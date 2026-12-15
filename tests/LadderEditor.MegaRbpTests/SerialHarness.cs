using System.Diagnostics;

namespace LadderEditor.MegaRbpTests;

// The host executable advances the Arduino clock only when asked. Commands use
// hex so Windows text-mode pipes cannot translate CR/LF bytes inside a frame.
internal sealed class SerialHarness(string executable) : Stream
{
    private readonly Process _process = Process.Start(new ProcessStartInfo(executable)
    {
        RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false
    })!;
    private ReadOnlyMemory<byte> _reply;
    internal Task<int>? PendingRead { get; set; }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        PendingRead is { } blocked ? new(blocked.WaitAsync(cancellationToken)) : base.ReadAsync(buffer, cancellationToken);

    internal byte[] Exchange(ReadOnlySpan<byte> input, int elapsed = 0, bool blocked = false) =>
        Command(input.IsEmpty ? "-" : Convert.ToHexString(input), elapsed, blocked);

    internal void Simulate(string action) =>
        Program.Check(Command(action, 0, false).Length == 0, $"Unexpected serial output simulating {action}.");

    // Test fixture input, outside the serial link. Change a 32-bit scalar between scans.
    internal void SetScalar(int slot, uint bits)
    {
        if (Command($"!{slot}:{bits:X8}", 0, false).Length != 0)
            throw new InvalidDataException("Unexpected serial output while setting up a sample.");
    }

    internal byte[] Command(string command, int elapsed = 0, bool blocked = false)
    {
        _process.StandardInput.WriteLine($"{elapsed} {(blocked ? 0 : 3)} {command}");
        var reply = _process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        return Convert.FromHexString(reply ?? throw new EndOfStreamException("Host firmware stopped unexpectedly."));
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (!_reply.IsEmpty) throw new IOException("Previous reply was not consumed.");
        _reply = Exchange(buffer.AsSpan(offset, count), elapsed: 200);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var size = Math.Min(3, Math.Min(count, _reply.Length));
        _reply.Span[..size].CopyTo(buffer.AsSpan(offset));
        _reply = _reply[size..];
        return size;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _process.StandardInput.Close();
            if (!_process.WaitForExit(2000)) _process.Kill();
            _process.Dispose();
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override void Flush() { }
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
