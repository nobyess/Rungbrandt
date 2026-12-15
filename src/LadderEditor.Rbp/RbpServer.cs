using System.Buffers.Binary;
using System.Formats.Cbor;
using System.Net;
using System.Net.Sockets;
using LadderEditor.Core;

namespace LadderEditor.Rbp;

/// <summary>Opt-in, local read-only observer. This listener never owns the simulator's run state.</summary>
public sealed class RbpServer : IDisposable
{
    public const int DefaultPort = 47633;
    internal const int MaxRequest = 2048, MaxReply = 4096, MaxRead = 128, Clients = 4;
    internal const int WatchGroups = 8, WatchItems = 128;
    internal const int PollMs = 100, IdleMs = 30000;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _server;
    private readonly SimulatorRuntime _runtime;
    private readonly Func<string, bool> _include;
    private readonly Guid? _expectedProject;
    private readonly object _gate = new();
    private DirectorySnapshot? _directory;
    private int _disposed;
    private long _requests, _duplicates, _badFrames, _partialTimeouts;

    public RbpServer(SimulatorRuntime runtime, int port, Func<string, bool> include, Guid? expectedProject = null)
    {
        _runtime = runtime;
        _include = include;
        _expectedProject = expectedProject;
        // Fail publication before opening the port, including on excessively large catalogs.
        Directory();
        _listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        try { _listener.Start(Clients); }
        catch
        {
            _listener.Stop();
            _stop.Dispose();
            throw;
        }
        Endpoint = (IPEndPoint)_listener.LocalEndpoint;
        _server = Task.Run(ServeAsync);
    }

    public IPEndPoint Endpoint { get; }
    internal uint UptimeMs => _runtime.UptimeMs;
    internal void CountRequest() => Interlocked.Increment(ref _requests);
    internal void CountDuplicate() => Interlocked.Increment(ref _duplicates);
    internal void CountBadFrame() => Interlocked.Increment(ref _badFrames);

    internal void Diagnostics(CborWriter writer)
    {
        writer.WriteStartArray(9);
        writer.WriteUInt32(UptimeMs);
        var timing = _runtime.ScanDiagnostics();
        writer.WriteUInt32(timing.PeakScanUs);
        writer.WriteNull(); // No scan-driven communication service loop on the simulator.
        writer.WriteUInt32(timing.Overruns);
        Counter(ref _partialTimeouts);
        Counter(ref _badFrames);
        Counter(ref _requests);
        Counter(ref _duplicates);
        writer.WriteUInt32(0);
        writer.WriteEndArray();

        void Counter(ref long counter) => writer.WriteUInt32((uint)Math.Min(uint.MaxValue, Interlocked.Read(ref counter)));
    }

    internal DirectorySnapshot Directory()
    {
        lock (_gate)
        {
            if (_directory?.Publication.IsCurrent == true) return _directory;
            var publication = _runtime.CreatePublication(_include);
            if (_expectedProject.HasValue && publication.ProjectId != _expectedProject)
                throw new InvalidDataException("The simulator project changed. Enable sharing again for this project.");
            return _directory = new DirectorySnapshot(publication);
        }
    }

    internal sealed class DirectorySnapshot(SimulatorPublication publication)
    {
        public SimulatorPublication Publication { get; } = publication;
        public Dictionary<Guid, PublishedTag> Keys { get; } = publication.Tags.ToDictionary(tag => tag.Key);
        public Dictionary<string, PublishedTag> Paths { get; } =
            publication.Tags.ToDictionary(tag => tag.Path, StringComparer.OrdinalIgnoreCase);
    }

    private async Task ServeAsync()
    {
        var token = _stop.Token;
        var tasks = new Task[Clients];
        Array.Fill(tasks, Task.CompletedTask);
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                var slot = Array.FindIndex(tasks, task => task.IsCompleted);
                if (slot < 0) client.Dispose();
                else tasks[slot] = Task.Run(() => ServeClientAsync(client, token));
            }
        }
        catch (Exception error) when (token.IsCancellationRequested &&
            error is OperationCanceledException or ObjectDisposedException or SocketException) { }
        finally { await Task.WhenAll(tasks).ConfigureAwait(false); }
    }

    private async Task ServeClientAsync(TcpClient client, CancellationToken token)
    {
        using var connection = client;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        var session = new RbpSession(this);
        var buffer = new byte[MaxRequest + 8];
        try
        {
            client.NoDelay = true;
            using var stream = client.GetStream();
            while (!token.IsCancellationRequested)
            {
                deadline.CancelAfter(IdleMs);
                await stream.ReadExactlyAsync(buffer.AsMemory(0, 1), deadline.Token).ConfigureAwait(false);
                int size;
                try
                {
                    await ReceiveUntilAsync(1, 6).ConfigureAwait(false);
                    size = RbpFrame.PayloadSize(buffer, session.Identified ? MaxRequest : 64);
                    await ReceiveUntilAsync(6, size + 8).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    Interlocked.Increment(ref _partialTimeouts);
                    return;
                }
                RbpFrame.CheckCrc(buffer.AsSpan(0, size + 8));
                deadline.CancelAfter(Timeout.Infinite);
                var reply = session.Process(buffer.AsMemory(6, size));
                if (reply is null) continue;
                deadline.CancelAfter(2000);
                await stream.WriteAsync(reply, deadline.Token).ConfigureAwait(false);
            }

            async Task ReceiveUntilAsync(int offset, int end)
            {
                while (offset < end)
                {
                    deadline.CancelAfter(2000);
                    int count = await stream.ReadAsync(buffer.AsMemory(offset, end - offset), deadline.Token).ConfigureAwait(false);
                    if (count == 0) throw new EndOfStreamException();
                    offset += count;
                }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or CborContentException or InvalidOperationException or OverflowException)
        {
            CountBadFrame();
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        _listener.Stop();
        _server.GetAwaiter().GetResult();
        _stop.Dispose();
    }
}

internal static class RbpFrame
{
    private const int HeaderSize = 6;

    public static int PayloadSize(byte[] buffer, int limit)
    {
        var length = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(4));
        if (!buffer.AsSpan(0, 4).SequenceEqual("RB\x01\x00"u8) || length == 0 || length > limit)
            throw new InvalidDataException("Invalid RBP 1 request header.");
        return length;
    }

    public static void CheckCrc(ReadOnlySpan<byte> frame)
    {
        if (Crc(frame[..^2]) != BinaryPrimitives.ReadUInt16BigEndian(frame[^2..]))
            throw new InvalidDataException("Invalid RBP checksum.");
    }

    public static byte[] Reply(CborWriter payload)
    {
        if (payload.BytesWritten > RbpServer.MaxReply) throw new InvalidDataException("Reply exceeds RBP budget.");
        var frame = new byte[HeaderSize + payload.BytesWritten + 2];
        "RB\x01\x01"u8.CopyTo(frame);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4), (ushort)payload.BytesWritten);
        payload.Encode(frame.AsSpan(HeaderSize));
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(frame.Length - 2), Crc(frame.AsSpan(0, frame.Length - 2)));
        return frame;
    }

    private static ushort Crc(ReadOnlySpan<byte> bytes)
    {
        int crc = 0xffff;
        foreach (byte octet in bytes)
        {
            crc ^= octet << 8;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 0x8000) == 0 ? crc << 1 : (crc << 1) ^ 0x1021;
        }
        return unchecked((ushort)crc);
    }
}
