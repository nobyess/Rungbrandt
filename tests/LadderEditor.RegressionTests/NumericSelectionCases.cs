using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class NumericSelectionCases
{
    internal static void MinimumMaximumClamp()
    {
        var project = LadderProject.Create();
        var routine = project.Routines.Single();
        var wide = Catalog.Scalars.Single(scalar => scalar.Name == "ULINT").Id;
        Fixtures.AddTag(project, "Enable", Catalog.Bool);
        Fixtures.AddTag(project, "Smaller", wide, "11");
        Fixtures.AddTag(project, "Larger", wide, "12");
        Fixtures.AddTag(project, "Value", Catalog.Real, "-5.25");
        Fixtures.AddTag(project, "Rounded", Catalog.Dint, "13");
        Fixtures.AddTag(project, "Lower", Catalog.Real, "-2.5");
        Fixtures.AddTag(project, "Upper", Catalog.Dint, "-4");
        Fixtures.AddTag(project, "Limited", Catalog.Scalars.Single(scalar => scalar.Name == "SINT").Id, "14");
        Instruction Op(string name, params string[] args) => Fixtures.WithOperands(project, routine, name, args);

        // These integers compare equal if either value is converted to double.
        var maximum = Op("MAX", "Smaller", "9007199254740993", "Larger");
        var clamp = Op("CLAMP", "Value", "Lower", "Upper", "Rounded");
        var result = Op("MAX", "Upper", "-1", "Limited");
        routine.Rungs.Single().Body.Elements.AddRange([
            Op("XIC", "Enable"), Op("MIN", "9007199254740993", "9007199254740992", "Smaller"), maximum,
            clamp, Op("CLAMP", "Value", "-3", "Upper", "Value"), result
        ]);
        var runtime = Start(project);
        Expect(runtime, ("Smaller", "11"), ("Larger", "12"), ("Rounded", "13"), ("Value", "-5.25"), ("Limited", "14"));
        Write(runtime, "Upper", "4");
        Write(runtime, "Enable", "true");
        var snapshot = Expect(runtime, ("Smaller", "9007199254740992"), ("Larger", "9007199254740993"),
            ("Rounded", "-2"), ("Value", "-3"), ("Limited", "4"));
        Check(snapshot.Instructions[maximum.Id].NumericValues is ["9007199254740992", null, "9007199254740993"],
            "MAX must display live sources and the selected result.");
        Write(runtime, "Value", "1.5");
        Expect(runtime, ("Rounded", "2"), ("Value", "1.5"));
        Write(runtime, "Value", "8.5");
        Expect(runtime, ("Rounded", "4"), ("Value", "4"));
        Write(runtime, "Lower", "1");
        Write(runtime, "Upper", "1");
        Expect(runtime, ("Rounded", "1"), ("Value", "1"));
        Write(runtime, "Upper", "0");
        Fault(runtime, clamp, "Low Limit", "Rounded", "1");

        runtime = Start(project);
        Write(runtime, "Upper", "128");
        Write(runtime, "Enable", "true");
        Fault(runtime, result, "outside", "Limited", "14");
    }

    internal static void Hysteresis()
    {
        var project = LadderProject.Create();
        var routine = project.Routines.Single();
        Fixtures.AddTag(project, "Enable", Catalog.Bool, "true");
        Fixtures.AddTag(project, "Sample", Catalog.Real, "5");
        Fixtures.AddTag(project, "Upper", Catalog.Real, "8");
        Fixtures.AddTag(project, "Cooling", Catalog.Bool, "true");
        Fixtures.AddTag(project, "Flags", Catalog.Dint, "8");
        Fixtures.AddTag(project, "Through", Catalog.Bool);
        Instruction Op(string name, params string[] args) => Fixtures.WithOperands(project, routine, name, args);
        var normal = Op("HYS", "Sample", "Upper", "2.5", "Cooling");
        var reverse = Op("HYS", "Sample", "Upper", "2.5", "Flags.0");
        reverse.Hysteresis = new(Reverse: true);
        routine.Rungs.Single().Body.Elements.AddRange([Op("XIC", "Enable"), normal, reverse, Op("OTE", "Through")]);
        var runtime = Start(project);
        Expect(runtime, ("Cooling", "true"), ("Flags", "8"), ("Through", "true"));
        Write(runtime, "Sample", "2.5");
        var snapshot = Expect(runtime, ("Cooling", "false"), ("Flags", "9"), ("Through", "true"));
        Check(snapshot.Instructions[reverse.Id].NumericValues is ["2.5", "8", null, "true"],
            "The HYS faceplate must include the live BOOL output.");
        Write(runtime, "Sample", "5");
        Expect(runtime, ("Cooling", "false"), ("Flags", "9"));
        Write(runtime, "Sample", "8");
        Expect(runtime, ("Cooling", "true"), ("Flags", "8"));
        Write(runtime, "Sample", "5");
        Write(runtime, "Cooling", "false");
        Expect(runtime, ("Cooling", "false"), ("Flags", "8"));
        Write(runtime, "Cooling", "true");
        Write(runtime, "Flags", "9");
        Expect(runtime, ("Cooling", "true"), ("Flags", "9"));
        Write(runtime, "Enable", "false");
        Write(runtime, "Upper", "1");
        Expect(runtime, ("Cooling", "false"), ("Flags", "8"), ("Through", "false"));
        Write(runtime, "Upper", "8");
        Write(runtime, "Enable", "true");
        Expect(runtime, ("Cooling", "false"), ("Flags", "8"));
        Write(runtime, "Sample", "8");
        Expect(runtime, ("Cooling", "true"), ("Flags", "8"));
        Write(runtime, "Upper", "2.5");
        Fault(runtime, normal, "High", "Cooling", "true");
    }

    private static SimulatorRuntime Start(LadderProject project)
    {
        var runtime = new SimulatorRuntime(ProjectFile.Deserialize(ProjectFile.Serialize(project)));
        Check(runtime.Run(), "Expected the simulator to enter Run.");
        return runtime;
    }

    private static void Write(SimulatorRuntime runtime, string name, string value) =>
        Check(runtime.TryWrite(runtime.Tags.Single(tag => tag.Name == name).Handle, value, out var error), error);

    private static string Read(SimulatorRuntime runtime, SimulatorSnapshot snapshot, string name) =>
        snapshot.Values[runtime.Tags.Single(tag => tag.Name == name).Handle];

    private static SimulatorSnapshot Expect(SimulatorRuntime runtime, params (string Name, string Value)[] expected)
    {
        runtime.Scan(TimeSpan.FromMilliseconds(20));
        var snapshot = runtime.Snapshot();
        Check(snapshot.Mode == SimulatorMode.Run, snapshot.Fault?.Message ?? "Unexpected simulator mode.");
        foreach (var (name, value) in expected)
        {
            var actual = Read(runtime, snapshot, name);
            Check(actual == value, $"Expected {name} = {value}, got {actual}.");
        }
        return snapshot;
    }

    private static void Fault(SimulatorRuntime runtime, Instruction instruction, string message, string name, string value)
    {
        runtime.Scan(TimeSpan.Zero);
        var snapshot = runtime.Snapshot();
        Check(snapshot.Mode == SimulatorMode.Fault && snapshot.Fault?.InstructionId == instruction.Id &&
            snapshot.Fault.Message.Contains(message) && Read(runtime, snapshot, name) == value,
            $"Expected {instruction.Definition} to fault before writing {name}. Got {snapshot.Fault?.Message}.");
    }
}
