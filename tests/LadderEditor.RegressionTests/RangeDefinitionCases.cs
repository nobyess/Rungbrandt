using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class RangeDefinitionCases
{
    internal static void Run()
    {
        var project = LadderProject.Create();
        var main = project.Routines.Single();
        var rung = main.Rungs.Single();
        var temp = Fixtures.AddTag(project, "Temperature", Catalog.Real, "70");
        var cooling = Fixtures.AddTag(project, "Cooling", Catalog.Bool);
        Fixtures.AddTag(project, "Result", Catalog.Real);
        Instruction Op(string name, params string[] args) => Fixtures.WithOperands(project, main, name, args);
        var hys = Op("HYS", "Temperature", "75", "72", "Cooling");
        var clamp = Op("CLAMP", "Temperature", "20", "20", "Result");
        foreach (var instruction in new[] { hys, clamp, Op("MIN", "Temperature", "90", "Result"),
                     Op("MAX", "Temperature", "0", "Result") })
        {
            rung.Body.Elements.Clear();
            rung.Body.Elements.Add(instruction);
            Check(!ProjectRules.Diagnostics(project).Any(), $"Legal {instruction.Definition} operands should pass.");
            var error = Esp32ProgramImage.CompatibilityError(project, Esp32ProgramImage.CurrentBytecodeVersion);
            Check(error?.Contains(instruction.Definition) == true, "VM Limited must identify the unsupported instruction.");
        }

        rung.Body.Elements.Clear();
        rung.Body.Elements.AddRange([clamp, hys]);
        bool Invalid(Instruction op) => ProjectRules.Diagnostics(project).Any(d => d.Instruction == op);
        clamp.Hysteresis = new(true);
        Check(Invalid(clamp), "Reverse only belongs on HYS.");
        clamp.Hysteresis = null;
        clamp.Operands["Low Limit"] = new(Guid.Empty, [], "20.5");
        Check(Invalid(clamp), "Reject reversed CLAMP limits.");
        clamp.Operands["Low Limit"] = new(Guid.Empty, [], "0");
        foreach (var high in new[] { "72", "71", "bad" })
        {
            hys.Operands["High"] = new(Guid.Empty, [], high);
            Check(Invalid(hys), $"Reject HYS High = {high} with Low = 72.");
        }
        hys.Operands["High"] = new(Guid.Empty, [], "75");
        hys.Operands["Output"] = new(temp.Id, []);
        Check(Invalid(hys), "HYS needs a writable BOOL output.");
        var sensor = Fixtures.AddTag(project, "Sensor", Catalog.Bool, io: IoDirection.Input);
        hys.Operands["Output"] = new(sensor.Id, []);
        Check(Invalid(hys), "HYS cannot drive a physical input.");
        project.GlobalTags.Remove(sensor);
        hys.Operands["Output"] = new(cooling.Id, []);
        var button = Op("BTN", "Cooling");
        rung.Body.Elements.Add(button);
        Check(Invalid(button), "HYS cannot take over a button's signal.");
        rung.Body.Elements.Remove(button);
        hys.Operands["Input"] = new(cooling.Id, []);
        Check(Invalid(hys), "HYS needs a numeric input.");
        hys.Operands["Input"] = new(temp.Id, []);

        var runtime = new SimulatorRuntime(ProjectFile.Deserialize(ProjectFile.Serialize(project)), enableOnlineProgramChanges: true);
        Check(runtime.Run(), "Expected the controller to enter Run.");
        var edit = new OnlineRungChange(runtime.Revision, Guid.NewGuid(), main.Id, rung.Id, null, rung);
        var normal = ProjectFile.ProgramSignature(project);
        hys.Hysteresis = new(Reverse: true);
        Check(ProjectFile.ProgramSignature(project) != normal, "Reverse must be part of the program definition.");
        Check(runtime.ChangeProgram(edit, apply: false) is null, "Verify should accept Reverse.");
        var handle = runtime.Tags.Single(tag => tag.Name == temp.Name).Handle;
        Check(runtime.TryWrite(handle, "80", out var message), message);
        Check(Cooling(), "Verify must leave the active HYS direction alone.");
        hys.Operands["High"] = new(Guid.Empty, [], "72");
        Reject(() => runtime.ChangeProgram(edit, apply: true), "HYS High");
        hys.Operands["High"] = new(Guid.Empty, [], "75");
        var submitted = ProjectFile.DeserializeOnlineChange(ProjectFile.SerializeOnlineChange(edit));
        Check(runtime.ChangeProgram(submitted, apply: true) is null && !Cooling(),
            "Apply must change direction while retaining the live temperature.");
        Check(runtime.ChangeProgram(edit, apply: true) is not null, "Reject a stale HYS revision.");

        bool Cooling()
        {
            runtime.Scan(TimeSpan.FromMilliseconds(10));
            var snapshot = runtime.Snapshot();
            Check(snapshot.Mode == SimulatorMode.Run, snapshot.Fault?.Message ?? "Expected Run.");
            return snapshot.Values[runtime.Tags.Single(tag => tag.Name == cooling.Name).Handle] == "true";
        }
    }
}
