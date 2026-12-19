using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class NativeDynamicCases
{
    internal static LadderProject CreateProject(ControllerTarget board, bool shiftInputs = false, bool bitInstructions = false)
    {
        var project = LadderProject.Create();
        var target = BuildCenter.AddTarget(project, "Native indexing", BuildSystem.NativeCode, board);
        BuildCenter.Activate(project, target.Id);
        var routine = project.Routines.Single();
        routine.Rungs.Clear();

        var words = new TypeMember { Name = "Words", Type = new(Catalog.Dint, 2) };
        var statusType = new DataType { Name = "STATUS_DATA", Members = [words] };
        var status = new TypeMember { Name = "Status", Type = new(statusType.Id) };
        var entryType = new DataType { Name = "ENTRY_DATA", Members = [status] };
        project.CustomTypes.AddRange([statusType, entryType]);

        var selector = new Tag { Name = "Selector", Type = new(Catalog.Dint) };
        routine.PrivateTags.Add(selector);
        var entries = Array("Entries", entryType.Id);
        entries.Value.AtPath([new IndexStep(0), new MemberStep(status.Id), new MemberStep(words.Id), new IndexStep(1)], true)!.Scalar = "50";
        var timers = Array("Timers", Catalog.TimerId);
        timers.Value.AtPath([new IndexStep(0), new MemberStep(Catalog.TimerPresetId)], true)!.Scalar = "1000";
        timers.Value.AtPath([new IndexStep(2), new MemberStep(Catalog.TimerPresetId)], true)!.Scalar = "3000";
        Array("Pulses", Catalog.Bool);
        var coils = Array("Coils", Catalog.Bool);
        coils.Value.AtPath([new IndexStep(0)], true)!.Scalar = "true";
        Fixtures.AddTag(project, "Source", Catalog.Dint, "4");
        Fixtures.AddTag(project, "Observed", Catalog.Dint);
        Fixtures.AddTag(project, "PulseIndex", Catalog.Dint);
        Fixtures.AddTag(project, "PulseSeen", Catalog.Bool);
        Fixtures.AddTag(project, "CoilIndex", Catalog.Dint);
        Fixtures.AddTag(project, "CoilPower", Catalog.Bool);
        Fixtures.AddTag(project, "Advance", Catalog.Bool, "true");
        Fixtures.AddTag(project, "TimerPower", Catalog.Bool, "true");
        Fixtures.AddTag(project, "UseBadIndex", Catalog.Bool);
        Fixtures.AddTag(project, "BadIndex", Catalog.Dint, "-1");
        var output = Fixtures.AddTag(project, "Signal", Catalog.Bool, io: IoDirection.Output);
        Fixtures.Assign(project, output, OutputPin(board), IoPinFunction.DigitalOutput);
        var held = Fixtures.AddTag(project, "Held", Catalog.Bool, io: IoDirection.Output);
        var heldPin = BoardProfiles.Find(board)!.Pins.Single(pin => pin.Number == HeldPin(board));
        IoConfiguration.Assign(project, heldPin, IoPinFunction.DigitalOutput, held,
            IoConfiguration.Defaults(heldPin, IoPinFunction.DigitalOutput) with { Stop = new(HoldLast: true) });
        var input = Fixtures.AddTag(project, "Sense", Catalog.Bool, io: IoDirection.Input);
        Fixtures.Assign(project, input, InputPin(board), IoPinFunction.DigitalInput);
        BuildCenter.SynchronizeActiveTarget(project);

        Rung(Instruction("XIC", "Advance"), Fixtures.Bypass(Instruction("XIO", "Advance")), Instruction("MOV", "2", "Selector"));
        Rung(Instruction("ADD", "Source", "1", "Entries[Selector].Status.Words[1]"));
        Rung(Instruction("XIC", "Entries[Selector].Status.Words[1].0"), Instruction("OTE", "Output.Signal"));
        Rung(Instruction("MOV", "Entries[Selector].Status.Words[1]", "Observed"));
        Rung(Instruction("XIC", "TimerPower"), Instruction("TON", "Timers[Selector]"));
        Rung(Instruction("ONS", "Pulses[PulseIndex]"), Instruction("OTE", "PulseSeen"));
        Rung(Instruction("XIC", "UseBadIndex"), Instruction("NEQ", "Entries[BadIndex].Status.Words[1]", "0.1"));
        Rung(Instruction("XIC", "CoilPower"), Instruction("OTE", "Coils[CoilIndex]"));
        Rung(Instruction("XIC", "Output.Signal"), Instruction("OTE", "Output.Held"));
        foreach (var (name, source) in new[]
        {
            ("ObservedFirstScan", "System.FirstScan"),
            ("ObservedOneSecond", "System.Timers.OneSecond"),
            ("ObservedOneMinute", "System.Timers.OneMinute"),
            ("ObservedScanTimeBit", "System.ScanTime.0"),
            ("ObservedOnTimeBit", "System.OnTime.31")
        })
        {
            Fixtures.AddTag(project, name, Catalog.Bool);
            Rung(Instruction("XIC", source), Instruction("OTE", name));
        }
        Fixtures.AddTag(project, "ObservedScanTime", Catalog.Dint);
        Rung(Instruction("MOV", "System.ScanTime", "ObservedScanTime"));
        Fixtures.AddTag(project, "ObservedOnTime", Catalog.Udint);
        Rung(Instruction("MOV", "System.OnTime", "ObservedOnTime"));
        Fixtures.AddTag(project, "ClearValue", Catalog.Bool);
        Rung(Instruction("XIC", "ClearValue"), Instruction("CLR", "Entries[Selector].Status.Words[1]"));

        Fixtures.AddTag(project, "StatefulIndex", Catalog.Dint);
        Fixtures.AddTag(project, "CountUp", Catalog.Bool, "true");
        Fixtures.AddTag(project, "CountDown", Catalog.Bool);
        Fixtures.AddTag(project, "ResetCounter", Catalog.Bool);
        Fixtures.AddTag(project, "TimeEnable", Catalog.Bool);
        Fixtures.AddTag(project, "ResetTimer", Catalog.Bool);
        Fixtures.AddTag(project, "LimitLow", Catalog.Dint, "1");
        Fixtures.AddTag(project, "LimitTest", Catalog.Dint, "1");
        Fixtures.AddTag(project, "LimitMatch", Catalog.Bool);
        var counters = Array("Counters", Catalog.CounterId);
        counters.Value.AtPath([new IndexStep(0), new MemberStep(Catalog.CounterPresetId)], true)!.Scalar = "1";
        var retentiveTimers = Array("RetentiveTimers", Catalog.TimerId);
        retentiveTimers.Value.AtPath([new IndexStep(0), new MemberStep(Catalog.TimerPresetId)], true)!.Scalar = "40";
        Rung(Instruction("XIC", "CountUp"), Instruction("CTU", "Counters[StatefulIndex]"));
        Rung(Instruction("XIC", "CountDown"), Instruction("CTD", "Counters[StatefulIndex]"));
        Rung(Instruction("XIC", "ResetCounter"), Instruction("RES", "Counters[StatefulIndex]"));
        Rung(Instruction("XIC", "TimeEnable"), Instruction("RTO", "RetentiveTimers[StatefulIndex]"));
        Rung(Instruction("XIC", "ResetTimer"), Instruction("RES", "RetentiveTimers[StatefulIndex]"));
        Rung(Instruction("LIM", "LimitLow", "LimitTest", "2.5"), Instruction("OTE", "LimitMatch"));
        if (bitInstructions)
        {
            Fixtures.AddTag(project, "BitOpsEnabled", Catalog.Bool);
            Fixtures.AddTag(project, "BitIndex", Catalog.Dint, "-1");
            Fixtures.AddTag(project, "BitShiftCount", Catalog.Dint, "-1");
            Fixtures.AddTag(project, "BitLeft", Catalog.Dint, "7");
            Fixtures.AddTag(project, "BitRight", Catalog.Dint, "8");
            Fixtures.AddTag(project, "BitAnd", Catalog.Dint, "10");
            Fixtures.AddTag(project, "BitOr", Catalog.Dint, "11");
            Fixtures.AddTag(project, "BitXor", Catalog.Dint, "12");
            Fixtures.AddTag(project, "BitNot", Catalog.Dint, "13");
            var populations = Array("BitPopulation", Catalog.Dint);
            populations.Value.AtPath([new IndexStep(0)], true)!.Scalar = "9";
            populations.Value.AtPath([new IndexStep(1)], true)!.Scalar = "19";
            Rung(Instruction("XIC", "BitOpsEnabled"),
                Instruction("POPCNT", "Entries[BitIndex].Status.Words[1]", "BitPopulation[BitIndex]"));
            Rung(Instruction("XIC", "BitOpsEnabled"), Instruction("SHL", "1", "BitShiftCount", "BitLeft"));
            Rung(Instruction("XIC", "BitOpsEnabled"),
                Instruction("SHR", "Entries[BitIndex].Status.Words[1]", "BitShiftCount", "BitRight"));
            Rung(Instruction("XIC", "BitOpsEnabled"),
                Instruction("AND", "Entries[BitIndex].Status.Words[1]", "-2147483648", "BitAnd"));
            Rung(Instruction("XIC", "BitOpsEnabled"), Instruction("OR", "-2147483648", "BitShiftCount", "BitOr"));
            Rung(Instruction("XIC", "BitOpsEnabled"),
                Instruction("XOR", "BitShiftCount", "Entries[BitIndex].Status.Words[1]", "BitXor"));
            Rung(Instruction("XIC", "BitOpsEnabled"), Instruction("NOT", "BitShiftCount", "BitNot"));
        }
        if (shiftInputs)
        {
            var serial = Fixtures.AddTag(project, "SriData", Catalog.Bool, io: IoDirection.Input);
            var clock = Fixtures.AddTag(project, "SriClock", Catalog.Bool, io: IoDirection.Output);
            var load = Fixtures.AddTag(project, "SriLoad", Catalog.Bool, io: IoDirection.Output);
            Fixtures.Assign(project, serial, SriDataPin(board), IoPinFunction.DigitalInput);
            Fixtures.Assign(project, clock, SriClockPin(board), IoPinFunction.DigitalOutput);
            Fixtures.Assign(project, load, SriLoadPin(board), IoPinFunction.DigitalOutput);
            Fixtures.AddTag(project, "ReadSri", Catalog.Bool);
            routine.PrivateTags.Add(new() { Name = "SriIndex", Type = new(Catalog.Dint), Value = new() { Scalar = "2" } });
            var results = Array("SriValues", Catalog.Dint);
            results.Value.AtPath([new IndexStep(0)], true)!.Scalar = "33";
            results.Value.AtPath([new IndexStep(2)], true)!.Scalar = "17";
            Fixtures.AddTag(project, "SriObserved", Catalog.Dint);
            var bitCount = board == BuildCenter.ArduinoNano ? "8" : "32";
            var sri = Instruction(ShiftRegisterInput.Name, "SriValues[SriIndex]", bitCount,
                "Input.SriData", "Output.SriClock", "Output.SriLoad");
            if (board == BuildCenter.ArduinoNano) sri.ShiftRegisterInput = new() { ActiveLow = false };
            Rung(Instruction("XIC", "ReadSri"), sri);
            Rung(Instruction("MOV", "SriValues[2]", "SriObserved"));
        }
        return project;

        Tag Array(string name, Guid elementType)
        {
            var tag = new Tag { Name = name, Type = new(elementType, 3) };
            project.GlobalTags.Add(tag);
            return tag;
        }

        Instruction Instruction(string name, params string[] operands) => Fixtures.WithOperands(project, routine, name, operands);
        void Rung(params LadderElement[] elements) => routine.Rungs.Add(new() { Body = new() { Elements = [.. elements] } });
    }

    private static int OutputPin(ControllerTarget board) => board == BuildCenter.ArduinoNano ? 13 : 18;
    private static int HeldPin(ControllerTarget board) => board == BuildCenter.ArduinoNano ? 12 : 19;
    private static int InputPin(ControllerTarget board) => board == BuildCenter.ArduinoNano ? 2 : 33;
    private static int SriLoadPin(ControllerTarget board) => board == BuildCenter.ArduinoNano ? 3 : ShiftRegisterInput.LoadPin;
    private static int SriClockPin(ControllerTarget board) => board == BuildCenter.ArduinoNano ? 4 : ShiftRegisterInput.ClockPin;
    private static int SriDataPin(ControllerTarget board) => board == BuildCenter.ArduinoNano ? 5 : ShiftRegisterInput.DataPin;

    internal static void Run()
    {
        var harness = Path.GetFullPath(Path.Combine("tests", "native_dynamic"));
        Check(Directory.Exists(harness), "Run --firmware from the workspace root.");
        var compiler = Environment.GetEnvironmentVariable("CXX") ?? "g++";
        var temp = Directory.CreateTempSubdirectory("ladder-native-dynamic-");
        var sketch = Path.Combine(temp.FullName, "sketch.inc");
        var watches = Path.Combine(temp.FullName, "watches.h");
        var executable = Path.Combine(temp.FullName, OperatingSystem.IsWindows() ? "scan.exe" : "scan");
        try
        {
            foreach (var board in new[] { BuildCenter.ArduinoNano, Esp32ProgramImage.Target })
            {
                var plain = CreateProject(board);
                var plainBuild = BuildCenter.PrepareNativeBuild(plain, BuildCenter.ActiveTarget(plain)!);
                Check(!plainBuild.SketchSource.Contains("plcCaptureShiftInput", StringComparison.Ordinal),
                    "Projects without an SRI instruction should omit the input-shift driver.");
                var project = CreateProject(board, shiftInputs: true, bitInstructions: true);
                var target = BuildCenter.ActiveTarget(project)!;
                target.StoreRbpProject = true;
                var build = BuildCenter.PrepareNativeBuild(project, target);
                Check(build.RbpSerial && !build.RbpSecureTcp && !build.RbpStandardTcp &&
                    build.ProjectArchiveBytes > 0,
                    "The host fixture needs USB editor firmware with a stored project.");
                var sri = project.Routines.Single().Rungs.SelectMany(rung => rung.Body.Elements).OfType<Instruction>()
                    .Single(instruction => instruction.Definition == ShiftRegisterInput.Name);
                Check(ShiftRegisterInput.TryGetBitCount(sri, out var sriBits), "The SRI test fixture must specify a valid bit count.");
                var selectedWord = build.RbpEngineeringWatches.Single(watch => watch.Name == "Entries[Selector].Status.Words[1]");
                Check(selectedWord.RoutineId == project.Routines.Single().Id && TagReferences.ValueWriteError(selectedWord.Binding) is not null,
                    "A global array indexed by a private tag must have a routine-scoped read-only watch.");
                var slots = build.Watches.Concat(build.RbpEngineeringWatches)
                    .ToDictionary(w => w.Name.StartsWith("Global.", StringComparison.Ordinal) ? w.Name[7..] : w.Name, w => w.Id);
                Check(!slots.ContainsKey("System.ScanTime.0"), "Bit reads must use the parent DINT slot.");
                File.WriteAllText(sketch, build.SketchSource);
                File.WriteAllLines(watches,
                [
                    Watch("selector", "Main.Selector"), Watch("pulseIndex", "PulseIndex"), Watch("advance", "Advance"),
                    Watch("observed", "Observed"), Watch("word0", "Entries[0].Status.Words[1]"), Watch("word2", "Entries[2].Status.Words[1]"),
                    Watch("selectedWord", selectedWord.Name), Watch("acc0", "Timers[0].ACC"), Watch("acc2", "Timers[2].ACC"),
                    Watch("selectedAcc", "Timers[Selector].ACC"), Watch("selectedPre", "Timers[Selector].PRE"), Watch("pulseSeen", "PulseSeen"),
                    Watch("firstPulse", "Pulses[0]"), Watch("secondPulse", "Pulses[1]"), Watch("useBadIndex", "UseBadIndex"),
                    Watch("coil0", "Coils[0]"), Watch("coilIndex", "CoilIndex"), Watch("coilPower", "CoilPower"),
                    Watch("sense", "Input.Sense"),
                    Watch("firstScan", "System.FirstScan"), Watch("oneSecond", "System.Timers.OneSecond"),
                    Watch("oneMinute", "System.Timers.OneMinute"), Watch("scanTime", "System.ScanTime"),
                    Watch("observedFirstScan", "ObservedFirstScan"),
                    Watch("observedOneSecond", "ObservedOneSecond"), Watch("observedOneMinute", "ObservedOneMinute"),
                    Watch("observedScanTime", "ObservedScanTime"), Watch("observedScanTimeBit", "ObservedScanTimeBit"),
                    Watch("onTime", "System.OnTime"), Watch("observedOnTime", "ObservedOnTime"),
                    Watch("observedOnTimeBit", "ObservedOnTimeBit"),
                    Watch("clearValue", "ClearValue"),
                    Watch("readSri", "ReadSri"), Watch("sriObserved", "SriObserved"), Watch("sriIndex", "Main.SriIndex"),
                    Watch("sriData", "Input.SriData"), Watch("sriClock", "Output.SriClock"), Watch("sriLoad", "Output.SriLoad"),
                    Watch("sriValue0", "SriValues[0]"), Watch("sriValue2", "SriValues[2]"),
                    Watch("countUp", "CountUp"), Watch("countDown", "CountDown"), Watch("resetCounter", "ResetCounter"),
                    Watch("countPre", "Counters[0].PRE"), Watch("countAcc", "Counters[0].ACC"), Watch("countCu", "Counters[0].CU"),
                    Watch("countCd", "Counters[0].CD"), Watch("countDn", "Counters[0].DN"), Watch("countOv", "Counters[0].OV"),
                    Watch("countUn", "Counters[0].UN"), Watch("countSelectedAcc", "Counters[StatefulIndex].ACC"),
                    Watch("timeEnable", "TimeEnable"), Watch("resetTimer", "ResetTimer"), Watch("timePre", "RetentiveTimers[0].PRE"),
                    Watch("timeAcc", "RetentiveTimers[0].ACC"), Watch("timeEn", "RetentiveTimers[0].EN"),
                    Watch("timeTt", "RetentiveTimers[0].TT"), Watch("timeDn", "RetentiveTimers[0].DN"),
                    Watch("limitLow", "LimitLow"), Watch("limitTest", "LimitTest"), Watch("limitMatch", "LimitMatch"),
                    Watch("bitEnable", "BitOpsEnabled"), Watch("bitIndex", "BitIndex"), Watch("bitCount", "BitShiftCount"),
                    Watch("bitLeft", "BitLeft"), Watch("bitRight", "BitRight"),
                    Watch("bitPopulation0", "BitPopulation[0]"), Watch("bitPopulation1", "BitPopulation[1]"),
                    Watch("bitAnd", "BitAnd"), Watch("bitOr", "BitOr"), Watch("bitXor", "BitXor"), Watch("bitNot", "BitNot"),
                    $"constexpr uint8_t outputPin = {OutputPin(board)};",
                    $"constexpr uint8_t heldPin = {HeldPin(board)};",
                    $"constexpr uint8_t inputPin = {InputPin(board)};",
                    $"constexpr uint8_t loadPin = {SriLoadPin(board)}, clockPin = {SriClockPin(board)}, dataPin = {SriDataPin(board)};",
                    $"constexpr uint8_t sriBitCount = {sriBits};",
                    $"constexpr bool sriActiveLow = {(ShiftRegisterInput.ActiveLow(sri) ? "true" : "false")};",
                    $"constexpr uint8_t loadMode = {(board == Esp32ProgramImage.Target ? "OUTPUT_OPEN_DRAIN | PULLUP" : "OUTPUT")};"
                ]);
                FirmwareCases.Run(compiler, "-std=c++11", "-Wall", "-Wextra", "-Werror", "-I", temp.FullName, "-I", harness,
                    Path.Combine(harness, "scan.cpp"), "-o", executable);
                foreach (var scenario in new[] { "scan", "negative", "false-coil", "prescan", "run-stop", "system", "clear", "sri",
                    "counter", "retentive-timer", "limit", "bit-instructions", "project-archive", "timing" })
                    FirmwareCases.Run(executable, scenario);

                string Watch(string identifier, string name) =>
                    $"constexpr uint16_t {identifier}Slot = {slots[name]};";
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
