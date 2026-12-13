using System.Globalization;

namespace LadderEditor.Core;

public sealed class TimerValues
{
    private static readonly ScalarType TimeType = Catalog.Scalar(Catalog.Dint)!;
    private readonly Tag _tag;
    public OperandBinding Reference { get; }

    internal TimerValues(Tag tag, OperandBinding reference)
    {
        _tag = tag;
        Reference = reference;
    }

    public string Preset => Read(Catalog.TimerPresetId);
    public string Accumulated => Read(Catalog.TimerAccumulatedId);

    public static bool TryParseMilliseconds(string? text, out int milliseconds) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out milliseconds) && milliseconds >= 0;

    private static bool IsTime(Guid id) => id == Catalog.TimerPresetId || id == Catalog.TimerAccumulatedId;

    public static string? WriteError(IReadOnlyList<ReferenceStep> path, string? value, bool toggle = false) => path switch
    {
        [.., MemberStep field] when IsTime(field.MemberId) && !TryParseMilliseconds(value, out _) =>
            "Enter a whole number from 0 to 2147483647 milliseconds.",
        [.., MemberStep field, BitStep { Bit: 31 }] when IsTime(field.MemberId) && (toggle || value is "true" or "1") =>
            "Timer PRE and ACC cannot be negative. Bit 31 can only be cleared.",
        _ => null
    };

    // Check sparse saved values, including timers inside structures and arrays, without expanding defaults.
    internal static bool HasNegativeTime(TagValue value) =>
        value.Members?.Any(entry => IsTime(entry.Key)
            ? !TryParseMilliseconds(Catalog.ScalarValue(TimeType, entry.Value), out _)
            : HasNegativeTime(entry.Value)) == true ||
        value.Elements?.Values.Any(HasNegativeTime) == true;

    public static TimerValues? For(LadderProject project, Routine routine, Instruction instruction, OperandDefinition operand) =>
        For(project, routine, instruction, operand, out _);

    internal static TimerValues? For(LadderProject project, Routine routine, Instruction instruction, OperandDefinition operand, out string? error)
    {
        error = null;
        return instruction.Operands.GetValueOrDefault(operand.Name) is { } binding &&
            TagReferences.ResolveValueTarget(project, routine, binding, operand, null, out error) is { } target
                ? new(target.Root, target.Reference) : null;
    }

    internal bool Enabled => Flag(Catalog.TimerEnabledId);
    internal bool Timing => Flag(Catalog.TimerTimingId);
    internal bool Done => Flag(Catalog.TimerDoneId);
    internal TagValue? Accumulator => _tag.Value.AtPath(Reference.Steps)?.Members?.GetValueOrDefault(Catalog.TimerAccumulatedId);

    internal void SetScanState(int accumulated, bool enabled, bool timing, bool done)
    {
        Write(Catalog.TimerAccumulatedId, accumulated.ToString(CultureInfo.InvariantCulture));
        SetFlag(Catalog.TimerEnabledId, enabled);
        SetFlag(Catalog.TimerTimingId, timing);
        SetFlag(Catalog.TimerDoneId, done);
    }

    public void Set(string? preset, string? accumulated)
    {
        Write(Catalog.TimerPresetId, preset);
        Write(Catalog.TimerAccumulatedId, accumulated);
    }

    private string Read(Guid id) => Catalog.ScalarValue(TimeType, _tag.Value.AtPath(Reference.Steps)?.Members?.GetValueOrDefault(id));

    private bool Flag(Guid id) =>
        _tag.Value.AtPath([.. Reference.Steps, new MemberStep(id)])?.Scalar is { } value &&
        (value.Trim() == "1" || bool.TryParse(value, out var flag) && flag);

    private void SetFlag(Guid id, bool value)
    {
        if (Flag(id) != value) _tag.Value.AtPath([.. Reference.Steps, new MemberStep(id)], create: true)!.Scalar = value ? "true" : "false";
    }

    private void Write(Guid id, string? value)
    {
        if (Read(id) == (value ?? "0")) return;
        _tag.Value.AtPath([.. Reference.Steps, new MemberStep(id)], create: true)!.Scalar = value;
    }
}
