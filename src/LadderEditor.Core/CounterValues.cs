using System.Globalization;

namespace LadderEditor.Core;

internal readonly struct CounterValues(Tag root, OperandBinding reference)
{
    private static readonly ScalarType CountType = Catalog.Scalar(Catalog.Dint)!;

    private TagValue? Instance => root.Value.AtPath(reference.Steps);
    public string Preset => ReadCount(Catalog.CounterPresetId);
    public string Accumulated => ReadCount(Catalog.CounterAccumulatedId);

    public void Scan(bool countingUp, bool power, bool firstScan)
    {
        var edge = countingUp ? Catalog.CounterCountUpId : Catalog.CounterCountDownId;
        var accumulated = int.Parse(Accumulated, CultureInfo.InvariantCulture);
        if (power && !firstScan && !Flag(edge))
        {
            if (countingUp && accumulated == int.MaxValue)
                SetFlag(Catalog.CounterOverflowId, true);
            else if (!countingUp && accumulated == int.MinValue)
                SetFlag(Catalog.CounterUnderflowId, true);
            accumulated = unchecked(accumulated + (countingUp ? 1 : -1));
            Write(Catalog.CounterAccumulatedId, accumulated.ToString(CultureInfo.InvariantCulture));
        }
        SetFlag(edge, power);
        SetFlag(Catalog.CounterDoneId, accumulated >= int.Parse(Preset, CultureInfo.InvariantCulture));
    }

    public void Reset()
    {
        if (Accumulated != "0") Write(Catalog.CounterAccumulatedId, "0");
        SetFlag(Catalog.CounterDoneId, false);
        SetFlag(Catalog.CounterOverflowId, false);
        SetFlag(Catalog.CounterUnderflowId, false);
    }

    public static CounterValues? For(LadderProject project, Routine routine, Instruction instruction, OperandDefinition operand,
        out string? error)
    {
        error = null;
        return instruction.Operands.GetValueOrDefault(operand.Name) is { } binding &&
            TagReferences.ResolveValueTarget(project, routine, binding, operand, null, out error) is { } target
                ? new(target.Root, target.Reference) : null;
    }

    private string ReadCount(Guid id) => Catalog.ScalarValue(CountType, Instance?.Members?.GetValueOrDefault(id));

    private bool Flag(Guid id) => Instance?.Members?.GetValueOrDefault(id)?.Scalar is { } value &&
        (value.Trim() == "1" || bool.TryParse(value, out var flag) && flag);

    private void SetFlag(Guid id, bool value)
    {
        if (Flag(id) != value) Write(id, value ? "true" : "false");
    }

    private void Write(Guid id, string value) =>
        root.Value.AtPath([.. reference.Steps, new MemberStep(id)], create: true)!.Scalar = value;
}
