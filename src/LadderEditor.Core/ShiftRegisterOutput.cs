using System.Globalization;
using System.Text.Json.Serialization;

namespace LadderEditor.Core;

public sealed record ShiftRegisterOutputSettings
{
    public bool ActiveLow { get; init; } = true;
    public bool HoldOnStop { get; init; }
    public bool HoldOnFault { get; init; }
    public int StopValue { get; init; }
    public int FaultValue { get; init; }

    // Retain separate policies from older projects until Hold Last is edited.
    [JsonIgnore]
    public bool? HoldLastSelection
    {
        get
        {
            if (HoldOnStop && HoldOnFault) return true;
            if (!HoldOnStop && !HoldOnFault && StopValue == 0 && FaultValue == 0) return false;
            return null;
        }
    }

    public ShiftRegisterOutputSettings WithHoldLast(bool holdLast) => this with
    {
        HoldOnStop = holdLast,
        HoldOnFault = holdLast,
        StopValue = 0,
        FaultValue = 0
    };
}

public static class ShiftRegisterOutput
{
    public const string Name = "SRO";
    public const string Data = "Data";
    public const string BitCount = "Bit Count";
    public const string SerialData = "Serial Data";
    public const string Clock = "Clock";
    public const string Latch = "Latch";
    public const string OutputEnable = "Output Enable";
    public const int DefaultBitCount = 8;
    public const int MaximumBitCount = 32;
    internal const string SignalWriteError = "This tag is driven by a shift register instruction.";
    private static readonly ShiftRegisterOutputSettings DefaultSettings = new();

    public static IReadOnlyList<string> PinOperands { get; } = Array.AsReadOnly(new[] { SerialData, Clock, Latch, OutputEnable });

    public static bool TryParseBitCount(string? text, out int count) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out count) && count is >= 1 and <= MaximumBitCount;

    public static bool TryGetBitCount(Instruction instruction, out int count)
    {
        if (!instruction.Operands.TryGetValue(BitCount, out var binding))
        {
            count = DefaultBitCount;
            return true;
        }

        count = 0;
        return binding is { Literal: not null, Steps.Count: 0 } && binding.TagId == Guid.Empty &&
            TryParseBitCount(binding.Literal, out count);
    }

    public static ShiftRegisterOutputSettings Settings(Instruction instruction) =>
        instruction.ShiftRegisterOutput ?? DefaultSettings;

    public static bool OwnsSignalTag(LadderProject project, Guid tagId) =>
        project.Routines.SelectMany(routine => routine.Rungs)
            .SelectMany(rung => ProjectRules.Paths(rung.Body))
            .SelectMany(path => path.Elements.OfType<Instruction>())
            .Any(instruction => instruction.Definition == Name && SignalTags(instruction).Contains(tagId));

    internal static IEnumerable<Guid> SignalTags(Instruction instruction) =>
        PinOperands.Select(name => instruction.Operands.GetValueOrDefault(name))
            .OfType<OperandBinding>()
            .Where(binding => binding is { Literal: null, Steps.Count: 0 } && binding.TagId != Guid.Empty)
            .Select(binding => binding.TagId);
}

internal sealed class SimulatedShiftRegister
{
    private readonly LadderProject _project;
    private readonly Routine _routine;
    private readonly OperandBinding _data;
    private readonly Tag?[] _signals;
    private readonly ShiftRegisterOutputSettings _settings;
    private readonly uint _mask;
    private uint _pending;
    private uint? _latched;
    private bool _transferNeeded;

    public SimulatedShiftRegister(LadderProject project, Routine routine, Instruction instruction)
    {
        _project = project;
        _routine = routine;
        _data = instruction.Operands[ShiftRegisterOutput.Data];
        _settings = ShiftRegisterOutput.Settings(instruction);
        if (!ShiftRegisterOutput.TryGetBitCount(instruction, out var count))
            throw new InvalidDataException("Invalid SRO Bit Count.");
        _mask = uint.MaxValue >> (ShiftRegisterOutput.MaximumBitCount - count);
        var tags = routine.PrivateTags.Concat(project.GlobalTags);
        _signals = ShiftRegisterOutput.PinOperands.Select(name =>
            instruction.Operands.GetValueOrDefault(name) is { } binding ? tags.First(tag => tag.Id == binding.TagId) : null).ToArray();
    }

    public IEnumerable<Guid> SignalTags => _signals.OfType<Tag>().Select(tag => tag.Id);

    public void InheritLatchedWord(SimulatedShiftRegister previous)
    {
        if (!_signals.Select(tag => tag?.Id).SequenceEqual(previous._signals.Select(tag => tag?.Id))) return;

        // Hold Last can retain the existing wire levels while the next transfer uses the new encoding.
        _latched = previous._latched;
        _transferNeeded = previous._transferNeeded || _mask != previous._mask || _settings.ActiveLow != previous._settings.ActiveLow;
    }

    public string? Stage(bool power, Tag system)
    {
        _pending = 0;
        if (!power) return null;

        if (TagReferences.ResolveValueTarget(_project, _routine, _data, system, out var error) is not { } source)
            return error ?? "SRO Data is unavailable.";
        var text = source.Root.Value.AtPath(source.Reference.Steps)?.Scalar ?? "0";
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var word))
            return "SRO Data must be a DINT value.";
        _pending = unchecked((uint)word);
        return null;
    }

    public void Publish() => Latch(_pending);

    public void ApplySafeState(SimulatorMode mode)
    {
        var fault = mode == SimulatorMode.Fault;
        var hold = fault ? _settings.HoldOnFault : _settings.HoldOnStop;
        if (hold && _latched.HasValue) return;
        var value = fault ? _settings.FaultValue : _settings.StopValue;
        Latch(hold ? 0 : unchecked((uint)value));
    }

    private void Latch(uint word)
    {
        word &= _mask;
        if (!_transferNeeded && word == _latched) return;

        // Model the stable electrical levels after the complete MSB-first transfer.
        _signals[0]!.Value.Scalar = ((word & 1) != 0) != _settings.ActiveLow ? "true" : "false";
        _signals[1]!.Value.Scalar = "false";
        _signals[2]!.Value.Scalar = "false";
        if (_signals[3] is { } enable) enable.Value.Scalar = "false";
        _latched = word;
        _transferNeeded = false;
    }
}
