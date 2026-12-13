using LadderEditor.Core;

namespace LadderEditor;

internal sealed record InstanceValueFields(OperandDefinition Operand, Guid PresetId, Guid AccumulatedId, bool UsesMilliseconds)
{
    public static InstanceValueFields? For(InstructionDefinition? definition)
    {
        if (definition?.TimerOperand is { } timer)
            return new(timer, Catalog.TimerPresetId, Catalog.TimerAccumulatedId, true);
        return definition?.CounterOperand is { } counter
            ? new(counter, Catalog.CounterPresetId, Catalog.CounterAccumulatedId, false) : null;
    }

    public OperandBinding Member(OperandBinding reference, InstructionField field) =>
        reference.WithMember(field == InstructionField.Preset ? PresetId : AccumulatedId);

    public InstanceValues? Resolve(LadderProject project, Routine routine, Instruction instruction) =>
        instruction.Operands.GetValueOrDefault(Operand.Name) is { } binding &&
        TagReferences.ResolveValueTarget(project, routine, binding, Operand) is { } target
            ? new(target.Root, target.Reference, this) : null;
}

internal sealed record InstanceValues(Tag Root, OperandBinding Reference, InstanceValueFields Fields)
{
    private static readonly ScalarType Dint = Catalog.Scalar(Catalog.Dint)!;

    public string Read(InstructionField field) =>
        Catalog.ScalarValue(Dint, Root.Value.AtPath(Fields.Member(Reference, field).Steps));

    public void Set(InstructionField field, string value)
    {
        if (Read(field) == value) return;
        Root.Value.AtPath(Fields.Member(Reference, field).Steps, create: true)!.Scalar = value;
    }
}
