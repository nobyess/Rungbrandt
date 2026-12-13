using System.Globalization;
using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class SeqCases
{
    internal static void Definition()
    {
        var (project, seq) = Fixture();
        var routine = project.Routines.Single();
        var instance = Catalog.Instruction(Sequencer.Name)!.Operands.Single();
        var coil = Catalog.Instruction("OTE")!.Operands.Single();
        var contact = Catalog.Instruction("XIC")!.Operands.Single();
        bool Binds(string name, OperandDefinition operand) =>
            TagReferences.TryBind(project, routine, name, operand, out _, out _);
        Check(TagReferences.TagCreationTypes(project, instance).SequenceEqual([new TypeUse(Catalog.SequencerId)]) &&
            !Binds("RunSequence", instance) && !Binds("Batch.Output", instance), "SEQ needs a SEQUENCER tag.");
        foreach (var member in new[] { "Step", "Back", "Reset" })
            Check(Binds("Batch." + member, coil), $"A coil should drive {member}.");
        foreach (var member in new[] { "EN", "DN", "Home", "Output.31", "POS.0" })
            Check(Binds("Batch." + member, contact) && !Binds("Batch." + member, coil), $"{member} must be read-only.");

        Check(Esp32ProgramImage.CompatibilityError(project, Esp32ProgramImage.CurrentBytecodeVersion)?.Contains("SEQ") == true,
            "The legacy VM must reject SEQ.");
        var signature = ProjectFile.ProgramSignature(project);
        seq.Sequencer = new(3, true);
        Check(ProjectFile.ProgramSignature(project) != signature, "Loop belongs to the program definition.");
        seq.Sequencer = new(0, false);
        Check(ProjectRules.Diagnostics(project).Any(d => d.Message.Contains("SEQ Length")), "Zero length must be rejected.");
        seq.Sequencer = null;
        Check(Sequencer.Settings(seq) is { Length: 6, Loop: false }, "New SEQ instructions start with six steps and Loop off.");

        var second = new Routine { Name = "Duplicate", Rungs = [new()] };
        project.Routines.Add(second);
        var duplicate = Fixtures.WithOperands(project, second, Sequencer.Name, "Batch");
        second.Rungs[0].Body.Elements.Add(Fixtures.Bypass(duplicate));
        Check(ProjectRules.Diagnostics(project).Count(d => d.Message.Contains("own SEQUENCER")) == 2 &&
            ProjectRules.Diagnostics(project, routine).Any(d => d.Instruction == seq),
            "Both owners must be flagged across routines and branches.");
        second.PrivateTags.Add(new Tag { Name = "Local", Type = new(Catalog.SequencerId) });
        duplicate.Operands[Sequencer.Instance] = new(second.PrivateTags.Single().Id, []);
        Check(!ProjectRules.Diagnostics(project).Any(), "A separate private instance resolves the conflict.");
    }

    internal static void StepAndReset()
    {
        var (project, _) = Fixture();
        var runtime = new SimulatorRuntime(project);
        Check(runtime.Run(), "SEQ should enter Run.");
        Scan(1, step: true, back: true);
        Scan(1, step: true);
        Scan(1);
        Scan(1, back: true);
        Scan(1);
        Scan(2, step: true);
        Scan(2, step: true);
        Scan(2);
        Scan(2, step: true, back: true);
        Scan(2, enabled: false);
        Scan(2, step: true, enabled: false);
        Scan(2, step: true);
        Scan(2);
        Scan(3, step: true);
        Scan(3);
        Scan(3, step: true);
        Scan(2, back: true);
        Scan(1, enabled: false, reset: true, step: true);
        Scan(1, step: true);
        Scan(1);
        Scan(1, step: true, reset: true);
        Scan(1, step: true);
        Scan(1);
        Scan(2, step: true);
        runtime.Stop();
        Check(runtime.Run(), "SEQ should restart.");
        Scan(1, back: true, enabled: false);

        void Scan(int position, bool step = false, bool back = false, bool reset = false, bool enabled = true)
        {
            Write(runtime, "RunSequence", enabled);
            Write(runtime, "Batch.Step", step);
            Write(runtime, "Batch.Back", back);
            Write(runtime, "Batch.Reset", reset);
            Expect(runtime, position, 3, enabled);
        }
    }

    internal static void OnlineSettings()
    {
        var (project, seq) = Fixture();
        var routine = project.Routines.Single();
        var rung = routine.Rungs.Single();
        var runtime = new SimulatorRuntime(project, enableOnlineProgramChanges: true);
        var output = runtime.Tags.Single(tag => tag.Name == "Batch.Output").Reference!;
        var bit = new OperandBinding(output.Binding.TagId, [.. output.Binding.Steps, new BitStep(31)]);
        foreach (var name in new[] { "Output", "POS", "EN", "DN", "Home" })
        {
            var watch = runtime.Tags.Single(tag => tag.Name == "Batch." + name);
            Check(!watch.Writable && !runtime.TryWrite(watch.Handle, "0", out _), $"{name} must reject watch writes.");
        }
        Check(!runtime.TryWriteValue(new(runtime.Revision, routine.Id, bit, null, Toggle: true), out _) &&
            !runtime.TryWriteValues(runtime.Revision, [new(output, LiveScalar.FromSigned(0))], out _, out _),
            "A live write to Output or any Output bit must be rejected.");

        Check(runtime.Run(), "SEQ should enter Run.");
        Expect(runtime, 1, 3);
        Write(runtime, "Batch.Step", true);
        Expect(runtime, 2, 3);
        var edit = Change(2, true);
        Check(runtime.ChangeProgram(edit, apply: false) is null && runtime.Revision == project.Revision,
            "Verify should leave the loaded revision alone.");
        Expect(runtime, 2, 3);
        seq.Sequencer = new(33, true);
        Reject(() => runtime.ChangeProgram(edit, apply: true), "SEQ Length");
        Check(runtime.Revision == project.Revision, "Apply must independently validate a changed length.");
        seq.Sequencer = new(2, true);
        Apply(edit);
        Expect(runtime, 2, 2);
        Write(runtime, "Batch.Step", false);
        Expect(runtime, 2, 2);
        Write(runtime, "Batch.Step", true);
        Expect(runtime, 1, 2);
        Write(runtime, "Batch.Step", false);
        Write(runtime, "Batch.Back", true);
        Apply(Change(32, true));
        Expect(runtime, 32, 32);
        Check(runtime.ReadLive([new(routine.Id, bit)]).Values.Single() is { Boolean: true },
            "Bit 31 must remain readable while the DINT is negative.");
        Apply(Change(1, false));
        Expect(runtime, 1, 1);
        Write(runtime, "Batch.Step", true);
        Expect(runtime, 1, 1);

        OnlineRungChange Change(int length, bool loop)
        {
            seq.Sequencer = new(length, loop);
            return new(runtime.Revision, Guid.NewGuid(), routine.Id, rung.Id, null, rung);
        }

        void Apply(OnlineRungChange change)
        {
            Check(runtime.ChangeProgram(change, apply: true) is null && runtime.Revision == change.Revision &&
                runtime.ChangeProgram(change, apply: true) is not null, "Only the current revision should apply.");
        }
    }

    private static (LadderProject Project, Instruction Sequence) Fixture()
    {
        var project = LadderProject.Create();
        var routine = project.Routines.Single();
        Fixtures.AddTag(project, "Batch", Catalog.SequencerId);
        Fixtures.AddTag(project, "RunSequence", Catalog.Bool, "true");
        Fixtures.AddTag(project, "Through", Catalog.Bool);
        var seq = Fixtures.WithOperands(project, routine, Sequencer.Name, "Batch");
        seq.Sequencer = new(3, false);
        routine.Rungs.Single().Body.Elements.AddRange([
            Fixtures.WithOperands(project, routine, "XIC", "RunSequence"), seq,
            Fixtures.WithOperands(project, routine, "OTE", "Through")
        ]);
        return (project, seq);
    }

    private static void Write(SimulatorRuntime runtime, string name, bool value) =>
        Check(runtime.TryWrite(runtime.Tags.Single(tag => tag.Name == name).Handle, value ? "1" : "0", out var error), error);

    private static void Expect(SimulatorRuntime runtime, int position, int length, bool enabled = true)
    {
        runtime.Scan(TimeSpan.Zero);
        var snapshot = runtime.Snapshot();
        string Read(string name) => snapshot.Values[runtime.Tags.Single(tag => tag.Name == name).Handle];
        Check(snapshot.Mode == SimulatorMode.Run && Read("Batch.POS") == position.ToString(CultureInfo.InvariantCulture) &&
            Read("Batch.Output") == (1 << (position - 1)).ToString(CultureInfo.InvariantCulture) &&
            bool.Parse(Read("Batch.DN")) == (position == length) && bool.Parse(Read("Batch.Home")) == (position == 1) &&
            bool.Parse(Read("Batch.EN")) == enabled && bool.Parse(Read("Through")) == enabled,
            $"Expected step {position} of {length} with enable {enabled} on scan {snapshot.Scans}, got {Read("Batch.POS")}.");
    }
}
