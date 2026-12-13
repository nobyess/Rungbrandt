using System.Globalization;
using System.Numerics;

namespace LadderEditor.Core;

internal readonly record struct NumericFraction(BigInteger Numerator, BigInteger Denominator)
{
    public double AsReal => (double)Numerator / (double)Denominator;

    public static bool TryParseLiteral(string text, out NumericFraction fraction)
    {
        fraction = default;
        var literal = text.AsSpan().Trim();
        var negative = literal.Length > 0 && literal[0] == '-';
        if (!literal.IsEmpty && literal[0] is '-' or '+') literal = literal[1..];

        var exponentStart = literal.IndexOfAny('e', 'E');
        var exponent = 0;
        if (exponentStart >= 0)
        {
            if (!int.TryParse(literal[(exponentStart + 1)..], NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out exponent)) return false;
            literal = literal[..exponentStart];
        }

        var point = literal.IndexOf('.');
        var fractionalDigits = point < 0 ? 0 : literal.Length - point - 1;
        var digits = point < 0 ? literal.ToString() : string.Concat(literal[..point], literal[(point + 1)..]);
        if (digits.Length == 0 || !digits.All(char.IsAsciiDigit)) return false;

        var withoutLeadingZeros = digits.AsSpan().TrimStart('0');
        if (withoutLeadingZeros.IsEmpty)
        {
            fraction = new(0, 1);
            return true;
        }
        var significant = withoutLeadingZeros.TrimEnd('0');
        var power = (long)exponent - fractionalDigits + (withoutLeadingZeros.Length - significant.Length);
        // Once trailing zeroes are removed, at least one power of 2 or 5 remains in
        // a fractional denominator. Exclude extreme exponents before computing 10^n.
        if (power is < -30 or > 9 || significant.Length > 40) return false;

        var mantissa = BigInteger.Parse(significant, NumberStyles.None, CultureInfo.InvariantCulture);
        if (negative) mantissa = -mantissa;
        var reduced = power >= 0 ? new NumericFraction(mantissa * BigInteger.Pow(10, (int)power), 1) :
            Reduce(mantissa, BigInteger.Pow(10, (int)-power));
        if (reduced.Numerator < int.MinValue || reduced.Numerator > int.MaxValue || reduced.Denominator > int.MaxValue)
            return false;
        fraction = reduced;
        return true;
    }

    public static NumericFraction FromDouble(double value)
    {
        var bits = BitConverter.DoubleToUInt64Bits(value);
        var exponent = (int)((bits >> 52) & 0x7ff);
        var significand = new BigInteger((bits & ((1UL << 52) - 1)) | (exponent == 0 ? 0 : 1UL << 52));
        if (value < 0) significand = -significand;
        var power = (exponent == 0 ? -1022 : exponent - 1023) - 52;
        return power < 0 ? new(significand, BigInteger.One << -power) : new(significand << power, 1);
    }

    public int CompareTo(NumericFraction other) =>
        (Numerator * other.Denominator).CompareTo(other.Numerator * Denominator);

    public BigInteger ToInteger(ArithmeticVersion arithmetic)
    {
        if (arithmetic == ArithmeticVersion.Legacy) return Numerator / Denominator;
        var quotient = BigInteger.DivRem(Numerator, Denominator, out var remainder);
        var comparison = (BigInteger.Abs(remainder) * 2).CompareTo(Denominator);
        return comparison > 0 || comparison == 0 && !quotient.IsEven ? quotient + Numerator.Sign : quotient;
    }

    public static NumericFraction Calculate(ScanOp op, NumericFraction first, NumericFraction second) => op switch
    {
        ScanOp.Add => Reduce(first.Numerator * second.Denominator + second.Numerator * first.Denominator,
            first.Denominator * second.Denominator),
        ScanOp.Subtract => Reduce(first.Numerator * second.Denominator - second.Numerator * first.Denominator,
            first.Denominator * second.Denominator),
        ScanOp.Multiply => Reduce(first.Numerator * second.Numerator, first.Denominator * second.Denominator),
        ScanOp.Divide => Reduce(first.Numerator * second.Denominator, first.Denominator * second.Numerator),
        ScanOp.Modulo => Reduce((first.Numerator * second.Denominator) % (second.Numerator * first.Denominator),
            first.Denominator * second.Denominator),
        _ => throw new InvalidOperationException("Invalid arithmetic opcode.")
    };

    private static NumericFraction Reduce(BigInteger numerator, BigInteger denominator)
    {
        if (denominator.Sign < 0)
        {
            numerator = -numerator;
            denominator = -denominator;
        }
        var factor = BigInteger.GreatestCommonDivisor(numerator, denominator);
        return new(numerator / factor, denominator / factor);
    }
}
