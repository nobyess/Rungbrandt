using System.Globalization;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed partial class LadderView
{
    private void EditSequencerField(LadderHit hit, Instruction instruction, InstructionField field)
    {
        if (!_host.CanEditRung(_routineId, hit.Rung.Id))
        {
            _host.Status(_host.ProgramEditUnavailableMessage("Choose Edit Rung to change the sequencer settings."));
            return;
        }

        var current = Sequencer.Settings(instruction);
        if (field == InstructionField.SequencerLoop)
        {
            Save(current with { Loop = !current.Loop }, "Updated SEQ Loop.");
            return;
        }

        OpenValueEditor(instruction.Id, new(field), "SEQ Length", current.Length.ToString(CultureInfo.InvariantCulture),
            null, Normalize, text => Save(current with { Length = int.Parse(text, CultureInfo.InvariantCulture) },
                $"Set SEQ Length to {text}."));

        string? Normalize(string? text)
        {
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var length) &&
                length is >= 1 and <= Sequencer.MaximumLength)
                return length.ToString(CultureInfo.InvariantCulture);
            _host.Status($"Enter a whole number from 1 through {Sequencer.MaximumLength}.");
            return null;
        }

        void Save(SequencerSettings settings, string message)
        {
            if (!IsCurrentPath(hit.Rung, hit.Path) || !hit.Path.Elements.Contains(instruction) || settings == current) return;
            _host.EditRung(_routineId, hit.Rung.Id, () => instruction.Sequencer = settings, message);
        }
    }
}
