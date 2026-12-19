using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class ExampleCases
{
    internal static void TrafficLight()
    {
        var runtime = Start("Traffic Light Sequencer", out _);
        LightAfter(0, "Green");
        LightAfter(3999, "Green");
        LightAfter(1, "Amber");
        LightAfter(1999, "Amber");
        LightAfter(1, "Red");
        LightAfter(4000, "Red");
        LightAfter(1, "Green");

        void LightAfter(int milliseconds, string expected)
        {
            runtime.Scan(TimeSpan.FromMilliseconds(milliseconds));
            var lights = new[] { "Green", "Amber", "Red" };
            Check(lights.Where(light => Read(runtime, "Output." + light) == "true").SequenceEqual([expected]),
                $"Only {expected} should be on at {Read(runtime, "Cycle.ACC")} ms.");
        }
    }

    internal static void CarWash()
    {
        var runtime = Start("Car Wash Sequencer", out var project);
        var controls = project.Routines.Single().Rungs.SelectMany(rung => rung.Body.Elements).OfType<Instruction>()
            .Where(instruction => instruction.Definition is "BTN" or "SW")
            .ToDictionary(instruction => project.GlobalTags.Single(tag => tag.Id == instruction.Operands["Tag"].TagId).Name);
        string[] stages = ["Ready", "Pre_Rinse", "Foam", "Rinse", "Dry", "Complete"];
        Stage(1);
        for (var position = 2; position <= stages.Length; position++) Press("Next", position);
        Press("Next", 6);
        Press("Back", 5);
        Check(runtime.TryToggle(controls["Enable"].Id, out var error), error);
        Press("Next", 5);
        Press("Reset", 1);

        void Press(string button, int position)
        {
            var lease = Guid.NewGuid();
            foreach (var held in new[] { true, true, false })
            {
                Check(runtime.SetMomentaryButton(runtime.Revision, controls[button].Id, lease, held) is null,
                    $"Could not operate {button}.");
                runtime.Scan(TimeSpan.FromMilliseconds(10));
                Stage(position);
            }
        }

        void Stage(int position) =>
            Check(Read(runtime, "Wash.POS") == position.ToString() &&
                stages.Where(stage => Read(runtime, stage) == "true").SequenceEqual([stages[position - 1]]),
                $"Only {stages[position - 1]} should be lit at position {position}.");
    }

    internal static void LeadLagPumps()
    {
        var runtime = Start("Lead Lag Pumps", out var project);
        var values = runtime.CreatePublication(_ => true).Tags.ToDictionary(t => t.Path, t => t.Reference);
        string? Live(string name) => runtime.ReadLive([values["Global." + name]]).Values.Single()?.ToString();
        var controls = project.Routines.Single().Rungs.SelectMany(rung => rung.Body.Elements).OfType<Instruction>()
            .Where(i => i.Definition is "SW" or "BTN")
            .ToDictionary(i => project.GlobalTags.Single(tag => tag.Id == i.Operands["Tag"].TagId).Name);
        void Scan(int ms = 10) => runtime.Scan(TimeSpan.FromMilliseconds(ms));
        void Toggle(string tag) => Check(runtime.TryToggle(controls[tag].Id, out var error), error);
        var demand = runtime.Tags.Single(t => t.Name == "Group.Demand").Handle;
        void Request(string count) => Check(runtime.TryWrite(demand, count, out var error), error);
        void Press(string tag)
        {
            var lease = Guid.NewGuid();
            foreach (var held in new[] { true, true, false, false })
            {
                Check(runtime.SetMomentaryButton(runtime.Revision, controls[tag].Id, lease, held) is null, tag);
                Scan();
            }
        }
        Check(Live("Pumps[0].Command") == "true", "Pump 0 should lead at startup.");
        Request("2");
        Scan(1000);
        Scan();
        Check(Live("Group.Satisfied") == "true" && Live("Group.Running") == "2", "Two pumps should run.");
        Toggle("Proof_0");
        Scan();
        Scan();
        Scan(2000);
        Scan();
        Check(Live("Pumps[0].Failed") == "true" && Live("Pumps[2].Command") == "true" &&
              Live("Group.Satisfied") == "true", "Pump 2 should replace pump 0 on loss of proof.");
        Toggle("Proof_0");
        Press("Reset_Failures");
        Check(Live("Group.Available") == "3" && Live("Group.LeadIndex") == "1",
            "Clearing the fault should preserve the lead.");
        Press("Advance");
        Check(Live("Group.LeadIndex") == "2", "Advance should promote the running lag pump.");
        Request("1");
        Scan();
        Check(Live("Pumps[1].Command") == "false" && Live("Pumps[2].Command") == "true",
            "The oldest running pump should stop first.");
        Request("2");
        Scan(1000);
        Scan();
        Check(Live("Pumps[0].Command") == "true" && Live("Group.Satisfied") == "true",
            "Pump 0 should rejoin after pump 2 without cycling Enable.");
        Toggle("Enable");
        Scan();
        Check(Live("Group.LeadIndex") == "1", "The next cycle should start after the last pump started.");
    }

    internal static void RoomControls()
    {
        var runtime = Start("Room Controls", out _);
        Check(Read(runtime, "Warmest") == "76" && Read(runtime, "Coolest") == "70" &&
            Read(runtime, "Cooling") == "true", "Room B should call for cooling at startup.");

        Set("RoomB", "74");
        Check(Read(runtime, "Cooling") == "true", "Cooling should stay on as Room B falls to 74.");
        Set("RoomB", "72");
        Check(Read(runtime, "Cooling") == "false", "Cooling should turn off at 72.");
        Set("RoomB", "74");
        Check(Read(runtime, "Cooling") == "false", "Cooling should stay off as Room B rises to 74.");
        Set("RoomB", "68");
        Check(Read(runtime, "Coolest") == "68" && Read(runtime, "Warmest") == "70",
            "MIN and MAX should follow the rooms when their temperatures cross.");
        Set("RoomA", "75");
        Check(Read(runtime, "Cooling") == "true", "Room A should also start cooling at 75.");

        foreach (var (request, speed) in new[] { ("10", "20"), ("60", "60"), ("95", "80") })
        {
            Set("Request", request);
            Check(Read(runtime, "FanSpeed") == speed, $"A request of {request} should give a fan speed of {speed}.");
        }

        void Set(string name, string value)
        {
            Check(runtime.TryWrite(runtime.Tags.Single(t => t.Name == name).Handle, value, out var error), error);
            runtime.Scan(TimeSpan.FromMilliseconds(10));
        }
    }

    internal static void BatchCounter()
    {
        var runtime = Start("Batch Counter", out var project);
        var controls = project.Routines.Single().Rungs.SelectMany(rung => rung.Body.Elements).OfType<Instruction>();
        var sensor = controls.Single(i => i.Definition == "SW");
        var reset = controls.Single(i => i.Definition == "BTN");
        for (var part = 1; part <= 4; part++)
        {
            Toggle();
            runtime.Scan(TimeSpan.FromMilliseconds(10));
            Check(Read(runtime, "Parts.ACC") == Math.Min(part, 3).ToString() &&
                Read(runtime, "Batch_Complete") == (part >= 3 ? "true" : "false"),
                $"The batch should count each rising edge and stop at three. Part {part} failed.");
            if (part < 4) Toggle();
        }

        var lease = Guid.NewGuid();
        Check(runtime.SetMomentaryButton(runtime.Revision, reset.Id, lease, true) is null, "Reset press failed.");
        runtime.Scan(TimeSpan.FromMilliseconds(10));
        Check(runtime.SetMomentaryButton(runtime.Revision, reset.Id, lease, false) is null, "Reset release failed.");
        runtime.Scan(TimeSpan.FromMilliseconds(10));
        Check(Read(runtime, "Parts.ACC") == "0" && Read(runtime, "Batch_Complete") == "false" &&
            Read(runtime, "Part_Sensor") == "false", "Reset should clear the count, completion light and sensor.");
        Toggle();
        Check(Read(runtime, "Parts.ACC") == "1", "The next part should start a new batch.");

        void Toggle()
        {
            Check(runtime.TryToggle(sensor.Id, out var error), error);
            runtime.Scan(TimeSpan.FromMilliseconds(10));
        }
    }

    internal static void BatchCounterBypass()
    {
        var project = BuiltInExamples.Load("Batch Counter");
        var elements = project.Routines.Single().Rungs[0].Body.Elements;
        var sensor = (Instruction)elements[0];
        elements[0] = Fixtures.Bypass(sensor);
        Check(!ProjectRules.Diagnostics(project).Any(), "A wire across Part_Sensor should be valid.");

        var build = BuildCenter.PrepareSimulatorDownload(project);
        var runtime = new SimulatorRuntime(ProjectFile.Deserialize(System.Text.Encoding.UTF8.GetString(build.Payload)));
        Check(runtime.Run(), "The bypassed batch counter should run.");
        runtime.Scan(TimeSpan.Zero);
        Check(Read(runtime, "Part_Sensor") == "false" && Read(runtime, "Parts.CU") == "true",
            "The lower wire should energize CTU even with the switch off.");
        Check(runtime.TryToggle(sensor.Id, out var error), error);
        runtime.Scan(TimeSpan.FromMilliseconds(20));
        Check(Read(runtime, "Part_Sensor") == "true" && Read(runtime, "Parts.ACC") == "0",
            "A switch in parallel with an energized wire cannot create a rising edge.");
    }

    internal static void SupplyFan()
    {
        var runtime = Start("Supply Fan", out _);
        Set("Fan_Request", "true");
        runtime.Scan(TimeSpan.FromMilliseconds(4999));
        Check(Read(runtime, "Output.Fan_Command") == "true" && Read(runtime, "Fan_Proof_Alarm") == "false",
            "The command should stay on while the proof timer runs.");
        runtime.Scan(TimeSpan.FromMilliseconds(1));
        Check(Read(runtime, "Fan_Proof_Alarm") == "true", "Missing feedback should trigger the alarm at five seconds.");
        Set("Input.Fan_Proven", "true");
        Check(Read(runtime, "Fan_Proof_Alarm") == "false", "Feedback should clear the alarm.");
        Set("Fan_Request", "false");
        Check(Read(runtime, "Output.Fan_Command") == "false", "Removing the request should stop the fan.");

        void Set(string name, string value)
        {
            Check(runtime.TryWrite(runtime.Tags.Single(t => t.Name == name).Handle, value, out var error), error);
            runtime.Scan(TimeSpan.FromMilliseconds(10));
        }
    }

    private static SimulatorRuntime Start(string name, out LadderProject project)
    {
        Check(BuiltInExamples.All.Any(item => item.Name == name), $"{name} is missing from the Examples menu.");
        var copy = BuiltInExamples.Load(name);
        copy.Routines.Clear();
        project = BuiltInExamples.Load(name);
        Check(project.Name == name && project.Routines.Count > 0, $"{name} should open as an independent copy.");
        Check(BuildCenter.ActiveTarget(project) is { System: BuildSystem.VmAdvanced, Board: null } && project.Target is null,
            $"{name} should open on the simulator.");
        Check(!ProjectRules.Diagnostics(project).Any(), $"{name} should open without errors or warnings.");
        var runtime = new SimulatorRuntime(null);
        Check(runtime.Download(Guid.Empty, project) is null && runtime.Run(), $"{name} should download and run.");
        runtime.Scan(TimeSpan.Zero);
        return runtime;
    }

    private static string Read(SimulatorRuntime runtime, string name)
    {
        var snapshot = runtime.Snapshot();
        Check(snapshot.Mode == SimulatorMode.Run, snapshot.Fault?.Message ?? "The simulator stopped.");
        return snapshot.Values[runtime.Tags.Single(t => t.Name == name).Handle];
    }
}
