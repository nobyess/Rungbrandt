using System.Globalization;

namespace LadderEditor.Core;

internal sealed class SimulatedSequencer
{
    private static readonly ScalarType Bool = Catalog.Scalar(Catalog.Bool)!;
    private readonly Tag _instance;
    private readonly SequencerSettings _settings;
    private int _position;
    private bool _previousStep;
    private bool _previousBack;

    public SimulatedSequencer(LadderProject project, Routine routine, Instruction instruction)
    {
        var id = instruction.Operands[Sequencer.Instance].TagId;
        _instance = routine.PrivateTags.Concat(project.GlobalTags).First(tag => tag.Id == id);
        _settings = Sequencer.Settings(instruction);
    }

    public Guid InstanceId => _instance.Id;

    public void InheritState(SimulatedSequencer previous)
    {
        _position = previous._position;
        _previousStep = previous._previousStep;
        _previousBack = previous._previousBack;
    }

    public void Scan(bool enabled, bool firstScan)
    {
        var members = _instance.Value.Members ??= [];
        var step = Read(Catalog.SeqStepId);
        var back = Read(Catalog.SeqBackId);
        var advance = step && !_previousStep;
        var retreat = back && !_previousBack;
        // Consume edges even during Reset or while disabled. Held inputs never move on re-enable.
        _previousStep = step;
        _previousBack = back;

        var position = _position;
        if (firstScan || position == 0 || position > _settings.Length || Read(Catalog.SeqResetId))
            position = 1;
        else if (enabled && advance != retreat)
        {
            position += advance ? 1 : -1;
            if (position > _settings.Length) position = _settings.Loop ? 1 : _settings.Length;
            if (position < 1) position = _settings.Loop ? _settings.Length : 1;
        }

        if (position != _position)
        {
            _position = position;
            Write(Catalog.SeqPositionId, position.ToString(CultureInfo.InvariantCulture));
            Write(Catalog.SeqOutputId, (1 << (position - 1)).ToString(CultureInfo.InvariantCulture));
        }
        Write(Catalog.SeqEnabledId, enabled ? "true" : "false");
        Write(Catalog.SeqHomeId, position == 1 ? "true" : "false");
        Write(Catalog.SeqDoneId, position == _settings.Length ? "true" : "false");

        bool Read(Guid id) =>
            LiveScalar.TryParse(Bool, members.GetValueOrDefault(id)?.Scalar, out var value) && value.Boolean;

        void Write(Guid id, string text)
        {
            if (!members.TryGetValue(id, out var member)) members[id] = member = new();
            member.Scalar = text;
        }
    }
}
