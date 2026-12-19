namespace LadderEditor.Core;

public enum LeadLagRotation { Fixed, Cyclic, Runtime, Manual }

public sealed record LeadLagSettings(LeadLagRotation Rotation = LeadLagRotation.Cyclic,
    int StartDelayMs = 5000, int StopDelayMs = 0, int ProofTimeMs = 10000);

public static class LeadLag
{
    public const string Name = "LLC", TypeName = "LEADLAG", UnitTypeName = "LEADLAG_UNIT";
    public const string Controller = "Controller", Units = "Units", Demand = "Demand";
    public const int MaximumUnits = 32;
    private static readonly LeadLagSettings Defaults = new();

    public static LeadLagSettings Settings(Instruction instruction) => instruction.LeadLag ?? Defaults;

    // These member IDs identify results computed by LLC on the controller and its units.
    // Inputs such as Demand and Ready can have initial values on the same structures.
    public static bool IsStatusMember(Guid id) => id == Catalog.LlRunningId || id == Catalog.LlAvailableId ||
        id == Catalog.LlLeadIndexId || id == Catalog.LlInsufficientId || id == Catalog.LlSatisfiedId ||
        id == Catalog.LlCommandId || id == Catalog.LlLeadId || id == Catalog.LlFailedId || id == Catalog.LlRuntimeId;

    public static bool IsStatus(OperandBinding binding) =>
        binding.Steps.Any(step => step is MemberStep member && IsStatusMember(member.MemberId));
}
