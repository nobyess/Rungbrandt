using System.Globalization;

namespace LadderEditor.Core;

public sealed class BooleanOperandValue
{
    private readonly Tag _tag;
    private readonly IReadOnlyList<ReferenceStep> _storagePath;
    private readonly ScalarType? _bitStorage;
    private readonly string _toggledScalar;
    public OperandBinding Reference { get; }
    public bool Value { get; }

    private BooleanOperandValue(Tag tag, OperandBinding reference, IReadOnlyList<ReferenceStep> storagePath,
        ScalarType? bitStorage, bool value, string toggledScalar)
    {
        _tag = tag;
        Reference = reference;
        _storagePath = storagePath;
        _bitStorage = bitStorage;
        Value = value;
        _toggledScalar = toggledScalar;
    }

    public static BooleanOperandValue? For(LadderProject project, Routine routine, Instruction instruction)
        => For(project, routine, instruction, null, out _);

    public static BooleanOperandValue? For(LadderProject project, Routine routine, OperandBinding binding)
    {
        if (TagReferences.ResolveValueTarget(project, routine, binding) is not { } target ||
            target.Resolved.Type.IsArray || target.Resolved.Type.TypeId != Catalog.Bool) return null;
        return Read(target.Root, target.Reference, target.BitStorage);
    }

    internal static BooleanOperandValue? For(LadderProject project, Routine routine, Instruction instruction, Tag? systemTag,
        out string? error, OperandDefinition? operand = null)
    {
        error = null;
        operand ??= Catalog.Instruction(instruction.Definition)?.BooleanOperand;
        if (operand is null ||
            instruction.Operands.GetValueOrDefault(operand.Name) is not { } binding ||
            TagReferences.ResolveValueTarget(project, routine, binding, operand, systemTag, out error) is not { } target) return null;

        return Read(target.Root, target.Reference, target.BitStorage);
    }

    internal static BooleanOperandValue? Read(Tag tag, OperandBinding reference, ScalarType? bitStorage)
    {
        var steps = reference.Steps;
        if (bitStorage is { } storage && steps.LastOrDefault() is BitStep bit)
        {
            var path = steps.GetRange(0, steps.Count - 1);
            var text = Catalog.ScalarValue(storage, tag.Value.AtPath(path));
            var culture = CultureInfo.InvariantCulture;
            var signed = storage.Kind == ValueKind.SignedInteger;
            ulong bits;
            if (signed)
            {
                if (!long.TryParse(text, NumberStyles.Integer, culture, out var number)) return null;
                bits = unchecked((ulong)number);
            }
            else if (!ulong.TryParse(text, NumberStyles.Integer, culture, out bits)) return null;

            var mask = 1UL << bit.Bit;
            var toggled = bits ^ mask;
            var shift = 64 - storage.Bits;
            var scalar = signed ? (unchecked((long)(toggled << shift)) >> shift).ToString(culture) : toggled.ToString(culture);
            return new(tag, reference, path, storage, (bits & mask) != 0, scalar);
        }

        var boolean = Catalog.Scalar(Catalog.Bool)!;
        if (!Catalog.TryNormalizeValue(boolean, Catalog.ScalarValue(boolean, tag.Value.AtPath(steps)), out var normalized))
            return null;
        var value = normalized == "true";
        return new(tag, reference, steps, null, value, value ? "false" : "true");
    }

    internal void ToggleCurrent() => Read(_tag, Reference, _bitStorage)?.Toggle();

    internal void SetCurrent(bool value)
    {
        if (Read(_tag, Reference, _bitStorage) is { } current && current.Value != value) current.Toggle();
    }

    public void Toggle()
    {
        _tag.Value.AtPath(_storagePath, create: true)!.Scalar = _toggledScalar;
    }
}
