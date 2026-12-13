using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class TimerCounterCases
{
    public static void CountAndReset()
    {
        var project = LadderProject.Create();
        var routine = project.Routines.Single();
        routine.Rungs.Clear();
        var up = Fixtures.AddTag(project, "Up", Catalog.Bool, "true");
        var down = Fixtures.AddTag(project, "Down", Catalog.Bool);
        var reset = Fixtures.AddTag(project, "Reset", Catalog.Bool);
        var counter = new Tag { Name = "Cycles", Type = new(Catalog.CounterId, 2) };
        project.GlobalTags.Add(counter);
        var instance = new OperandBinding(counter.Id, [new IndexStep(1)]);
        var preset = instance.WithMember(Catalog.CounterPresetId);
        var accumulated = instance.WithMember(Catalog.CounterAccumulatedId);
        var done = instance.WithMember(Catalog.CounterDoneId);
        var overflow = instance.WithMember(Catalog.CounterOverflowId);
        var underflow = instance.WithMember(Catalog.CounterUnderflowId);
        counter.Value.AtPath(preset.Steps, create: true)!.Scalar = "1";
        var ctu = AddRung(project, routine, "Up", "CTU", "Cycles[1]");
        AddRung(project, routine, "Down", "CTD", "Cycles[1]");
        AddRung(project, routine, "Reset", "RES", "Cycles[1]");

        var resetOperand = Catalog.Instruction("RES")!.Operands.Single();
        Check(TagReferences.TagCreationTypes(project, resetOperand).Select(type => type.TypeId)
            .SequenceEqual([Catalog.TimerId, Catalog.CounterId]), "RES should offer a choice of timer or counter tag creation.");
        Check(TagReferences.PickerChoices(project, routine, "Cycles[", resetOperand).Any(choice => choice.Reference == "Cycles[1]"),
            "RES should offer compatible counter array elements.");
        Check(!TagReferences.TryBind(project, routine, "Cycles", resetOperand, out _, out _),
            "RES must require a single instance.");
        var earlierCustomType = new DataType { Name = "Counter" };
        project.CustomTypes.Add(earlierCustomType);
        var saved = ProjectFile.Deserialize(ProjectFile.Serialize(project));
        Check(ProjectFile.ProgramSignature(saved) == ProjectFile.ProgramSignature(project) &&
            Catalog.TypeName(saved, new(earlierCustomType.Id)) == "Counter (Custom)",
            "Existing custom COUNTER types should keep their stored name and signature.");
        var runtime = new SimulatorRuntime(saved);
        Check(runtime.Run(), "The counter fixture should enter Run.");
        runtime.Scan(TimeSpan.Zero);
        ExpectCount("0", "false");

        Set(up, false);
        Set(up, true);
        ExpectCount("1", "true");
        runtime.Scan(TimeSpan.FromMilliseconds(20));
        ExpectCount("1", "true");
        Check(runtime.Snapshot().Instructions[ctu.Id].Accumulated == "1", "The CTU faceplate should show the current count.");
        Set(down, true);
        ExpectCount("0", "false");

        Set(up, false);
        Write(accumulated, int.MaxValue.ToString());
        Set(up, true);
        Check(Read(accumulated, overflow) is ["-2147483648", "true"], "CTU should wrap to the DINT minimum and set OV.");
        Set(down, false);
        Set(down, true);
        Check(Read(accumulated, underflow) is ["2147483647", "true"], "CTD should wrap to the DINT maximum and set UN.");
        Set(reset, true);
        Check(Read(preset, accumulated, done, overflow, underflow) is ["1", "0", "false", "false", "false"],
            "RES should preserve PRE and clear the count and latched status.");
        Set(reset, false);
        ExpectCount("0", "false");

        void Set(Tag tag, bool state)
        {
            Write(new(tag.Id, []), state ? "true" : "false");
            runtime.Scan(TimeSpan.FromMilliseconds(20));
        }

        void Write(OperandBinding binding, string value) =>
            Check(runtime.TryWriteValue(new(project.Revision, routine.Id, binding, value), out var error), error);

        string?[]? Read(params OperandBinding[] bindings) => runtime.ReadValues(new(routine.Id, bindings));
        void ExpectCount(string count, string isDone) =>
            Check(Read(accumulated, done) is [var actualCount, var actualDone] && actualCount == count && actualDone == isDone,
                $"Expected count {count} and DN {isDone}.");
    }

    public static void TimerBitWrites()
    {
        var project = LadderProject.Create();
        var routine = project.Routines.Single();
        var timer = new Tag { Name = "Timers", Type = new(Catalog.TimerId, 2) };
        project.GlobalTags.Add(timer);
        var word = Fixtures.AddTag(project, "Word", Catalog.Dint);
        var instance = new OperandBinding(timer.Id, [new IndexStep(1)]);
        var preset = instance.WithMember(Catalog.TimerPresetId);
        var accumulated = instance.WithMember(Catalog.TimerAccumulatedId);
        timer.Value.AtPath(preset.Steps, create: true)!.Scalar = "1000";
        routine.Rungs.Single().Body.Elements.Add(Fixtures.WithOperands(project, routine, "TON", "Timers[1]"));
        var runtime = new SimulatorRuntime(project);
        Check(runtime.Run(), "The timer fixture should enter Run.");
        runtime.Scan(TimeSpan.Zero);

        OperandBinding Bit(OperandBinding field, int bit) => new(field.TagId, [.. field.Steps, new BitStep(bit)]);
        var wordSign = new LiveReference(routine.Id, new(word.Id, [new BitStep(31)]));
        var accSign = new LiveReference(routine.Id, Bit(accumulated, 31));
        Check(!runtime.TryWriteValue(new(project.Revision, routine.Id, Bit(preset, 31), null, Toggle: true), out _),
            "Toggling the preset sign bit must be rejected before the scan.");
        Check(!runtime.TryWriteValues(project.Revision,
            [new(wordSign, LiveScalar.FromBoolean(true)), new(accSign, LiveScalar.FromBoolean(true))], out var index, out _) && index == 1,
            "Setting the accumulator sign bit must reject the whole batch.");
        runtime.Scan(TimeSpan.FromMilliseconds(10));
        Check(Read() is ["1000", "10", "0"], "Rejected writes must not change values or interrupt timing.");

        Check(runtime.TryWriteValue(new(project.Revision, routine.Id, Bit(accumulated, 0), null, Toggle: true), out var error), error);
        Check(runtime.TryWriteValues(project.Revision, [new(wordSign, LiveScalar.FromBoolean(true)),
            new(accSign, LiveScalar.FromBoolean(false)), new(new(routine.Id, Bit(accumulated, 2)), LiveScalar.FromBoolean(true))],
            out _, out error), error);
        runtime.Scan(TimeSpan.FromMilliseconds(10));
        Check(Read() is ["1000", "15", "-2147483648"], "ACC bit writes must compose without adding elapsed time on that scan.");
        runtime.Scan(TimeSpan.FromMilliseconds(10));
        Check(Read() is ["1000", "25", "-2147483648"], "Timing must resume on the following scan.");

        string?[]? Read() => runtime.ReadValues(new(routine.Id, [preset, accumulated, new(word.Id, [])]));
    }

    public static void TimerStartingValues()
    {
        foreach (var member in new[] { Catalog.TimerPresetId, Catalog.TimerAccumulatedId })
        {
            var project = LadderProject.Create();
            var routine = project.Routines.Single();
            var timer = Fixtures.AddTag(project, "Delay", Catalog.TimerId);
            var field = new OperandBinding(timer.Id, [new MemberStep(member)]);
            var sign = new List<ReferenceStep> { new MemberStep(member), new BitStep(31) };
            Check(TimerValues.WriteError(field.Steps, "-1") is not null &&
                TimerValues.WriteError(sign, "true") is not null && TimerValues.WriteError(sign, null, toggle: true) is not null,
                "Neither a scalar edit nor a bit edit may set a negative timer time.");
            Check(TimerValues.WriteError(field.Steps, "0") is null && TimerValues.WriteError(field.Steps, "2147483647") is null &&
                TimerValues.WriteError(sign, "false") is null && TimerValues.WriteError([new MemberStep(Catalog.CounterAccumulatedId)], "-1") is null,
                "Valid timer times and signed counter values must remain editable.");

            // An older file must still open for repair, but neither build may accept its invalid value.
            timer.Value.AtPath(field.Steps, create: true)!.Scalar = "-1";
            routine.Rungs.Single().Body.Elements.Add(Fixtures.WithOperands(project, routine, "TON", "Delay"));
            var saved = ProjectFile.Deserialize(ProjectFile.Serialize(project));
            var runtime = new SimulatorRuntime(null);
            Reject(() => BuildCenter.PrepareSimulatorDownload(saved), "must start at zero or greater");
            Reject(() => runtime.Download(Guid.Empty, saved), "must start at zero or greater");
            Check(runtime.Revision == Guid.Empty, "The rejected download must not change the active revision.");
            var target = BuildCenter.AddTarget(saved, "Nano", BuildSystem.NativeCode, BuildCenter.ArduinoNano);
            Reject(() => BuildCenter.PrepareNativeBuild(saved, target), "must start at zero or greater");
        }
    }

    public static void RetainAndCompare()
    {
        var project = LadderProject.Create();
        var routine = project.Routines.Single();
        routine.Rungs.Clear();
        var enabled = Fixtures.AddTag(project, "FanRunning", Catalog.Bool);
        var reset = Fixtures.AddTag(project, "ClearRuntime", Catalog.Bool);
        var timer = Fixtures.AddTag(project, "Runtime", Catalog.TimerId);
        var reading = Fixtures.AddTag(project, "Reading", Catalog.Dint, "20");
        var low = Fixtures.AddTag(project, "Low", Catalog.Dint, "20");
        var high = Fixtures.AddTag(project, "High", Catalog.Dint, "60");
        var inRange = Fixtures.AddTag(project, "InRange", Catalog.Bool);
        var preset = Field(Catalog.TimerPresetId);
        var accumulated = Field(Catalog.TimerAccumulatedId);
        var done = Field(Catalog.TimerDoneId);
        var timing = Field(Catalog.TimerTimingId);
        timer.Value.AtPath(preset.Steps, create: true)!.Scalar = "100";
        var rto = AddRung(project, routine, "FanRunning", "RTO", "Runtime");
        AddRung(project, routine, "ClearRuntime", "RES", "Runtime");
        routine.Rungs.Add(new() { Body = new() { Elements =
        [
            Fixtures.WithOperands(project, routine, "LIM", "Low", "Reading", "High"),
            Fixtures.WithOperands(project, routine, "OTE", "InRange")
        ] } });

        var runtime = new SimulatorRuntime(project);
        Check(runtime.Run(), "The RTO and LIM fixture should enter Run.");
        runtime.Scan(TimeSpan.Zero);
        ExpectRange(true);
        Set(reading, "60");
        ExpectRange(true);
        Set(reading, "61");
        ExpectRange(false);
        Set(low, "80");
        Set(reading, "80");
        ExpectRange(true);
        Set(reading, "60");
        ExpectRange(true);
        Set(reading, "70");
        ExpectRange(false);
        Set(high, "80");
        ExpectRange(false);
        Set(reading, "80");
        ExpectRange(true);

        Set(enabled, "true");
        runtime.Scan(TimeSpan.FromMilliseconds(40));
        Set(enabled, "false");
        runtime.Scan(TimeSpan.FromSeconds(1));
        Check(Read(accumulated, done, timing) is ["40", "false", "false"], "A false RTO rung should hold ACC and stop timing.");
        Set(enabled, "true");
        Check(Read(accumulated) is ["40"], "RTO must exclude elapsed time before re-enable.");
        runtime.Scan(TimeSpan.FromMilliseconds(60));
        Set(enabled, "false");
        Check(Read(accumulated, done) is ["100", "true"], "RTO should resume accumulating and hold its done bit.");
        Check(runtime.TryWriteTimer(rto.Id, preset: false, "125", out var error), error);
        runtime.Scan(TimeSpan.Zero);
        Check(Read(accumulated) is ["125"], "RTO should accept live ACC writes.");
        Set(reset, "true");
        Check(Read(preset, accumulated, done, timing) is ["100", "0", "false", "false"],
            "RES should clear TIMER state and preserve PRE.");

        OperandBinding Field(Guid field) => new(timer.Id, [new MemberStep(field)]);
        string?[]? Read(params OperandBinding[] bindings) => runtime.ReadValues(new(routine.Id, bindings));
        void ExpectRange(bool inside) =>
            Check(Read(new OperandBinding(inRange.Id, [])) is [var value] && value == (inside ? "true" : "false"),
                $"LIM should evaluate to {inside}.");
        void Set(Tag tag, string value)
        {
            Check(runtime.TryWriteValue(new(project.Revision, routine.Id, new(tag.Id, []), value), out var error), error);
            runtime.Scan(TimeSpan.Zero);
        }
    }

    private static Instruction AddRung(LadderProject project, Routine routine, string enable, string mnemonic, string instance)
    {
        var instruction = Fixtures.WithOperands(project, routine, mnemonic, instance);
        routine.Rungs.Add(new() { Body = new() { Elements =
        [
            Fixtures.WithOperands(project, routine, "XIC", enable),
            instruction
        ] } });
        return instruction;
    }
}
