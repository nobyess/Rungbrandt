using System.Globalization;
using System.Numerics;

namespace LadderEditor.Core;

internal readonly record struct NumericValue(BigInteger Integer, double? Real = null, NumericFraction? Decimal = null)
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
    private const string DecimalBoundsError = "Enter an exact decimal whose reduced numerator fits a DINT and whose denominator is from 1 to 2147483647.";

    public bool IsZero => Decimal is { } fraction ? fraction.Numerator.IsZero : Real is double real ? real == 0 : Integer.IsZero;
    public double AsReal => Real ?? Decimal?.AsReal ?? (double)Integer;

    public static bool TryLiteral(string text, out string normalized, ArithmeticVersion arithmetic = ArithmeticVersion.Legacy)
    {
        normalized = "";
        if (BigInteger.TryParse(text, NumberStyles.Integer, Culture, out var integer))
        {
            if (integer < long.MinValue || integer > ulong.MaxValue) return false;
            normalized = integer.ToString(Culture);
            return true;
        }
        if (!double.TryParse(text, NumberStyles.Float, Culture, out var real) || !double.IsFinite(real))
            return false;
        if (arithmetic == ArithmeticVersion.NearestEven)
            normalized = text.Trim();
        else
        {
            normalized = real.ToString("R", Culture);
            if (normalized.IndexOfAny(['.', 'E', 'e']) < 0) normalized += ".0";
        }
        return true;
    }

    public static string? ValidateLiteral(string literal, ArithmeticVersion arithmetic) =>
        arithmetic == ArithmeticVersion.NearestEven && !BigInteger.TryParse(literal, NumberStyles.Integer, Culture, out _) &&
            !NumericFraction.TryParseLiteral(literal, out _) ? DecimalBoundsError : null;

    public static NumericValue FromLiteral(string literal, ArithmeticVersion arithmetic = ArithmeticVersion.Legacy)
    {
        if (BigInteger.TryParse(literal, NumberStyles.Integer, Culture, out var integer)) return new(integer);
        if (arithmetic == ArithmeticVersion.Legacy) return new(default, double.Parse(literal, Culture));
        if (!NumericFraction.TryParseLiteral(literal, out var fraction)) throw new InvalidDataException(DecimalBoundsError);
        return new(default, Decimal: fraction);
    }

    public static NumericValue FromTag(ScalarType type, string value) => type.Kind == ValueKind.Real
        ? new(default, type.Bits == 32 ? float.Parse(value, Culture) : double.Parse(value, Culture))
        : new(BigInteger.Parse(value, Culture));

    public string? FormatFor(ScalarType destination, ArithmeticVersion arithmetic = ArithmeticVersion.Legacy)
    {
        if (Decimal is { } fraction)
            return destination.Kind == ValueKind.Real ? fraction.AsReal.ToString("R", Culture) : fraction.ToInteger(arithmetic).ToString(Culture);
        if (Real is not double real) return Integer.ToString(Culture);
        if (!double.IsFinite(real)) return null;
        if (destination.Kind == ValueKind.Real) return real.ToString("R", Culture);
        var whole = arithmetic == ArithmeticVersion.NearestEven ? Math.Round(real, MidpointRounding.ToEven) : real;
        return new BigInteger(whole).ToString(Culture);
    }

    public int CompareTo(NumericValue other)
    {
        if (Decimal.HasValue || other.Decimal.HasValue) return AsFraction().CompareTo(other.AsFraction());
        if (Real is double a && other.Real is double b) return a.CompareTo(b);
        if (Real is double left) return -CompareIntegerToReal(other.Integer, left);
        return other.Real is double right ? CompareIntegerToReal(Integer, right) : Integer.CompareTo(other.Integer);
    }

    public NumericFraction AsFraction() => Decimal ?? (Real is double real ? NumericFraction.FromDouble(real) : new(Integer, 1));

    private static int CompareIntegerToReal(BigInteger integer, double real)
    {
        var comparison = integer.CompareTo(new BigInteger(real));
        return comparison == 0 ? Math.Truncate(real).CompareTo(real) : comparison;
    }
}

internal static class NumericInstructions
{
    internal static Instruction Lower(Instruction instruction) =>
        instruction.Definition == "CLR" ? new()
        {
            Id = instruction.Id,
            Definition = "MOV",
            Operands = new(StringComparer.Ordinal)
            {
                ["Source"] = new(Guid.Empty, [], "0"),
                ["Destination"] = instruction.Operands["Destination"]
            }
        } : instruction;

    public static string? Execute(LadderProject project, ScanInstruction source, ScanOp op, Tag system, ref bool power)
    {
        if (!power && op != ScanOp.Hysteresis) return null;
        var instruction = source.Instruction;
        var operands = Catalog.Instruction(instruction.Definition)!.Operands;
        if (op == ScanOp.Hysteresis)
        {
            var output = BooleanOperandValue.For(project, source.Routine, instruction, system, out var outputError, operands[^1]);
            if (output is null) return outputError ?? "The HYS output is unavailable.";
            if (!power)
            {
                output.SetCurrent(false);
                return null;
            }
            if (Read(0, out var input) is { } inputError) return inputError;
            if (Read(1, out var high) is { } highError) return highError;
            if (Read(2, out var low) is { } lowError) return lowError;
            if (BoundsError(hysteresis: true, low, high) is { } boundsError) return boundsError;

            // The output itself holds the state between thresholds, including any live write.
            var reverse = instruction.Hysteresis?.Reverse == true;
            if (input.CompareTo(high) >= 0) output.SetCurrent(!reverse);
            else if (input.CompareTo(low) <= 0) output.SetCurrent(reverse);
            return null;
        }

        var first = default(NumericValue);
        if (instruction.Definition != "CLR" && Read(0, out first) is { } firstError) return firstError;
        var second = default(NumericValue);
        if (op is not (ScanOp.Move or ScanOp.Absolute) && Read(1, out second) is { } secondError) return secondError;

        if (op == ScanOp.Limit)
        {
            if (Read(2, out var high) is { } highError) return highError;
            var atOrAboveLow = second.CompareTo(first) >= 0;
            var atOrBelowHigh = second.CompareTo(high) <= 0;
            power = first.CompareTo(high) <= 0 ? atOrAboveLow && atOrBelowHigh : atOrAboveLow || atOrBelowHigh;
            return null;
        }

        if (op is >= ScanOp.Equal and <= ScanOp.LessOrEqual)
        {
            var comparison = first.CompareTo(second);
            power = op switch
            {
                ScanOp.Equal => comparison == 0,
                ScanOp.NotEqual => comparison != 0,
                ScanOp.Greater => comparison > 0,
                ScanOp.Less => comparison < 0,
                ScanOp.GreaterOrEqual => comparison >= 0,
                ScanOp.LessOrEqual => comparison <= 0,
                _ => throw new InvalidOperationException("Invalid comparison opcode.")
            };
            return null;
        }

        var destination = operands[^1];
        if (TagReferences.ResolveValueTarget(project, source.Routine, instruction.Operands[destination.Name], null, out var error)
                is not { } target || Catalog.Scalar(target.Resolved.Type.TypeId) is not { } type)
            return error ?? "The numeric destination is unavailable.";
        if (op is (ScanOp.Divide or ScanOp.Modulo) && second.IsZero) return "Division by zero.";

        NumericValue value;
        if (op == ScanOp.Scale)
        {
            if (Read(2, out var inputMax) is { } maxError) return maxError;
            if (Read(3, out var scaledMin) is { } lowError) return lowError;
            if (Read(4, out var scaledMax) is { } highError) return highError;
            if (second.CompareTo(inputMax) == 0) return "SCP Input Min and Input Max must be different.";
            value = Scale(first, second, inputMax, scaledMin, scaledMax);
        }
        else if (op == ScanOp.Clamp)
        {
            if (Read(2, out var high) is { } highError) return highError;
            if (BoundsError(hysteresis: false, second, high) is { } boundsError) return boundsError;
            value = Clamp(first, second, high);
        }
        else value = op == ScanOp.Move ? first : Calculate(op, first, second, type);
        var result = value.FormatFor(type, project.Arithmetic);
        if (result is null || !Catalog.TryNormalizeValue(type, result, out var normalized))
            return $"{instruction.Definition} result is outside the {type.Name} range.";
        target.Root.Value.AtPath(target.Reference.Steps, create: true)!.Scalar = normalized;
        return null;

        string? Read(int index, out NumericValue value)
        {
            var operand = operands[index];
            var binding = instruction.Operands[operand.Name];
            if (binding.Literal is { } literal)
            {
                try
                {
                    value = NumericValue.FromLiteral(literal, project.Arithmetic);
                    return null;
                }
                catch (InvalidDataException exception)
                {
                    value = default;
                    return exception.Message;
                }
            }
            if (TagReferences.ResolveValueTarget(project, source.Routine, binding, system, out var resolutionError) is { } resolved &&
                Catalog.Scalar(resolved.Resolved.Type.TypeId) is { } scalar)
            {
                value = NumericValue.FromTag(scalar, Catalog.ScalarValue(scalar, resolved.Root.Value.AtPath(resolved.Reference.Steps)));
                return null;
            }
            value = default;
            return resolutionError ?? $"{operand.Name} is unavailable.";
        }
    }

    internal static NumericValue Scale(NumericValue input, NumericValue inputMin, NumericValue inputMax,
        NumericValue scaledMin, NumericValue scaledMax)
    {
        if (input.Real.HasValue || inputMin.Real.HasValue || inputMax.Real.HasValue ||
            scaledMin.Real.HasValue || scaledMax.Real.HasValue)
        {
            // A large offset can otherwise erase a small endpoint through cancellation.
            if (input.CompareTo(inputMin) == 0) return scaledMin;
            if (input.CompareTo(inputMax) == 0) return scaledMax;
            var position = (input.AsReal - inputMin.AsReal) / (inputMax.AsReal - inputMin.AsReal);
            return new(default, Real: scaledMin.AsReal + position * (scaledMax.AsReal - scaledMin.AsReal));
        }

        // Keep the ratio exact, including for all-integer operands. Round only the final destination.
        var low = inputMin.AsFraction();
        var start = scaledMin.AsFraction();
        var offset = NumericFraction.Calculate(ScanOp.Subtract, input.AsFraction(), low);
        var span = NumericFraction.Calculate(ScanOp.Subtract, inputMax.AsFraction(), low);
        var range = NumericFraction.Calculate(ScanOp.Subtract, scaledMax.AsFraction(), start);
        var delta = NumericFraction.Calculate(ScanOp.Divide, NumericFraction.Calculate(ScanOp.Multiply, offset, range), span);
        return new(default, Decimal: NumericFraction.Calculate(ScanOp.Add, start, delta));
    }

    internal static string? BoundsError(bool hysteresis, NumericValue low, NumericValue high)
    {
        // CLAMP can collapse to a single value. HYS needs distinct switching thresholds.
        var order = low.CompareTo(high);
        if (hysteresis) return order >= 0 ? "HYS High must be greater than Low." : null;
        return order > 0 ? "CLAMP Low Limit cannot exceed High Limit." : null;
    }

    internal static NumericValue Clamp(NumericValue input, NumericValue low, NumericValue high) =>
        input.CompareTo(low) < 0 ? low : input.CompareTo(high) > 0 ? high : input;

    internal static NumericValue Calculate(ScanOp op, NumericValue first, NumericValue second, ScalarType destination)
    {
        if (op == ScanOp.Minimum) return first.CompareTo(second) <= 0 ? first : second;
        if (op == ScanOp.Maximum) return first.CompareTo(second) >= 0 ? first : second;
        if (op == ScanOp.Absolute)
        {
            if (first.Real is double value) return new(default, Real: Math.Abs(value));
            if (first.Decimal is { } fraction)
                return new(default, Decimal: new NumericFraction(BigInteger.Abs(fraction.Numerator), fraction.Denominator));
            return new(BigInteger.Abs(first.Integer));
        }
        var realDestination = destination.Kind == ValueKind.Real;
        if (first.Real is null && second.Real is null)
        {
            if (first.Decimal.HasValue || second.Decimal.HasValue)
                return new(default, Decimal: NumericFraction.Calculate(op, first.AsFraction(), second.AsFraction()));
            if (op != ScanOp.Divide || !realDestination)
            {
                var integer = op switch
                {
                    ScanOp.Add => first.Integer + second.Integer,
                    ScanOp.Subtract => first.Integer - second.Integer,
                    ScanOp.Multiply => first.Integer * second.Integer,
                    ScanOp.Divide => first.Integer / second.Integer,
                    ScanOp.Modulo => first.Integer % second.Integer,
                    _ => throw new InvalidOperationException("Invalid arithmetic opcode.")
                };
                return new(integer);
            }
        }

        var left = first.AsReal;
        var right = second.AsReal;
        var real = op switch
        {
            ScanOp.Add => left + right,
            ScanOp.Subtract => left - right,
            ScanOp.Multiply => left * right,
            ScanOp.Divide => left / right,
            ScanOp.Modulo => left % right,
            _ => throw new InvalidOperationException("Invalid arithmetic opcode.")
        };
        return new(default, real);
    }
}
