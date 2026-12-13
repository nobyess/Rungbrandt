using System.Globalization;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed partial class LadderView
{
    private void OpenBitCountEditor(Rung rung, LadderPath path, Instruction instruction, OperandDefinition operand, int operandIndex)
    {
        var value = instruction.Operands.GetValueOrDefault(operand.Name)?.Literal ?? LadderLayout.DefaultOperandText(instruction, operand);
        if (value is null) return;
        OpenValueEditor(instruction.Id, new(InstructionField.Operand, operandIndex), operand.Name, value, null, Normalize, Save);

        string? Normalize(string? text)
        {
            var input = instruction.Definition == ShiftRegisterInput.Name;
            var valid = input ? ShiftRegisterInput.TryParseBitCount(text, out var count) :
                ShiftRegisterOutput.TryParseBitCount(text, out count);
            if (valid) return count.ToString(CultureInfo.InvariantCulture);
            var maximum = input ? ShiftRegisterInput.MaximumBitCount : ShiftRegisterOutput.MaximumBitCount;
            _host.Status($"Enter a bit count from 1 through {maximum}.");
            return null;
        }

        void Save(string text)
        {
            if (!IsCurrentPath(rung, path) || !path.Elements.Contains(instruction)) return;
            _host.EditRung(_routineId, rung.Id, () => instruction.Operands[operand.Name] = new(Guid.Empty, [], text),
                $"Set the shift register bit count to {text}.");
        }
    }

    private void ToggleShiftRegisterOption(LadderHit hit, Instruction instruction, InstructionField field)
    {
        if (!IsCurrentPath(hit.Rung, hit.Path) || !hit.Path.Elements.Contains(instruction)) return;
        if (instruction.Definition == ShiftRegisterInput.Name)
        {
            var activeLow = !ShiftRegisterInput.ActiveLow(instruction);
            _host.EditRung(_routineId, hit.Rung.Id,
                () => instruction.ShiftRegisterInput = new() { ActiveLow = activeLow }, "Updated SRI Active Low.");
            return;
        }
        var current = ShiftRegisterOutput.Settings(instruction);
        var (updated, message) = field == InstructionField.ActiveLow
            ? (current with { ActiveLow = !current.ActiveLow }, "Updated SRO Active Low.")
            : (current.WithHoldLast(current.HoldLastSelection != true), "Updated SRO Hold Last.");
        _host.EditRung(_routineId, hit.Rung.Id, () => instruction.ShiftRegisterOutput = updated, message);
    }
}
