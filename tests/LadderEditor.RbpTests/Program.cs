using System.Formats.Cbor;
using System.Net;
using LadderEditor.Core;
using LadderEditor.Rbp;
using RbpMonitor = global::Rbp.Client.RbpMonitor;
using RbpMonitorException = global::Rbp.Client.RbpMonitorException;
using static LadderEditor.RbpTests.Peer;

namespace LadderEditor.RbpTests;

internal static partial class Program
{
    private static readonly Guid ProjectId = new("10111213-1415-1617-1819-1a1b1c1d1e1f");
    private static readonly Guid RequestId = new("22222222-2222-2222-2222-222222222222");
    // Section 5's independent example of a stable, network-byte-order leaf key.
    private static readonly byte[] Key = Convert.FromHexString("F048DF54BFE3F8D9381E086954ED5931");

    private static async Task Main()
    {
        CatalogCases.Run();
        EmptyController();
        DirectoryAndLiveReads();
        BatchLimits();
        WatchGroups();
        WatchQuality();
        Redownload();
        BadRequests();
        await Task.WhenAll(MonitorReconnect("project"), MonitorReconnect("key"), MonitorReconnect("type"), MonitorOverflow());
        Console.WriteLine("PASS RBP catalog, loopback discovery, read-only live values, watch groups, deadbands, retries and rebinding");
    }

    internal static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static LadderProject Fixture()
    {
        var project = new LadderProject { Id = ProjectId };
        var request = new Tag { Name = "Request", Type = new(Catalog.Bool), Id = RequestId };
        var running = new Tag { Name = "Running", Type = new(Catalog.Bool) };
        project.GlobalTags.AddRange([request, running,
            new Tag { Name = "Speed", Type = new(Catalog.Real), Value = new() { Scalar = "1" } },
            new Tag { Name = "Hidden", Type = new(Catalog.Dint) }]);
        var rung = new Rung();
        rung.Body.Elements.Add(new Instruction { Definition = "XIC", Operands = { ["Tag"] = new(request.Id, []) } });
        rung.Body.Elements.Add(new Instruction { Definition = "OTE", Operands = { ["Tag"] = new(running.Id, []) } });
        project.Routines.Add(new Routine { Rungs = [rung] });
        return project;
    }

    private static void EmptyController()
    {
        var runtime = new SimulatorRuntime(null);
        using var server = new RbpServer(runtime, 0, _ => false);
        Check(IPAddress.IsLoopback(server.Endpoint.Address), "The test listener must stay on loopback.");
        using var peer = new Peer(server.Endpoint, null);
        peer.Call(3, [null, 1], result: 14);
        peer.Call(7, [0, Array.Empty<object>()], result: 14);
        peer.Call(8, [0], result: 14);
        var status = new CborReader(peer.Call(2, []));
        Check(status.ReadStartArray() == 4 && status.ReadInt32() == 0 && status.ReadUInt32() == 0,
            "STATUS should work in Stop with no project.");
    }

    private static void DirectoryAndLiveReads()
    {
        var runtime = new SimulatorRuntime(Fixture());
        Observe(runtime);
        Check(runtime.Status().Mode == SimulatorMode.Run, "Removing all RBP clients must leave the program running.");
    }

    private static void Observe(SimulatorRuntime runtime)
    {
        using var server = new RbpServer(runtime, 0, path => path != "Global.Hidden");
        using var first = new Peer(server.Endpoint, ProjectId);
        using var second = new Peer(server.Endpoint, ProjectId);
        Check(!first.Session.SequenceEqual(second.Session) && first.CatalogId == second.CatalogId,
            "Two observers should share a directory, never a session.");
        var request = new object[] { 0, Key, "Global.Request", 0, 1 };
        Check(first.Call(3, [null, 1]).SequenceEqual(Encode(true, new object[] { request })), "Wrong first page.");
        var page = new CborReader(first.Call(3, [0, 100]));
        Check(page.ReadStartArray() == 2 && !page.ReadBoolean() && page.ReadStartArray() == 2,
            "The final page should exclude hidden slots.");
        Check(first.Call(4, ["global.REQUEST"]).SequenceEqual(Encode(request)), "Case-insensitive resolution failed.");
        first.Call(4, ["Global.Hidden"], result: 6);
        Check(first.Call(5, [0, 3], result: 6) is [1], "Hidden slots must fail at their batch index.");
        first.Call(6, [new object[] { 0, 0, true }], result: 1);
        Check(runtime.Run(), "Could not start fixture.");
        runtime.Scan(TimeSpan.FromMilliseconds(20));
        var prior = first.Call(5, [0, 1, 2]);
        Check(prior.SequenceEqual(Convert.FromHexString("830101838200F48200F48200FA3F800000")),
            "Expected Run, scan 1, two false values and binary32 REAL 1.0. A refused WRITE must have no effect.");
        Check(runtime.TryWriteValue(new(runtime.Revision, Guid.Empty, new(RequestId, []), "true"), out var error), error);
        runtime.Scan(TimeSpan.FromMilliseconds(20));
        Check(first.Call(5, [0, 1, 2], repeat: true).SequenceEqual(prior), "A retry must return the original snapshot.");
        Check(second.Call(5, [0, 1]).SequenceEqual(Convert.FromHexString("830102828200F58200F5")),
            "The second observer should see both the live request and the coil after scan 2.");
        first.Call(2, [], result: 5, repeat: true);
        first.Call(2, [], result: 3); // A transaction conflict must retire this session only.
        var diagnostics = new CborReader(second.Call(9, []));
        Check(diagnostics.ReadStartArray() == 9, "Missing diagnostics.");
        var timing = runtime.ScanDiagnostics();
        Check(diagnostics.ReadUInt32() <= runtime.UptimeMs && diagnostics.ReadUInt32() == timing.PeakScanUs,
            "RBP should report actual simulator uptime and scan timing.");
        diagnostics.ReadNull();
        Check(diagnostics.ReadUInt32() == timing.Overruns, "Expected simulator overrun count.");
        for (var i = 4; i < 7; i++) diagnostics.SkipValue();
        Check(diagnostics.ReadUInt32() >= 3, "Expected handshake and READ duplicates.");
    }

    private static void BatchLimits()
    {
        var project = Fixture();
        project.GlobalTags.Add(new Tag { Name = "Samples", Type = new(Catalog.Scalars.Single(s => s.Name == "LREAL").Id, 129) });
        var runtime = new SimulatorRuntime(project);
        using var server = new RbpServer(runtime, 0, path => path.StartsWith("Global.Samples[", StringComparison.Ordinal));
        using var peer = new Peer(server.Endpoint, ProjectId);
        var first = new CborReader(peer.Call(3, [null, 65535]));
        Check(first.ReadStartArray() == 2 && first.ReadBoolean(), "BROWSE must split oversized pages.");
        int count = first.ReadStartArray()!.Value;
        var next = new CborReader(peer.Call(3, [count - 1, 65535]));
        Check(count > 0 && next.ReadStartArray() == 2 && !next.ReadBoolean() && next.ReadStartArray() == 129 - count &&
            next.ReadStartArray() == 5 && next.ReadInt32() == count, "No skipped or duplicated slots across pages.");

        object[] slots = Enumerable.Range(0, 129).Cast<object>().ToArray();
        peer.Call(5, slots, result: 10);
        var snapshot = new CborReader(peer.Call(5, slots[..128]));
        Check(snapshot.ReadStartArray() == 3 && snapshot.ReadInt32() == 0 && snapshot.ReadInt32() == 0 &&
            snapshot.ReadStartArray() == 128 && snapshot.ReadStartArray() == 2 && snapshot.ReadInt32() == 0 &&
            snapshot.PeekState() == CborReaderState.DoublePrecisionFloat && snapshot.ReadDouble() == 0,
            "A maximum-size read should include fixed-width binary64 values.");
        WatchLimits(runtime, peer, project.GlobalTags.Last().Id);
    }

    private static void Redownload()
    {
        var project = Fixture();
        var runtime = new SimulatorRuntime(project);
        using var server = new RbpServer(runtime, 0, _ => true);
        using var old = new Peer(server.Endpoint, ProjectId);
        old.Call(5, [0]);
        Check(runtime.Download(runtime.Revision, project) is null, "Same-program download failed.");
        old.Call(5, [0], result: 3, repeat: true); // No stale cached reply, even for a byte-identical program.
        using var before = new Peer(server.Endpoint, ProjectId);
        before.Call(7, [0, new object[] { Item(0) }]);
        before.Call(8, [0]);
        project.GlobalTags[0].Name = "Renamed";
        (project.GlobalTags[0], project.GlobalTags[1]) = (project.GlobalTags[1], project.GlobalTags[0]);
        Check(runtime.Download(runtime.Revision, project) is null, "Reordered download failed.");
        before.Call(8, [0], result: 3, repeat: true); // No replay of the old watch after its slot changed.
        using var after = new Peer(server.Endpoint, ProjectId);
        after.Call(8, [0], result: 12);
        Check(before.CatalogId != after.CatalogId && after.Call(4, [Key]).SequenceEqual(Encode(1, Key, "Global.Renamed", 0, 1)),
            "Resolve the original identity to its new name and slot.");
        after.Call(4, ["Global.Request"], result: 6);
    }

    // Drive the same monitor as Explorer (full directory) and the CLI (selected paths).
    private static async Task MonitorReconnect(string incompatibleChange)
    {
        var project = Fixture();
        var runtime = new SimulatorRuntime(project);
        using var server = new RbpServer(runtime, 0, _ => true);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        string[] paths = incompatibleChange == "project" ? ["Global.Request"] : [];
        var monitor = RbpMonitor.WatchAsync(server.Endpoint.Port, paths, stop.Token);
        await using var updates = monitor.GetAsyncEnumerator();
        Check(await updates.MoveNextAsync() && updates.Current.Directory?[0] is { Slot: 0, Path: "Global.Request" },
            "Initial monitor directory missing.");
        var first = updates.Current.Directory![0];
        Check(await updates.MoveNextAsync() && updates.Current.Batch is { Changes: null } snapshot &&
            snapshot.Samples[0].Value is false,
            "Initial BOOL sample missing.");
        var baseline = updates.Current.Batch!.Samples;
        Check(await updates.MoveNextAsync() && updates.Current.Batch is { Changes: [] } idle &&
            idle.Samples.SequenceEqual(baseline), "A quiet watch must return a confirmed, unchanged baseline.");

        project.GlobalTags[0].Name = "Renamed";
        project.GlobalTags[0].Value.Scalar = "true";
        project.GlobalTags.Reverse();
        Check(runtime.Download(runtime.Revision, project) is null, "Monitor test download failed.");
        Check(await updates.MoveNextAsync() && updates.Current.OfflineReason != null && updates.Current.Batch == null,
            "A replaced session must mark values stale before reconnect.");
        Check(await updates.MoveNextAsync() && updates.Current.Reconnects == 1 &&
            updates.Current.Directory!.Single(t => t.Key == first.Key) is { Slot: 3, Path: "Global.Renamed" },
            "A stable tag key did not follow a rename and slot move.");
        Check(await updates.MoveNextAsync() && updates.Current.Batch is { Changes: null } replacement &&
            replacement.Samples.Single(s => s.Tag.Key == first.Key).Value is true,
            "Read from the wrong slot after reconnect.");

        if (incompatibleChange == "project")
            project = new LadderProject { GlobalTags = project.GlobalTags, Routines = project.Routines };
        else if (incompatibleChange == "key")
            project.GlobalTags[0] = new Tag { Name = "Hidden", Type = new(Catalog.Dint) };
        else
            project.GlobalTags[0].Type = new(Catalog.Real);
        Check(runtime.Download(runtime.Revision, project) is null, "Could not download incompatible directory.");
        Check(await updates.MoveNextAsync() && updates.Current.OfflineReason != null, "No monitor loss event.");
        try { await updates.MoveNextAsync(); }
        catch (RbpMonitorException error) when (error.InnerException is InvalidDataException) { return; }
        throw new InvalidOperationException($"A changed {incompatibleChange} must stop automatic rebinding.");
    }

    private static void BadRequests()
    {
        using var server = new RbpServer(new SimulatorRuntime(Fixture()), 0, _ => true);
        using var bad = new Peer(server.Endpoint, ProjectId);
        bad.InvalidArguments();
        bad.Call(5, [0, 0], result: 2);
        bad.Call(99, [], result: 1);
        bad.Call(7, [0, Array.Empty<object>()]);
        bad.Call(8, [0], result: 12);
        bad.CorruptCrc();
        using var next = new Peer(server.Endpoint, ProjectId);
        next.Call(2, []);
    }
}
