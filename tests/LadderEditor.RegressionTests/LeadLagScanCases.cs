using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class LeadLagScanCases
{
    internal static void Run()
    {
        CyclicOrder();
        Staging();
        Rotation();
        Proof();
        Demand();
        OnlineSettings();
        OnlineRotation();
    }

    private static void CyclicOrder()
    {
        var b = new Bench(new(StartDelayMs: 0, ProofTimeMs: 0));
        // The group need not go idle to share the work. Each drop retires the oldest command.
        Request(0, 0);
        Request(1, 0, 0);
        Request(2, 0, 0, 1);
        Request(1, 1, 1);
        Request(2, 1, 1, 2);
        Request(1, 2, 2);
        Request(2, 2, 2, 0);
        Request(1, 0, 0);
        Request(0, 1);

        // Start 1 and 0 in one scan. A recovered unit joins at the back, even when
        // its index would put it ahead of an older unit in circular order.
        b.Write("Pumps[2].Ready", "0");
        Request(3, 1, 1, 0);
        b.Expect("Group.Insufficient", "true");
        b.Write("Pumps[2].Ready", "1");
        Request(3, 1, 1, 0, 2);
        b.Expect("Group.Insufficient", "false");
        b.Write("Group.Rotate", "1");
        Request(3, 2, 1, 0, 2);
        Request(2, 0, 0, 2);
        Request(1, 2, 2);
        Request(0, 0);

        void Request(int demand, int lead, params int[] commanded)
        {
            b.Write("Group.Demand", demand.ToString(System.Globalization.CultureInfo.InvariantCulture));
            b.Scan(0, lead, commanded);
        }
    }

    private static void Staging()
    {
        var b = new Bench(new(StartDelayMs: 100, StopDelayMs: 50, ProofTimeMs: 0));
        b.Write("Group.Demand", "4");
        b.Scan(500, 0, 0);
        b.Expect("Group.Insufficient", "true");
        b.Scan(99, 0, 0);
        b.Scan(1, 0, 0, 1);
        b.Scan(100, 0, 0, 1, 2);
        b.Write("Group.Demand", "1");
        b.Scan(0, 1, 1, 2);
        b.Expect("Group.Insufficient", "false");
        b.Scan(49, 1, 1, 2);
        b.Scan(1, 2, 2);
        b.Write("Group.Demand", "0");
        b.Scan(49, 2, 2);
        b.Scan(1, 0);
        b.Scan(10, 0);
        b.Write("Group.Demand", "2");
        b.Scan(0, 0, 0);
        b.Scan(100, 0, 0, 1);
        b.Write("Pumps[0].Ready", "0");
        b.Scan(1, 1, 1);
        b.Scan(99, 1, 1, 2);
        b.Write("Pumps[0].Ready", "1");
        b.Scan(100, 1, 1, 2);
        b.Write("Enable", "0");
        b.Scan(0, 0);
        b.Expect("Through", "false");
        b.Expect("Group.Satisfied", "true");
        b.Write("Enable", "1");
        b.Scan(0, 0, 0);
        b.Expect("Through", "true");
        b.Write("Group.Demand", "1");
        b.Write("Group.Rotate", "1");
        b.Scan(1, 1);
        b.Scan(98, 1);
        b.Scan(1, 1, 1);

        // A common start timestamp still has a deterministic FIFO order.
        b = new(new(StartDelayMs: 0, StopDelayMs: 50, ProofTimeMs: 0));
        b.Write("Group.Demand", "3");
        b.Scan(0, 0, 0, 1, 2);
        b.Write("Group.Demand", "1");
        b.Scan(0, 1, 1, 2);
        b.Scan(49, 1, 1, 2);
        b.Scan(1, 2, 2);
    }

    private static void Rotation()
    {
        var b = new Bench(new(LeadLagRotation.Manual, 0, 0, 0));
        b.Write("Group.Rotate", "1");
        b.Write("Group.Demand", "2");
        b.Scan(0, 0, 0, 1);
        b.Write("Group.Rotate", "0");
        b.Scan(0, 0, 0, 1);
        b.Write("Group.Rotate", "1");
        b.Scan(0, 1, 0, 1);
        b.Scan(0, 1, 0, 1);
        b.Write("Group.Rotate", "0");
        b.Write("Group.Demand", "1");
        b.Scan(0, 1, 1);
        b.Write("Group.Rotate", "1");
        b.Scan(0, 2, 2);
        b.Write("Group.Demand", "-1");
        b.Scan(0, 2);
        b.Write("Group.Demand", "1");
        b.Scan(0, 2, 2);

        b = new(new(LeadLagRotation.Runtime, 0, 0, 0));
        b.Write("Pumps[0].Feedback", "1");
        b.Scan(5000, 0);
        b.Scan(600, 0);
        b.Runtime.Stop();
        b.Expect("Group.LeadIndex", "-1");
        Check(b.Runtime.Run(), "LLC should restart.");
        b.Scan(5000, 0);
        b.Scan(400, 1);
        b.Expect("Pumps[0].Runtime", "1");
        b.Write("Group.Demand", "1");
        b.Write("Pumps[0].Feedback", "0");
        b.Write("Pumps[1].Feedback", "1");
        b.Scan(0, 1, 1);
        b.Scan(2000, 1, 1);
        b.Write("Group.Demand", "2");
        b.Scan(0, 1, 1, 2);
        b.Write("Group.Demand", "1");
        b.Scan(0, 2, 2);
        b.Expect("Group.Satisfied", "false");
        b.Write("Group.Demand", "0");
        b.Scan(0, 2);
        b.Runtime.Scan(TimeSpan.FromSeconds(int.MaxValue));
        b.Expect("Pumps[1].Runtime", "2147483647");

        b = new(new(LeadLagRotation.Runtime, 0, 0, 0));
        b.Write("Group.Demand", "3");
        b.Write("Pumps[0].Feedback", "1");
        b.Scan(0, 0, 0, 1, 2);
        b.Scan(1000, 0, 0, 1, 2);
        b.Write("Pumps[1].Feedback", "1");
        b.Scan(1000, 0, 0, 1, 2);
        // Runtime is 2, 1, 0 seconds. Shed the current lead and promote the least-used survivor.
        b.Write("Group.Demand", "2");
        b.Scan(0, 2, 1, 2);

        b = new(new(LeadLagRotation.Fixed, 0, 0, 0));
        b.Write("Pumps[0].Ready", "0");
        b.Write("Group.Demand", "1");
        b.Scan(0, 1, 1);
        b.Write("Pumps[0].Ready", "1");
        b.Write("Group.Rotate", "1");
        b.Scan(0, 1, 1);
        b.Write("Group.Demand", "0");
        b.Scan(0, 0);
    }

    private static void Proof()
    {
        var b = new Bench(new(StartDelayMs: 0, ProofTimeMs: 100));
        b.Write("Group.Demand", "1");
        b.Write("Pumps[2].Feedback", "1");
        b.Scan(0, 0, 0);
        b.Expect("Group.Running", "1");
        b.Expect("Group.Satisfied", "false");
        b.Scan(99, 0, 0);
        b.Scan(1, 1, 1);
        b.Expect("Group.Available", "2");
        b.Expect("Pumps[0].Failed", "true");
        b.Write("Pumps[1].Feedback", "1");
        b.Write("Pumps[2].Feedback", "0");
        b.Scan(1000, 1, 1);
        b.Expect("Group.Satisfied", "true");
        b.Write("Pumps[1].Feedback", "0");
        b.Scan(1000, 1, 1);
        b.Scan(100, 2, 2);
        b.Scan(100, -1);
        b.Expect("Group.Insufficient", "true");
        b.Write("Group.Reset", "1");
        b.Scan(0, 0, 0);
        b.Expect("Group.Available", "3");
        b.Expect("Pumps[1].Runtime", "1");
        b.Scan(100, 1, 1);
        b.Scan(10, 1, 1);
        b.Expect("Pumps[0].Failed", "true");
        b.Runtime.Stop();
        b.Expect("Pumps[1].Command", "false");
        Check(b.Runtime.Run(), "Restart should retain failures.");
        b.Scan(200, 2, 2);
        b.Expect("Pumps[0].Failed", "true");
        b.Write("Enable", "0");
        b.Scan(100, 1);
        b.Expect("Pumps[2].Failed", "false");

        // A proof failure drops the request immediately. The replacement still observes start spacing.
        b = new(new(StartDelayMs: 200, ProofTimeMs: 50));
        b.Write("Group.Demand", "1");
        b.Scan(0, 0, 0);
        b.Scan(50, 1);
        b.Expect("Group.Insufficient", "false");
        b.Expect("Group.Satisfied", "false");
        b.Scan(149, 1);
        b.Scan(1, 1, 1);
    }

    private static void Demand()
    {
        var b = new Bench(new(StartDelayMs: 0), "2147483647", 32);
        b.Scan(0, 0, Enumerable.Range(0, 32).ToArray());
        b.Expect("Group.Insufficient", "true");
        b.Expect("Group.Demand", "0");
        b = new(new(StartDelayMs: 0), "Requests[Index]");
        b.Write("Group.Demand", "3");
        b.Write("Requests[1]", "2");
        b.Scan(0, 0);
        b.Write("Index", "1");
        b.Scan(0, 0, 0, 1);
        b.Expect("Group.Demand", "3");
        b.Write("Index", "2");
        b.Write("Enable", "0");
        b.Scan(0, 2);
        b.Write("Enable", "1");
        b.Write("Index", "1");
        b.Scan(0, 2, 2, 0);
        b.Write("Index", "2");
        b.Runtime.Scan(TimeSpan.Zero);
        Check(b.Runtime.Status() is { Mode: SimulatorMode.Fault, Fault.Message: var error } &&
            error.Contains("index", StringComparison.OrdinalIgnoreCase), "Invalid powered Demand index should fault.");
        b.Expect("Pumps[0].Command", "false");
        b.Expect("Pumps[2].Lead", "false");
    }

    private static void OnlineSettings()
    {
        var b = new Bench(new(StartDelayMs: 1000, ProofTimeMs: 1200));
        var runtime = b.Runtime;
        var routine = b.Project.Routines.Single();
        var rung = routine.Rungs.Single();
        var settings = b.Instruction.LeadLag!;
        var command = b.Tags["Pumps[0].Command"];
        Check(!runtime.TryWriteValues(runtime.Revision, [new(command, LiveScalar.FromBoolean(true))], out _, out _) &&
            !runtime.TryWriteValue(new(runtime.Revision, routine.Id, command.Binding, null, Toggle: true), out _) &&
            !runtime.Tags.Single(watch => watch.Name == "Group.LeadIndex").Writable,
            "Controller and unit status must reject live writes.");
        b.Write("Group.Demand", "2");
        b.Scan(0, 0, 0);
        b.Scan(900, 0, 0);
        var unrelated = new OnlineTagCreation(runtime.Revision, Guid.NewGuid(), null, Guid.NewGuid(), "Other", new(Catalog.Bool));
        b.Write("Pumps[1].Feedback", "true");
        Check(runtime.ChangeProgram(unrelated, apply: true) is null, "Unrelated edit should apply.");
        b.Scan(100, 0, 0, 1);
        b.Expect("Group.Running", "1");
        var edit = new OnlineRungChange(runtime.Revision, Guid.NewGuid(), routine.Id, rung.Id, null, rung);
        b.Instruction.LeadLag = settings with { StartDelayMs = 0 };
        Check(runtime.ChangeProgram(edit, apply: false) is null, "Verify should accept legal LLC settings.");
        b.Instruction.LeadLag = settings with { StopDelayMs = -1 };
        Reject(() => runtime.ChangeProgram(edit, apply: true), "LLC");
        b.Instruction.LeadLag = settings with { StartDelayMs = 0 };
        Check(runtime.ChangeProgram(edit, apply: true) is null && runtime.ChangeProgram(edit, apply: true) is not null,
            "Apply should recheck the active revision.");
        b.Scan(200, 1, 1, 2);
        b.Expect("Pumps[0].Failed", "true");
        runtime.Checkpoint();
        b.Expect("Pumps[1].Command", "true");
        var removed = new OnlineRungChange(runtime.Revision, Guid.NewGuid(), routine.Id, rung.Id, null, null);
        Check(runtime.ChangeProgram(removed, apply: true) is null, "Removing LLC should release its array.");
        b.Expect("Pumps[1].Command", "false");
        b.Expect("Pumps[1].Lead", "false");
        b.Expect("Group.LeadIndex", "-1");
        var saved = ProjectFile.Deserialize(b.Persisted!);
        Check(TagReferences.ReadScalarValue(saved, saved.Routines.Single(), b.Tags["Pumps[1].Command"].Binding) == "false",
            "Released command must also be cleared in the persisted project.");
    }

    private static void OnlineRotation()
    {
        var b = new Bench(new(LeadLagRotation.Fixed, 100, 80, 0));
        b.Write("Pumps[1].Ready", "0");
        b.Write("Group.Demand", "3");
        b.Scan(0, 0, 0);
        b.Scan(100, 0, 0, 2);
        b.Write("Pumps[1].Ready", "1");
        b.Scan(100, 0, 0, 2, 1);
        // Entering Cyclic must retain the actual 0, 2, 1 command history.
        Apply(LeadLagRotation.Cyclic);
        b.Write("Group.Demand", "1");
        b.Scan(0, 2, 2, 1);
        b.Scan(79, 2, 2, 1);
        Apply(LeadLagRotation.Manual);
        b.Scan(0, 2, 2, 1);
        b.Scan(1, 2, 2);
        Apply(LeadLagRotation.Cyclic);
        b.Write("Group.Demand", "2");
        b.Scan(19, 2, 2);
        b.Scan(1, 2, 2, 0);

        void Apply(LeadLagRotation rotation)
        {
            var routine = b.Project.Routines.Single();
            var rung = routine.Rungs.Single();
            b.Instruction.LeadLag = b.Instruction.LeadLag! with { Rotation = rotation };
            var edit = new OnlineRungChange(b.Runtime.Revision, Guid.NewGuid(), routine.Id, rung.Id, null, rung);
            Check(b.Runtime.ChangeProgram(edit, apply: false) is null && b.Runtime.ChangeProgram(edit, apply: true) is null,
                $"LLC should verify and apply a switch to {rotation}.");
        }
    }

    private sealed class Bench
    {
        public LadderProject Project { get; } = LadderProject.Create();
        public SimulatorRuntime Runtime { get; }
        public Instruction Instruction { get; }
        public Dictionary<string, LiveReference> Tags { get; }
        public string? Persisted { get; private set; }
        private readonly int _count;

        public Bench(LeadLagSettings settings, string? demand = null, int count = 3)
        {
            _count = count;
            var routine = Project.Routines.Single();
            Fixtures.AddTag(Project, "Group", Catalog.LeadLagId);
            Fixtures.AddTag(Project, "Pumps", Catalog.LeadLagUnitId).Type = new(Catalog.LeadLagUnitId, count);
            Fixtures.AddTag(Project, "Enable", Catalog.Bool, "true");
            Fixtures.AddTag(Project, "Through", Catalog.Bool);
            Fixtures.AddTag(Project, "Index", Catalog.Dint);
            Fixtures.AddTag(Project, "Requests", Catalog.Dint).Type = new(Catalog.Dint, 2);
            Instruction = Fixtures.WithOperands(Project, routine, LeadLag.Name, demand is null ?
                ["Group", "Pumps"] : ["Group", "Pumps", demand]);
            Instruction.LeadLag = settings;
            routine.Rungs.Single().Body.Elements.AddRange([
                Fixtures.WithOperands(Project, routine, "XIC", "Enable"), Instruction,
                Fixtures.WithOperands(Project, routine, "OTE", "Through")
            ]);
            Runtime = new(Project, text => Persisted = text, enableOnlineProgramChanges: true);
            Tags = Runtime.CreatePublication(_ => true).Tags.ToDictionary(tag => tag.Path["Global.".Length..], tag => tag.Reference);
            for (var i = 0; i < count; ++i) Write($"Pumps[{i}].Ready", "1");
            Check(Runtime.Run(), "LLC should enter Run.");
        }

        public void Write(string name, string value) =>
            Check(Runtime.TryWriteValue(new(Runtime.Revision, Guid.Empty, Tags[name].Binding, value), out var error), error);

        public void Expect(string name, string expected)
        {
            var actual = Runtime.ReadLive([Tags[name]]).Values.Single()?.ToString();
            Check(expected == actual, $"After scan {Runtime.Status().Scans}, {name} should be {expected}, got {actual}.");
        }

        public void Scan(int ms, int lead, params int[] commanded)
        {
            Runtime.Scan(TimeSpan.FromMilliseconds(ms));
            var status = Runtime.Status();
            Check(status.Mode == SimulatorMode.Run, status.Fault?.Message ?? "Expected LLC in Run.");
            Expect("Group.LeadIndex", lead.ToString(System.Globalization.CultureInfo.InvariantCulture));
            for (var i = 0; i < _count; i++)
            {
                Expect($"Pumps[{i}].Lead", i == lead ? "true" : "false");
                Expect($"Pumps[{i}].Command", commanded.Contains(i) ? "true" : "false");
            }
        }
    }
}
