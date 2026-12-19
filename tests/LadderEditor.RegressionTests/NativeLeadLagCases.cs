using System.Globalization;
using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class NativeLeadLagCases
{
    private static LadderProject CreateProject(ControllerTarget board)
    {
        var project = LadderProject.Create();
        var target = BuildCenter.AddTarget(project, "Lead-lag", BuildSystem.NativeCode, board);
        BuildCenter.Activate(project, target.Id);
        var routine = project.Routines.Single();
        routine.Rungs.Clear();
        Fixtures.AddTag(project, "Enabled", Catalog.Bool);
        Fixtures.AddTag(project, "Index", Catalog.Dint);
        project.GlobalTags.Add(new() { Name = "Calls", Type = new(Catalog.Dint, 2) });
        foreach (var mode in Enum.GetValues<LeadLagRotation>())
        {
            var group = mode.ToString();
            Fixtures.AddTag(project, group, Catalog.LeadLagId);
            var units = new Tag { Name = group + "Units", Type = new(Catalog.LeadLagUnitId, 3) };
            if (mode == LeadLagRotation.Runtime) routine.PrivateTags.Add(units);
            else project.GlobalTags.Add(units);
            string[] operands = mode switch
            {
                LeadLagRotation.Fixed => [group, units.Name, "2"],
                LeadLagRotation.Manual => [group, units.Name, "Calls[Index]"],
                _ => [group, units.Name]
            };
            var instruction = Fixtures.WithOperands(project, routine, LeadLag.Name, operands);
            instruction.LeadLag = mode == LeadLagRotation.Fixed ? new(mode, 0, 0, 0) : new(mode, 60, 40, 120);
            routine.Rungs.Add(new() { Body = new() { Elements =
                [Fixtures.WithOperands(project, routine, "XIC", "Enabled"), instruction] } });
        }
        return project;
    }

    internal static void Run()
    {
        var harness = Path.GetFullPath(Path.Combine("tests", "native_dynamic"));
        var compiler = Environment.GetEnvironmentVariable("CXX") ?? "g++";
        var temp = Directory.CreateTempSubdirectory("ladder-native-leadlag-");
        var sketch = Path.Combine(temp.FullName, "sketch.inc");
        var trace = Path.Combine(temp.FullName, "trace.txt");
        var executable = Path.Combine(temp.FullName, OperatingSystem.IsWindows() ? "scan.exe" : "scan");
        try
        {
            foreach (var board in new[] { BuildCenter.ArduinoNano, Esp32ProgramImage.Target })
            {
                var project = CreateProject(board);
                var build = BuildCenter.PrepareNativeBuild(project, BuildCenter.ActiveTarget(project)!);
                File.WriteAllText(sketch, build.SketchSource);
                WriteTrace(project, build, trace);
                FirmwareCases.Run(compiler, "-std=c++11", "-Wall", "-Wextra", "-Werror", "-I", temp.FullName,
                    "-I", harness, Path.Combine(harness, "trace.cpp"), "-o", executable);
                FirmwareCases.Run(executable, trace);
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

    // Replay exactly the same inputs and scan intervals in both engines. Include every unit
    // and controller field so an incorrect native binding cannot hide behind aggregate counts.
    private static void WriteTrace(LadderProject project, NativeLadderBuild build, string path)
    {
        using var trace = File.CreateText(path);
        var runtime = new SimulatorRuntime(project);
        var slots = build.Watches.Concat(build.RbpEngineeringWatches)
            .Where(w => w.Binding.TagId != Catalog.SystemTag.Id && !w.Binding.Steps.Any(s => s is IndexStep { IndexTagId: not null }))
            .ToArray();
        var references = slots.Select(w => new LiveReference(w.RoutineId, w.Binding)).ToArray();
        var byName = slots.ToDictionary(w => w.Name.Replace("Global.", "").Replace("Main.", ""));
        var random = new Random(127);
        Check(runtime.Run(), "LLC simulator failed to enter Run.");
        foreach (var slot in slots.Where(w => LeadLag.IsStatus(w.Binding))) trace.WriteLine($"locked {slot.Id} 1");

        Write(byName["Enabled"], 1);
        foreach (var group in new[] { "Cyclic", "Runtime" })
            for (var i = 0; i < 3; i++) Write(byName[$"{group}Units[{i}].Ready"], 1);

        // Demand 0, 1, 2, 1, 2, 1, 2, 1. Each drop retires the oldest command.
        Write(byName["Cyclic.Rotate"], 1); // Already held at startup.
        Stage("Cyclic", [], lead: 0);
        Write(byName["Cyclic.Rotate"], 0);
        Stage("Cyclic", [0], lead: 0);
        Stage("Cyclic", [0, 1], lead: 0);
        Stage("Cyclic", [1], lead: 1);
        Stage("Cyclic", [1, 2], lead: 1);
        Stage("Cyclic", [2], lead: 2);
        Stage("Cyclic", [2, 0], lead: 2);
        Stage("Cyclic", [0], lead: 0);
        Stage("Cyclic", [], lead: 1);

        // Start out of array order (1, 0, 2) when pump 2 returns. Stop in that same order.
        Stage("Cyclic", [1], lead: 1);
        Write(byName["CyclicUnits[2].Ready"], 0);
        Stage("Cyclic", [1, 0], lead: 1);
        Write(byName["CyclicUnits[2].Ready"], 1);
        Stage("Cyclic", [1, 0, 2], lead: 1);
        Stage("Cyclic", [0, 2], lead: 0);
        Stage("Cyclic", [2], lead: 2);
        Stage("Cyclic", [], lead: 0);

        // One second between starts makes the original lead the highest-runtime pump.
        Stage("Runtime", [0], lead: 0);
        Stage("Runtime", [0, 1], lead: 0);
        Stage("Runtime", [0, 1, 2], lead: 0);
        Stage("Runtime", [1, 2], lead: 2);
        Stage("Runtime", [2], lead: 2);

        const int last = 300;
        for (var step = 0; step <= last; step++)
        {
            if (step == 150)
            {
                runtime.Stop();
                trace.WriteLine("mode 0 0");
                Compare(SimulatorMode.Stop);
                Check(runtime.Run(), "LLC should restart.");
                trace.WriteLine("mode 1 0");
            }
            // Hold most inputs across several scans so start, stop and proof timers can expire.
            foreach (var slot in slots)
            {
                if (LeadLag.IsStatus(slot.Binding)) continue;
                int? value = slot.Name.Split('.').Last() switch
                {
                    "Enabled" => step == last - 1 || step % 47 == 46 ? 0 : 1,
                    "Index" => step >= last - 1 ? 2 : step / 11 % 2,
                    "Rotate" => step % 23 <= 2 ? 1 : 0,
                    "Reset" => step % 31 <= 1 ? 1 : 0,
                    "Ready" => step % 9 == 0 ? (random.Next(4) == 0 ? 0 : 1) : null,
                    "Feedback" => step % 4 == 0 ? random.Next(2) : null,
                    _ => step % 7 == 0 ? random.Next(-1, 5) : null
                };
                if (value.HasValue) Write(slot, value.Value);
            }
            // The invalid demand index is harmless on a false rung and faults when re-enabled.
            Scan(step % 13 == 12 ? 193 : 20, fault: step == last);
        }

        void Write(NativeWatchTag slot, int value)
        {
            Check(runtime.TryWriteValue(new(runtime.Revision, slot.RoutineId, slot.Binding,
                value.ToString(CultureInfo.InvariantCulture)), out var error), error);
            trace.WriteLine($"write {slot.Id} {value}");
        }

        void Scan(int elapsed, bool fault = false)
        {
            runtime.Scan(TimeSpan.FromMilliseconds(elapsed));
            trace.WriteLine($"scan {elapsed} {(fault ? 1 : 0)}");
            Compare(fault ? SimulatorMode.Fault : SimulatorMode.Run);
        }

        void Stage(string group, int[] expected, int lead)
        {
            var demand = expected.Length;
            Write(byName[$"{group}.Demand"], demand);
            Scan(1000);
            for (var i = 0; i < 3; i++) Write(byName[$"{group}Units[{i}].Feedback"], expected.Contains(i) ? 1 : 0);
            Scan(20);
            Expect($"{group}.LeadIndex", lead);
            Expect($"{group}.Satisfied", 1);
            for (var i = 0; i < 3; i++)
            {
                Expect($"{group}Units[{i}].Command", expected.Contains(i) ? 1 : 0);
                Expect($"{group}Units[{i}].Lead", i == lead ? 1 : 0);
            }

            void Expect(string name, int value)
            {
                var slot = byName[name];
                var actual = runtime.ReadLive([new(slot.RoutineId, slot.Binding)]).Values.Single()?.Signed;
                Check(actual == value, $"Demand {demand}: expected {name} = {value}, got {actual}.");
            }
        }

        void Compare(SimulatorMode expected)
        {
            var (status, values) = runtime.ReadLive(references);
            Check(status.Mode == expected, status.Fault?.Message ?? $"Expected {expected}.");
            for (var i = 0; i < slots.Length; i++)
            {
                Check(values[i].HasValue, $"Missing {slots[i].Name}.");
                trace.WriteLine($"read {slots[i].Id} {values[i]!.Value.Signed} {slots[i].Name}");
            }
        }
    }
}
