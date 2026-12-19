using System.Formats.Cbor;

namespace Rbp.Client;

public sealed record CommandResult(string Mode, uint Scan);

/// <summary>A complete, matching reply confirmed that the command was rejected.
/// A lost or malformed reply cannot make that guarantee.</summary>
public sealed class CommandRejectedException : Exception
{
    public int Code { get; }

    internal CommandRejectedException(int code, string message) : base(message) => Code = code;
}

public sealed partial class Connection
{
    private const int WriteEngineering = 12, SetMode = 13, ButtonLease = 14;

    public bool SupportsEngineeringWrites => SupportsEngineeringReads && (_services & 0x0800) != 0;
    public bool SupportsModeControl => SupportsEngineeringReads && (_services & 0x1000) != 0;
    public bool SupportsButtonLeases => SupportsEngineeringReads && (_services & 0x2000) != 0;

    /// <summary>Write a compiled engineering slot. Operations are set (0), toggle BOOL (1),
    /// set bit (2) and toggle bit (3). Pass the parent DINT or UDINT type for a bit.</summary>
    public Task<CommandResult> WriteEngineeringAsync(ushort slot, Scalar type, int operation,
        uint raw, int bit, CancellationToken token)
    {
        if (type is not (Scalar.BOOL or Scalar.DINT or Scalar.UDINT or Scalar.REAL))
            throw new ArgumentOutOfRangeException(nameof(type));
        if (operation is < 0 or > 3 || operation == 1 && type != Scalar.BOOL ||
            operation >= 2 && type is not (Scalar.DINT or Scalar.UDINT))
            throw new ArgumentOutOfRangeException(nameof(operation), "This operation is unavailable for the selected type.");
        if (operation < 2 ? bit != 0 : bit is < 0 or > 31)
            throw new ArgumentOutOfRangeException(nameof(bit));
        if (operation is 1 or 3 && raw != 0 || (type == Scalar.BOOL || operation == 2) && raw > 1 ||
            type == Scalar.REAL && !float.IsFinite(BitConverter.UInt32BitsToSingle(raw)))
            throw new ArgumentOutOfRangeException(nameof(raw));

        return CommandAsync(WriteEngineering, SupportsEngineeringWrites, 6, w =>
        {
            w.WriteUInt32(slot);
            w.WriteInt32((int)type);
            w.WriteInt32(operation);
            w.WriteUInt32(raw);
            w.WriteInt32(bit);
        }, token);
    }

    public Task<CommandResult> SetModeAsync(bool run, CancellationToken token) =>
        CommandAsync(SetMode, SupportsModeControl, 2, w => w.WriteInt32(run ? 1 : 0), token);

    public Task<CommandResult> SetButtonLeaseAsync(ushort slot, bool held, uint lease, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfZero(lease);
        return CommandAsync(ButtonLease, SupportsButtonLeases, 4, w =>
        {
            w.WriteUInt32(slot);
            w.WriteBoolean(held);
            w.WriteUInt32(lease);
        }, token);
    }

    private Task<CommandResult> CommandAsync(int service, bool supported, int count,
        Action<CborWriter> arguments, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_peer == null) throw new InvalidOperationException("Open a connection first.");
        if (!supported) throw new InvalidDataException("This command requires USB or paired Secure TCP with compatible firmware.");
        if (_verifiedBuild is not { } build)
            throw new InvalidOperationException("Verify the controller build on this connection before sending commands.");
        token.ThrowIfCancellationRequested();
        return RequestAsync(service, count, w =>
        {
            w.WriteByteString(build);
            arguments(w);
        }, r =>
        {
            Begin(r, 2);
            var result = new CommandResult(Mode(r), r.ReadUInt32());
            r.ReadEndArray();
            return result;
        }, token);
    }
}
