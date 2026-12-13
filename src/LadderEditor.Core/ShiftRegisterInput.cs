using System.Globalization;

namespace LadderEditor.Core;

public sealed record ShiftRegisterInputSettings
{
    public bool ActiveLow { get; init; } = true;
}

public static class ShiftRegisterInput
{
    public const string Name = "SRI";
    public const string Destination = "Destination";
    public const string BitCount = "Bit Count";
    public const string SerialData = "Serial Data";
    public const string Clock = "Clock";
    public const string Load = "Load";
    public const int DefaultBitCount = ShiftRegisterOutput.DefaultBitCount;
    public const int MaximumBitCount = ShiftRegisterOutput.MaximumBitCount;
    public const int LoadPin = 0;
    public const int ClockPin = 2;
    public const int DataPin = 15;

    public static IReadOnlyList<string> PinOperands { get; } = Array.AsReadOnly(new[] { SerialData, Clock, Load });

    public static bool ActiveLow(Instruction instruction) => instruction.ShiftRegisterInput?.ActiveLow ?? true;

    public static bool TryParseBitCount(string? text, out int count) => ShiftRegisterOutput.TryParseBitCount(text, out count);

    public static bool TryGetBitCount(Instruction instruction, out int count) => ShiftRegisterOutput.TryGetBitCount(instruction, out count);

    internal static string? ReservedRole(int pin) => pin switch
    {
        LoadPin => Load,
        ClockPin => Clock,
        DataPin => SerialData,
        _ => null
    };

    internal static IEnumerable<Guid> OutputTags(Instruction instruction) =>
        PinOperands.Skip(1).Select(name => instruction.Operands.GetValueOrDefault(name))
            .OfType<OperandBinding>().Where(binding => binding is { Literal: null, Steps.Count: 0 })
            .Select(binding => binding.TagId);

    internal static bool OwnsOutputTag(LadderProject project, Guid tagId) => IoConfiguration.Instructions(project)
        .Any(instruction => instruction.Definition == Name && OutputTags(instruction).Contains(tagId));
}

internal sealed class SimulatedShiftRegisterInput
{
    private readonly LadderProject _project;
    private readonly Routine _routine;
    private readonly OperandBinding _destination;
    private readonly Tag _data;
    private readonly Tag _clock;
    private readonly Tag _load;
    private readonly uint _mask;
    private readonly bool _activeLow;

    public SimulatedShiftRegisterInput(LadderProject project, Routine routine, Instruction instruction)
    {
        _project = project;
        _routine = routine;
        _destination = instruction.Operands[ShiftRegisterInput.Destination];
        _data = Signal(ShiftRegisterInput.SerialData);
        _clock = Signal(ShiftRegisterInput.Clock);
        _load = Signal(ShiftRegisterInput.Load);
        ShiftRegisterInput.TryGetBitCount(instruction, out var count);
        _mask = uint.MaxValue >> (ShiftRegisterInput.MaximumBitCount - count);
        _activeLow = ShiftRegisterInput.ActiveLow(instruction);

        Tag Signal(string role) => routine.PrivateTags.Concat(project.GlobalTags)
            .First(tag => tag.Id == instruction.Operands[role].TagId);
    }

    public IEnumerable<Guid> OutputTags => [_clock.Id, _load.Id];

    public string? Capture(bool power)
    {
        if (!power) return null;
        if (TagReferences.ResolveValueTarget(_project, _routine, _destination, null, out var error) is not { } target)
            return error ?? "SRI Destination is unavailable.";

        // The simulator holds the assigned Serial Data tag steady throughout the transfer.
        var high = bool.TryParse(_data.Value.Scalar, out var value) && value;
        var word = high != _activeLow ? unchecked((int)_mask) : 0;
        target.Root.Value.AtPath(target.Reference.Steps, create: true)!.Scalar = word.ToString(CultureInfo.InvariantCulture);
        SetIdle();
        return null;
    }

    public void SetIdle()
    {
        _clock.Value.Scalar = "false";
        _load.Value.Scalar = "true";
    }
}
