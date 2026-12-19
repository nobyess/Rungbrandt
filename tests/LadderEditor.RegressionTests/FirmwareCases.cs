using System.Buffers.Binary;
using System.Diagnostics;
using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class FirmwareCases
{
    private const int CurrentBytecode = Esp32ProgramImage.CurrentBytecodeVersion;

    internal static void PrepareArtifacts()
    {
        var (project, _, _, _) = Fixtures.Digital();
        BuildCenter.EnsureTargets(project);
        var signature = ProjectFile.ProgramSignature(project);
        project.Name = "Fan Controls";
        project.Description = "Controls the fan.\nMonitor the proof signal.";
        Check(ProjectFile.ProgramSignature(project) == signature, "Project details should not change the controller program signature.");
        var built = Esp32ProgramImage.Compile(project);
        var download = Prepare(project, includeProject: true);
        var legacy = Prepare(project, includeProject: false);
        Check(built.SequenceEqual(legacy.Payload) && legacy.MappedPins == download.MappedPins &&
            legacy.MappedPins == 2 && legacy.CodeBytes == download.CodeBytes, "Raw and archived payloads should use the same legacy ESP32 image.");
        Check(legacy.Payload.AsSpan(0, 4).SequenceEqual("PLC1"u8) && download.Payload.AsSpan(0, 4).SequenceEqual("PLCP"u8),
            "An older controller receives the raw image. A controller with Upload receives an archive.");
        var imageLength = BinaryPrimitives.ReadInt32LittleEndian(download.Payload.AsSpan(4));
        Check(imageLength == legacy.Payload.Length && download.Payload.AsSpan(8, imageLength).SequenceEqual(legacy.Payload),
            "The archive should contain the same compiled image, regardless of Upload support.");
        var uploaded = ProjectFile.Deserialize(Esp32ProjectArchive.UnpackProject(download.Payload[(8 + imageLength)..]));
        Check(uploaded.Revision == project.Revision && ProjectFile.ProgramSignature(uploaded) == ProjectFile.ProgramSignature(project),
            "The compressed source should match the revision and signature of the packaged image.");
        Check(uploaded.Name == project.Name && uploaded.Description == project.Description,
            "The compressed source should keep the project name and description for upload.");
        Reject(() => BuildCenter.PrepareEsp32Download(project, legacy.PayloadBytes, CurrentBytecode, includeProject: true), "editable project");
        Reject(() => BuildCenter.PrepareEsp32Download(project, Esp32ProgramImage.MaximumSize,
            Esp32ProgramImage.ScanTimeBytecodeVersion, includeProject: false), "use ONS, MOV");

        var nearest = NumericCases.CreateProject();
        nearest.Target = Esp32ProgramImage.Target;
        Reject(() => BuildCenter.PrepareEsp32Download(nearest, Esp32ProgramImage.MaximumSize,
            Esp32ProgramImage.MomentaryButtonGatingBytecodeVersion, includeProject: false), "nearest-even arithmetic");

        var countersAndLimits = CounterAndLimitProject();
        Check(Esp32ProgramImage.RequiredBytecodeVersion(countersAndLimits) == Esp32ProgramImage.CounterAndLimitBytecodeVersion,
            "Counters, retentive timers and limits need compatible firmware.");
        Reject(() => Esp32ProgramImage.Compile(countersAndLimits,
            bytecodeVersion: Esp32ProgramImage.ShiftRegisterInputBytecodeVersion), "0.14.0");

        var simulator = BuildCenter.AddTarget(project, "Desktop simulator", BuildSystem.VmAdvanced, null);
        var simulatorBuild = BuildCenter.Build(project, simulator);
        BuildCenter.Activate(project, simulator.Id);
        var simulatorDownload = BuildCenter.PrepareSimulatorDownload(project, simulatorBuild.PayloadBytes);
        Check(simulatorBuild.Payload.SequenceEqual(simulatorDownload.Payload) && simulatorBuild.Operations == simulatorDownload.Operations,
            "Simulator build and download should produce and measure the same source document.");
        Reject(() => BuildCenter.PrepareSimulatorDownload(project, simulatorBuild.PayloadBytes - 1), "frame size");
    }

    internal static void RejectEmptyProgram()
    {
        var (project, _, _, _) = Fixtures.Digital();
        project.Routines.Single().Rungs.Clear();
        Check(ProjectRules.ShapeError(project) is null, "The editor should still allow saving a project with an empty routine.");
        Reject(() => Esp32ProgramImage.Compile(project), "Add at least one rung");
        Reject(() => Prepare(project, includeProject: true), "Add at least one rung");
    }

    internal static void SriInputs()
    {
        var project = SriProject();
        var roundTrip = ProjectFile.Deserialize(ProjectFile.Serialize(project));
        var instruction = roundTrip.Routines.Single().Rungs[0].Body.Elements.OfType<Instruction>().Last();
        Check(instruction.Definition == ShiftRegisterInput.Name && ShiftRegisterInput.ActiveLow(instruction) &&
            ShiftRegisterInput.TryGetBitCount(instruction, out var bits) && bits == 8 &&
            roundTrip.IoBindings.SequenceEqual(project.IoBindings), "SRI operands and settings should survive a project round trip.");
        Check(Esp32ProgramImage.RequiredBytecodeVersion(project) == Esp32ProgramImage.ShiftRegisterInputBytecodeVersion,
            "An SRI instruction needs SRI support on the VM.");
        Reject(() => Esp32ProgramImage.Compile(project, bytecodeVersion: 9), "0.13.0");
        Check(Esp32ProgramImage.Compile(project).Length > Esp32ProgramImage.HeaderSize, "Compile the SRI fixture.");

        var data = project.IoBindings[0];
        project.IoBindings[0] = data with { Settings = new() { OnDebounceMs = 10 } };
        Reject(() => Esp32ProgramImage.Compile(project), "no pull resistor and zero debounce");
        project.IoBindings[0] = data;
        var clock = project.IoBindings[1];
        var load = project.IoBindings[2];
        project.IoBindings[1] = clock with { Pin = load.Pin };
        project.IoBindings[2] = load with { Pin = clock.Pin };
        Reject(() => Esp32ProgramImage.Compile(project), "reserved for SRI Load");
    }

    private static LadderProject SriProject()
    {
        var project = LadderProject.Create();
        project.Target = Esp32ProgramImage.Target;
        var data = Fixtures.AddTag(project, "Serial", Catalog.Bool, io: IoDirection.Input);
        var clock = Fixtures.AddTag(project, "Clock", Catalog.Bool, io: IoDirection.Output);
        var load = Fixtures.AddTag(project, "Load", Catalog.Bool, io: IoDirection.Output);
        project.GlobalTags.Add(new()
        {
            Id = new("00000000-0000-0000-0000-000000000060"), Name = "Enable", Type = new(Catalog.Bool)
        });
        Fixtures.AddTag(project, "Selection", Catalog.Dint, "1");
        var word = new Tag
        {
            Id = new("00000000-0000-0000-0000-000000000061"), Name = "Captured", Type = new(Catalog.Dint, 2)
        };
        word.Value.AtPath([new IndexStep(0)], create: true)!.Scalar = "123";
        word.Value.AtPath([new IndexStep(1)], create: true)!.Scalar = "456";
        project.GlobalTags.Add(word);
        var routine = project.Routines.Single();
        routine.Rungs[0].Body.Elements.AddRange([
            Fixtures.WithOperands(project, routine, "XIC", "Enable"),
            Fixtures.WithOperands(project, routine, ShiftRegisterInput.Name, "Captured[Selection]", "8", "Input.Serial", "Output.Clock", "Output.Load")
        ]);
        Fixtures.Assign(project, data, ShiftRegisterInput.DataPin, IoPinFunction.DigitalInput);
        Fixtures.Assign(project, clock, ShiftRegisterInput.ClockPin, IoPinFunction.DigitalOutput);
        Fixtures.Assign(project, load, ShiftRegisterInput.LoadPin, IoPinFunction.DigitalOutput);
        return project;
    }

    internal static void SystemReferences()
    {
        var project = SystemClockProject();
        var routine = project.Routines.Single();
        Check(Esp32ProgramImage.RequiredBytecodeVersion(project) == Esp32ProgramImage.SystemTagsBytecodeVersion,
            "System clock flags need the new firmware even when the project also uses nearest-even arithmetic.");
        Reject(() => Esp32ProgramImage.Compile(project, bytecodeVersion: Esp32ProgramImage.NearestEvenBytecodeVersion), "0.11.0");
        Check(Esp32ProgramImage.Compile(project).Length > Esp32ProgramImage.HeaderSize, "Compile the System clock fixture.");

        var runtime = new SimulatorRuntime(project);
        Check(runtime.Run(), "The fixture should start in Run.");
        Scan(60000, "true", "false", "false");
        Scan(999, "false", "false", "false");
        Scan(1, "false", "true", "false");
        Scan(59000, "false", "true", "true");
        Scan(20, "false", "false", "false");
        var scanTime = routine.Rungs[3].Body.Elements.OfType<Instruction>().Single().Operands["Source"];
        var previousDuration = runtime.ReadValues(new(routine.Id, [scanTime]))?.Single();
        runtime.Stop();
        Check(runtime.ReadValues(new(routine.Id, [scanTime]))?.Single() == previousDuration,
            "Stop should retain the last completed Run scan duration.");
        Check(!runtime.TryWriteValue(new(project.Revision, routine.Id, scanTime, "123"), out _), "System values must be read-only.");

        var legacy = SystemClockProject();
        legacy.Routines.Single().Rungs.RemoveRange(0, 4);
        Check(Esp32ProgramImage.RequiredBytecodeVersion(legacy) == Esp32ProgramImage.ScanTimeBytecodeVersion,
            "A System.ScanTime bit alone should still work with the original ScanTime firmware.");
        Esp32ProgramImage.Compile(legacy, bytecodeVersion: Esp32ProgramImage.ScanTimeBytecodeVersion);
        CheckOnTime();

        void Scan(int milliseconds, string first, string second, string minute)
        {
            runtime.Scan(TimeSpan.FromMilliseconds(milliseconds));
            Check(runtime.ReadValues(new(routine.Id, project.GlobalTags.Take(3).Select(tag => new OperandBinding(tag.Id, [])).ToArray()))
                is [var actualFirst, var actualSecond, var actualMinute] &&
                actualFirst == first && actualSecond == second && actualMinute == minute,
                "The compiled ladder should see FirstScan and the elapsed-time pulses on the intended scans.");
        }
    }

    private sealed class TestClock : TimeProvider
    {
        public long Milliseconds { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }

    private static void CheckOnTime()
    {
        var project = LadderProject.Create();
        project.Target = Esp32ProgramImage.Target;
        var routine = project.Routines.Single();
        var high = Fixtures.AddTag(project, "High", Catalog.Bool);
        var contact = Fixtures.WithOperands(project, routine, "XIC", "System.OnTime.31");
        routine.Rungs[0].Body.Elements.AddRange([contact, Fixtures.WithOperands(project, routine, "OTE", "High")]);
        var bit = contact.Operands.Values.Single();
        Check(!Esp32ProgramImage.SupportsSystemReference(bit, CurrentBytecode), "The legacy VM has no OnTime slot.");
        Reject(() => Esp32ProgramImage.Compile(project), "System.OnTime");
        var target = BuildCenter.AddTarget(project, "Nano", BuildSystem.NativeCode, BuildCenter.ArduinoNano);
        BuildCenter.Activate(project, target.Id);
        var build = BuildCenter.PrepareNativeBuild(project, target);
        Check(build.RbpEngineeringWatches.Last() is { Name: "System.OnTime" } watch && watch.Type.Id == Catalog.Udint &&
            TagReferences.ValueWriteError(watch.Binding) is not null && build.Watches.All(w => w.Binding.TagId != Catalog.SystemTag.Id),
            "Reading OnTime.31 alone should append the unsigned read-only engineering slot without publishing System.");

        var stamp = Fixtures.AddTag(project, "Stamp", Catalog.Udint);
        var move = Fixtures.WithOperands(project, routine, "MOV", "System.OnTime", "Stamp");
        routine.Rungs.Add(new() { Body = new() { Elements = [move] } });
        var onTime = move.Operands["Source"];
        Check(!TagReferences.TryBind(project, routine, "System.OnTime", Catalog.Instruction("MOV")!.Operands.Last(), out _, out _) &&
            !TagReferences.TryBind(project, routine, "System.OnTime.31", Catalog.Instruction("OTE")!.Operands.Single(), out _, out _),
            "Neither OnTime nor any bit may be a ladder destination.");

        var clock = new TestClock { Milliseconds = 500 };
        var runtime = new SimulatorRuntime(project, clock: clock);
        var reference = new LiveReference(Guid.Empty, onTime);
        var reader = new SimulatorRuntime.LiveReader(reference);
        var tag = runtime.Tags.Single(t => t.Name == "System.OnTime");
        Check(!tag.Writable && !runtime.TryWrite(tag.Handle, "42", out _) &&
            !runtime.TryWriteValue(new(project.Revision, routine.Id, bit, "true"), out _) &&
            !runtime.TryWriteValues(project.Revision, [new(reference, LiveScalar.FromUnsigned(42))], out _, out _),
            "Every live write path must reject OnTime and its bits.");
        Check(runtime.UptimeMs == 0 && runtime.Run(), "A new simulator clock starts at zero.");
        clock.Milliseconds += uint.MaxValue;
        runtime.Scan(TimeSpan.Zero);
        ++clock.Milliseconds;
        Check(runtime.ReadValues(new(routine.Id, [onTime, new(stamp.Id, []), new(high.Id, [])])) is
            ["4294967295", "4294967295", "true"] && runtime.ReadWatches([reader]).Values.Single() == LiveScalar.FromUnsigned(uint.MaxValue),
            "The scan and its live watch must keep the same unsigned sample until the next scan.");
        runtime.Scan(TimeSpan.FromMilliseconds(1));
        Check(runtime.ReadValues(new(routine.Id, [onTime, new(stamp.Id, []), new(high.Id, [])])) is ["0", "0", "false"],
            "The clock must wrap to zero at 2^32 milliseconds.");
        runtime.Stop();
        clock.Milliseconds += 42;
        Check(runtime.ReadWatches([reader]).Values.Single() == LiveScalar.FromUnsigned(42) &&
            runtime.Snapshot().Values[tag.Handle] == "42" && runtime.ReadLive([reference]).Values.Single() == LiveScalar.FromUnsigned(42),
            "OnTime must keep advancing while stopped.");
        Check(runtime.Download(runtime.Revision, project) is null && runtime.Run(), "The simulator should accept a stopped download.");
        runtime.Scan(TimeSpan.Zero);
        Check(runtime.ReadValues(new(routine.Id, [onTime, new(stamp.Id, [])])) is ["42", "42"],
            "Changing mode and replacing the program must not restart the simulator clock.");
    }

    private static LadderProject SystemClockProject()
    {
        var project = LadderProject.Create();
        project.Target = Esp32ProgramImage.Target;
        var routine = project.Routines.Single();
        routine.Rungs.Clear();
        AddCoil("FirstSeen", "System.FirstScan", 0x40);
        AddCoil("SecondSeen", "System.Timers.OneSecond", 0x41);
        AddCoil("MinuteSeen", "System.Timers.OneMinute", 0x42);
        AddValue("PreviousScan", Catalog.Dint, 0x43);
        routine.Rungs.Add(new() { Body = new() { Elements = [Instruction("MOV", "System.ScanTime", "PreviousScan")] } });
        AddCoil("DurationBit", "System.ScanTime.0", 0x44);
        return project;

        void AddValue(string name, Guid type, byte id) => project.GlobalTags.Add(new()
        {
            Id = new Guid(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, id), Name = name, Type = new(type)
        });

        void AddCoil(string name, string condition, byte id)
        {
            AddValue(name, Catalog.Bool, id);
            routine.Rungs.Add(new() { Body = new() { Elements = [Instruction("XIC", condition), Instruction("OTE", name)] } });
        }

        Instruction Instruction(string name, params string[] operands) => Fixtures.WithOperands(project, routine, name, operands);
    }

    private static LadderProject CounterAndLimitProject()
    {
        var project = LadderProject.Create();
        project.Target = Esp32ProgramImage.Target;
        var routine = project.Routines.Single();
        routine.Rungs.Clear();
        AddTag("Up", Catalog.Bool, 0x70).Value.Scalar = "true";
        AddTag("Down", Catalog.Bool, 0x71);
        AddTag("Reset", Catalog.Bool, 0x72);
        AddTag("TimerOn", Catalog.Bool, 0x73).Value.Scalar = "true";
        var pulses = AddTag("Pulses", Catalog.CounterId, 0x74, 2);
        pulses.Value.AtPath([new IndexStep(1), new MemberStep(Catalog.CounterPresetId)], create: true)!.Scalar = "2";
        AddTag("PulseIndex", Catalog.Dint, 0x75).Value.Scalar = "1";
        var timer = AddTag("Runtime", Catalog.TimerId, 0x76);
        timer.Value.AtPath([new MemberStep(Catalog.TimerPresetId)], create: true)!.Scalar = "50";
        AddTag("Reading", Catalog.Dint, 0x77).Value.Scalar = "5";
        AddTag("InWindow", Catalog.Bool, 0x78);
        AddTag("OutsideWindow", Catalog.Bool, 0x79);
        AddTag("BoundaryIndex", Catalog.Dint, 0x7a);
        var boundary = AddTag("Boundary", Catalog.Dint, 0x7b, 2);
        boundary.Value.AtPath([new IndexStep(0)], create: true)!.Scalar = "3";
        AddRung(Op("XIC", "Up"), Op("CTU", "Pulses[PulseIndex]"));
        AddRung(Op("XIC", "Down"), Op("CTD", "Pulses[PulseIndex]"));
        AddRung(Op("XIC", "TimerOn"), Op("RTO", "Runtime"));
        AddRung(Op("XIC", "Reset"), Op("RES", "Pulses[PulseIndex]"), Op("RES", "Runtime"));
        AddRung(Op("LIM", "1.5", "Reading", "5"), Op("OTE", "InWindow"));
        AddRung(Op("LIM", "7", "Reading", "Boundary[BoundaryIndex]"), Op("OTE", "OutsideWindow"));
        return project;

        Tag AddTag(string name, Guid type, byte id, int? length = null)
        {
            var tag = new Tag { Id = new Guid(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, id), Name = name, Type = new(type, length) };
            project.GlobalTags.Add(tag);
            return tag;
        }

        void AddRung(params Instruction[] instructions) => routine.Rungs.Add(new() { Body = new() { Elements = [.. instructions] } });
        Instruction Op(string name, params string[] operands) => Fixtures.WithOperands(project, routine, name, operands);
    }

    private static LadderProject PidProject()
    {
        var project = LadderProject.Create();
        project.Target = Esp32ProgramImage.Target;
        var routine = project.Routines.Single();
        var loop = Add("HeatingLoop", Catalog.PidLoopId, 0x90);
        Add("Temperature", Catalog.Real, 0x91, "8");
        Add("Setpoint", Catalog.Real, 0x92, "10");
        Add("Valve", Catalog.Real, 0x93);
        Add("Sample", Catalog.Bool, 0x94);
        Set(Catalog.PidKpId, "10");
        Set(Catalog.PidKiId, "2");
        Set(Catalog.PidOutputMaxId, "100");
        Set(Catalog.PidReverseActingId, "true");
        Set(Catalog.PidAutoId, "true");
        routine.Rungs.Clear();
        routine.Rungs.Add(new()
        {
            Body = new()
            {
                Elements =
                [
                    Fixtures.WithOperands(project, routine, "XIC", "Sample"),
                    Fixtures.WithOperands(project, routine, "PID", "HeatingLoop", "Temperature", "Setpoint", "Valve")
                ]
            }
        });
        return project;

        Tag Add(string name, Guid type, byte id, string? value = null)
        {
            var tag = new Tag { Id = new Guid(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, id), Name = name, Type = new(type) };
            tag.Value.Scalar = value;
            project.GlobalTags.Add(tag);
            return tag;
        }
        void Set(Guid member, string value) => loop.Value.AtPath([new MemberStep(member)], create: true)!.Scalar = value;
    }

    internal static void RunHostDecoder()
    {
        // Host compilation uses the local C toolchain.
        var firmware = Path.GetFullPath(Path.Combine("firmware", "main"));
        var harness = Path.GetFullPath(Path.Combine("tests", "firmware_decode.c"));
        Check(File.Exists(harness), "Run --firmware from the workspace root.");
        var compiler = Environment.GetEnvironmentVariable("CC") ?? "gcc";
        var temp = Directory.CreateTempSubdirectory("ladder-firmware-check-");
        var raw = Path.Combine(temp.FullName, "program.plc");
        var archive = Path.Combine(temp.FullName, "program.plcp");
        var nearest = Path.Combine(temp.FullName, "nearest.plc");
        var system = Path.Combine(temp.FullName, "system.plc");
        var clear = Path.Combine(temp.FullName, "clear.plc");
        var sri = Path.Combine(temp.FullName, "sri.plc");
        var counterAndLimit = Path.Combine(temp.FullName, "counter-limit.plc");
        var pid = Path.Combine(temp.FullName, "pid.plc");
        var executable = Path.Combine(temp.FullName, OperatingSystem.IsWindows() ? "firmware_decode.exe" : "firmware_decode");
        try
        {
            var (project, _, _, _) = Fixtures.Digital();
            // The bypass around XIO must preserve the upstream XIC for both input states.
            var main = project.Routines.Single();
            main.Rungs[0].Body.Elements.Insert(1, Fixtures.Bypass(Fixtures.WithOperands(project, main, "XIO", "Input.Enable")));
            File.WriteAllBytes(raw, Prepare(project, includeProject: false).Payload);
            File.WriteAllBytes(archive, Prepare(project, includeProject: true).Payload);
            var nearestProject = NumericCases.CreateProject();
            nearestProject.Target = Esp32ProgramImage.Target;
            File.WriteAllBytes(nearest, Prepare(nearestProject, includeProject: false).Payload);
            File.WriteAllBytes(system, Prepare(SystemClockProject(), includeProject: false).Payload);
            File.WriteAllBytes(clear, Esp32ProgramImage.Compile(NumericCases.CreateClearProject(),
                bytecodeVersion: Esp32ProgramImage.NumericAndOneShotBytecodeVersion));
            File.WriteAllBytes(sri, Esp32ProgramImage.Compile(SriProject()));
            File.WriteAllBytes(counterAndLimit, Esp32ProgramImage.Compile(CounterAndLimitProject()));
            var pidProject = PidProject();
            Reject(() => Esp32ProgramImage.Compile(pidProject, bytecodeVersion: Esp32ProgramImage.CounterAndLimitBytecodeVersion),
                "0.15.0");
            File.WriteAllBytes(pid, Esp32ProgramImage.Compile(pidProject));
            Run(compiler, "-std=c11", "-Wall", "-Wextra", "-Werror", "-I", firmware, harness,
                Path.Combine(firmware, "plc_vm.c"), Path.Combine(firmware, "plc_numeric.c"),
                Path.Combine(firmware, "plc_package.c"), Path.Combine(firmware, "plc_wire.c"), "-lm", "-o", executable);
            Run(executable, raw, archive, nearest, system, clear, sri, counterAndLimit, pid);
        }
        finally
        {
            File.Delete(executable);
            File.Delete(raw);
            File.Delete(archive);
            File.Delete(nearest);
            File.Delete(system);
            File.Delete(clear);
            File.Delete(sri);
            File.Delete(counterAndLimit);
            File.Delete(pid);
            temp.Delete();
        }
    }

    private static BuildResult Prepare(LadderProject project, bool includeProject) =>
        BuildCenter.PrepareEsp32Download(project, Esp32ProgramImage.MaximumSize, CurrentBytecode, includeProject);

    internal static void Run(string executable, params string[] arguments)
    {
        var command = new ProcessStartInfo(executable) { UseShellExecute = false };
        foreach (var argument in arguments) command.ArgumentList.Add(argument);
        using var process = Process.Start(command) ?? throw new InvalidOperationException($"Could not start {executable}.");
        process.WaitForExit();
        Check(process.ExitCode == 0, $"{Path.GetFileName(executable)} exited with code {process.ExitCode}.");
    }
}
