using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed partial class LadderSurface
{
    private static Rect ShiftRegisterCheckboxBounds(InstructionShape shape, InstructionField field)
    {
        var fieldName = shape.Instruction.Definition == ShiftRegisterInput.Name ? ShiftRegisterInput.BitCount : ShiftRegisterOutput.BitCount;
        var bitCount = shape.Operands.First(row => row.Name == fieldName);
        var top = OperandLineTop(shape, bitCount.Line + 1) - 1;
        var width = (shape.Bounds.Width - 20) / 2;
        var left = field == InstructionField.ActiveLow ? shape.Bounds.Left + 10 : shape.Bounds.Center.X;
        return new Rect(left, top, width, LadderLayout.OperandLineHeight);
    }

    private static InstructionField? ShiftRegisterFieldAt(InstructionShape shape, Point point)
    {
        if (shape.Instruction.Definition is not (ShiftRegisterOutput.Name or ShiftRegisterInput.Name)) return null;
        var activeLow = ShiftRegisterCheckboxBounds(shape, InstructionField.ActiveLow);
        if (point.Y < activeLow.Top || point.Y >= activeLow.Bottom) return null;
        if (point.X < activeLow.Right && activeLow.Contains(point)) return InstructionField.ActiveLow;
        return shape.Instruction.Definition == ShiftRegisterOutput.Name &&
            ShiftRegisterCheckboxBounds(shape, InstructionField.HoldLast).Contains(point) ? InstructionField.HoldLast : null;
    }

    private static string? ShiftRegisterToolTip(InstructionShape shape, Point point) =>
        ShiftRegisterFieldAt(shape, point) switch
        {
            InstructionField.ActiveLow when shape.Instruction.Definition == ShiftRegisterInput.Name =>
                "Invert the serial data read from the shift register.",
            InstructionField.ActiveLow => "Invert the serial data sent to the shift register.",
            InstructionField.HoldLast when ShiftRegisterOutput.Settings(shape.Instruction).HoldLastSelection is null =>
                "This instruction uses saved Stop and Fault settings. Select Hold Last to use one setting for both modes.",
            InstructionField.HoldLast => "Hold the last latched word in Stop and Fault. Clear to turn all outputs off.",
            _ => null
        };

    private void DrawShiftRegisterOptions(DrawingContext context, InstructionShape shape, IBrush foreground, IBrush accent, Pen glyph)
    {
        var border = new Pen(Dim(foreground, 0.48), 1);
        if (shape.Instruction.Definition == ShiftRegisterInput.Name)
            DrawOption(InstructionField.ActiveLow, "Active Low", ShiftRegisterInput.ActiveLow(shape.Instruction));
        else
        {
            var settings = ShiftRegisterOutput.Settings(shape.Instruction);
            DrawOption(InstructionField.ActiveLow, "Active Low", settings.ActiveLow);
            DrawOption(InstructionField.HoldLast, "Hold Last", settings.HoldLastSelection);
        }

        void DrawOption(InstructionField field, string text, bool? value)
        {
            var row = ShiftRegisterCheckboxBounds(shape, field);
            var box = new Rect(row.Left + 1, row.Top + 2.5, 11, 11);
            DrawCheckbox(context, box, value, border, accent, glyph);
            DrawText(context, text, 11, foreground, new(box.Right + 5, row.Top + 1), OperandTypeface);
        }
    }
}
