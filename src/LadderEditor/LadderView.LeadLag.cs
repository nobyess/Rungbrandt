using System.Globalization;
using Avalonia.Controls;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed partial class LadderView
{
    private void EditLeadLagField(LadderHit hit, Instruction instruction, InstructionEditField field)
    {
        if (!_host.CanEditRung(_routineId, hit.Rung.Id))
        {
            _host.Status(_host.ProgramEditUnavailableMessage("Choose Edit Rung to change the LLC settings."));
            return;
        }

        var current = LeadLag.Settings(instruction);
        var version = _selectionVersion;
        if (field.Field == InstructionField.LeadLagRotation)
        {
            if (_canvas.ValueEditorBounds(instruction.Id, field) is not { } bounds) return;
            ClosePicker();
            CloseValueEditor();
            var choices = Enum.GetValues<LeadLagRotation>().Select(mode =>
            {
                var item = new MenuItem
                {
                    Header = mode.ToString(), ToggleType = MenuItemToggleType.Radio, IsChecked = current.Rotation == mode
                };
                item.Click += (_, _) => Save(current with { Rotation = mode }, $"Set LLC rotation to {mode}.");
                return item;
            });
            OpenCanvasMenu(bounds.BottomLeft, Ui.ContextMenuItems(choices));
            return;
        }

        var time = LeadLagTime.Rows[field.OperandIndex];
        OpenValueEditor(instruction.Id, field, $"LLC {time.Label} (ms)", time.Read(current).ToString(CultureInfo.InvariantCulture),
            null, text => NormalizeInstanceValue(text, usesMilliseconds: true),
            text => Save(time.Set(current, int.Parse(text, CultureInfo.InvariantCulture)), $"Set LLC {time.Label} to {text} ms."));

        void Save(LeadLagSettings settings, string message)
        {
            if (version != _selectionVersion || !IsCurrentPath(hit.Rung, hit.Path) || !hit.Path.Elements.Contains(instruction) ||
                LeadLag.Settings(instruction) != current || settings == current) return;
            _host.EditRung(_routineId, hit.Rung.Id, () => instruction.LeadLag = settings, message);
        }
    }
}
