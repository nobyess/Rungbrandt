using System.Globalization;

namespace LadderEditor.Core;

public sealed record LiveReference(Guid RoutineId, OperandBinding Binding);
public sealed record LiveWrite(LiveReference Reference, LiveScalar? Value, bool Toggle = false);

public readonly record struct LiveScalar
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
    private readonly ulong _raw;

    private LiveScalar(ValueKind kind, ulong raw, int bits = 0)
    {
        Kind = kind;
        _raw = raw;
        Bits = bits;
    }

    public ValueKind Kind { get; }
    public int Bits { get; }
    public bool Boolean => _raw != 0;
    public long Signed => unchecked((long)_raw);
    public ulong Unsigned => _raw;
    public float Single => Bits == 32 ? BitConverter.UInt32BitsToSingle((uint)_raw) : (float)Double;
    public double Double => Bits == 32 ? Single : BitConverter.UInt64BitsToDouble(_raw);

    public static LiveScalar FromBoolean(bool value) => new(ValueKind.Boolean, value ? 1UL : 0);
    public static LiveScalar FromSigned(long value) => new(ValueKind.SignedInteger, unchecked((ulong)value));
    public static LiveScalar FromUnsigned(ulong value) => new(ValueKind.UnsignedInteger, value);
    public static LiveScalar FromSingle(float value) => new(ValueKind.Real, BitConverter.SingleToUInt32Bits(value), 32);
    public static LiveScalar FromDouble(double value) => new(ValueKind.Real, BitConverter.DoubleToUInt64Bits(value), 64);

    public static bool TryParse(ScalarType type, string? text, out LiveScalar value)
    {
        ReadOnlySpan<char> input = string.IsNullOrWhiteSpace(text) ? "0" : text.AsSpan();

        switch (type.Kind)
        {
            case ValueKind.Boolean when bool.TryParse(input, out var boolean):
                value = FromBoolean(boolean);
                return true;
            case ValueKind.Boolean when input is "0" or "1":
                value = FromBoolean(input is "1");
                return true;
            case ValueKind.SignedInteger when long.TryParse(input, NumberStyles.Integer, Culture, out var signed) &&
                                                  FitsSigned(signed, type.Bits):
                value = FromSigned(signed);
                return true;
            case ValueKind.UnsignedInteger when ulong.TryParse(input, NumberStyles.Integer, Culture, out var unsigned) &&
                                                    FitsUnsigned(unsigned, type.Bits):
                value = FromUnsigned(unsigned);
                return true;
            case ValueKind.Real when type.Bits == 32 && float.TryParse(input, NumberStyles.Float, Culture, out var single) &&
                                     float.IsFinite(single):
                value = FromSingle(single);
                return true;
            case ValueKind.Real when type.Bits == 64 && double.TryParse(input, NumberStyles.Float, Culture, out var real) &&
                                     double.IsFinite(real):
                value = FromDouble(real);
                return true;
            default:
                value = default;
                return false;
        }
    }

    internal bool TryConvert(ScalarType type, out LiveScalar value)
    {
        value = this;
        switch (type.Kind)
        {
            case ValueKind.Boolean:
                return Kind == ValueKind.Boolean;
            case ValueKind.SignedInteger:
                // CBOR uses the unsigned integer encoding for every nonnegative integer.
                if (Kind == ValueKind.UnsignedInteger && Unsigned <= long.MaxValue)
                    value = FromSigned(Signed);
                return value.Kind == ValueKind.SignedInteger && FitsSigned(value.Signed, type.Bits);
            case ValueKind.UnsignedInteger:
                if (Kind == ValueKind.SignedInteger && Signed >= 0)
                    value = FromUnsigned(Unsigned);
                return value.Kind == ValueKind.UnsignedInteger && FitsUnsigned(value.Unsigned, type.Bits);
            case ValueKind.Real when Kind == ValueKind.Real && type.Bits == 32:
                value = FromSingle(Single);
                return float.IsFinite(value.Single);
            case ValueKind.Real when Kind == ValueKind.Real && type.Bits == 64:
                value = FromDouble(Double);
                return double.IsFinite(value.Double);
            default:
                return false;
        }
    }

    private static bool FitsSigned(long value, int bits)
    {
        var min = Catalog.SignedMinimum(bits);
        return value >= min && value <= ~min;
    }

    private static bool FitsUnsigned(ulong value, int bits) => value <= Catalog.UnsignedMaximum(bits);

    public override string ToString() => Kind switch
    {
        ValueKind.Boolean => Boolean ? "true" : "false",
        ValueKind.SignedInteger => Signed.ToString(Culture),
        ValueKind.UnsignedInteger => Unsigned.ToString(Culture),
        ValueKind.Real when Bits == 32 => Single.ToString("R", Culture),
        ValueKind.Real => Double.ToString("R", Culture),
        _ => throw new InvalidOperationException("Expected a live scalar value.")
    };
}
