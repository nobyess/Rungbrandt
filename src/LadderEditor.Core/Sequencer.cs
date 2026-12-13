namespace LadderEditor.Core;

public sealed record SequencerSettings(int Length = 6, bool Loop = false);

public static class Sequencer
{
    public const string Name = "SEQ", TypeName = "SEQUENCER", Instance = "Sequencer";
    public const int MaximumLength = 32;
    private static readonly SequencerSettings Defaults = new();

    public static SequencerSettings Settings(Instruction instruction) => instruction.Sequencer ?? Defaults;

    public static bool IsStatusMember(Guid id) => id == Catalog.SeqPositionId || id == Catalog.SeqOutputId ||
        id == Catalog.SeqEnabledId || id == Catalog.SeqDoneId || id == Catalog.SeqHomeId;

    // A bit of Output or POS is just as read-only as the whole word.
    public static bool IsStatus(OperandBinding binding) =>
        binding.Steps.Any(step => step is MemberStep member && IsStatusMember(member.MemberId));
}
