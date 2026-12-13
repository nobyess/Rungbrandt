using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class InstructionCases
{
    internal static void FallingEdge()
    {
        var project = LadderProject.Create();
        var routine = project.Routines.Single();
        Fixtures.AddTag(project, "Signal", Catalog.Bool);
        Fixtures.AddTag(project, "Flags", Catalog.Dint, "11");
        Fixtures.AddTag(project, "Through", Catalog.Bool);
        Fixtures.AddTag(project, "Released", Catalog.Bool);
        var falling = Fixtures.WithOperands(project, routine, "OSF", "Flags.0", "Flags.1");
        routine.Rungs.Single().Body.Elements.AddRange([
            Fixtures.WithOperands(project, routine, "XIC", "Signal"), falling,
            Fixtures.WithOperands(project, routine, "OTE", "Through")
        ]);
        routine.Rungs.Add(new() { Body = new() { Elements = [
            Fixtures.WithOperands(project, routine, "XIC", "Flags.1"),
            Fixtures.WithOperands(project, routine, "OTE", "Released")
        ] } });

        var runtime = Start(project);
        Scan("8", "false", "false");
        Write(runtime, "Signal", "true");
        Scan("9", "true", "false");
        Scan("9", "true", "false");
        Write(runtime, "Signal", "false");
        Scan("10", "false", "true");
        Scan("8", "false", "false");
        Write(runtime, "Signal", "true");
        Scan("9", "true", "false");
        runtime.Stop();
        Write(runtime, "Signal", "false");
        Check(runtime.Run(), "OSF should restart.");
        Scan("8", "false", "false");

        void Scan(string flags, string through, string released)
        {
            var snapshot = Step(runtime);
            Check(Read(runtime, snapshot, "Flags") == flags && Read(runtime, snapshot, "Through") == through &&
                Read(runtime, snapshot, "Released") == released &&
                snapshot.Instructions[falling.Id].NumericValues!.SequenceEqual([through, released]),
                $"OSF should preserve the word, pass rung power through and pulse for one scan (expected Flags={flags}).");
        }
    }

    internal static void FallingEdgeBindings()
    {
        var project = LadderProject.Create();
        var routine = project.Routines.Single();
        var rung = routine.Rungs.Single();
        foreach (var name in new[] { "Signal", "Previous", "Released", "Other" })
            Fixtures.AddTag(project, name, Catalog.Bool, "true");
        rung.Body.Elements.Add(Fixtures.WithOperands(project, routine, "XIC", "Signal"));
        var falling = Fixtures.WithOperands(project, routine, "OSF", "Previous", "Released");
        rung.Body.Elements.Add(falling);
        var runtime = Start(project);
        Step(runtime);
        var draft = ProjectFile.Deserialize(ProjectFile.Serialize(project)).Routines.Single().Rungs.Single();
        var replacement = (Instruction)draft.Body.Elements[1];
        var edit = new OnlineRungChange(project.Revision, Guid.NewGuid(), routine.Id, rung.Id, null, draft);
        replacement.Operands["Output"] = replacement.Operands["Storage"];
        Reject(() => runtime.ChangeProgram(edit, apply: true), "distinct");
        Check(runtime.Revision == project.Revision, "Rejected OSF bindings must leave the active revision intact.");
        replacement.Operands["Output"] = Fixtures.WithOperands(project, routine, "OSF", "Previous", "Other").Operands["Output"];
        Check(runtime.ChangeProgram(edit, apply: false) is null && Read(runtime, runtime.Snapshot(), "Other") == "true",
            "Verify must leave live bits alone.");
        Write(runtime, "Signal", "false");
        Check(runtime.ChangeProgram(edit, apply: true) is null && runtime.ChangeProgram(edit, apply: true) is not null,
            "Apply should accept the current revision only once.");
        Check(Read(runtime, Step(runtime), "Other") == "false", "Rebinding OSF must not manufacture a falling edge.");

        project.GlobalTags.Add(new() { Name = "Bits", Type = new(Catalog.Bool, 2) });
        Fixtures.AddTag(project, "Index", Catalog.Dint, "1");
        var indexed = Fixtures.WithOperands(project, routine, "OSF", "Bits[Index]", "Bits[0]");
        rung.Body.Elements[1] = indexed;
        runtime = Start(project);
        Step(runtime);
        Write(runtime, "Index", "0");
        runtime.Scan(TimeSpan.Zero);
        Check(runtime.Status().Fault?.InstructionId == indexed.Id && runtime.Status().Fault!.Message.Contains("distinct"),
            "Dynamic addresses must be checked for aliasing on every scan.");
    }

    internal static void Arithmetic()
    {
        var project = LadderProject.Create();
        var routine = project.Routines.Single();
        routine.Rungs.Clear();
        var definition = Catalog.Instruction("SCP")!;
        Check(!definition.HasInstance && definition.Operands.Length == 6 &&
            definition.Operands.Take(5).All(operand => operand.AllowsLiteral) &&
            definition.Operands[^1].Access == OperandAccess.Write, "SCP needs five numbers and a writable destination.");
        Fixtures.AddTag(project, "Raw", Catalog.Dint, "12");
        Fixtures.AddTag(project, "High", Catalog.Dint, "20");
        Fixtures.AddTag(project, "Negative", Catalog.Real, "-7.75");
        var scale = Add("SCP", "Percent", "Raw", "4", "High", "0", "100");
        Add("SCP", "Reversed", "Raw", "20", "4", "0", "100");
        Add("SCP", "Inverted", "Raw", "4", "20", "100", "0");
        Add("SCP", "Wide", "Raw", "-2147483648", "2147483647", "-2147483648", "2147483647");
        Add("SCP", "Tie", "7", "0", "10", "0", "5");
        Add("SCP", "Fractional", "0.2", "0.1", "0.3", "-5", "2");
        Fixtures.AddTag(project, "Large", Catalog.Real, "1e24");
        Add("SCP", "Endpoint", "20", "4", "20", "Large", "1");
        Add("MOD", "Remainder", "-17", "5");
        Add("MOD", "Minimum", "-2147483648", "-1");
        Add("MOD", "Decimal", "-8.5", "-3");
        Add("ABS", "Magnitude", "Remainder");
        Fixtures.AddTag(project, "RealResult", Catalog.Real);
        routine.Rungs.Add(new() { Body = new() { Elements = [
            Fixtures.WithOperands(project, routine, "MOD", "Negative", "2.5", "RealResult"),
            Fixtures.WithOperands(project, routine, "ABS", "Negative", "Negative"),
            Fixtures.WithOperands(project, routine, "SCP", "Negative", "0", "10", "-1", "4", "Negative")
        ] } });
        Check(!TagReferences.TryBind(project, routine, "0", definition.Operands[^1], out _, out _),
            "A literal is not a destination.");
        var runtime = Start(project);
        var snapshot = Step(runtime);
        Check(snapshot.Instructions[scale.Id].NumericValues is ["12", null, "20", null, null, "50"],
            "SCP must expose tag values in faceplate order, including the destination.");
        Expect("Reversed", "50");
        Expect("Inverted", "50");
        Expect("Wide", "12");
        Expect("Tie", "4");
        Expect("Fractional", "-2");
        Expect("Endpoint", "1");
        Expect("Remainder", "-2");
        Expect("Minimum", "0");
        Expect("Decimal", "-2");
        Expect("Magnitude", "2");
        Expect("RealResult", "-0.25");
        Expect("Negative", "2.875");
        Write(runtime, "Raw", "24");
        Write(runtime, "High", "14");
        snapshot = Step(runtime);
        Expect("Percent", "200");
        Expect("Reversed", "-25");
        Expect("Inverted", "-25");
        project.Arithmetic = ArithmeticVersion.Legacy;
        runtime = Start(project);
        snapshot = Step(runtime);
        Expect("Tie", "3");
        project.Target = Esp32ProgramImage.Target;
        Check(Esp32ProgramImage.CompatibilityError(project, Esp32ProgramImage.CurrentBytecodeVersion)?.Contains("SCP") == true,
            "The legacy VM must diagnose unsupported instructions.");

        Instruction Add(string name, string destination, params string[] sources)
        {
            Fixtures.AddTag(project, destination, Catalog.Dint);
            var instruction = Fixtures.WithOperands(project, routine, name, [.. sources, destination]);
            routine.Rungs.Add(new() { Body = new() { Elements = [instruction] } });
            return instruction;
        }

        void Expect(string name, string expected)
        {
            var actual = Read(runtime, snapshot, name);
            Check(actual == expected, $"Expected {name} = {expected}, got {actual}.");
        }
    }

    internal static void Faults()
    {
        Fault("MOD", "zero", "3", "0");
        Fault("ABS", "outside", "-2147483648");
        Fault("SCP", "different", "8", "4", "4.0", "0", "100");
        Fault("SCP", "outside", "2", "0", "1", "0", "2147483647");

        static void Fault(string name, string error, params string[] sources)
        {
            var project = LadderProject.Create();
            var routine = project.Routines.Single();
            Fixtures.AddTag(project, "Enabled", Catalog.Bool);
            Fixtures.AddTag(project, "Result", Catalog.Dint, "77");
            var instruction = Fixtures.WithOperands(project, routine, name, [.. sources, "Result"]);
            routine.Rungs.Single().Body.Elements.AddRange([Fixtures.WithOperands(project, routine, "XIC", "Enabled"), instruction]);
            var runtime = Start(project);
            Check(Read(runtime, Step(runtime), "Result") == "77", $"Unpowered {name} should leave Result alone.");
            Write(runtime, "Enabled", "true");
            runtime.Scan(TimeSpan.Zero);
            var snapshot = runtime.Snapshot();
            Check(snapshot.Mode == SimulatorMode.Fault && snapshot.Fault?.InstructionId == instruction.Id &&
                snapshot.Fault.Message.Contains(error) && Read(runtime, snapshot, "Result") == "77",
                $"Powered {name} should fault at the instruction before writing Result.");
        }
    }

    private static SimulatorRuntime Start(LadderProject project)
    {
        var runtime = new SimulatorRuntime(ProjectFile.Deserialize(ProjectFile.Serialize(project)), enableOnlineProgramChanges: true);
        Check(runtime.Run(), "The instruction fixture should enter Run.");
        return runtime;
    }

    private static SimulatorSnapshot Step(SimulatorRuntime runtime)
    {
        runtime.Scan(TimeSpan.FromMilliseconds(20));
        var snapshot = runtime.Snapshot();
        Check(snapshot.Mode == SimulatorMode.Run, snapshot.Fault?.Message ?? "Expected the simulator to remain in Run.");
        return snapshot;
    }

    private static void Write(SimulatorRuntime runtime, string name, string value) =>
        Check(runtime.TryWrite(runtime.Tags.Single(tag => tag.Name == name).Handle, value, out var error), error);

    private static string Read(SimulatorRuntime runtime, SimulatorSnapshot snapshot, string name) =>
        snapshot.Values[runtime.Tags.Single(tag => tag.Name == name).Handle];
}
