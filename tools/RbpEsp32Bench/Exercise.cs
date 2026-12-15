using System.Diagnostics;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Rbp.Client;

namespace RbpEsp32Bench;

internal sealed class Exercise(Action<string> log)
{
    private volatile TaskCompletionSource? pendingRejection;
    public void ReportPinRejection() => pendingRejection?.TrySetResult();

    private const string Project = "4dd27794680945468717344e277a7c88";
    private static readonly string[] Paths =
    [
        "Output.Green", "Output.Amber", "Output.Red", "Global.Cycle.PRE",
        "Global.Cycle.ACC", "Global.Cycle.EN", "Global.Cycle.TT", "Global.Cycle.DN"
    ];

    public async Task RunAsync(string ip, int seconds, X509Certificate2 server, X509Certificate2 first,
        X509Certificate2 second, X509Certificate2 unpaired, CancellationToken token)
    {
        var pin = server.GetCertHashString(HashAlgorithmName.SHA256);
        RbpNetworkEndpoint Endpoint(X509Certificate2 client, string fingerprint) =>
            new(ip, Pairing.Port, client, fingerprint, tls12Bench: true);

        log("Opening TLS 1.2 with mutual authentication and server pinning.");
        using var a = new Connection();
        var peer = await a.OpenAsync(Endpoint(first, pin), token);
        Require(peer.Device != null && peer.Project == Project && peer.Catalog != null &&
            peer.Services == 0x1df && peer.WatchGroups >= 1 && peer.WatchItems >= Paths.Length,
            "Expected the read-only Traffic Light Sequencer bench firmware.");
        var tags = await a.BrowseAsync(token).ToArrayAsync(token);
        Require(tags.Length == Paths.Length && Paths.All(path => tags.Any(t => t.Path == path)),
            "Unexpected Traffic Light Sequencer tag directory.");
        log($"A identified the project, {tags.Length} tags, {peer.WatchGroups} groups, {peer.PollMs} ms poll.");
        await RejectAsync(Endpoint(first, (pin[0] == '0' ? "1" : "0") + pin[1..]), false, token);
        await RejectAsync(Endpoint(unpaired, pin), true, token);

        // The same group number with opposite item orders detects leaked per-session baselines.
        var endpointB = Endpoint(second, pin);
        using var b = new Connection();
        Require(await b.OpenAsync(endpointB, token) == peer, "B identified a different controller or catalog.");
        var reversed = await b.BrowseAsync(token).ToArrayAsync(token);
        Require(reversed.SequenceEqual(tags), "Client directories disagree.");
        // Handles belong to the session that browsed them, even when the records compare equal.
        Array.Reverse(reversed);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        log($"Watching both sessions for {seconds} seconds. B will reconnect halfway through.");
        await Task.WhenAll(MonitorAsync("A", a, tags, seconds), ReconnectAsync());

        async Task ReconnectAsync()
        {
            try
            {
                await MonitorAsync("B", b, reversed, seconds / 2);
                b.Dispose();
                log("B disconnected. A continues to poll.");
                await Task.Delay(500, linked.Token);
                using var next = new Connection();
                Require(await next.OpenAsync(endpointB, linked.Token) == peer, "Identity changed after reconnect.");
                var resolved = new Tag[reversed.Length];
                for (int i = 0; i < resolved.Length; i++)
                {
                    var saved = reversed[i];
                    resolved[i] = await next.ResolveAsync(saved.Path, saved, linked.Token);
                    Require(resolved[i] == saved, "Tag changed after reconnect.");
                }
                log($"B reconnected and verified all {resolved.Length} saved keys.");
                await MonitorAsync("B2", next, resolved, seconds - seconds / 2);
            }
            catch { linked.Cancel(); throw; }
        }

        async Task MonitorAsync(string name, Connection connection, Tag[] group, int duration)
        {
            try { await WatchAsync(name, connection, group, duration, linked.Token); }
            catch { linked.Cancel(); throw; }
        }
    }

    private async Task RejectAsync(RbpNetworkEndpoint endpoint, bool unpairedClient, CancellationToken token)
    {
        string name = unpairedClient ? "unpaired client signed by the same CA" : "incorrect server pin";
        using var connection = new Connection();
        // Arm only for this connection. A dropped socket alone cannot prove pin enforcement.
        if (unpairedClient) pendingRejection = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try { await connection.OpenAsync(endpoint, token); }
        catch (AuthenticationException ex)
        {
            if (unpairedClient)
            {
                try { await pendingRejection!.Task.WaitAsync(TimeSpan.FromSeconds(2), token); }
                catch (TimeoutException) { throw new InvalidDataException("Missing USB confirmation of client pin rejection."); }
            }
            else Require(ex.Message.Contains("SHA-256 fingerprint", StringComparison.Ordinal),
                "TLS failed without confirming the server fingerprint mismatch.");
            log($"Rejected {name} before identification.");
            await Task.Delay(350, token);
            return;
        }
        finally { pendingRejection = null; }
        throw new InvalidDataException($"Unexpectedly accepted {name}.");
    }

    private async Task WatchAsync(string name, Connection connection, Tag[] tags, int duration, CancellationToken token)
    {
        var initial = await connection.WatchAsync(0, tags.Select(t => new WatchItem(t)).ToArray(), token);
        int colors = CheckLights(initial);
        var previous = initial;
        var lastAdvance = TimeSpan.Zero;
        int repeats = 0;
        double maxResponseMs = connection.Metrics.LastMs;
        int polls = 0, changed = 0, stale = initial.IsStale ? 1 : 0, progress = 5;
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed.TotalSeconds < duration)
        {
            var batch = await connection.ChangesAsync(0, token);
            if (batch.IsStale) stale++;
            maxResponseMs = Math.Max(maxResponseMs, connection.Metrics.LastMs);
            if (Advanced(previous, batch, elapsed.Elapsed - lastAdvance)) lastAdvance = elapsed.Elapsed;
            else repeats++;
            colors |= CheckLights(batch);
            previous = batch;
            polls++;
            changed += batch.Changes!.Length;
            if (elapsed.Elapsed.TotalSeconds >= progress)
            {
                log($"{name} scan {previous.Scan}, {polls} polls, {changed} updates, {repeats} repeated scans, {stale} stale.");
                progress += 5;
            }
        }
        var d = await connection.DiagnosticsAsync(token);
        var m = connection.Metrics;
        log($"{name} checked {(polls + 1) * tags.Length} values, scan {initial.Scan} to {previous.Scan}, " +
            $"{m.AverageMs:F1} ms average, {maxResponseMs:F1} ms peak watch, {repeats} repeated scans, " +
            $"{m.Timeouts} timeouts, {m.Errors} errors, {stale} stale, " +
            $"{d.PeakScanUs} us peak scan, {d.Overruns} overruns, {d.BadFrames} bad frames, " +
            $"{d.PartialTimeouts} partial timeouts, {m.BytesSent + m.BytesReceived} RBP bytes.");
        Require(polls > 1 && changed > 1 && (duration < 12 || colors == 7), $"{name} missed light transitions.");
        Require(stale == 0 && m.Timeouts == 0 && m.Errors == 0 && m.Unmatched == 0 &&
            d.Overruns is null or 0 && d.BadFrames is null or 0 && d.PartialTimeouts is null or 0,
            $"{name} reported a reliability issue.");
    }

    // Poll starts are spaced on the PC. Variable Wi-Fi delay can deliver two
    // requests within one 20 ms scan. A repeat must be identical and short.
    private static bool Advanced(ReadBatch previous, ReadBatch batch, TimeSpan sinceAdvance)
    {
        uint delta = unchecked(batch.Scan - previous.Scan);
        Require(delta < 0x80000000, $"Scan reversed from {previous.Scan} to {batch.Scan}.");
        if (delta != 0) return true;
        Require(batch.Samples.SequenceEqual(previous.Samples) && batch.Changes is { Length: 0 },
            $"Values changed within scan {batch.Scan}.");
        Require(sinceAdvance < TimeSpan.FromMilliseconds(500),
            $"Scan {batch.Scan} has not advanced for {sinceAdvance.TotalMilliseconds:F0} ms.");
        return false;
    }

    private static int CheckLights(ReadBatch batch)
    {
        var values = batch.Samples.ToDictionary(s => s.Tag.Path, s => s.Value);
        Require(batch.Mode == "Run" && values["Global.Cycle.PRE"] is 10000 &&
            values["Global.Cycle.ACC"] is int and >= 0 and <= 10000, "Invalid timer or controller mode.");
        int ms = (int)values["Global.Cycle.ACC"]!;
        Require(Equals(values["Output.Green"], ms < 4000) &&
            Equals(values["Output.Amber"], ms is >= 4000 and < 6000) &&
            Equals(values["Output.Red"], ms >= 6000) &&
            values["Global.Cycle.EN"] is bool enabled && (enabled || ms == 0) &&
            Equals(values["Global.Cycle.DN"], ms == 10000) &&
            Equals(values["Global.Cycle.TT"], enabled && ms < 10000),
            $"Inconsistent timer and lamp snapshot at scan {batch.Scan}.");
        return ms < 4000 ? 1 : ms < 6000 ? 2 : 4;
    }

    public static void SelfTest()
    {
        var a = new ReadBatch("Run", 7, [], 0, 0) { Changes = [] };
        Require(!Advanced(a, a, TimeSpan.FromMilliseconds(120)) &&
            Advanced(a with { Scan = uint.MaxValue }, a with { Scan = 0 }, TimeSpan.Zero),
            "Repeated or wrapped scan rejected.");
        MustReject(a with { Scan = 6 }, TimeSpan.Zero);
        MustReject(a, TimeSpan.FromMilliseconds(500));
        MustReject(a with { Changes = null }, TimeSpan.Zero);
        void MustReject(ReadBatch b, TimeSpan interval)
        {
            try { Advanced(a, b, interval); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("Accepted a reversed, stalled or inconsistent scan.");
        }

        foreach (var (ms, color) in new[] { (0, 1), (3999, 1), (4000, 2), (5999, 2), (6000, 4), (10000, 4) })
        {
            object[] values = [color == 1, color == 2, color == 4, 10000, ms, ms != 0, ms is > 0 and < 10000, ms == 10000];
            var samples = Paths.Select((path, i) => new Sample(
                new Tag((ushort)i, "", path, values[i] is bool ? Scalar.BOOL : Scalar.DINT, false), values[i])).ToArray();
            var batch = new ReadBatch("Run", 1, samples, 0, 0);
            Require(CheckLights(batch) == color, "Light phase self-test failed.");
            Array.Reverse(samples);
            Require(CheckLights(batch) == color, "Reversed watch self-test failed.");
            samples[^1] = samples[^1] with { Value = color != 1 };
            try { CheckLights(batch); }
            catch (InvalidDataException) { continue; }
            throw new InvalidDataException("Accepted an inconsistent lamp snapshot.");
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
