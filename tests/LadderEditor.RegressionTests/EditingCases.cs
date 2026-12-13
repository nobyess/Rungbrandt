using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class EditingCases
{
    internal static void OnlineChangesDisabled()
    {
        var project = LadderProject.Create();
        var source = Fixtures.AddTag(project, "Source", Catalog.Dint, "11");
        var destination = Fixtures.AddTag(project, "Destination", Catalog.Dint);
        var routine = project.Routines.Single();
        var rung = routine.Rungs.Single();
        rung.Body.Elements.Add(Fixtures.WithOperands(project, routine, "MOV", "Source", "Destination"));
        var runtime = new SimulatorRuntime(project);
        var draft = new Rung { Id = rung.Id, Comment = "Offline edit", Body = rung.Body };
        var edit = new OnlineRungChange(project.Revision, Guid.NewGuid(), routine.Id, rung.Id, null, draft);
        var addTag = new OnlineTagCreation(project.Revision, Guid.NewGuid(), null, Guid.NewGuid(), "NewTag", new(Catalog.Dint));

        Check(runtime.Run(), "A loaded Virtual Machine project should still enter Run.");
        Check(runtime.ChangeProgram(edit, apply: false) == SimulatorRuntime.OnlineProgramChangesDisabledMessage &&
            runtime.ChangeProgram(edit, apply: true) == SimulatorRuntime.OnlineProgramChangesDisabledMessage &&
            runtime.ChangeProgram(addTag, apply: true) == SimulatorRuntime.OnlineProgramChangesDisabledMessage,
            "The default Virtual Machine should reject rung edits and tag creation through the online change API.");
        Check(runtime.Revision == project.Revision, "A disabled online edit must preserve the current revision.");
        Check(runtime.TryWriteValue(new(project.Revision, routine.Id, new(source.Id, []), "42"), out var liveError), liveError);
        runtime.Scan(TimeSpan.FromMilliseconds(20));
        Check(runtime.ReadValues(new(routine.Id, [new(destination.Id, [])])) is ["42"],
            "The running program should still process live writes and expose current values.");

        runtime.Stop();
        Check(runtime.ChangeProgram(edit, apply: true) == SimulatorRuntime.OnlineProgramChangesDisabledMessage,
            "Stopping the Virtual Machine should still require a full download for definition changes.");
        var uploaded = ProjectFile.Deserialize(runtime.Upload()!);
        Check(uploaded.GlobalTags.Count == 2 && uploaded.GlobalTags.Single(tag => tag.Id == source.Id).Value.Scalar == "42",
            "Upload should preserve current values and leave the tag definitions unchanged.");
        edit.ApplyTo(uploaded);
        var downloadError = runtime.Download(project.Revision, uploaded);
        Check(downloadError is null && runtime.Revision == edit.Revision,
            downloadError ?? "A full download in Stop should apply the offline revision.");
    }

    internal static void OnlineRungEdit()
    {
        var project = LadderProject.Create();
        var source = Fixtures.AddTag(project, "Source", Catalog.Dint, "11");
        var destination = Fixtures.AddTag(project, "Destination", Catalog.Dint);
        var spare = Fixtures.AddTag(project, "Spare", Catalog.Dint);
        var routine = project.Routines.Single();
        var rung = routine.Rungs.Single();
        rung.Body.Elements.Add(Fixtures.WithOperands(project, routine, "MOV", "Source", "Destination"));
        var runtime = new SimulatorRuntime(project, enableOnlineProgramChanges: true);
        Check(runtime.Run(), "The simulator should enter Run with a loaded program.");
        runtime.Scan(TimeSpan.FromMilliseconds(20));
        Check(Read() is ["11", "11", "0"], "The active rung should copy the source to its original destination.");

        var draft = new Rung { Id = rung.Id, Comment = "Draft destination" };
        draft.Body.Elements.Add(Fixtures.WithOperands(project, routine, "MOV", "Source", "Spare"));
        var edit = new OnlineRungChange(project.Revision, Guid.NewGuid(), routine.Id, rung.Id, null, draft);
        var verified = ProjectFile.DeserializeOnlineChange(ProjectFile.SerializeOnlineChange(edit));
        var verifyError = runtime.ChangeProgram(verified, apply: false);
        Check(verifyError is null && runtime.Revision == project.Revision, verifyError ?? "Verify must leave the active revision alone.");
        Check(runtime.TryWriteValue(new(project.Revision, routine.Id, new(source.Id, []), "42"), out var writeError), writeError);
        Check(Read() is ["11", "11", "0"], "Run-mode live writes should wait for the next scan boundary.");

        var applyError = runtime.ChangeProgram(verified, apply: true);
        Check(applyError is null && runtime.Revision == edit.Revision, applyError ?? "Apply should publish the verified revision.");
        Check(Read() is ["11", "11", "0"], "Apply should preserve existing live values.");
        runtime.Scan(TimeSpan.FromMilliseconds(20));
        Check(Read() is ["42", "11", "42"], "The queued write should survive Apply and feed the changed rung in the next scan.");
        Check(runtime.ChangeProgram(verified, apply: true) is not null && runtime.Revision == edit.Revision,
            "Applying a stale revision should be rejected and leave the current program selected.");

        string?[]? Read() => runtime.ReadValues(new(routine.Id, [new(source.Id, []), new(destination.Id, []), new(spare.Id, [])]));
    }

    internal static void OperandPicker()
    {
        var project = LadderProject.Create();
        var words = Fixtures.AddTag(project, "Word", Catalog.Dint);
        var input = Fixtures.AddTag(project, "Sample", Catalog.Dint, io: IoDirection.Input);
        var output = Fixtures.AddTag(project, "SetPoint", Catalog.Real, io: IoDirection.Output);
        var routine = project.Routines.Single();
        var (source, destination) = (Catalog.Instruction("MOV")!.Operands[0], Catalog.Instruction("MOV")!.Operands[1]);
        var contact = Catalog.Instruction("XIC")!.Operands[0];
        var bitCount = Catalog.Instruction(ShiftRegisterOutput.Name)!.Operands.Single(operand => operand.LiteralOnly);

        var types = TagReferences.TagCreationTypes(project, source).Select(type => type.TypeId);
        Check(types.Order().SequenceEqual(Catalog.Scalars.Where(Catalog.IsNumeric).Select(type => type.Id).Order()),
            "MOV should offer each defined numeric scalar when creating a source tag.");
        Check(TagReferences.TagCreationTypes(project, bitCount).Count == 0, "A literal-only operand should not offer tag creation.");
        Check(TagReferences.PickerChoices(project, routine, "Input.", source).Any(choice => choice.Reference == "Input.Sample") &&
            TagReferences.PickerChoices(project, routine, "Input.", destination).Count == 0,
            "Integer input tags should be offered for reads and excluded from writable destinations.");
        Check(TagReferences.TryBind(project, routine, "Input.Sample", source, out var sourceBinding, out _) &&
            sourceBinding?.TagId == input.Id && !TagReferences.TryBind(project, routine, "Input.Sample", destination, out _, out _),
            "Binding validation should enforce the same direction rules as the picker.");
        Check(TagReferences.TryBind(project, routine, "Output.SetPoint", destination, out var outputBinding, out _) &&
            outputBinding?.TagId == output.Id && !TagReferences.TryBind(project, routine, "System.ScanTime", destination, out _, out _),
            "Writable numeric output tags and read-only system members should have different binding permissions.");
        Check(TagReferences.PickerChoices(project, routine, "Word.", contact).Any(choice => choice.Reference == "Word.31") &&
            TagReferences.TryBind(project, routine, "Word.31", contact, out var bit, out _) && bit?.TagId == words.Id &&
            bit.Steps is [BitStep { Bit: 31 }], "A Boolean contact should browse and bind an integer's individual bits.");
    }

    internal static void ShiftInputInstruction()
    {
        var project = LadderProject.Create();
        var enable = Fixtures.AddTag(project, "Enable", Catalog.Bool);
        var data = Fixtures.AddTag(project, "Data", Catalog.Bool, "true");
        var clock = Fixtures.AddTag(project, "Clock", Catalog.Bool);
        var load = Fixtures.AddTag(project, "Load", Catalog.Bool);
        var replacementLoad = Fixtures.AddTag(project, "ReplacementLoad", Catalog.Bool);
        var index = Fixtures.AddTag(project, "Index", Catalog.Dint, "1");
        var words = new Tag { Name = "Words", Type = new(Catalog.Dint, 2) };
        words.Value.AtPath([new IndexStep(0)], create: true)!.Scalar = "10";
        words.Value.AtPath([new IndexStep(1)], create: true)!.Scalar = "123";
        project.GlobalTags.Add(words);
        var seen = Fixtures.AddTag(project, "Seen", Catalog.Dint);
        var routine = project.Routines.Single();
        var rung = routine.Rungs.Single();
        var shift = Fixtures.WithOperands(project, routine, ShiftRegisterInput.Name, "Words[Index]", "32", "Data", "Clock", "Load");
        shift.ShiftRegisterInput = new() { ActiveLow = false };
        rung.Body.Elements.AddRange([Fixtures.WithOperands(project, routine, "XIC", "Enable"), shift]);
        routine.Rungs.Add(new() { Body = new() { Elements = [Fixtures.WithOperands(project, routine, "MOV", "Words[1]", "Seen")] } });

        var restored = ProjectFile.Deserialize(ProjectFile.Serialize(project));
        var restoredShift = (Instruction)restored.Routines[0].Rungs[0].Body.Elements[1];
        Check(!ShiftRegisterInput.ActiveLow(restoredShift) && ShiftRegisterInput.TryGetBitCount(restoredShift, out var count) && count == 32,
            "SRI settings should survive save and reopen.");
        var runtime = new SimulatorRuntime(restored, enableOnlineProgramChanges: true);
        Check(runtime.Run(), "The SRI fixture should enter Run.");
        Scan();
        Check(Read() is ["10", "123", "123", "false", "true"], "A false rung must leave Destination alone, with idle signal levels.");
        Check(runtime.TryWriteValue(new(project.Revision, routine.Id, new(enable.Id, []), "true"), out var error), error);
        Scan();
        Check(Read() is ["10", "-1", "-1", "false", "true"], "A powered SRI should capture 32 repeated bits and publish the result before downstream rungs.");
        Check(runtime.TryWriteValue(new(project.Revision, routine.Id, new(data.Id, []), "false"), out error), error);
        Scan();
        Check(Read() is ["10", "0", "0", "false", "true"], "The simulator should read live Serial Data every energized scan.");
        Check(!runtime.TryWriteValue(new(project.Revision, routine.Id, new(clock.Id, []), "true"), out _),
            "SRI Clock is protected from live writes.");

        shift.ShiftRegisterInput = new() { ActiveLow = true };
        shift.Operands[ShiftRegisterInput.BitCount] = new(Guid.Empty, [], "8");
        var draft = new OnlineRungChange(project.Revision, Guid.NewGuid(), routine.Id, rung.Id, null, rung);
        Apply(runtime, draft);
        Check(Read() is ["10", "0", "0", "false", "true"], "Apply should preserve the captured word until the next scan.");
        Scan();
        Check(Read() is ["10", "255", "255", "false", "true"], "The next scan should use the new SRI bit count and polarity.");

        Check(runtime.TryWriteValue(new(draft.Revision, routine.Id, new(enable.Id, []), "false"), out error), error);
        Check(runtime.TryWriteValue(new(draft.Revision, routine.Id, new(replacementLoad.Id, []), "false"), out error), error);
        Check(runtime.TryWriteValues(draft.Revision,
            [new(new(routine.Id, new(replacementLoad.Id, [])), LiveScalar.FromBoolean(false)),
             new(new(routine.Id, new(data.Id, [])), LiveScalar.FromBoolean(true))], out _, out error), error);
        shift.Operands[ShiftRegisterInput.Load] = new(replacementLoad.Id, []);
        var rebind = new OnlineRungChange(draft.Revision, Guid.NewGuid(), routine.Id, rung.Id, null, rung);
        Apply(runtime, rebind);
        Scan();
        Check(Read() is ["10", "255", "255", "false", "true"], "A false rung should hold the captured word after changing Load.");
        Check(runtime.ReadValues(new(routine.Id, [new(replacementLoad.Id, []), new(data.Id, [])])) is ["true", "false"],
            "A newly owned Load must idle high and cancel previously queued writes, including entire batches that would touch it.");
        Check(!runtime.TryWriteValue(new(rebind.Revision, routine.Id, new(replacementLoad.Id, []), "false"), out _) &&
            runtime.TryWriteValue(new(rebind.Revision, routine.Id, new(load.Id, []), "false"), out _),
            "Live-write permission should follow the active SRI binding.");

        void Scan()
        {
            runtime.Scan(TimeSpan.FromMilliseconds(20));
            Check(runtime.Snapshot().Mode == SimulatorMode.Run, "Valid SRI operands should stay in Run.");
        }

        string?[]? Read() => runtime.ReadValues(new(routine.Id,
            [new(words.Id, [new IndexStep(0)]), new(words.Id, [new IndexStep(1)]), new(seen.Id, []), new(clock.Id, []), new(load.Id, [])]));
    }

    internal static void ShiftOutputInstruction()
    {
        var project = LadderProject.Create();
        project.Target = Esp32ProgramImage.Target;
        var word = Fixtures.AddTag(project, "Word", Catalog.Dint, "0");
        var serial = Fixtures.AddTag(project, "Serial", Catalog.Bool, io: IoDirection.Output);
        var clock = Fixtures.AddTag(project, "Clock", Catalog.Bool, io: IoDirection.Output);
        var latch = Fixtures.AddTag(project, "Latch", Catalog.Bool, io: IoDirection.Output);
        var ordinary = Fixtures.AddTag(project, "Ordinary", Catalog.Bool, io: IoDirection.Output);
        Fixtures.Assign(project, serial, 18, IoPinFunction.DigitalOutput);
        Fixtures.Assign(project, clock, 19, IoPinFunction.DigitalOutput);
        Fixtures.Assign(project, latch, 21, IoPinFunction.DigitalOutput);
        Fixtures.Assign(project, ordinary, 22, IoPinFunction.DigitalOutput);
        var routine = project.Routines.Single();
        var rung = routine.Rungs.Single();
        var shift = Fixtures.WithOperands(project, routine, ShiftRegisterOutput.Name, "Word", "8", "Output.Serial", "Output.Clock", "Output.Latch");
        shift.ShiftRegisterOutput = new() { ActiveLow = false };
        rung.Body.Elements.Add(shift);
        routine.Rungs.Add(new() { Body = new() { Elements = [Fixtures.WithOperands(project, routine, "OTE", "Output.Ordinary")] } });

        var runtime = new SimulatorRuntime(project, enableOnlineProgramChanges: true);
        Check(runtime.Run(), "The SRO fixture should enter Run.");
        Scan();
        Check(Read() == "false", "Active High should publish a low serial signal for the zero word.");

        shift.ShiftRegisterOutput = shift.ShiftRegisterOutput with { ActiveLow = true, HoldOnStop = true };
        var invert = new OnlineRungChange(runtime.Revision, Guid.NewGuid(), routine.Id, rung.Id, null, rung);
        Apply(runtime, invert);
        Check(Read() == "false", "Verify and Apply in Run should leave the serial value alone until the next scan.");
        Scan();
        Check(Read() == "true", "SRO should publish the inverted word even when its logical value stays zero.");
        Check(ProjectFile.Deserialize(runtime.Upload()!).IoBindings.SequenceEqual(project.IoBindings),
            "Applying instruction settings should preserve every physical I/O binding.");

        shift.Operands[ShiftRegisterOutput.SerialData] = new(ordinary.Id, []);
        var conflict = new OnlineRungChange(runtime.Revision, Guid.NewGuid(), routine.Id, rung.Id, null, rung);
        Reject(() => runtime.ChangeProgram(conflict, apply: false), "exclusive control");
        Reject(() => runtime.ChangeProgram(conflict, apply: true), "exclusive control");
        Check(runtime.Revision == invert.Revision && Read() == "true", "A conflicting signal assignment must leave the active SRO alone.");
        shift.Operands[ShiftRegisterOutput.SerialData] = new(serial.Id, []);

        runtime.Stop();
        shift.ShiftRegisterOutput = shift.ShiftRegisterOutput with { ActiveLow = false };
        shift.Operands[ShiftRegisterOutput.BitCount] = new(Guid.Empty, [], "4");
        var stopped = new OnlineRungChange(runtime.Revision, Guid.NewGuid(), routine.Id, rung.Id, null, rung);
        Apply(runtime, stopped);
        Check(Read() == "true", "Editing SRO in Stop with Hold Last should preserve the prior serial signal.");
        Check(runtime.Run(), "The edited SRO fixture should return to Run.");
        Scan();
        Check(Read() == "false", "Returning to Run should publish the new SRO definition.");

        Fixtures.Assign(project, ordinary, 23, IoPinFunction.DigitalOutput);
        Check(runtime.Download(stopped.Revision, project) == "Stop the controller before downloading." &&
            Fixtures.Pin(ProjectFile.Deserialize(runtime.Upload()!), ordinary) == 22,
            "A changed physical pin assignment should still require stopped Download.");

        void Scan() => runtime.Scan(TimeSpan.FromMilliseconds(20));
        string? Read() => runtime.ReadValues(new(routine.Id, [new(serial.Id, [])]))?.Single();
    }

    private static void Apply(SimulatorRuntime runtime, OnlineRungChange change)
    {
        var verification = runtime.ChangeProgram(change, apply: false);
        Check(verification is null && runtime.Revision == change.BaseRevision, verification ?? "Verify must preserve the active revision.");
        var applied = runtime.ChangeProgram(change, apply: true);
        Check(applied is null && runtime.Revision == change.Revision, applied ?? "Apply must publish the edited revision.");
    }

    internal static void IntegerAnalog()
    {
        var project = LadderProject.Create();
        project.Target = Esp32ProgramImage.Target;
        var input = Fixtures.AddTag(project, "Level", Catalog.Dint, io: IoDirection.Input);
        var uintType = Catalog.Scalars.Single(type => type.Name == "UINT").Id;
        var output = Fixtures.AddTag(project, "Position", uintType, io: IoDirection.Output);
        Fixtures.Assign(project, input, 36, IoPinFunction.AnalogInput);
        Fixtures.Assign(project, output, 25, IoPinFunction.AnalogOutput);
        var routine = project.Routines.Single();
        routine.Rungs.Single().Body.Elements.Add(Fixtures.WithOperands(project, routine, "MOV", "Input.Level", "Output.Position"));

        var restored = ProjectFile.Deserialize(ProjectFile.Serialize(project));
        Check(Fixtures.Pin(restored, input) == 36 && Fixtures.Pin(restored, output) == 25 &&
            restored.IoBindings.All(binding => binding.Settings is { EngineeringMin: 0, EngineeringMax: 100 }),
            "Signed and unsigned scalar analog maps and their scale should survive save and reopen.");
        Check(!IoConfiguration.MatchesTag(IoPinFunction.AnalogOutput, input) &&
            !IoConfiguration.MatchesType(IoPinFunction.AnalogInput, new(Catalog.Bool)) &&
            !IoConfiguration.MatchesType(IoPinFunction.DigitalInput, input.Type) &&
            !IoConfiguration.MatchesType(IoPinFunction.AnalogInput, new(Catalog.Dint, 2)),
            "Analog mappings should still enforce direction and require a numeric scalar, while digital mappings require BOOL.");
        Reject(() => Esp32ProgramImage.Compile(restored), "digital I/O only");
    }

    internal static void ProjectDiagnostics()
    {
        var project = LadderProject.Create();
        var main = project.Routines.Single();
        var register = new Routine { Name = "Register", Rungs = [new()] };
        var writers = new Routine { Name = "Writers", Rungs = [new(), new(), new()] };
        project.Routines.AddRange([register, writers]);
        Fixtures.AddTag(project, "Push", Catalog.Bool);
        Fixtures.AddTag(project, "Word", Catalog.Dint);
        Fixtures.AddTag(project, "SerialData", Catalog.Bool);
        Fixtures.AddTag(project, "Clock", Catalog.Bool);
        Fixtures.AddTag(project, "Latch", Catalog.Bool);

        var button = Fixtures.WithOperands(project, main, MomentaryButton.Name, "Push");
        main.Rungs.Add(new Rung { Body = new() { Elements = [button] } });
        var shift = Fixtures.WithOperands(project, register, ShiftRegisterOutput.Name, "Word", "8", "SerialData", "Clock", "Latch");
        register.Rungs.Single().Body.Elements.Add(shift);
        writers.Rungs[0].Body.Elements.Add(Fixtures.WithOperands(project, writers, "OTE", "Push"));
        writers.Rungs[1].Body.Elements.Add(Fixtures.WithOperands(project, writers, "OTE", "SerialData"));
        writers.Rungs[2].Body.Elements.Add(Fixtures.WithOperands(project, writers, "OTU", "Push"));

        var diagnostics = ProjectRules.Diagnostics(project);
        var issues = diagnostics.ToArray();
        Check(issues.Length == 3 && issues[0] is { Message: "Empty rung.", Instruction: null } && issues[0].Rung == main.Rungs[0] &&
            issues[1].Routine == main && issues[1].Instruction == button && issues[1].Message.StartsWith("BTN tag Push", StringComparison.Ordinal) &&
            issues[2].Routine == register && issues[2].Instruction == shift && issues[2].Message.StartsWith("SRO signal SerialData", StringComparison.Ordinal),
            "Empty paths and cross-routine write conflicts should retain their routine, rung, instruction, and order.");
        Check(issues.SequenceEqual(project.Routines.SelectMany(routine => ProjectRules.Diagnostics(project, routine))),
            "Per-routine diagnostics should still report conflicts with writers in other routines.");
        Reject(() => _ = new SimulatorRuntime(project), "Main, rung 1. Empty rung.");

        writers.Rungs.RemoveRange(0, 2);
        Check(diagnostics.SequenceEqual(issues.Take(1)), "A new pass should use the current writer set and allow OTU to clear a button tag.");
    }

    internal static void BypassWires()
    {
        var project = LadderProject.Create();
        var main = project.Routines.Single();
        var rung = main.Rungs.Single();
        foreach (var name in new[] { "Enable", "Sensor", "Seen", "Permit", "Result" })
            Fixtures.AddTag(project, name, Catalog.Bool);
        Instruction Op(string code, string tag) => Fixtures.WithOperands(project, main, code, tag);

        var branch = new Branch();
        rung.Body.Elements.Add(branch);
        Check(ProjectRules.Diagnostics(project).Single().Message == "Empty rung.",
            "Wire-only branches cannot turn an empty rung into a program.");
        var missing = new Instruction { Definition = "XIC" };
        branch.Paths[1].Elements.Add(missing);
        Check(ProjectRules.Diagnostics(project).Single().Instruction == missing,
            "A bypass should still report an incomplete instruction on the other path.");

        branch.Paths[1].Elements[0] = Op("XIC", "Sensor");
        branch.Paths[1].Elements.Add(Op("OTE", "Seen"));
        Check(!ProjectRules.Diagnostics(project, main).Any(), "A populated leg can be the only logic in the rung.");
        rung.Body.Elements.Insert(0, Op("XIC", "Enable"));
        rung.Body.Elements.AddRange([Op("XIC", "Permit"), Op("OTE", "Result")]);
        var runtime = new SimulatorRuntime(project);
        Check(runtime.Run(), "The branch fixture should run.");
        Set("Permit", true);
        Expect(false, false);
        Set("Enable", true);
        Expect(false, true);
        Set("Sensor", true);
        Expect(true, true);
        Set("Permit", false);
        Expect(true, false);

        void Set(string tag, bool state)
        {
            Check(runtime.TryWrite(runtime.Tags.Single(t => t.Name == tag).Handle, state ? "true" : "false", out var error), error);
            runtime.Scan(TimeSpan.FromMilliseconds(20));
        }

        void Expect(bool seen, bool result)
        {
            var snapshot = runtime.Snapshot();
            bool On(string name) => snapshot.Values[runtime.Tags.Single(t => t.Name == name).Handle] == "true";
            Check(snapshot.Mode == SimulatorMode.Run && On("Seen") == seen && On("Result") == result,
                $"Expected the parallel coil to be {seen} and the series coil to be {result}.");
        }
    }

    internal static void DiagnosticLevels()
    {
        var project = LadderProject.Create();
        BuildCenter.EnsureTargets(project);
        var simulator = project.BuildTargets.Single();
        var nano = BuildCenter.AddTarget(project, "Nano", BuildSystem.NativeCode, BuildCenter.ArduinoNano);
        var esp = BuildCenter.AddTarget(project, "ESP32", BuildSystem.NativeCode, Esp32ProgramImage.Target);
        var input = Fixtures.AddTag(project, "Proof", Catalog.Bool, io: IoDirection.Input);
        var output = Fixtures.AddTag(project, "Command", Catalog.Bool, io: IoDirection.Output);
        var routine = project.Routines.Single();
        var rung = routine.Rungs.Single();
        rung.Body.Elements.AddRange([
            Fixtures.WithOperands(project, routine, "XIC", "Input.Proof"),
            Fixtures.WithOperands(project, routine, "OTE", "Output.Command")
        ]);
        BuildCenter.Activate(project, nano.Id);
        Fixtures.Assign(project, input, 3, IoPinFunction.DigitalInput);

        var warnings = ProjectRules.Diagnostics(project).ToArray();
        const string inputWarning = "Input.Proof has no assigned pin.";
        const string outputWarning = "Output.Command has no assigned pin.";
        Check(warnings.All(issue => issue.Level == DiagnosticLevel.Warning && issue.Rung is null) &&
            warnings.Select(issue => (issue.TargetId, issue.Message)).SequenceEqual([
                (nano.Id, outputWarning), (esp.Id, inputWarning), (esp.Id, outputWarning)
            ]), "Each unmapped tag should have its own warning per hardware target, with inputs before outputs.");
        Check(BuildCenter.PrepareNativeBuild(project, nano).Warnings.SequenceEqual([outputWarning]) &&
            BuildCenter.PrepareNativeBuild(project, esp).Warnings.SequenceEqual([inputWarning, outputWarning]) &&
            BuildCenter.Build(project, simulator).Warnings.Count == 0 && new SimulatorRuntime(project).Run(),
            "Unassigned I/O should allow native builds and simulator Run.");

        rung.Body.Elements.Add(new Instruction { Definition = "XIC" });
        var issues = ProjectRules.Diagnostics(project).ToArray();
        Check(issues.Length == warnings.Length + 1 && issues[..^1].SequenceEqual(warnings) &&
            issues[^1] is { Level: DiagnosticLevel.Error } && issues[^1].Rung == rung,
            "Warnings should precede the blocking rung error.");
        Reject(() => BuildCenter.PrepareNativeBuild(project, nano), "XIC needs");
        Reject(() => BuildCenter.Build(project, simulator), "XIC needs");

        Fixtures.Assign(project, output, 4, IoPinFunction.DigitalOutput);
        Check(ProjectRules.Diagnostics(project).Where(issue => issue.Level == DiagnosticLevel.Warning)
            .SequenceEqual(warnings.Skip(1)), "Mapping the Nano output should leave both ESP32 warnings intact.");
    }
}
