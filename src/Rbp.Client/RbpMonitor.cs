using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Cryptography;

namespace Rbp.Client;

public sealed class RbpMonitorException(string message, Metrics metrics, Exception cause) : IOException(message, cause)
{
    public Metrics Metrics { get; } = metrics;
}

/// <summary>Rotating, read-only polling with session revalidation and cumulative metrics.</summary>
public static class RbpMonitor
{
    public static IAsyncEnumerable<MonitorUpdate> WatchAsync(int port, CancellationToken token) =>
        WatchAsync(port, [], token);

    public static IAsyncEnumerable<MonitorUpdate> WatchAsync(string serialPort, CancellationToken token) =>
        WatchAsync(serialPort, [], token);

    public static IAsyncEnumerable<MonitorUpdate> WatchAsync(RbpTcpEndpoint endpoint, CancellationToken token) =>
        WatchAsync(endpoint, [], token);

    /// <summary>Monitor a trusted network over Standard TCP. Reported device and project IDs
    /// are checked on reconnect but cannot authenticate a controller.</summary>
    public static IAsyncEnumerable<MonitorUpdate> WatchAsync(RbpTcpEndpoint endpoint, string[] paths, CancellationToken token) =>
        MonitorAsync((c, ct) => c.OpenAsync(endpoint, ct), paths.ToArray(), token);

    public static IAsyncEnumerable<MonitorUpdate> WatchAsync(RbpNetworkEndpoint endpoint, CancellationToken token) =>
        WatchAsync(endpoint, [], token);

    /// <summary>Reauthenticate the paired controller on every connection before rebinding saved keys.</summary>
    public static IAsyncEnumerable<MonitorUpdate> WatchAsync(RbpNetworkEndpoint endpoint, string[] paths, CancellationToken token) =>
        MonitorAsync((c, ct) => c.OpenAsync(endpoint, ct), paths.ToArray(), token);

    /// <summary>Monitor selected paths, or the complete directory if paths is empty.</summary>
    public static IAsyncEnumerable<MonitorUpdate> WatchAsync(int port, string[] paths, CancellationToken token) =>
        MonitorAsync((c, ct) => c.OpenAsync(port, ct), paths.ToArray(), token);

    /// <summary>Monitor selected paths, or the complete directory if paths is empty.</summary>
    public static IAsyncEnumerable<MonitorUpdate> WatchAsync(string serialPort, string[] paths, CancellationToken token) =>
        MonitorAsync((c, ct) => c.OpenAsync(serialPort, ct), paths.ToArray(), token);

    private static async IAsyncEnumerable<MonitorUpdate> MonitorAsync(
        Func<Connection, CancellationToken, Task<Peer>> open, string[] paths,
        [EnumeratorCancellation] CancellationToken token)
    {
        var stats = new Connection.Counters();
        Peer? expected = null;
        Tag[]? previous = null;
        int reconnects = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            using var connection = new Connection(stats);
            await using var session = SessionAsync(open, connection, expected, previous, paths, reconnects, token)
                .GetAsyncEnumerator(token);
            string? reason = null;
            while (reason is null)
            {
                try
                {
                    if (!await session.MoveNextAsync().ConfigureAwait(false)) yield break;
                }
                catch (Exception ex) when (ex is IOException or SocketException or TimeoutException or
                    InvalidDataException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or
                    AuthenticationException or CryptographicException)
                {
                    token.ThrowIfCancellationRequested();
                    if (expected == null || ex is not (IOException or SocketException or TimeoutException or UnauthorizedAccessException))
                        throw new RbpMonitorException(ex.Message, connection.Metrics, ex);
                    reason = ex.Message;
                    break;
                }
                var update = session.Current;
                if (update.Directory is not null)
                {
                    expected ??= update.Peer;
                    previous = update.Directory.ToArray();
                    reconnects = update.Reconnects;
                }
                yield return update;
            }
            connection.Dispose();
            yield return new MonitorUpdate(null, null, null, null, null, connection.Metrics, reason, reconnects);
            await Task.Delay(750, token).ConfigureAwait(false);
        }
    }

    private static async IAsyncEnumerable<MonitorUpdate> SessionAsync(
        Func<Connection, CancellationToken, Task<Peer>> open, Connection connection, Peer? expected,
        Tag[]? previous, string[] paths, int reconnects, [EnumeratorCancellation] CancellationToken token)
    {
        var peer = await open(connection, token).ConfigureAwait(false);
        if (expected != null)
        {
            if (peer.Device != expected.Device || peer.Project != expected.Project)
                throw new InvalidDataException("The device or project changed. Connect again to inspect it.");
            reconnects++;
        }

        var tags = new List<Tag>();
        if (paths.Length != 0)
        {
            if (peer.Project == null) throw new InvalidDataException("No project is loaded.");
            for (var i = 0; i < paths.Length; i++)
                tags.Add(await connection.ResolveAsync(paths[i], previous?[i], token).ConfigureAwait(false));
            if (tags.DistinctBy(t => t.Key).Count() != tags.Count)
                throw new InvalidDataException("Multiple paths resolved to the same tag.");
        }
        else if (peer.Project != null)
        {
            await foreach (var tag in connection.BrowseAsync(token).ConfigureAwait(false)) tags.Add(tag);
            if (previous != null)
            {
                var current = tags.ToDictionary(tag => tag.Key);
                foreach (var tag in previous)
                    if (!current.TryGetValue(tag.Key, out var match) || match.Type != tag.Type)
                        throw new InvalidDataException($"'{tag.Path}' was removed or changed type. Connect again to inspect the new directory.");
            }
        }
        // Allocate as many groups as the peer can hold. Keep rotating through ordinary
        // READs for excess tags and for older peers with no change monitoring.
        int watchSize = connection.WatchBatch;
        int watched = Math.Min(tags.Count, peer.WatchGroups * watchSize);
        var batches = new List<Tag[]>();
        if (watched != 0) batches.AddRange(tags.Take(watched).Chunk(watchSize));
        int groups = batches.Count, installed = 0;
        batches.AddRange(tags.Skip(watched).Chunk(peer.Batch));
        int refreshSlots = batches.Count + (batches.Count + 8) / 9;
        var status = await connection.StatusAsync(token).ConfigureAwait(false);
        yield return new MonitorUpdate(peer, tags.ToArray(), null, status, null, connection.Metrics, null, reconnects);

        // Reserve at most one in ten periodic slots for diagnostics or status, alternating.
        // An empty directory still gets heartbeat updates. Never restart a long sweep for telemetry.
        int index = 0, sinceTelemetry = 0;
        bool diagnosticsNext = (peer.Services & 0x100) != 0;
        while (true)
        {
            ReadBatch? batch = null;
            ControllerStatus? state = null;
            Diagnostics? diagnostics = null;
            if (batches.Count > 0 && sinceTelemetry < 9)
            {
                if (index >= groups)
                    batch = await connection.ReadAsync(batches[index], token).ConfigureAwait(false);
                else if (index < installed)
                    batch = await connection.ChangesAsync(index, token).ConfigureAwait(false);
                else
                {
                    var items = batches[index].Select(tag => new WatchItem(tag)).ToArray();
                    batch = await connection.WatchAsync(index, items, token).ConfigureAwait(false);
                    installed++;
                }
                index = (index + 1) % batches.Count;
                sinceTelemetry++;
                batch = batch with { FreshnessMs = batch.FreshnessMs * refreshSlots };
            }
            else
            {
                if (diagnosticsNext)
                    diagnostics = await connection.DiagnosticsAsync(token).ConfigureAwait(false);
                else
                    state = await connection.StatusAsync(token).ConfigureAwait(false);
                diagnosticsNext = !diagnosticsNext && (peer.Services & 0x100) != 0;
                sinceTelemetry = 0;
            }
            yield return new MonitorUpdate(peer, null, batch, state, diagnostics, connection.Metrics, null, reconnects);
        }
    }
}
