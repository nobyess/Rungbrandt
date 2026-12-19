using System.Globalization;
using Avalonia;
using Avalonia.Media;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed record LeadLagTime(string Label, string Hint, Func<LeadLagSettings, int> Read,
    Func<LeadLagSettings, int, LeadLagSettings> Set)
{
    public static readonly LeadLagTime[] Rows =
    [
        new("Start delay", "Time between starts. The first unit starts immediately.",
            s => s.StartDelayMs, (s, ms) => s with { StartDelayMs = ms }),
        new("Stop delay", "Time between stops as demand falls. The first unit stops immediately.",
            s => s.StopDelayMs, (s, ms) => s with { StopDelayMs = ms }),
        new("Proof time", "Time allowed without run feedback before a unit fails. Zero disables this check.",
            s => s.ProofTimeMs, (s, ms) => s with { ProofTimeMs = ms })
    ];
}

internal sealed partial class LadderSurface
{
    private static int LeadLagRotationLine(InstructionShape shape)
    {
        var demand = shape.Operands.First(row => row.Name == LeadLag.Demand);
        return demand.Line + (demand.ShowsValue ? 2 : 1);
    }

    private static Rect LeadLagSettingBounds(InstructionShape shape, InstructionEditField field)
    {
        var line = LeadLagRotationLine(shape) + (field.Field == InstructionField.LeadLagRotation ? 0 : field.OperandIndex + 1);
        var width = shape.Bounds.Width - LadderLayout.OperandNameWidth;
        return new(shape.Bounds.Right - 10 - width, OperandLineTop(shape, line) - 1, width, LadderLayout.OperandLineHeight);
    }

    private static InstructionEditField? LeadLagSettingAt(InstructionShape shape, Point point)
    {
        if (point.X < shape.Bounds.Left + 8 || point.X > shape.Bounds.Right - 8) return null;
        var top = OperandLineTop(shape, LeadLagRotationLine(shape)) - 1;
        var row = (int)Math.Floor((point.Y - top) / LadderLayout.OperandLineHeight);
        if (row == 0) return new(InstructionField.LeadLagRotation);
        return row > 0 && row <= LeadLagTime.Rows.Length ? new(InstructionField.LeadLagTime, row - 1) : null;
    }

    private static string? LeadLagToolTip(InstructionShape shape, Point point)
    {
        if (LeadLagSettingAt(shape, point) is { } setting)
            return setting.Field == InstructionField.LeadLagRotation
                ? "Click to choose how units start and stop.\n" +
                  "Fixed favors the lowest available index.\n" +
                  "Cyclic starts units in turn and stops them in start order.\n" +
                  "Runtime starts the unit with the least run time and stops the one with the most.\n" +
                  "Pulse Rotate to change the lead in Manual or Cyclic."
                : LeadLagTime.Rows[setting.OperandIndex].Hint + " Double-click to edit in milliseconds.";
        foreach (var row in shape.Operands)
        {
            var y = OperandLineTop(shape, row.Line);
            if (point.Y < y || point.Y >= y + LadderLayout.OperandLineHeight * (row.ShowsValue ? 2 : 1)) continue;
            return row.InstanceMember?.Description ?? row.Name switch
            {
                LeadLag.Controller => "Select a LEADLAG controller tag.",
                LeadLag.Units => $"Select a LEADLAG_UNIT array of 1 to {LeadLag.MaximumUnits} units.",
                LeadLag.Demand => "Enter a unit count or select a DINT tag. Clear the operand to use the controller's Demand member.",
                _ => null
            };
        }
        return null;
    }

    private void DrawLeadLagSettings(DrawingContext context, InstructionShape shape, IBrush foreground, IBrush subdued, Pen outline)
    {
        var settings = LeadLag.Settings(shape.Instruction);
        var line = LeadLagRotationLine(shape);
        var left = shape.Bounds.Left + 10;
        var right = shape.Bounds.Right - 10;
        var top = OperandLineTop(shape, line);
        context.DrawLine(outline, new(left, top - 2), new(right, top - 2));
        DrawText(context, "Rotation", 11, subdued, new(left, top), OperandTypeface);
        var (mode, origin) = FormatOperandLine(shape, settings.Rotation.ToString(), line, foreground);
        context.DrawText(mode, new(origin.X - 14, origin.Y));
        var chevron = new Pen(foreground, 1.25);
        context.DrawLine(chevron, new(right - 8, top + 5), new(right - 4, top + 9));
        context.DrawLine(chevron, new(right - 4, top + 9), new(right, top + 5));

        for (var index = 0; index < LeadLagTime.Rows.Length; index++)
        {
            var time = LeadLagTime.Rows[index];
            var row = line + index + 1;
            DrawText(context, time.Label, 11, subdued, new(left, OperandLineTop(shape, row)), OperandTypeface);
            if (_editingValueField == (shape.Instruction.Id, new InstructionEditField(InstructionField.LeadLagTime, index))) continue;
            var value = time.Read(settings).ToString(CultureInfo.InvariantCulture) + " ms";
            var (text, position) = FormatOperandLine(shape, value, row, foreground);
            context.DrawText(text, position);
        }
    }
}
