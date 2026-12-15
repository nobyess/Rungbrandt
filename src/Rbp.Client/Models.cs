using System.Diagnostics;
using System.Globalization;

namespace Rbp.Client;

public enum Scalar { BOOL, DINT, REAL, SINT, INT, LINT, USINT, UINT, UDINT, ULINT, LREAL }

public sealed record Tag(ushort Slot, string Key, string Path, Scalar Type, bool Writable);
public sealed record Peer(string? Device, string? Project, string? Catalog, int Batch, int PollMs, ushort Services)
{
    public bool SupportsBuildId => (Services & 0x200) != 0;
    public int WatchGroups { get; init; }
    public int WatchItems { get; init; }
}

/// <summary>Null reports every value change. A positive threshold is encoded at the tag's REAL or LREAL width.</summary>
public sealed record WatchItem(Tag Tag, double? Deadband = null);
public sealed record ControllerStatus(string Mode, uint Scan, uint UptimeMs, ushort? Fault);
public sealed record Diagnostics(uint UptimeMs, uint? PeakScanUs, uint? MaxGapMs, uint? Overruns,
    uint? PartialTimeouts, uint? BadFrames, uint? Requests, uint? Duplicates, uint? Busy);

/// <summary>Value is the exact PLC scalar represented by its .NET equivalent, or null for bad quality.</summary>
public sealed record Sample(Tag Tag, object? Value)
{
    public string Display => Value switch
    {
        null => "<Bad>",
        bool b => b ? "true" : "false",
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        _ => Convert.ToString(Value, CultureInfo.InvariantCulture)!
    };
}

/// <summary>SentAt uses Stopwatch ticks from the first send, including when a retry succeeds.</summary>
public sealed record ReadBatch(string Mode, uint Scan, Sample[] Samples, long SentAt, long FreshnessMs)
{
    /// <summary>Only the samples sent by CHANGES, in group order. Null for a full READ or WATCH snapshot.</summary>
    public Sample[]? Changes { get; init; }

    public bool IsStale => Stopwatch.GetElapsedTime(SentAt).TotalMilliseconds >= FreshnessMs;
}

/// <summary>Local counters. Requests counts initial transmissions, Retries counts retransmissions.</summary>
public sealed record Metrics(long Requests, long Errors, long Retries, long Timeouts, long CrcErrors,
    long Unmatched, double AverageMs, double LastMs, int PollMs)
{
    /// <summary>RBP bytes including framing and retries, excluding serial start/stop bits and TLS/TCP overhead.</summary>
    public long BytesSent { get; init; }
    public long BytesReceived { get; init; }
}

/// <summary>Directory marks the start of a verified session. Discard cached samples on loss or restart.</summary>
public sealed record MonitorUpdate(Peer? Peer, Tag[]? Directory, ReadBatch? Batch, ControllerStatus? Status,
    Diagnostics? Diagnostics, Metrics Metrics, string? OfflineReason, int Reconnects);
