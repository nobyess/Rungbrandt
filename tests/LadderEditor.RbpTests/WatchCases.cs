using LadderEditor.Core;
using LadderEditor.Rbp;
using RbpMonitor = global::Rbp.Client.RbpMonitor;
using static LadderEditor.RbpTests.Peer;

namespace LadderEditor.RbpTests;

internal static partial class Program
{
    private static object?[] Item(int slot, object? deadband = null) => [slot, deadband];
    private static byte[] Stopped(params object?[][] samples) => Encode(0, 0, samples);

    private static void WatchGroups()
    {
        var project = Fixture();
        project.GlobalTags.Add(new Tag { Name = "Level", Type = new(Catalog.Scalars.Single(s => s.Name == "LREAL").Id) });
        var runtime = new SimulatorRuntime(project);
        using var server = new RbpServer(runtime, 0, _ => true);
        using var peer = new Peer(server.Endpoint, ProjectId);
        using var other = new Peer(server.Endpoint, ProjectId);
        object[] items = [Item(2, 0.5f), Item(0), Item(4, 0.25d)];
        var initial = peer.Call(7, [0, items]);
        Check(initial.SequenceEqual(Stopped([0, 1f], [0, false], [0, 0d])), "WATCH lost order or floating widths.");
        other.Call(8, [0], result: 12);
        other.Call(7, [0, new object[] { Item(2) }]);
        Write(2, "1.25");
        Write(0, "true");
        Check(peer.Call(7, [0, items], repeat: true).SequenceEqual(initial), "Duplicated WATCH advanced its baseline.");
        var delta = peer.Call(8, [0]);
        Check(delta.SequenceEqual(Stopped([1, 0, true])), "CHANGES should use the group position and suppress small movement.");
        Check(other.Call(8, [0]).SequenceEqual(Stopped([0, 0, 1.25f])), "Two sessions shared a baseline or a deadband.");
        Write(2, "1.5");
        Write(4, "-0.25");
        Check(peer.Call(8, [0], repeat: true).SequenceEqual(delta), "Lost CHANGES reply was not replayed exactly.");
        Check(peer.Call(8, [0]).SequenceEqual(Stopped([0, 0, 1.5f], [2, 0, -0.25d])),
            "Expected accumulated movement at the exact deadband in ascending position order.");
        Check(peer.Call(8, [0]).SequenceEqual(Stopped()), "An unchanged group should be confirmed with an empty list.");

        // An invalid replacement or a malformed clear cannot discard an existing subscription.
        Write(2, "2");
        peer.InvalidArguments();
        peer.Call(7, [8, items], result: 10);
        peer.Call(8, [8], result: 10);
        peer.Call(8, [0, 1], result: 2);
        Reject(Item(1), 2);
        Reject(Item(65535), 6);
        Reject(Item(0, 1f), 8);
        Reject(Item(3, 1f), 8);
        Reject(Item(2, 1d), 8);
        Reject(Item(4, 1f), 8);
        Reject(Item(2, 0f), 9);
        Reject(Item(2, float.NaN), 9);
        Reject(Item(4, double.PositiveInfinity), 9);
        Reject(Item(4, -0.1d), 9);
        foreach (var invalid in new object[] { (Half)0.5, 1, true, Array.Empty<object>() })
            peer.Call(7, [0, new object[] { Item(2, invalid) }], result: 2);
        Check(peer.Call(8, [0]).SequenceEqual(Stopped([0, 0, 2f])), "A failed replacement affected the active group.");

        Write(4, "0");
        Check(peer.Call(7, [0, new object[] { Item(4) }]).SequenceEqual(Stopped([0, 0d])), "Replacement needs a new snapshot.");
        Write(4, "-0");
        Check(peer.Call(8, [0]).SequenceEqual(Stopped()), "A zero sign change must not produce a delta.");
        for (var i = 0; i < 2; ++i)
            Check(peer.Call(7, [0, Array.Empty<object>()]).SequenceEqual(Stopped()), "Clearing should be idempotent.");
        peer.Call(8, [0], result: 12);
        other.Reidentify();
        other.Call(8, [0], result: 12);

        peer.Call(7, [0, new object[] { Item(1), Item(0) }]);
        Check(runtime.Run(), "Could not run watch fixture.");
        runtime.Scan(SimulatorRuntime.ScanPeriod);
        Check(peer.Call(8, [0]).SequenceEqual(Encode(1, 1, new object[] { new object[] { 0, 0, true } })),
            "The first scan should have energized the watched coil.");
        runtime.Scan(SimulatorRuntime.ScanPeriod);
        Check(peer.Call(8, [0]).SequenceEqual(Encode(1, 2, Array.Empty<object>())),
            "A quiet group must still report the latest mode and scan.");

        void Write(int slot, string value) =>
            Check(runtime.TryWriteValue(new(runtime.Revision, Guid.Empty, new(project.GlobalTags[slot].Id, []), value),
                out var error), error);
        void Reject(object?[] item, int code) =>
            Check(peer.Call(7, [0, new object[] { Item(1), item }], result: code) is [1], "Expected item index 1.");
    }

    private static void WatchQuality()
    {
        // The simulator rejects nonfinite project values and live writes before a poll can read them.
        var good = LiveScalar.FromSingle(0);
        Check(RbpSession.SampleChanged(good, null, 10), "A new Bad sample must bypass deadband.");
        Check(!RbpSession.SampleChanged(null, null, 10), "Repeated Bad samples must be suppressed.");
        Check(RbpSession.SampleChanged(null, good, 10), "Quality recovery must bypass deadband.");
        Check(!RbpSession.SampleChanged(LiveScalar.FromSingle(1e-9f), LiveScalar.FromSingle(1), 1),
            "Rounding a REAL difference back to binary32 would spuriously reach this deadband.");
    }

    private static void WatchLimits(SimulatorRuntime runtime, Peer peer, Guid array)
    {
        var items = Enumerable.Range(0, 129).Select(i => Item(i, 1d)).ToArray();
        var expected = Stopped(Enumerable.Range(0, 128).Select(_ => new object[] { 0, 0d }).ToArray());
        for (int group = 0; group < 8; ++group)
            Check(peer.Call(7, [group, items[..128]]).SequenceEqual(expected), "Could not fill advertised group capacity.");
        peer.Call(7, [7, items], result: 10);
        for (int i = 0; i < 128; ++i)
            Check(runtime.TryWriteValue(new(runtime.Revision, Guid.Empty, new(array, [new IndexStep(i)]), "1"), out var error), error);
        var all = Stopped(Enumerable.Range(0, 128).Select(i => new object[] { i, 0, 1d }).ToArray());
        Check(peer.Call(8, [7]).SequenceEqual(all) && peer.Call(8, [7]).SequenceEqual(Stopped()) &&
            peer.Call(8, [0]).SequenceEqual(all), "Maximum CHANGES reply was incomplete or shared between groups.");
    }

    private static async Task MonitorOverflow()
    {
        var project = Fixture();
        var array = new Tag { Name = "Counts", Type = new(Catalog.Dint, 1025) };
        project.GlobalTags.Add(array);
        var runtime = new SimulatorRuntime(project);
        using var server = new RbpServer(runtime, 0, path => path.StartsWith("Global.Counts[", StringComparison.Ordinal));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await using var updates = RbpMonitor.WatchAsync(server.Endpoint.Port, stop.Token).GetAsyncEnumerator();
        Check(await updates.MoveNextAsync() && updates.Current.Directory is { Length: 1025 } &&
            updates.Current.Peer is { WatchGroups: 8, WatchItems: 128 }, "Missing large directory or watch limits.");

        // Fill all eight groups and leave one value on a regular READ. Check that telemetry
        // still gets its slot and every value receives a refresh during the second sweep.
        for (int sweep = 0; sweep < 2; ++sweep)
        {
            for (int batch = 0; batch < 9; ++batch)
            {
                Check(await updates.MoveNextAsync(), "Unexpected monitor end.");
                var reply = updates.Current.Batch ?? throw new InvalidOperationException("Expected a monitor batch.");
                int start = batch * 128;
                bool watched = batch < 8;
                Check(reply.Samples.Length == (watched ? 128 : 1) && reply.FreshnessMs >= 3000,
                    "Incorrect batch size or freshness window for ten scheduled polls.");
                for (int i = 0; i < reply.Samples.Length; ++i)
                {
                    var sample = reply.Samples[i];
                    Check(sample.Tag.Slot == start + i && sample.Value is int value && value == (i == 0 ? sweep : 0),
                        "A rotated tag was skipped, reordered or given an incorrect value.");
                }
                if (sweep == 1 && watched)
                    Check(reply.Changes is [var change] && change == reply.Samples[0], "Expected exactly one changed item.");
                else
                    Check(reply.Changes is null, "Initial and overflow values require full snapshots.");
                if (sweep == 0)
                    Check(runtime.TryWriteValue(new(runtime.Revision, Guid.Empty, new(array.Id, [new IndexStep(start)]), "1"),
                        out var error), error);
            }
            Check(await updates.MoveNextAsync() && updates.Current.Batch == null &&
                (sweep == 0 ? updates.Current.Diagnostics != null : updates.Current.Status != null),
                "The monitor should alternate diagnostics and status after nine data batches.");
        }
    }
}
