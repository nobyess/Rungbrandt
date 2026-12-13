using System.Text;

namespace LadderEditor.Core;

public static partial class NativeLadderCompiler
{
    private sealed partial class Builder
    {
        private sealed record ShiftRegister(int Index, int BitCount, uint Mask, ShiftRegisterOutputSettings Settings,
            Pin SerialData, Pin Clock, Pin Latch, Pin? Enable)
        {
            public string Requested => $"plcShiftRequested{Index}";
            public string Latched => $"plcShiftLatched{Index}";
        }

        private sealed record ShiftInput(Pin SerialData, Pin Clock, Pin Load, bool OpenDrain);

        private readonly List<ShiftRegister> _shiftRegisters = [];
        private readonly List<ShiftInput> _shiftInputs = [];
        private readonly HashSet<int> _shiftPins = [];

        private bool HasShiftRegisters => _shiftRegisters.Count > 0;
        private bool IsShiftRegisterPin(Pin pin) => _shiftPins.Contains(pin.Number);

        private void EmitShiftRegister(Instruction instruction, int depth)
        {
            if (!ShiftRegisterOutput.TryGetBitCount(instruction, out var count))
                throw new InvalidDataException("Invalid SRO Bit Count.");

            var binding = instruction.Operands[ShiftRegisterOutput.Data];
            var shift = new ShiftRegister(_shiftRegisters.Count, count, uint.MaxValue >> (32 - count),
                ShiftRegisterOutput.Settings(instruction), ShiftSignal(instruction, ShiftRegisterOutput.SerialData),
                ShiftSignal(instruction, ShiftRegisterOutput.Clock), ShiftSignal(instruction, ShiftRegisterOutput.Latch),
                instruction.Operands.ContainsKey(ShiftRegisterOutput.OutputEnable) ? ShiftSignal(instruction, ShiftRegisterOutput.OutputEnable) : null);
            _shiftRegisters.Add(shift);
            if (HasDynamicIndex(binding))
            {
                Emit(_scan, depth, "if (power) {");
                var data = BindDintLocation(binding, depth + 1);
                Emit(_scan, depth + 1, $"{shift.Requested} = static_cast<uint32_t>({data}) & {ShiftWord(shift.Mask)};");
                Emit(_scan, depth, "} else {");
                Emit(_scan, depth + 1, $"{shift.Requested} = 0;");
                Emit(_scan, depth, "}");
            }
            else
            {
                var data = BindDintLocation(binding, depth);
                Emit(_scan, depth, $"{shift.Requested} = (power ? static_cast<uint32_t>({data}) : 0) & {ShiftWord(shift.Mask)};");
            }
        }

        private Pin ShiftSignal(Instruction instruction, string name)
        {
            var signal = instruction.Operands[name];
            var mapping = project.IoBindings.Single(item => item.GlobalTagId == signal.TagId);
            var pin = MapPin(mapping);
            _shiftPins.Add(pin.Number);
            return pin;
        }

        private void EmitShiftRegisterInput(Instruction instruction, int depth)
        {
            if (!ShiftRegisterInput.TryGetBitCount(instruction, out var count))
                throw new InvalidDataException("Invalid SRI Bit Count.");

            var load = ShiftSignal(instruction, ShiftRegisterInput.Load);
            var shift = new ShiftInput(ShiftSignal(instruction, ShiftRegisterInput.SerialData),
                ShiftSignal(instruction, ShiftRegisterInput.Clock), load, board.IsClassicEsp32 && load.Number == ShiftRegisterInput.LoadPin);
            _shiftInputs.Add(shift);

            Emit(_scan, depth, "if (power) {");
            var destination = BindDintLocation(instruction.Operands[ShiftRegisterInput.Destination], depth + 1);
            var activeLow = ShiftRegisterInput.ActiveLow(instruction) ? "true" : "false";
            Emit(_scan, depth + 1, $"{destination} = plcSignedWord(plcCaptureShiftInput({shift.SerialData.Number}, {shift.Clock.Number}, " +
                $"{load.Number}, {count}, {activeLow}, {(shift.OpenDrain ? 10 : 1)}, {shift.SerialData.Slot.Variable}));");
            Emit(_scan, depth + 1, $"{shift.Clock.Slot.Variable} = false;");
            Emit(_scan, depth + 1, $"{load.Slot.Variable} = true;");
            Emit(_scan, depth, "}");
        }

        private void InitializeShiftInputPins(StringBuilder code)
        {
            foreach (var shift in _shiftInputs)
            {
                // An ESP32 GPIO0 load line must coexist with the BOOT switch.
                InitializeOutputPin(code, shift.Load.Number, "HIGH", shift.OpenDrain ? "OUTPUT_OPEN_DRAIN | PULLUP" : "OUTPUT");
                InitializeOutputPin(code, shift.Clock.Number, "LOW");
                InitializeInputPin(code, shift.SerialData);
                Emit(code, 1, $"{shift.Clock.Slot.Variable} = false;");
                Emit(code, 1, $"{shift.Load.Slot.Variable} = true;");
            }
        }

        private void WriteShiftRegisters(StringBuilder code)
        {
            if (!HasShiftRegisters) return;

            code.AppendLine().AppendLine(ShiftRegisterDriver);
            foreach (var shift in _shiftRegisters)
            {
                code.AppendLine($"static uint32_t {shift.Requested};");
                code.AppendLine($"static uint32_t {shift.Latched};");
            }

            code.AppendLine().AppendLine("static void plcInitializeShiftRegisters() {");
            foreach (var shift in _shiftRegisters)
                if (shift.Enable is { } enable) InitializeOutputPin(code, enable.Number, "HIGH");
            foreach (var shift in _shiftRegisters)
            {
                InitializeOutputPin(code, shift.SerialData.Number, "LOW");
                InitializeOutputPin(code, shift.Clock.Number, "LOW");
                InitializeOutputPin(code, shift.Latch.Number, "LOW");
                Emit(code, 1, $"{shift.Clock.Slot.Variable} = false;");
                Emit(code, 1, $"{shift.Latch.Slot.Variable} = false;");
                var stopWord = shift.Settings.HoldOnStop ? 0 : unchecked((uint)shift.Settings.StopValue) & shift.Mask;
                Transfer(shift, ShiftWord(stopWord), 1);
                if (shift.Enable is { } enable)
                {
                    Emit(code, 1, $"digitalWrite({enable.Number}, LOW);");
                    Emit(code, 1, $"{enable.Slot.Variable} = false;");
                }
            }
            code.AppendLine("}");

            code.AppendLine().AppendLine("static void plcPublishShiftRegisters() {");
            foreach (var shift in _shiftRegisters)
                TransferIfChanged(shift, shift.Requested);
            code.AppendLine("}");

            code.AppendLine().AppendLine("static void plcStopShiftRegisters() {");
            foreach (var shift in _shiftRegisters.Where(shift => !shift.Settings.HoldOnStop))
                TransferIfChanged(shift, ShiftWord(unchecked((uint)shift.Settings.StopValue) & shift.Mask));
            code.AppendLine("}");

            code.AppendLine().AppendLine("static void plcFaultShiftRegisters() {");
            foreach (var shift in _shiftRegisters.Where(shift => !shift.Settings.HoldOnFault))
                TransferIfChanged(shift, ShiftWord(unchecked((uint)shift.Settings.FaultValue) & shift.Mask));
            code.AppendLine("}");

            void TransferIfChanged(ShiftRegister shift, string word)
            {
                Emit(code, 1, $"if ({shift.Latched} != {word}) {{");
                Transfer(shift, word, 2);
                Emit(code, 1, "}");
            }

            void Transfer(ShiftRegister shift, string word, int depth)
            {
                var wireWord = shift.Settings.ActiveLow ? $"~({word})" : word;
                Emit(code, depth, $"plcTransferShiftWord({shift.SerialData.Number}, {shift.Clock.Number}, {shift.Latch.Number}, " +
                    $"{shift.BitCount}, {wireWord}, {shift.SerialData.Slot.Variable});");
                Emit(code, depth, $"{shift.Latched} = {word};");
            }
        }

        private static string ShiftWord(uint value) => $"UINT32_C(0x{value:X8})";
    }

    private const string ShiftInputDriver = """
        static uint32_t plcCaptureShiftInput(uint8_t serialPin, uint8_t clockPin, uint8_t loadPin,
                uint8_t count, bool activeLow, uint8_t releaseUs, bool& serialLevel) {
            digitalWrite(loadPin, LOW);
            delayMicroseconds(1);
            digitalWrite(loadPin, HIGH);
            delayMicroseconds(releaseUs);
            uint32_t captured = 0;
            // QH already presents the first bit before the Clock edge.
            for (uint8_t bit = 0; bit < count; ++bit) {
                serialLevel = digitalRead(serialPin) == HIGH;
                captured = (captured << 1) | (serialLevel != activeLow ? UINT32_C(1) : UINT32_C(0));
                digitalWrite(clockPin, HIGH);
                delayMicroseconds(1);
                digitalWrite(clockPin, LOW);
                delayMicroseconds(1);
            }
            return captured;
        }
        """;

    private const string ShiftRegisterDriver = """
        static void plcTransferShiftWord(uint8_t serialPin, uint8_t clockPin, uint8_t latchPin,
                uint8_t count, uint32_t wireWord, bool& serialValue) {
            for (uint32_t bit = UINT32_C(1) << (count - 1); bit != 0; bit >>= 1) {
                digitalWrite(serialPin, wireWord & bit ? HIGH : LOW);
                delayMicroseconds(1);
                digitalWrite(clockPin, HIGH);
                delayMicroseconds(1);
                digitalWrite(clockPin, LOW);
            }
            digitalWrite(latchPin, HIGH);
            delayMicroseconds(1);
            digitalWrite(latchPin, LOW);
            serialValue = (wireWord & 1) != 0;
        }
        """;
}
