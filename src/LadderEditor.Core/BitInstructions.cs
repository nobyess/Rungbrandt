using System.Globalization;
using System.Numerics;

namespace LadderEditor.Core;

internal static class BitInstructions
{
    internal const string PopCount = "POPCNT", ShiftLeft = "SHL", ShiftRight = "SHR";
    internal const string And = "AND", Or = "OR", Xor = "XOR", Not = "NOT";

    internal static bool IsInstruction(string name) => name is PopCount or ShiftLeft or ShiftRight or And or Or or Xor or Not;

    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    public static string? Execute(LadderProject project, ScanInstruction source, ScanOp op, Tag system, bool power)
    {
        if (!power) return null;
        var operands = source.Instruction.Operands;
        var binary = op is ScanOp.BitAnd or ScanOp.BitOr or ScanOp.BitXor;
        if (Read(binary ? "Source A" : "Source", out var input, out var width) is { } sourceError) return sourceError;
        var sourceMask = Catalog.UnsignedMaximum(width);
        var bits = input.Unsigned & sourceMask;
        ulong result;
        if (binary)
        {
            if (Read("Source B", out var second, out var secondWidth) is { } secondError) return secondError;
            var right = second.Unsigned & Catalog.UnsignedMaximum(secondWidth);
            result = op switch
            {
                ScanOp.BitAnd => bits & right,
                ScanOp.BitOr => bits | right,
                _ => bits ^ right
            };
        }
        else if (op == ScanOp.BitNot)
        {
            result = ~bits & sourceMask;
        }
        else if (op == ScanOp.PopCount)
        {
            result = (ulong)BitOperations.PopCount(bits);
        }
        else
        {
            if (Read("Count", out var count, out _) is { } countError) return countError;
            if (count.Kind == ValueKind.SignedInteger && count.Signed < 0) return "Shift count cannot be negative.";
            result = count.Unsigned >= (ulong)width ? 0 : op == ScanOp.ShiftLeft
                ? (bits << (int)count.Unsigned) & sourceMask
                : bits >> (int)count.Unsigned;
        }

        if (TagReferences.ResolveValueTarget(project, source.Routine, operands["Destination"], system, out var error) is not { } target ||
            target.Resolved.Type.IsArray || target.Resolved.ReadOnly || Catalog.Scalar(target.Resolved.Type.TypeId) is not { } destination ||
            !Catalog.IsInteger(destination))
            return error ?? "The integer destination is unavailable.";

        var destinationMask = Catalog.UnsignedMaximum(destination.Bits);
        result &= destinationMask;
        var signed = destination.Kind == ValueKind.SignedInteger;
        if (signed && (result & (1UL << (destination.Bits - 1))) != 0)
            result |= ~destinationMask;
        target.Root.Value.AtPath(target.Reference.Steps, create: true)!.Scalar = signed
            ? unchecked((long)result).ToString(Culture)
            : result.ToString(Culture);
        return null;

        string? Read(string name, out LiveScalar value, out int bits)
        {
            var binding = operands[name];
            if (binding.Literal is { } literal)
            {
                value = LiveScalar.FromSigned(int.Parse(literal, Culture));
                bits = 32;
                return null;
            }
            if (TagReferences.ResolveValueTarget(project, source.Routine, binding, system, out var resolutionError) is { } target &&
                !target.Resolved.Type.IsArray && Catalog.Scalar(target.Resolved.Type.TypeId) is { } scalar && Catalog.IsInteger(scalar) &&
                LiveScalar.TryParse(scalar, target.Root.Value.AtPath(target.Reference.Steps)?.Scalar, out value))
            {
                bits = scalar.Bits;
                return null;
            }
            value = default;
            bits = 0;
            return resolutionError ?? $"{name} is unavailable.";
        }
    }
}
