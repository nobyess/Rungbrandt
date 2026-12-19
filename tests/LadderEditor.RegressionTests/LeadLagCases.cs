using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class LeadLagCases
{
    internal static void Definition()
    {
        var project = LadderProject.Create();
        var main = project.Routines.Single();
        var group = Fixtures.AddTag(project, "Group", Catalog.LeadLagId);
        var pumps = new Tag { Name = "Pumps", Type = new(Catalog.LeadLagUnitId, 3) };
        project.GlobalTags.Add(pumps);
        project.GlobalTags.Add(new() { Name = "TooMany", Type = new(Catalog.LeadLagUnitId, 33) });
        Fixtures.AddTag(project, "ScalarUnit", Catalog.LeadLagUnitId);
        Fixtures.AddTag(project, "Count", Catalog.Dint);
        Fixtures.AddTag(project, "Other", Catalog.Real);
        var llc = Fixtures.WithOperands(project, main, LeadLag.Name, "Group", "Pumps");
        main.Rungs.Single().Body.Elements.Add(llc);
        var operands = Catalog.Instruction(LeadLag.Name)!.Operands;
        var units = operands[1];
        var demand = operands[2];
        var coil = Catalog.Instruction("OTE")!.Operands.Single();
        var contact = Catalog.Instruction("XIC")!.Operands.Single();

        bool Binds(string name, OperandDefinition operand) =>
            TagReferences.TryBind(project, main, name, operand, out _, out _);
        Check(!ProjectRules.Diagnostics(project).Any() && LeadLag.Settings(llc) == new LeadLagSettings(),
            "Demand defaults to the controller member with cyclic rotation.");
        Check(TagReferences.TagCreationTypes(project, units).Select(type => type.Length)
                .SequenceEqual(Enumerable.Range(1, 32).Select(i => (int?)i)) &&
              TagReferences.PickerChoices(project, main, "", units) is [{ Reference: "Pumps", BrowseSuffix: null }] &&
              !Binds("Pumps[0]", units) && !Binds("TooMany", units) && !Binds("ScalarUnit", units),
            "The unit picker should accept only a complete array of 1 to 32 units.");
        Check(Binds("Count", demand) && Binds("Group.Demand", demand) && Binds("-2147483648", demand) &&
              !Binds("Other", demand) && !Binds("1.5", demand) && !Binds("2147483648", demand),
            "Demand must be a DINT reference or a signed DINT literal.");
        foreach (var writable in new[] { "Group.Rotate", "Group.Reset", "Pumps[1].Ready", "Pumps[2].Feedback" })
            Check(Binds(writable, coil), $"{writable} must accept ladder logic.");
        foreach (var status in new[] { "Group.LeadIndex.0", "Group.Running.1", "Group.Available.2",
                     "Group.Satisfied", "Group.Insufficient", "Pumps[1].Command", "Pumps[0].Failed",
                     "Pumps[2].Lead", "Pumps[0].Runtime.31" })
            Check(TagReferences.TryBind(project, main, status, contact, out var binding, out _) &&
                  TagReferences.ValueWriteError(project, binding!) is not null && !Binds(status, coil),
                $"{status} must be read-only to the ladder and live clients.");

        Check(Esp32ProgramImage.CompatibilityError(project, Esp32ProgramImage.CurrentBytecodeVersion)?.Contains("LLC") == true,
            "The legacy VM must flag LLC before download.");
        var signature = ProjectFile.ProgramSignature(project);
        group.Value.AtPath([new MemberStep(Catalog.LlDemandId)], true)!.Scalar = "2";
        Check(ProjectFile.ProgramSignature(project) == signature, "Live demand is separate from the rung definition.");
        llc.LeadLag = new(LeadLagRotation.Manual, 12, 13, 14);
        var copy = ProjectFile.Deserialize(ProjectFile.Serialize(project));
        Check(ProjectFile.ProgramSignature(project) != signature &&
              copy.Routines.Single().Rungs.Single().Body.Elements.Single() is Instruction instruction &&
              instruction.LeadLag == llc.LeadLag, "LLC settings must survive a project round trip.");
        foreach (var bad in new LeadLagSettings[] { new((LeadLagRotation)99), new(StartDelayMs: -1),
                     new(StopDelayMs: -1), new(ProofTimeMs: -1) })
        {
            llc.LeadLag = bad;
            Check(ProjectRules.Diagnostics(project).Any(d => d.Instruction == llc), $"Reject invalid settings {bad}.");
        }
        llc.LeadLag = null;
        var other = new Routine { Name = "OtherRoutine", Rungs = [new()] };
        project.Routines.Add(other);
        var second = Fixtures.WithOperands(project, other, LeadLag.Name, "Group", "Pumps", "2");
        other.Rungs.Single().Body.Elements.Add(Fixtures.Bypass(second));
        Check(ProjectRules.Diagnostics(project).Count(d => d.Message.Contains("own LEADLAG")) == 4,
            "Both owners of each shared controller and array must be flagged across routines.");
        var local = new Tag { Name = "Local", Type = group.Type };
        var localUnits = new Tag { Name = "Fans", Type = new(Catalog.LeadLagUnitId, 32) };
        other.PrivateTags.AddRange([local, localUnits]);
        second.Operands[LeadLag.Controller] = new(local.Id, []);
        Check(ProjectRules.Diagnostics(project, main).Single().Message.Contains("LEADLAG_UNIT"),
            "A separate controller must not share the same array.");
        second.Operands[LeadLag.Units] = new(localUnits.Id, []);
        Check(!ProjectRules.Diagnostics(project).Any(), "A private controller with its own array is valid.");
    }
}
