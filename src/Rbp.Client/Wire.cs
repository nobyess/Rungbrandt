using System.Buffers.Binary;
using System.Diagnostics;
using System.Formats.Cbor;

namespace Rbp.Client;

public sealed partial class Connection
{
    private static readonly string[] Errors =
    [
        "Success", "Unsupported service", "Bad request", "Session lost", "Out of order",
        "Transaction conflict", "Tag not found or unpublished", "Access denied", "Type mismatch",
        "Out of range", "Limit exceeded", "Busy", "No watch group", "Invalid mode",
        "No project loaded", "Internal error"
    ];

    internal sealed class Counters
    {
        internal long Requests, Errors, Retries, Timeouts, CrcErrors, Unmatched, Replies;
        internal long BytesSent, BytesReceived;
        internal double TotalMs, LastMs;
    }

    private readonly Counters _stats;
    private int _active, _pollMs, _maxPollMs, _pollAtSend;
    private long _lastPoll, _sentAt;
    private bool _broken;

    public Connection() : this(new Counters()) { }
    internal Connection(Counters stats) => _stats = stats;
    public Metrics Metrics => new(_stats.Requests, _stats.Errors, _stats.Retries, _stats.Timeouts, _stats.CrcErrors,
        _stats.Unmatched, _stats.Replies == 0 ? 0 : _stats.TotalMs / _stats.Replies, _stats.LastMs, _pollMs)
        { BytesSent = _stats.BytesSent, BytesReceived = _stats.BytesReceived };

    private async Task<T> RequestAsync<T>(int service, int count, Action<CborWriter>? write,
        Func<CborReader, T> parse, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_broken || (service != 1 && _peer == null))
            throw new InvalidOperationException("Open a new RBP connection first.");
        if (service != 1 && (_services & (1 << (service - 1))) == 0)
            throw new InvalidDataException($"Service {service} is unavailable on this controller.");
        if (Interlocked.Exchange(ref _active, 1) != 0)
            throw new InvalidOperationException("Wait for the current RBP request to finish.");
        long errors = _stats.Errors;
        try
        {
            return await ExchangeAsync(service, count, write, parse, token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && _stats.Errors == errors) _stats.Errors++;
            if (ex is CborContentException or OverflowException or InvalidOperationException)
                throw new InvalidDataException("Malformed RBP reply.", ex);
            throw;
        }
        finally { Volatile.Write(ref _active, 0); }
    }

    /// <summary>Wait for the next polling interval without reserving the link.
    /// The actual request also enforces this limit, including after a backoff.</summary>
    public async Task WaitForPollAsync(CancellationToken token)
    {
        while (_lastPoll != 0)
        {
            var remaining = _pollMs - Stopwatch.GetElapsedTime(_lastPoll).TotalMilliseconds;
            if (remaining <= 0) break;
            await Task.Delay((int)Math.Ceiling(remaining), token).ConfigureAwait(false);
        }
    }

    private async Task<T> ExchangeAsync<T>(int service, int count, Action<CborWriter>? write,
        Func<CborReader, T> parse, CancellationToken token)
    {
        bool handshake = service == 1, periodic = service is 2 or 5 or 7 or 8 or 9 or 11;
        bool command = service is WriteEngineering or SetMode or ButtonLease;
        for (int busy = 0; ; busy++)
        {
            if (!handshake && _tx == uint.MaxValue) throw new IOException("Renewing RBP session.");
            uint tx = handshake ? 0 : _tx + 1;
            var writer = new CborWriter();
            writer.WriteStartArray(4);
            writer.WriteByteString(_session);
            writer.WriteUInt32(tx);
            writer.WriteInt32(service);
            writer.WriteStartArray(count);
            write?.Invoke(writer);
            writer.WriteEndArray();
            writer.WriteEndArray();
            if (writer.BytesWritten > _maxRequest) throw new InvalidDataException("Request exceeds the negotiated limit.");
            var request = Frame(writer);
            if (periodic) await WaitForPollAsync(token).ConfigureAwait(false);

            // A canceled send, partial frame, lost terminal reply or malformed response
            // abandons the session. Only a matching complete reply unlocks the next tx.
            _broken = true;
            _tx = tx;
            _pollAtSend = _pollMs;
            _sentAt = Stopwatch.GetTimestamp();
            if (periodic) _lastPoll = _sentAt;
            _stats.Requests++;
            var (reader, result) = await TransactAsync(request, tx, command, token).ConfigureAwait(false);
            if (result == 0)
            {
                var value = parse(reader);
                Finish(reader);
                Complete();
                if (periodic && _peer != null)
                {
                    if (_stats.LastMs > _pollMs) BackOff();
                    else _pollMs = Math.Max(_peer.PollMs, _pollMs - Math.Max(1, _peer.PollMs / 8));
                }
                return value;
            }

            ushort? detail = ReadNull(reader) ? null : UInt16(reader);
            Finish(reader);
            Check(result < Errors.Length);
            if (result is 3 or 4 or 5) throw new IOException(Errors[result]);
            if (result == 11) Check(detail > 0);
            else if (command) Check(detail is null);
            Complete();
            _stats.Errors++;
            if (command)
                throw new CommandRejectedException(result, $"{Errors[result]} (service {service}).");
            if (result == 11 && busy < 2)
            {
                BackOff();
                await Task.Delay(detail!.Value, token).ConfigureAwait(false);
                continue; // BUSY consumed the transaction. A handshake keeps the original nonce.
            }
            throw new InvalidDataException($"{Errors[result]} (service {service}).");
        }
    }

    private void Complete()
    {
        _stats.LastMs = Stopwatch.GetElapsedTime(_sentAt).TotalMilliseconds;
        _stats.TotalMs += _stats.LastMs;
        _stats.Replies++;
        _broken = false;
    }

    private void BackOff() => _pollMs = Math.Min(_maxPollMs, _pollMs * 2);

    private async Task<(CborReader Reader, ushort Result)> TransactAsync(byte[] request, uint tx, bool command,
        CancellationToken token)
    {
        for (int retry = 0; ; retry++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(Serial ? 1000 : 2000);
            bool sent = false;
            try
            {
                await SendAsync(request, timeout.Token).ConfigureAwait(false);
                _stats.BytesSent += request.Length;
                sent = true;
                while (true)
                {
                    var payload = await ReadFrameAsync(timeout.Token).ConfigureAwait(false);
                    var reader = new CborReader(payload, CborConformanceMode.Canonical);
                    Begin(reader, 4);
                    var sid = reader.ReadByteString();
                    Check(sid.Length == 8);
                    if (reader.ReadUInt32() != tx || (tx != 0 && !sid.SequenceEqual(_session)))
                    {
                        _stats.Unmatched++;
                        continue;
                    }
                    var result = UInt16(reader);
                    if (tx == 0)
                    {
                        Check(sid.Any(b => b != 0) == (result == 0));
                        if (result == 0)
                        {
                            // A late reply to a previous handshake has tx=0 too. Match its nonce.
                            Begin(reader, 6);
                            if (!reader.ReadByteString().SequenceEqual(_nonce))
                            {
                                _stats.Unmatched++;
                                continue;
                            }
                            _session = sid;
                        }
                    }
                    return (reader, result);
                }
            }
            catch (TimeoutException)
            {
                // A serial driver write timeout may have sent only part of the frame.
                _stats.Timeouts++;
                throw;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                _stats.Errors++;
                _stats.Timeouts++;
                // Never repeat a command. A missing confirmation leaves its outcome unknown
                // and _broken true, even if the transport could normally replay a read.
                if (command || !sent || !Serial || retry >= 2)
                    throw new TimeoutException(tx == 0 && Serial
                        ? "No RBP response. Check the selected port and that RBP serial firmware is running."
                        : $"RBP transaction {tx} timed out.");
                _stats.Retries++;
                BackOff();
            }
        }
    }

    private static ushort UInt16(CborReader r) => checked((ushort)r.ReadUInt32());

    private static void Finish(CborReader r)
    {
        r.ReadEndArray();
        Check(r.BytesRemaining == 0);
    }

    private static byte[] Frame(CborWriter writer)
    {
        var bytes = new byte[8 + writer.BytesWritten];
        "RB\x01\x00"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(4), (ushort)writer.BytesWritten);
        writer.Encode(bytes.AsSpan(6));
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(^2), Crc(bytes.AsSpan(..^2)));
        return bytes;
    }
}
