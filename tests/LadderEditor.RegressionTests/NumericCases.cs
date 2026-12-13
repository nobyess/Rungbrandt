using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class NumericCases
{
    internal static LadderProject CreateProject()
    {
        var project = LadderProject.Create();
        var routine = project.Routines.Single();
        routine.Rungs.Clear();
        Fixtures.AddTag(project, "Seven", Catalog.Dint, "7");
        Fixtures.AddTag(project, "Ninety", Catalog.Dint, "90");
        Fixtures.AddTag(project, "ThirtySeven", Catalog.Dint, "37");
        Fixtures.AddTag(project, "Minimum", Catalog.Dint, int.MinValue.ToString());
        Add("MOV", "2.5");
        Add("MOV", "3.5");
        Add("MOV", "-3.5");
        Add("DIV", "Seven", "2");
        Add("DIV", "Seven", "2.0");
        Add("MUL", "Ninety", "0.35");
        Add("MUL", "ThirtySeven", "0.1");
        Add("ADD", "1.2", "1.3");
        Add("SUB", "Minimum", "0.5");
        return project;

        void Add(string instruction, params string[] operands)
        {
            var index = project.GlobalTags.Count - 4;
            var tag = new Tag { Id = new Guid(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)(0x20 + index)),
                Name = $"Result{index}", Type = new(Catalog.Dint) };
            project.GlobalTags.Add(tag);
            var rung = new Rung();
            rung.Body.Elements.Add(Fixtures.WithOperands(project, routine, instruction, [.. operands, tag.Name]));
            routine.Rungs.Add(rung);
        }
    }

    internal static void ArithmeticVersions()
    {
        var project = CreateProject();
        Check(project.Arithmetic == ArithmeticVersion.NearestEven, "New projects must use nearest-even arithmetic.");
        var nearest = ProjectFile.ProgramSignature(project);
        var saved = ProjectFile.Deserialize(ProjectFile.Serialize(project));
        Check(saved.Arithmetic == ArithmeticVersion.NearestEven && ProjectFile.ProgramSignature(saved) == nearest,
            "Saving a project must preserve its arithmetic version and signature.");
        Check(Scan(saved).SequenceEqual(new[] { "2", "4", "-4", "3", "4", "32", "4", "2", int.MinValue.ToString() }),
            "Nearest-even arithmetic must preserve real operand intent, exact decimal ties, and signed integer division.");

        project.Arithmetic = ArithmeticVersion.Legacy;
        var oldDocument = ProjectFile.Serialize(project);
        var legacy = ProjectFile.Deserialize(oldDocument);
        Check(!oldDocument.Contains("\"arithmetic\"") && legacy.Arithmetic == ArithmeticVersion.Legacy &&
            ProjectFile.ProgramSignature(legacy) != nearest, "Files without an arithmetic version must keep their original semantics.");
        Check(Scan(legacy).SequenceEqual(new[] { "2", "3", "-3", "3", "3", "31", "3", "2", int.MinValue.ToString() }),
            "Legacy projects must keep truncation and their existing binary real results.");

        var routine = saved.Routines.Single();
        Fixtures.AddTag(saved, "Maximum", Catalog.Dint, int.MaxValue.ToString());
        routine.Rungs.Add(new() { Body = new() { Elements = [Fixtures.WithOperands(saved, routine, "ADD", "Maximum", "0.5", "Result0")] } });
        var overflow = new SimulatorRuntime(saved);
        Check(overflow.Run(), "The range test should enter Run.");
        overflow.Scan(TimeSpan.FromMilliseconds(20));
        Check(overflow.Snapshot().Mode == SimulatorMode.Fault && overflow.Snapshot().Fault?.Message.Contains("outside") == true,
            "Range checks must fault when rounding puts a result outside DINT.");
    }

    internal static LadderProject CreateClearProject(bool includeReal = false)
    {
        var project = LadderProject.Create();
        project.Target = Esp32ProgramImage.Target;
        project.Arithmetic = ArithmeticVersion.Legacy;
        var routine = project.Routines.Single();
        routine.Rungs.Clear();
        project.GlobalTags.Add(new() { Id = new("00000000-0000-0000-0000-000000000051"), Name = "Enable", Type = new(Catalog.Bool) });
        Fixtures.AddTag(project, "Index", Catalog.Dint, "1");
        var values = new Tag { Id = new("00000000-0000-0000-0000-000000000052"), Name = "Values", Type = new(Catalog.Dint, 2) };
        values.Value.AtPath([new IndexStep(0)], true)!.Scalar = "42";
        values.Value.AtPath([new IndexStep(1)], true)!.Scalar = "-17";
        project.GlobalTags.Add(values);
        AddRung("Values[Index]");
        if (includeReal)
        {
            Fixtures.AddTag(project, "Reading", Catalog.Real, "12.5");
            AddRung("Reading");
        }
        return project;

        void AddRung(string destination) => routine.Rungs.Add(new()
        {
            Body = new() { Elements = [
                Fixtures.WithOperands(project, routine, "XIC", "Enable"),
                Fixtures.WithOperands(project, routine, "CLR", destination)
            ] }
        });
    }

    internal static void Clear()
    {
        var project = ProjectFile.Deserialize(ProjectFile.Serialize(CreateClearProject(includeReal: true)));
        var routine = project.Routines.Single();
        var clear = (Instruction)routine.Rungs[0].Body.Elements[1];
        var operand = Catalog.Instruction("CLR")!.Operands.Single();
        Check(clear.Definition == "CLR" && clear.Operands.Keys.SequenceEqual(["Destination"]) && operand.Access == OperandAccess.Write && operand.Numeric,
            "Saving CLR must preserve its mnemonic and one writable numeric operand.");
        foreach (var reference in new[] { "0", "Enable", "Values", "System.ScanTime" })
            Check(!TagReferences.TryBind(project, routine, reference, operand, out _, out _), $"CLR must reject {reference} as a destination.");

        var runtime = new SimulatorRuntime(project, enableOnlineProgramChanges: true);
        var value0 = new OperandBinding(project.GlobalTags[2].Id, [new IndexStep(0)]);
        var value1 = new OperandBinding(project.GlobalTags[2].Id, [new IndexStep(1)]);
        var reading = new OperandBinding(project.GlobalTags[3].Id, []);
        var enable = new OperandBinding(project.GlobalTags[0].Id, []);
        Check(runtime.Run(), "The CLR fixture should enter Run.");
        Scan();
        Check(Read() is ["42", "-17", "12.5"], "An unpowered CLR must leave its destinations unchanged.");
        Check(runtime.Snapshot().Instructions[clear.Id].NumericValues is ["-17"], "CLR must show only its destination's current value.");
        Check(runtime.TryWriteValue(new(project.Revision, routine.Id, enable, "true"), out var error), error);
        Scan();
        Check(Read() is ["42", "0", "0"], "A powered CLR must write zero only to the selected integer element and to the REAL destination.");
        Check(runtime.Snapshot().Instructions[clear.Id].NumericValues is ["0"], "The CLR value readout must follow the cleared destination.");

        var rung = routine.Rungs[0];
        var invalid = new Instruction { Definition = "CLR", Operands = new() { [operand.Name] = new(Guid.Empty, [], "0") } };
        var draft = new Rung { Id = rung.Id, Body = new() { Elements = [invalid] } };
        var edit = new OnlineRungChange(project.Revision, Guid.NewGuid(), routine.Id, rung.Id, null, draft);
        Reject(() => runtime.ChangeProgram(edit, apply: false), "Destination requires");
        Reject(() => runtime.ChangeProgram(edit, apply: true), "Destination requires");
        Check(runtime.Revision == project.Revision, "A rejected CLR edit must leave the active revision alone.");

        var esp32 = CreateClearProject();
        var esp32Routine = esp32.Routines.Single();
        var clearImage = Esp32ProgramImage.Compile(esp32, bytecodeVersion: Esp32ProgramImage.NumericAndOneShotBytecodeVersion);
        var target = (Instruction)esp32Routine.Rungs[0].Body.Elements[1];
        Check(Esp32ProgramImage.RequiredBytecodeVersion(esp32) == Esp32ProgramImage.NumericAndOneShotBytecodeVersion,
            "CLR must work on ESP32 firmware that already supports MOV.");
        esp32Routine.Rungs[0].Body.Elements[1] = new Instruction
        {
            Id = target.Id, Definition = "MOV", Operands = new()
            {
                ["Source"] = new(Guid.Empty, [], "0"), ["Destination"] = target.Operands["Destination"]
            }
        };
        var moveImage = Esp32ProgramImage.Compile(esp32, bytecodeVersion: Esp32ProgramImage.NumericAndOneShotBytecodeVersion);
        Check(clearImage.AsSpan(Esp32ProgramImage.HeaderSize).SequenceEqual(moveImage.AsSpan(Esp32ProgramImage.HeaderSize)),
            "CLR and MOV 0 should compile to identical ESP32 execution data.");
        Check(!clearImage.AsSpan(0, Esp32ProgramImage.HeaderSize).SequenceEqual(moveImage.AsSpan(0, Esp32ProgramImage.HeaderSize)),
            "The ESP32 image must retain the signature of its original ladder definition.");

        void Scan()
        {
            runtime.Scan(TimeSpan.FromMilliseconds(20));
            Check(runtime.Snapshot().Mode == SimulatorMode.Run, runtime.Snapshot().Fault?.Message ?? "CLR must stay in Run.");
        }

        string?[]? Read() => runtime.ReadValues(new(routine.Id, [value0, value1, reading]));
    }

    private static IReadOnlyList<string?> Scan(LadderProject project)
    {
        var runtime = new SimulatorRuntime(project);
        Check(runtime.Run(), "The arithmetic fixture should enter Run.");
        runtime.Scan(TimeSpan.FromMilliseconds(20));
        Check(runtime.Snapshot().Mode == SimulatorMode.Run, runtime.Snapshot().Fault?.Message ?? "The arithmetic fixture should stay in Run.");
        return runtime.ReadValues(new(project.Routines[0].Id, project.GlobalTags.Skip(4).Select(tag => new OperandBinding(tag.Id, [])).ToArray()))!;
    }
}
