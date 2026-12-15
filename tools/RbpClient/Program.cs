using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using Rbp.Client;

const string usage = """
    RbpClient [transport] [--list | --status | --diagnostics | --read PATH... | --watch PATH... [--count N] [--stats]]
    Defaults to the simulator on 127.0.0.1:47633. With no action, lists published tags.
    Simulator: --port N (loopback only)
    USB: --serial COM5 or --serial /dev/ttyACM0 (local RBP controller at 115200 baud)
    Network: --host HOST --port N --client-cert CERT.pem --client-key KEY.pem --server-sha256 HEX
    Network defaults to mutual TLS 1.3. Supply local PEM file paths and the 64-digit SHA-256
    fingerprint of the controller's DER certificate obtained during trusted pairing.
    --tls12-bench selects mutual TLS 1.2 only for a matching ESP32 bench build. No fallback.
    Standard TCP: --standard-tcp --host HOST [--port N] (default 49443)
    Read-only, unencrypted and unauthenticated. Use only on a trusted network.
    Use canonical paths such as Input.Fan_Request or Global.Fans[0].Status.Speed.
    --watch uses change monitoring when available and regular reads for remaining tags.
    It prints full values until Ctrl+C or N successful sweeps.
    --stats adds per-batch sample counts and cumulative wire bytes to standard error.
    """;

int? port = null;
string? serial = null;
var network = new Dictionary<string, string>();
var action = "";
var paths = new List<string>();
int? count = null;
bool stats = false, tls12Bench = false, standardTcp = false;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--help" or "-h":
            Console.WriteLine(usage);
            return 0;
        case "--port" when serial == null && port == null && i + 1 < args.Length &&
            int.TryParse(args[i + 1], out var p) && p is > 0 and <= 65535:
            port = p;
            i++;
            break;
        case "--serial" when serial == null && port == null && i + 1 < args.Length &&
            !string.IsNullOrWhiteSpace(args[i + 1]) && !args[i + 1].StartsWith('-'):
            serial = args[++i];
            break;
        case "--host" or "--client-cert" or "--client-key" or "--server-sha256" when i + 1 < args.Length &&
            !string.IsNullOrWhiteSpace(args[i + 1]) && !args[i + 1].StartsWith('-') && network.TryAdd(args[i], args[i + 1]):
            i++;
            break;
        case "--stats":
            stats = true;
            break;
        case "--tls12-bench" when !tls12Bench:
            tls12Bench = true;
            break;
        case "--standard-tcp" when !standardTcp:
            standardTcp = true;
            break;
        case "--count" when i + 1 < args.Length && int.TryParse(args[i + 1], out var n) && n > 0:
            count = n;
            i++;
            break;
        case "--read" or "--watch" or "--list" or "--status" or "--diagnostics" when action == "":
            action = args[i];
            break;
        case var path when action is "--read" or "--watch" && !path.StartsWith('-'):
            paths.Add(path);
            break;
        default:
            Console.Error.WriteLine(usage);
            return 2;
    }
}
bool validTransport = standardTcp
    ? serial == null && !tls12Bench && network.Count == 1 && network.ContainsKey("--host")
    : (network.Count == 0 && !tls12Bench) || (network.Count == 4 && port.HasValue && serial == null);
if (!validTransport ||
    (action is "--read" or "--watch" && (paths.Count == 0 ||
        paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Count)) ||
    ((count.HasValue || stats) && action != "--watch"))
{
    Console.Error.WriteLine(usage);
    return 2;
}

int tcp = port ?? (standardTcp ? RbpTcpEndpoint.DefaultPort : 47633);
RbpNetworkEndpoint? endpoint = null;
RbpTcpEndpoint? standard = null;
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
    using var certificate = network.Count == 0 || standardTcp ? null :
        RbpNetworkEndpoint.LoadClientCertificate(network["--client-cert"], network["--client-key"]);
    if (standardTcp)
    {
        standard = new RbpTcpEndpoint(network["--host"], tcp);
        Console.Error.WriteLine("Standard TCP is read-only, unencrypted and unauthenticated. Use only on a trusted network.");
    }
    else if (certificate != null)
        endpoint = new RbpNetworkEndpoint(network["--host"], tcp, certificate, network["--server-sha256"], tls12Bench);
    if (action == "--watch") await WatchAsync(stop.Token);
    else await QueryAsync(stop.Token);
    return 0;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 0; }
catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException or
    InvalidOperationException or TimeoutException or ArgumentException or UnauthorizedAccessException or
    AuthenticationException or CryptographicException)
{
    var address = serial ?? $"{network.GetValueOrDefault("--host", "127.0.0.1")}:{tcp}";
    Console.Error.WriteLine($"RBP at {address} — {ex.Message}");
    return 1;
}

static bool PrintBatch(ReadBatch batch)
{
    if (batch.IsStale)
    {
        Console.WriteLine("Stale — reply exceeded the freshness deadline.");
        return false;
    }
    var values = string.Join("  ", batch.Samples.Select(s => $"{s.Tag.Path}={s.Display}"));
    Console.WriteLine($"{batch.Mode}  Scan {batch.Scan}  {values}");
    return true;
}

async Task WatchAsync(CancellationToken token)
{
    var selected = paths.ToArray();
    var updates = endpoint != null ? RbpMonitor.WatchAsync(endpoint, selected, token)
        : standard != null ? RbpMonitor.WatchAsync(standard, selected, token)
        : serial != null ? RbpMonitor.WatchAsync(serial, selected, token)
        : RbpMonitor.WatchAsync(tcp, selected, token);
    bool offline = false, fresh = true;
    int read = 0, sweeps = 0;
    await foreach (var update in updates)
    {
        if (update.OfflineReason is { } reason)
        {
            if (!offline) Console.Error.WriteLine($"Stale — {reason} Reconnecting…");
            offline = true;
        }
        if (update.Directory != null)
        {
            if (offline) Console.Error.WriteLine("Reconnected. Verified the project, tag keys and types.");
            offline = false;
            read = 0;
            fresh = true;
        }
        if (update.Batch is not { } batch) continue;
        if (stats)
        {
            var received = batch.Changes is { } changes
                ? $"{changes.Length} of {batch.Samples.Length} changed"
                : $"{batch.Samples.Length} full samples";
            Console.Error.WriteLine($"{received}  ·  {update.Metrics.BytesSent} bytes sent  ·  {update.Metrics.BytesReceived} bytes received");
        }
        fresh &= PrintBatch(batch);
        read += batch.Samples.Length;
        if (read < paths.Count) continue;
        if (fresh && ++sweeps == count) return;
        read = 0;
        fresh = true;
    }
}

async Task QueryAsync(CancellationToken token)
{
    using var connection = new Connection();
    var peer = endpoint != null ? await connection.OpenAsync(endpoint, token)
        : standard != null ? await connection.OpenAsync(standard, token)
        : serial != null ? await connection.OpenAsync(serial, token) : await connection.OpenAsync(tcp, token);
    if (action == "--status")
    {
        var status = await connection.StatusAsync(token);
        var fault = status.Fault == null ? "" : $"  Fault {status.Fault}";
        Console.WriteLine($"{status.Mode}  Scan {status.Scan}  Uptime {status.UptimeMs} ms{fault}");
        return;
    }
    if (action == "--diagnostics")
    {
        var d = await connection.DiagnosticsAsync(token);
        void Show(string name, uint? value) => Console.WriteLine($"{name,-20} {value?.ToString() ?? "—"}");
        Show("Uptime (ms)", d.UptimeMs);
        Show("Peak scan (µs)", d.PeakScanUs);
        Show("Monitor gap (ms)", d.MaxGapMs);
        Show("Overruns", d.Overruns);
        Show("Partial timeouts", d.PartialTimeouts);
        Show("Bad frames", d.BadFrames);
        Show("Requests", d.Requests);
        Show("Duplicates", d.Duplicates);
        Show("Busy", d.Busy);
        return;
    }
    if (peer.Project is null) throw new InvalidDataException("Download a project to the controller first.");
    if (action is "" or "--list")
    {
        Console.WriteLine($"Project {peer.Project}   Catalog {peer.Catalog}");
        Console.WriteLine("Slot   Type    Access  Path");
        await foreach (var tag in connection.BrowseAsync(token))
            Console.WriteLine($"{tag.Slot,5}  {tag.Type,-7} {(tag.Writable ? "RW" : "RO"),-7} {tag.Path}");
        return;
    }

    var tags = new List<Tag>();
    foreach (var path in paths) tags.Add(await connection.ResolveAsync(path, null, token));
    if (tags.DistinctBy(tag => tag.Slot).Count() != tags.Count)
        throw new InvalidDataException("Multiple bindings resolved to the same slot.");
    foreach (var batch in tags.Chunk(peer.Batch)) PrintBatch(await connection.ReadAsync(batch, token));
}
