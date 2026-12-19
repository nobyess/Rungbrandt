using LadderEditor.Core;

namespace LadderEditor;

// Both USB and paired RBP use the same scalar and fixed-bit operations.
internal readonly record struct NativeLiveWrite(int Operation, uint Raw)
{
    internal static string? Prepare(LiveScalar? value, bool toggle, int? bit, out NativeLiveWrite write)
    {
        write = default;
        if (bit is < 0 or > 31) return "Choose a fixed DINT or UDINT bit from 0 to 31.";
        if (toggle && value is not null) return "A toggle does not take a value.";

        uint raw = 0;
        if (!toggle)
        {
            if (value is { Kind: ValueKind.Boolean } boolean) raw = boolean.Boolean ? 1u : 0u;
            else if (bit is null && value is { Kind: ValueKind.SignedInteger, Signed: >= int.MinValue and <= int.MaxValue } integer)
                raw = unchecked((uint)integer.Signed);
            else if (bit is null && value is { Kind: ValueKind.UnsignedInteger, Unsigned: <= uint.MaxValue } word)
                raw = (uint)word.Unsigned;
            else if (bit is null && value is { Kind: ValueKind.Real, Bits: 32 } real && float.IsFinite(real.Single))
                raw = BitConverter.SingleToUInt32Bits(real.Single);
            else return bit.HasValue ? "Enter a BOOL value for the fixed bit." : "Enter a valid BOOL, DINT, UDINT, or REAL value.";
        }

        var operation = bit.HasValue ? (toggle ? NativeControl.ToggleBit : NativeControl.SetBit) :
            (toggle ? NativeControl.ToggleValue : NativeControl.SetValue);
        write = new(operation, raw);
        return null;
    }
}
