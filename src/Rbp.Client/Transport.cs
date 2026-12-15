using System.Buffers.Binary;
using System.IO.Ports;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;

namespace Rbp.Client;

/// <summary>The secure editor socket closed during negotiation. No session was established.</summary>
public sealed class RbpHandshakeClosedException : AuthenticationException
{
    internal RbpHandshakeClosedException(IOException cause)
        : base("Secure TCP closed during the handshake. Check for another connected editor or an interrupted connection.", cause) { }
}

public sealed partial class Connection
{
    private TcpClient? _tcp;
    private SerialPort? _port;
    private Stream? _stream;
    private bool _started, _disposed;
    private bool Serial => _tcp is null;
    private bool _secureEngineering;

    /// <summary>True only on a successfully authenticated, explicitly paired editor link.</summary>
    public bool IsSecureEngineering => !_disposed && _secureEngineering;

    public static string[] SerialPorts() => SerialPort.GetPortNames().Order(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Connect to the local simulator on loopback only.</summary>
    public Task<Peer> OpenAsync(int port, CancellationToken token) =>
        OpenPlainAsync(IPAddress.Loopback.ToString(), port, token);

    /// <summary>Open a read-only, unauthenticated Standard TCP session on a trusted network.</summary>
    public Task<Peer> OpenAsync(RbpTcpEndpoint endpoint, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        return OpenPlainAsync(endpoint.Host, endpoint.Port, token);
    }

    private Task<Peer> OpenPlainAsync(string host, int port, CancellationToken token) => OpenCoreAsync(async () =>
    {
        _tcp = new TcpClient { NoDelay = true };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(2000);
        try { await _tcp.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Connection timed out.");
        }
        _stream = _tcp.GetStream();
    }, token);

    /// <summary>Authenticate both peers before exchanging RBP frames over TCP.</summary>
    public async Task<Peer> OpenAsync(RbpNetworkEndpoint endpoint, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        try
        {
            return await OpenCoreAsync(async () =>
            {
                _tcp = new TcpClient { NoDelay = true };
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    await _tcp.ConnectAsync(endpoint.Host, endpoint.Port, timeout.Token).ConfigureAwait(false);
                    var tls = new SslStream(_tcp.GetStream());
                    _stream = tls;
                    try { await endpoint.AuthenticateAsync(tls, timeout.Token).ConfigureAwait(false); }
                    catch (IOException ex) when (endpoint.EngineeringTls12 && !timeout.IsCancellationRequested &&
                        HandshakeSocketClosed(ex, _tcp.Client))
                    {
                        // A busy ESP32 closes the socket before speaking TLS.
                        // Certificate failures and TLS alerts remain terminal.
                        throw new RbpHandshakeClosedException(ex);
                    }
                    _secureEngineering = endpoint.Engineering;
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new TimeoutException("The TLS connection timed out.");
                }
            }, token).ConfigureAwait(false);
        }
        catch (IOException ex) when (_stream is SslStream && !token.IsCancellationRequested)
        {
            // TLS 1.3 can surface rejection of our certificate as EOF or a fatal alert
            // on the first read. Stop monitoring until the operator checks the pairing.
            throw new AuthenticationException("The controller closed the TLS session before identification. Check client authorization.", ex);
        }
    }

    // SslStream reports a TCP reset via SocketException, but a clean EOF
    // during negotiation can surface as an IOException with no inner error.
    private static bool HandshakeSocketClosed(IOException error, Socket socket) =>
        error.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted } ||
        error.InnerException is null && socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0;

    /// <summary>Open an explicitly selected local RBP controller at 115200 baud, 8-N-1.</summary>
    public Task<Peer> OpenAsync(string serialPort, CancellationToken token) => OpenCoreAsync(async () =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serialPort);
        _port = new SerialPort(serialPort, 115200, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None, DtrEnable = false, RtsEnable = false,
            ReadTimeout = 40, WriteTimeout = 500
        };
        try
        {
            await Task.Run(_port.Open, token).ConfigureAwait(false);
            // Some USB adapters reset the board when the port opens. Let its bootloader finish.
            await Task.Delay(1500, token).ConfigureAwait(false);
            _port.DiscardInBuffer();
        }
        catch (InvalidOperationException ex) { throw SerialClosed(ex); }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException($"Cannot open {serialPort}. Close other serial monitors and check access to this port.", ex);
        }
    }, token);

    /// <summary>Use serial framing on an owned duplex stream that supports cancellable reads and writes.</summary>
    public Task<Peer> OpenAsync(Stream serialStream, CancellationToken token) => OpenCoreAsync(() =>
    {
        ArgumentNullException.ThrowIfNull(serialStream);
        if (!serialStream.CanRead || !serialStream.CanWrite)
            throw new ArgumentException("A duplex stream is required.", nameof(serialStream));
        _stream = serialStream;
        return Task.CompletedTask;
    }, token);

    private async Task<Peer> OpenCoreAsync(Func<Task> connect, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_started) throw new InvalidOperationException("Use a new connection for each session.");
        _started = true;
        var previous = _stats.Errors;
        try
        {
            await connect().ConfigureAwait(false);
            return await IdentifyAsync(token).ConfigureAwait(false);
        }
        catch
        {
            if (!token.IsCancellationRequested && _stats.Errors == previous) _stats.Errors++;
            Dispose();
            throw;
        }
    }

    // Windows can surface a physical unplug as InvalidOperationException. Translate
    // it only at the serial I/O boundary so malformed CBOR remains a protocol error.
    private static IOException SerialClosed(InvalidOperationException cause) =>
        new("The serial connection closed.", cause);

    private async Task SendAsync(byte[] bytes, CancellationToken token)
    {
        try
        {
            if (_port != null)
                await Task.Run(() => _port.Write(bytes, 0, bytes.Length), token).ConfigureAwait(false);
            else
                await _stream!.WriteAsync(bytes, token).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (Serial) { throw SerialClosed(ex); }
    }

    private async Task<ReadOnlyMemory<byte>> ReadFrameAsync(CancellationToken token)
    {
        if (Serial) return await ReadSerialFrameAsync(token).ConfigureAwait(false);
        var header = new byte[6];
        await _stream!.ReadExactlyAsync(header, token).ConfigureAwait(false);
        _stats.BytesReceived += header.Length;
        int count = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
        Check(header.AsSpan(..4).SequenceEqual("RB\x01\x01"u8) && count > 0 && count <= _maxReply);
        var bytes = new byte[8 + count];
        header.CopyTo(bytes, 0);
        await _stream.ReadExactlyAsync(bytes.AsMemory(6), token).ConfigureAwait(false);
        _stats.BytesReceived += bytes.Length - 6;
        if (!ValidCrc(bytes))
        {
            _stats.CrcErrors++;
            throw new IOException("Bad RBP reply checksum.");
        }
        return bytes.AsMemory(6, count);
    }

    // SerialPort.BaseStream on Windows can ignore read cancellation. Short synchronous reads
    // on a worker bound cancellation latency without leaving an orphan reader on the port.
    private readonly byte[] _input = new byte[512];
    private int _position, _available;

    private Task<int> FillAsync(CancellationToken token)
    {
        if (_port == null) return _stream!.ReadAsync(_input, token).AsTask();
        return Task.Run(() =>
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try { return _port.Read(_input, 0, _input.Length); }
                catch (TimeoutException) { }
            }
        }, token);
    }

    private async Task<ReadOnlyMemory<byte>> ReadSerialFrameAsync(CancellationToken token)
    {
        var frame = new byte[_maxReply + 8];
        int used = 0, length = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (_position == _available)
            {
                using var gap = CancellationTokenSource.CreateLinkedTokenSource(token);
                if (used != 0) gap.CancelAfter(250);
                try { _available = await FillAsync(gap.Token).ConfigureAwait(false); }
                catch (InvalidOperationException ex) { throw SerialClosed(ex); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    _stats.Errors++;
                    used = 0;
                    continue;
                }
                // A synchronous port read can complete just beyond the gap. Search the
                // returned bytes for a fresh frame instead of appending them to a stale one.
                if (gap.IsCancellationRequested)
                {
                    _stats.Errors++;
                    used = 0;
                }
                if (_available == 0) throw new EndOfStreamException("The serial link closed.");
                _stats.BytesReceived += _available;
                _position = 0;
            }
            var b = _input[_position++];
            if (used == 0 && b != 'R') continue;
            if (used == 1 && b != 'B')
            {
                used = b == 'R' ? 1 : 0;
                continue;
            }
            frame[used++] = b;
            if (used == 6)
            {
                length = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(4));
                if (frame[2] != 1 || frame[3] != 1 || length < 1 || length > _maxReply)
                {
                    _stats.Errors++;
                    // Preserve any new frame prefix that falls within the invalid header.
                    int prefix = frame.AsSpan(2, 4).IndexOf("RB"u8);
                    used = prefix >= 0 ? 4 - prefix : b == 'R' ? 1 : 0;
                    if (used > 0) Array.Copy(frame, 6 - used, frame, 0, used);
                }
            }
            if (used < 8 || used != length + 8) continue;
            if (ValidCrc(frame.AsSpan(0, used))) return frame.AsMemory(6, length);
            _stats.Errors++;
            _stats.CrcErrors++;
            used = 0;
        }
    }

    private static bool ValidCrc(ReadOnlySpan<byte> frame) =>
        BinaryPrimitives.ReadUInt16BigEndian(frame[^2..]) == Crc(frame[..^2]);

    private static ushort Crc(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (var b in data)
        {
            crc ^= (ushort)(b << 8);
            for (var bit = 0; bit < 8; bit++)
                crc = (ushort)((crc << 1) ^ ((crc & 0x8000) != 0 ? 0x1021 : 0));
        }
        return crc;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _tcp?.Dispose();
        _stream?.Dispose();
        try { _port?.Dispose(); }
        catch (IOException) { } // A physically unplugged USB port may fail the final flush.
    }
}
