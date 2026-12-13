namespace LadderEditor.Core;

public static class MomentaryButton
{
    public const string Name = "BTN";
    public const string Tag = "Tag";
    public const int LeaseMilliseconds = 750;
    internal const string TagWriteError = "This tag is controlled by a momentary button. Press the button or use an OTU instruction.";

    public static bool OwnsTag(LadderProject project, Guid tagId) =>
        project.Routines.SelectMany(routine => routine.Rungs)
            .SelectMany(rung => ProjectRules.Paths(rung.Body))
            .SelectMany(path => path.Elements.OfType<Instruction>())
            .Any(instruction => Target(instruction) == tagId);

    internal static Guid? Target(Instruction instruction) =>
        instruction.Definition == Name && instruction.Operands.GetValueOrDefault(Tag) is
            { Literal: null, Steps.Count: 0, TagId: var id } && id != Guid.Empty ? id : null;
}

internal sealed class SimulatedMomentaryButton(Tag target)
{
    private Guid _lease;
    private long _expiresAt;
    private bool _needsScan;
    private bool _released;

    public Tag Target { get; } = target;

    public string? Set(Guid lease, bool held, long now)
    {
        Expire(now);
        if (!held)
        {
            if (_lease == lease && _expiresAt != 0)
            {
                if (_needsScan && Target.Value.Scalar == "true") _released = true;
                else Clear();
            }
            return null;
        }

        if (_lease == lease)
        {
            if (_expiresAt == 0 || _released) return "The button press ended. Press again to start a new hold.";
            _expiresAt = now + MomentaryButton.LeaseMilliseconds;
            return null;
        }
        if (_expiresAt != 0) return "This button is already held.";

        _lease = lease;
        _expiresAt = now + MomentaryButton.LeaseMilliseconds;
        _needsScan = true;
        Target.Value.Scalar = "true";
        return null;
    }

    public void Expire(long now)
    {
        if (_expiresAt != 0 && now >= _expiresAt) Clear();
    }

    public void FinishScan()
    {
        _needsScan = false;
        if (_released) Clear();
    }

    public void Clear()
    {
        _expiresAt = 0;
        _needsScan = false;
        _released = false;
        Target.Value.Scalar = "false";
    }
}
