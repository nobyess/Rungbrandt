using System.Globalization;
using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class NativeSelectionCases
{
    private static LadderProject CreateProject(ControllerTarget board, ArithmeticVersion arithmetic)
    {
        var project = LadderProject.Create();
        project.Arithmetic = arithmetic;
        var target = BuildCenter.AddTarget(project, "Selection", BuildSystem.NativeCode, board);
        BuildCenter.Activate(project, target.Id);
        var routine = project.Routines.Single();
        routine.Rungs.Clear();
        foreach (var name in new[] { "Enabled", "Cooling", "Threshold" })
            Fixtures.AddTag(project, name, Catalog.Bool);
        foreach (var name in new[] { "Index", "Flags", "Low", "High", "Count", "Smaller", "Larger", "Fixed", "Bounded" })
            Fixtures.AddTag(project, name, Catalog.Dint);
        foreach (var name in new[] { "Samples", "Limited" })
            project.GlobalTags.Add(new() { Name = name, Type = new(Catalog.Real, 2) });

        const string sample = "Samples[Index]";
        Add("HYS", sample, "High", "Low", "Cooling");
        Add("HYS", sample, "High", "Low", "Flags.3").Hysteresis = new(Reverse: true);
        Add("HYS", sample, "0.7", "0.1", "Threshold");
        Add("MIN", sample, "Count", "Smaller");
        Add("MAX", "Count", sample, "Larger");
        Add("CLAMP", sample, "Low", "Count", "Limited[Index]");
        Add("MIN", "Count", "4294967296", "Bounded");
        Add("CLAMP", "7.5", "2.5", "3.5", "Fixed");
        return project;

        Instruction Add(string name, params string[] operands)
        {
            var operation = Fixtures.WithOperands(project, routine, name, operands);
            routine.Rungs.Add(new() { Body = new() { Elements =
                [Fixtures.WithOperands(project, routine, "XIC", "Enabled"), operation] } });
            return operation;
        }
    }

    internal static void Run()
    {
        var harness = Path.GetFullPath(Path.Combine("tests", "native_dynamic"));
        var compiler = Environment.GetEnvironmentVariable("CXX") ?? "g++";
        var temp = Directory.CreateTempSubdirectory("ladder-native-selection-");
        var sketch = Path.Combine(temp.FullName, "sketch.inc");
        var trace = Path.Combine(temp.FullName, "trace.txt");
        var executable = Path.Combine(temp.FullName, OperatingSystem.IsWindows() ? "scan.exe" : "scan");
        try
        {
            foreach (var board in new[] { BuildCenter.ArduinoNano, Esp32ProgramImage.Target })
            foreach (var arithmetic in new[] { ArithmeticVersion.NearestEven, ArithmeticVersion.Legacy })
            {
                var project = CreateProject(board, arithmetic);
                var build = BuildCenter.PrepareNativeBuild(project, BuildCenter.ActiveTarget(project)!);
                File.WriteAllText(sketch, build.SketchSource);
                FirmwareCases.Run(compiler, "-std=c++11", "-Wall", "-Wextra", "-Werror", "-I", temp.FullName,
                    "-I", harness, Path.Combine(harness, "trace.cpp"), "-o", executable);
                foreach (var scenario in new[] { "hys", "clamp", "index", "overflow" })
                {
                    WriteTrace(project, build, trace, scenario);
                    FirmwareCases.Run(executable, trace);
                }
            }
        }
        finally
        {
            File.Delete(executable);
            File.Delete(sketch);
            File.Delete(trace);
            temp.Delete();
        }
    }

    private static void WriteTrace(LadderProject project, NativeLadderBuild build, string path, string scenario)
    {
        using var trace = File.CreateText(path);
        var runtime = new SimulatorRuntime(project);
        var slots = build.Watches.ToDictionary(w => w.Name.Replace("Global.", ""));
        var references = build.Watches.Select(w => new LiveReference(w.RoutineId, w.Binding)).ToArray();
        Check(runtime.Run(), "Selection simulator failed to enter Run.");
        Write("Index", -1);
        Write("Cooling", 1);
        Write("Flags", 15);
        Scan(); // No power. Clear both HYS outputs without touching the invalid sample.
        Write("Index", 1);
        Write("Enabled", 1);
        Write("Low", -2);
        Write("High", 3);
        Write("Count", 4);
        foreach (var sample in new[] { -3f, -2, 0.7f, 0.75f, 0.1f, 3, 4, 5.5f, 1.5f, -2, -2.5f })
        {
            Write("Samples[1]", sample);
            Scan();
        }
        Write("Samples[1]", 0);
        Write("Cooling", 1); // A live write inside the band must persist.
        Write("Count", -2); // A single-point CLAMP range is legal.
        Scan();
        Write("Index", 0);
        // This DINT is one greater than the sample, even on AVR where double is 32 bits.
        Write("Cooling", 0);
        Write("High", 16777217);
        Write("Count", 16777217);
        Write("Samples[0]", 16777216);
        Scan();
        switch (scenario)
        {
            case "hys": Write("High", -2); break;
            case "clamp": Write("Count", -3); break;
            case "index": Write("Index", 2); break;
            case "overflow": Write("Samples[0]", 2147483648); break;
        }
        Scan(fault: true);

        void Write(string name, double number)
        {
            var slot = slots[name];
            Check(runtime.TryWriteValue(new(runtime.Revision, slot.RoutineId, slot.Binding,
                number.ToString("R", CultureInfo.InvariantCulture)), out var error), error);
            var raw = slot.Type.Id == Catalog.Real ? BitConverter.SingleToInt32Bits((float)number) : (int)number;
            trace.WriteLine($"write {slot.Id} {raw}");
        }

        void Scan(bool fault = false)
        {
            runtime.Scan(TimeSpan.FromMilliseconds(20));
            trace.WriteLine($"scan 20 {(fault ? 1 : 0)}");
            var (status, values) = runtime.ReadLive(references);
            Check(status.Mode == (fault ? SimulatorMode.Fault : SimulatorMode.Run), status.Fault?.Message ?? scenario);
            for (var i = 0; i < references.Length; i++)
            {
                var slot = build.Watches[i];
                var read = slot.Type.Id == Catalog.Real ? "readReal" : "read";
                var value = values[i] ?? throw new InvalidDataException($"Missing {slot.Name}.");
                trace.WriteLine($"{read} {slot.Id} {unchecked((int)value.Signed)} {slot.Name}");
            }
        }
    }
}
