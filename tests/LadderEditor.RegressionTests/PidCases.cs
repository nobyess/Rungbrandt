using System.Globalization;
using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class PidCases
{
    public static void SampledControl()
    {
        var project = LadderProject.Create();
        var routine = project.Routines.Single();
        var tick = Fixtures.AddTag(project, "Sample", Catalog.Bool);
        var pv = Fixtures.AddTag(project, "Measurement", Catalog.Real, "10");
        var sp = Fixtures.AddTag(project, "Setpoint", Catalog.Real, "12");
        var cv = Fixtures.AddTag(project, "Command", Catalog.Real);
        var loop = Fixtures.AddTag(project, "HeatingLoop", Catalog.PidLoopId);
        Configure(loop, Catalog.PidKpId, "2");
        Configure(loop, Catalog.PidKiId, "1");
        Configure(loop, Catalog.PidOutputMaxId, "8");
        Configure(loop, Catalog.PidReverseActingId, "1");
        Configure(loop, Catalog.PidAutoId, "1");
        var instruction = BindPid(project, routine);
        routine.Rungs.Single().Body.Elements.AddRange([Fixtures.WithOperands(project, routine, "XIC", tick.Name), instruction]);

        var runtime = new SimulatorRuntime(project);
        Check(runtime.Run(), "The PID fixture should enter Run.");
        Scan(false, 0);
        Expect(0, 0, 0);
        Scan(true, 80);
        Expect(4, 0, 2);
        Scan(true, 1500);
        Expect(4, 0, 2);
        Pulse(250);
        Expect(8, 4, 2);
        Pulse(500);
        Expect(8, 4, 2);
        Write(new(pv.Id, []), "11");
        Pulse(250);
        Expect(6.5f, 4.5f, 1);

        Write(Field(Catalog.PidAutoId), "0");
        Write(Field(Catalog.PidManualOutputId), "6");
        Scan(false, 300);
        Expect(6.5f, 4.5f, 1);
        Scan(true, 200);
        Expect(6, 4, 1);
        Write(Field(Catalog.PidAutoId), "1");
        Write(new(sp.Id, []), "13");
        Pulse(500);
        Expect(6, 2, 2);
        Pulse(500);
        Expect(8, 4, 2);

        Write(Field(Catalog.PidKiId), "0");
        Write(Field(Catalog.PidKdId), "2");
        Write(new(sp.Id, []), "12");
        Pulse(500);
        Expect(6, 4, 1);
        Write(new(pv.Id, []), "12");
        Pulse(500);
        Expect(2, 4, 0);

        Write(Field(Catalog.PidOutputMaxId), "-1");
        Scan(false, 500);
        Check(runtime.Status().Mode == SimulatorMode.Run, "PID should check limits on its next sampling edge.");
        Scan(true, 500);
        var fault = runtime.Status().Fault;
        Check(fault?.InstructionId == instruction.Id && fault.Message.Contains("OutputMin", StringComparison.Ordinal),
            "Reversed PID limits should fault on the exact PID instruction.");
        Expect(2, 4, 0);
        Check(runtime.ClearFault(), "The PID fault should be clearable.");
        Write(Field(Catalog.PidOutputMaxId), "8");
        Check(runtime.Run(), "The corrected loop should restart.");
        Scan(true, 100);
        Expect(0, 0, 0);

        var second = new Routine { Name = "Other", Rungs = [new() { Body = new() { Elements = [] } }] };
        project.Routines.Add(second);
        second.Rungs[0].Body.Elements.Add(BindPid(project, second));
        Check(ProjectRules.Diagnostics(project).Count(issue => issue.Message.Contains("its own PID_LOOP", StringComparison.Ordinal)) == 2,
            "The same PID_LOOP tag must be diagnosed in both routines.");
        Check(!TagReferences.TryBind(project, routine, "1.5", Catalog.Instruction(PidLoop.Name)!.Operands[1], out _, out _),
            "PID PV should require a REAL tag.");

        OperandBinding Field(Guid member) => new OperandBinding(loop.Id, []).WithMember(member);

        void Write(OperandBinding binding, string value) =>
            Check(runtime.TryWriteValue(new(project.Revision, routine.Id, binding, value), out var error), error);

        void Scan(bool sample, int elapsed)
        {
            Write(new(tick.Id, []), sample ? "1" : "0");
            runtime.Scan(TimeSpan.FromMilliseconds(elapsed));
        }

        void Pulse(int halfInterval)
        {
            Scan(false, halfInterval);
            Scan(true, halfInterval);
        }

        void Expect(float output, float integral, float error)
        {
            var references = new[] { new OperandBinding(cv.Id, []), Field(Catalog.PidIntegralId), Field(Catalog.PidErrorId) };
            var values = runtime.ReadValues(new(routine.Id, references))!;
            var actual = values.Select(value => float.Parse(value!, CultureInfo.InvariantCulture)).ToArray();
            Check(actual.SequenceEqual([output, integral, error]),
                $"Expected PID output, integral, and error {output}, {integral}, {error}, got {string.Join(", ", actual)}.");
        }
    }

    public static void TimerOrdering()
    {
        foreach (var timerFirst in new[] { true, false })
        {
            var project = LadderProject.Create();
            var routine = project.Routines.Single();
            routine.Rungs.Clear();
            Fixtures.AddTag(project, "Measurement", Catalog.Real, "1");
            Fixtures.AddTag(project, "Setpoint", Catalog.Real, "2");
            var cv = Fixtures.AddTag(project, "Command", Catalog.Real);
            var loop = Fixtures.AddTag(project, "HeatingLoop", Catalog.PidLoopId);
            var timer = Fixtures.AddTag(project, "Period", Catalog.TimerId);
            Configure(timer, Catalog.TimerPresetId, "1000");
            Configure(loop, Catalog.PidKpId, "3");
            Configure(loop, Catalog.PidOutputMaxId, "100");
            Configure(loop, Catalog.PidReverseActingId, "1");
            Configure(loop, Catalog.PidAutoId, "1");

            var producer = new Rung { Body = new() { Elements =
            [
                Fixtures.WithOperands(project, routine, "XIO", "Period.DN"),
                Fixtures.WithOperands(project, routine, "TON", "Period")
            ] } };
            var consumer = new Rung { Body = new() { Elements =
            [
                Fixtures.WithOperands(project, routine, "XIC", "Period.DN"),
                BindPid(project, routine)
            ] } };
            routine.Rungs.AddRange(timerFirst ? [producer, consumer] : [consumer, producer]);
            var runtime = new SimulatorRuntime(project);
            Check(runtime.Run(), "The timer-driven loop should enter Run.");
            runtime.Scan(TimeSpan.Zero);
            runtime.Scan(TimeSpan.FromMilliseconds(500));
            Check(Output() == "0", "The loop must wait for its timer.");
            runtime.Scan(TimeSpan.FromMilliseconds(500));
            Check(Output() == (timerFirst ? "3" : "0"), "Only a PID after the timer should see the done bit this scan.");
            runtime.Scan(TimeSpan.FromMilliseconds(50));
            Check(Output() == "3", "A PID above the timer should see the done bit on the following scan.");

            string? Output() => runtime.ReadValues(new(routine.Id, [new(cv.Id, [])]))?.Single();
        }
    }

    private static Instruction BindPid(LadderProject project, Routine routine) =>
        Fixtures.WithOperands(project, routine, PidLoop.Name, "HeatingLoop", "Measurement", "Setpoint", "Command");

    private static void Configure(Tag tag, Guid member, string value) =>
        tag.Value.AtPath([new MemberStep(member)], create: true)!.Scalar = value;
}
