using System.Globalization;
using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class NativeUdintCases
{
    private sealed record Fixture(LadderProject Project, Dictionary<string, long> Expected, int FaultCount);

    private static Fixture Create(ControllerTarget board, ArithmeticVersion arithmetic)
    {
        var project = LadderProject.Create();
        project.Arithmetic = arithmetic;
        var target = BuildCenter.AddTarget(project, "Unsigned math", BuildSystem.NativeCode, board);
        BuildCenter.Activate(project, target.Id);
        var routine = project.Routines.Single();
        routine.Rungs.Clear();
        var expected = new Dictionary<string, long>();
        var faultCount = 0;
        var unsigned = Catalog.Udint;
        var signed = Catalog.Dint;
        Fixtures.AddTag(project, "Top", unsigned, "4294967295");
        Fixtures.AddTag(project, "Mid", unsigned, "2147483649");
        Fixtures.AddTag(project, "Negative", signed, "-1");
        Fixtures.AddTag(project, "Bottom", signed, "-2147483648");
        Fixtures.AddTag(project, "FloatLimit", Catalog.Real, "2147483648");
        Fixtures.AddTag(project, "Index", unsigned, "1");
        project.GlobalTags.Add(new() { Name = "Words", Type = new(unsigned, 2) });

        // Comparisons use mathematical values even when both words contain identical bits.
        Compare("GRT", 1, "Top", "Negative");
        Compare("EQU", 0, "Negative", "Top");
        Compare("LES", 1, "Negative", "Mid");
        Compare("EQU", 1, "Top", "4294967295");
        Compare("GRT", 1, "Top", "-1");
        Compare("LES", 1, "Top", "4294967296");
        Compare("GRT", 1, "Top", "FloatLimit");
        Compare("SW", 1, "Top.31");
        Compare("LIM", 1, "Negative", "Mid", "Top");
        Add("MOV", unsigned, uint.MaxValue, "4294967295");
        Add("MOV", unsigned, 2147483648, "FloatLimit");
        Add("ADD", signed, int.MaxValue, "Top", "Bottom");
        Add("SUB", signed, -2147483646, "Mid", "Top");
        Add("SUB", unsigned, uint.MaxValue, "8589934590", "Top");
        Add("MUL", unsigned, 4294967294, "2147483647", "2");
        Add("MUL", unsigned, uint.MaxValue, "Negative", "-4294967295");
        Add("DIV", unsigned, uint.MaxValue, "18446744065119617025", "Top");
        Add("DIV", unsigned, 1, "Top", "2147483648");
        if (arithmetic == ArithmeticVersion.Legacy) Add("DIV", unsigned, 1, "Top", "4294967295.0");
        Add("DIV", unsigned, int.MaxValue, "Top", "2");
        var roundedHalf = arithmetic == ArithmeticVersion.NearestEven ? 2147483648L : int.MaxValue;
        Add("DIV", unsigned, roundedHalf, "Top", "2.0");
        Add("MUL", unsigned, roundedHalf, "Top", "0.5");
        Add("MOD", unsigned, int.MaxValue, "Top", "2147483648");
        Add("MOD", unsigned, 1, "Top", "-2");
        Add("MOD", unsigned, 3, "18446744073709551615", "Mid");
        Add("ABS", unsigned, 2147483648, "Bottom");
        Add("ABS", unsigned, uint.MaxValue, "Top");
        Add("MIN", signed, -1, "Top", "Negative");
        Add("MAX", unsigned, uint.MaxValue, "Negative", "Top");
        Add("CLAMP", unsigned, 2147483649, "Top", "Negative", "Mid");
        Add("SCP", unsigned, 2147483649, "Mid", "Bottom", "Top", "Bottom", "Top");
        Add("SCP", unsigned, roundedHalf, "Top", "0", "2", "0", "1");
        // All operands fit DINT, but the weighted numerator exceeds INT64_MAX.
        Add("SCP", unsigned, arithmetic == ArithmeticVersion.NearestEven ? 3579139411 : 3579139410,
            "2147483647", "Bottom", "1073741824", "Bottom", "2147483647");

        // A REAL at 2^31 cannot distinguish Mid from Mid - 1 after a float conversion.
        Rung(Op("MOV", "Mid", "Words[Index]"));
        Rung(Op("XIC", "Words[Index].31"), Op("OTE", "Words[0].31"));
        Rung(Op("HYS", "FloatLimit", "Words[Index]", "Negative", "Words[0].0"));
        expected["Words[0]"] = 2147483648;
        expected["Words[1]"] = 2147483649;
        Add("POPCNT", unsigned, 32, "Top");
        Add("SHL", unsigned, 2147483648, "1", "31");
        Add("SHR", signed, int.MaxValue, "Top", "1");
        Add("SHR", unsigned, 0, "Mid", "Top");
        Add("OR", signed, -1, "Mid", "Negative");
        Add("NOT", unsigned, 2147483646, "Mid");
        Add("CLR", unsigned, 0);

        // Enable one failing operation per run. The failing store must leave its tag intact.
        Fixtures.AddTag(project, "Scenario", signed);
        Fixtures.AddTag(project, "Guard", unsigned, "4294967294");
        Fixtures.AddTag(project, "SignedGuard", signed, "-7");
        expected["Guard"] = 4294967294;
        expected["SignedGuard"] = -7;
        Fault("ADD", "Top", "1", "Guard");
        Fault("SUB", "0", "Mid", "Guard");
        Fault("MUL", "Top", "Top", "Guard");
        Fault("DIV", "Mid", "0", "Guard");
        Fault("MOV", "Negative", "Guard");
        Fault("MOV", "Mid", "SignedGuard");
        Fault("MOV", "Words[Top]", "Guard");
        Fault("MIN", "Negative", "Top", "Guard");
        Fault("MAX", "Top", "Bottom", "SignedGuard");
        if (arithmetic == ArithmeticVersion.NearestEven)
            Fault("ADD", "Top", "0.5", "Guard");

        return new(project, expected, faultCount);

        Instruction Op(string name, params string[] operands) => Fixtures.WithOperands(project, routine, name, operands);
        void Rung(params LadderElement[] elements) => routine.Rungs.Add(new() { Body = new() { Elements = [.. elements] } });
        void Add(string name, Guid type, long result, params string[] inputs)
        {
            var output = Fixtures.AddTag(project, $"{name}_Result{expected.Count}", type, "7");
            expected[output.Name] = result;
            Rung(Op(name, [.. inputs, output.Name]));
        }
        void Compare(string name, long result, params string[] inputs)
        {
            var output = Fixtures.AddTag(project, $"{name}_Result{expected.Count}", Catalog.Bool, result == 0 ? "1" : "0");
            expected[output.Name] = result;
            Rung(Op(name, inputs), Op("OTE", output.Name));
        }
        void Fault(string name, params string[] operands) =>
            Rung(Op("EQU", "Scenario", (++faultCount).ToString(CultureInfo.InvariantCulture)), Op(name, operands));
    }

    internal static void Simulate()
    {
        Check(Catalog.Scalar(Catalog.Udint) is { Name: "UDINT", Kind: ValueKind.UnsignedInteger, Bits: 32 },
            "UDINT must be the catalog's 32-bit unsigned integer.");
        foreach (var arithmetic in new[] { ArithmeticVersion.NearestEven, ArithmeticVersion.Legacy })
        {
            var fixture = Create(BuildCenter.ArduinoNano, arithmetic);
            CheckScans(fixture);
            var build = BuildCenter.PrepareNativeBuild(fixture.Project, BuildCenter.ActiveTarget(fixture.Project)!);
            Check(build.Watches.Single(w => w.Name == "Global.Top").Type.Id == Catalog.Udint,
                "The native watch must retain the unsigned type.");
        }
    }

    private static void CheckScans(Fixture fixture, Action<string>? runTrace = null)
    {
        for (var i = 1; i <= fixture.FaultCount; i++)
        {
            var runtime = new SimulatorRuntime(fixture.Project);
            var slots = runtime.CreatePublication(_ => true).Tags.ToDictionary(w => w.Path.Replace("Global.", ""));
            var references = fixture.Expected.Keys.Select(name => slots[name].Reference).ToArray();
            var scenario = slots["Scenario"];
            using var trace = new StringWriter(CultureInfo.InvariantCulture);
            Check(runtime.Run(), "The unsigned math fixture should enter Run.");
            Scan(fault: false);
            Check(runtime.TryWriteValue(new(runtime.Revision, Guid.Empty, scenario.Reference.Binding,
                i.ToString(CultureInfo.InvariantCulture)), out var error), error);
            trace.WriteLine($"write {scenario.Slot} {i}");
            Scan(fault: true);
            runTrace?.Invoke(trace.ToString());

            void Scan(bool fault)
            {
                runtime.Scan(TimeSpan.FromMilliseconds(20));
                var (status, values) = runtime.ReadLive(references);
                Check(status.Mode == (fault ? SimulatorMode.Fault : SimulatorMode.Run),
                    status.Fault?.Message ?? $"UDINT scenario {i} should have faulted.");
                trace.WriteLine($"scan 20 {(fault ? 1 : 0)}");
                var index = 0;
                foreach (var (name, expected) in fixture.Expected)
                {
                    var value = values[index++] ?? throw new InvalidDataException($"Missing {name}.");
                    Check(value.Signed == expected,
                        $"UDINT scenario {i} expected {name} = {expected}, got {value.Signed} ({value.Kind}).");
                    // The C++ trace transports every 32-bit word as a signed bit pattern.
                    trace.WriteLine($"read {slots[name].Slot} {unchecked((int)value.Signed)} {name}");
                }
            }
        }
    }

    internal static void Run()
    {
        var harness = Path.GetFullPath(Path.Combine("tests", "native_dynamic"));
        var compiler = Environment.GetEnvironmentVariable("CXX") ?? "g++";
        var temp = Directory.CreateTempSubdirectory("ladder-native-udint-");
        var sketch = Path.Combine(temp.FullName, "sketch.inc");
        var trace = Path.Combine(temp.FullName, "trace.txt");
        var executable = Path.Combine(temp.FullName, OperatingSystem.IsWindows() ? "scan.exe" : "scan");
        try
        {
            foreach (var board in new[] { BuildCenter.ArduinoNano, Esp32ProgramImage.Target })
            foreach (var arithmetic in new[] { ArithmeticVersion.NearestEven, ArithmeticVersion.Legacy })
            {
                var fixture = Create(board, arithmetic);
                var build = BuildCenter.PrepareNativeBuild(fixture.Project, BuildCenter.ActiveTarget(fixture.Project)!);
                File.WriteAllText(sketch, build.SketchSource);
                FirmwareCases.Run(compiler, "-std=c++11", "-Wall", "-Wextra", "-Werror", "-I", temp.FullName,
                    "-I", harness, Path.Combine(harness, "trace.cpp"), "-o", executable);
                CheckScans(fixture, text =>
                {
                    File.WriteAllText(trace, text);
                    FirmwareCases.Run(executable, trace);
                });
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
}
