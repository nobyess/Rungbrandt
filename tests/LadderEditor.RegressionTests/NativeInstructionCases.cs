using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class NativeInstructionCases
{
    private static LadderProject CreateProject(ControllerTarget board, ArithmeticVersion arithmetic)
    {
        var project = LadderProject.Create();
        project.Arithmetic = arithmetic;
        var target = BuildCenter.AddTarget(project, "Native instructions", BuildSystem.NativeCode, board);
        BuildCenter.Activate(project, target.Id);
        var routine = project.Routines.Single();
        routine.Rungs.Clear();

        Fixtures.AddTag(project, "SignalOn", Catalog.Bool);
        Fixtures.AddTag(project, "PriorState", Catalog.Bool, "true");
        Fixtures.AddTag(project, "Released", Catalog.Bool, "true");
        Fixtures.AddTag(project, "Continuity", Catalog.Bool);
        Rung(Op("XIC", "SignalOn"), Op("OSF", "PriorState", "Released"), Op("OTE", "Continuity"));
        Fixtures.AddTag(project, "Flags", Catalog.Dint, "11");
        Rung(Op("XIC", "SignalOn"), Op("OSF", "Flags.0", "Flags.1"));
        Fixtures.AddTag(project, "Index", Catalog.Dint);
        project.GlobalTags.Add(new() { Name = "Bits", Type = new(Catalog.Bool, 2) });
        Rung(Op("XIC", "SignalOn"), Op("OSF", "Bits[Index]", "Bits[1]"));

        Fixtures.AddTag(project, "RunBatch", Catalog.Bool);
        Fixtures.AddTag(project, "Batch", Catalog.SequencerId);
        Fixtures.AddTag(project, "BatchPowered", Catalog.Bool);
        var batch = Op(Sequencer.Name, "Batch");
        batch.Sequencer = new(3, false);
        Rung(Op("XIC", "RunBatch"), batch, Op("OTE", "BatchPowered"));
        Fixtures.AddTag(project, "Ring", Catalog.SequencerId);
        Fixtures.AddTag(project, "LastBit", Catalog.Bool);
        var ring = Op(Sequencer.Name, "Ring");
        ring.Sequencer = new(32, true);
        Rung(ring);
        Rung(Op("XIC", "Ring.Output.31"), Op("OTE", "LastBit"));

        Fixtures.AddTag(project, "Calculate", Catalog.Bool);
        foreach (var name in new[] { "Dividend", "Divisor", "SignedValue", "RawValue", "LowIn", "HighIn", "LowOut", "HighOut" })
            Fixtures.AddTag(project, name, Catalog.Dint);
        Fixtures.AddTag(project, "Remainder", Catalog.Dint, "11");
        Fixtures.AddTag(project, "Magnitude", Catalog.Dint, "12");
        Fixtures.AddTag(project, "Scaled", Catalog.Dint, "13");
        Rung(Op("XIC", "Calculate"), Op("MOD", "Dividend", "Divisor", "Remainder"));
        Rung(Op("XIC", "Calculate"), Op("ABS", "SignedValue", "Magnitude"));
        Rung(Op("XIC", "Calculate"), Op("SCP", "RawValue", "LowIn", "HighIn", "LowOut", "HighOut", "Scaled"));

        Fixtures.AddTag(project, "Sensor", Catalog.Dint, "1");
        Fixtures.AddTag(project, "DecimalScaled", Catalog.Dint);
        Fixtures.AddTag(project, "DecimalRemainder", Catalog.Dint);
        Rung(Op("XIC", "Calculate"), Op("SCP", "Sensor", "0.3", "1.3", "0.6", "7.6", "DecimalScaled"));
        Rung(Op("XIC", "Calculate"), Op("MOD", "Dividend", "3.8", "DecimalRemainder"));

        Fixtures.AddTag(project, "RealSource", Catalog.Real, "-7.75");
        foreach (var name in new[] { "RealRemainder", "RealMagnitude", "RealScaled" })
            Fixtures.AddTag(project, name, Catalog.Real);
        Rung(Op("XIC", "Calculate"), Op("MOD", "RealSource", "2.5", "RealRemainder"));
        Rung(Op("XIC", "Calculate"), Op("ABS", "RealSource", "RealMagnitude"));
        Rung(Op("XIC", "Calculate"), Op("SCP", "RealMagnitude", "0.5", "15", "5", "-10", "RealScaled"));
        return project;

        Instruction Op(string name, params string[] operands) => Fixtures.WithOperands(project, routine, name, operands);
        void Rung(params LadderElement[] elements) => routine.Rungs.Add(new() { Body = new() { Elements = [.. elements] } });
    }

    internal static void Run()
    {
        var harness = Path.GetFullPath(Path.Combine("tests", "native_dynamic"));
        Check(Directory.Exists(harness), "Run --firmware from the workspace root.");
        var compiler = Environment.GetEnvironmentVariable("CXX") ?? "g++";
        var temp = Directory.CreateTempSubdirectory("ladder-native-instructions-");
        var sketch = Path.Combine(temp.FullName, "sketch.inc");
        var watches = Path.Combine(temp.FullName, "watches.h");
        var executable = Path.Combine(temp.FullName, OperatingSystem.IsWindows() ? "scan.exe" : "scan");
        try
        {
            foreach (var board in new[] { BuildCenter.ArduinoNano, Esp32ProgramImage.Target })
            foreach (var arithmetic in new[] { ArithmeticVersion.NearestEven, ArithmeticVersion.Legacy })
            {
                var project = CreateProject(board, arithmetic);
                var build = BuildCenter.PrepareNativeBuild(project, BuildCenter.ActiveTarget(project)!);
                File.WriteAllText(sketch, build.SketchSource);
                File.WriteAllLines(watches, build.Watches.Where(watch => watch.Binding.TagId != Catalog.SystemTag.Id &&
                    watch.Binding.Steps is [] or [MemberStep]).Select(watch =>
                    $"constexpr uint16_t {watch.Name.Replace('.', '_')}Slot = {watch.Id};")
                    .Append($"constexpr bool nearestEven = {(arithmetic == ArithmeticVersion.NearestEven ? "true" : "false")};"));
                FirmwareCases.Run(compiler, "-std=c++11", "-Wall", "-Wextra", "-Werror", "-I", temp.FullName, "-I", harness,
                    Path.Combine(harness, "instructions.cpp"), "-o", executable);
                foreach (var scenario in new[] { "scan", "seq", "osf-alias", "mod-zero", "abs-overflow", "scale-zero", "scale-overflow" })
                    FirmwareCases.Run(executable, scenario);
            }
        }
        finally
        {
            File.Delete(executable);
            File.Delete(watches);
            File.Delete(sketch);
            temp.Delete();
        }
    }
}
