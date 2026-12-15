using System.Globalization;
using LadderEditor.Core;

namespace LadderEditor;

public sealed partial class MainWindow
{
    private sealed class NativeSlotMap(IEnumerable<NativeWatchTag> watches)
    {
        private readonly Dictionary<LiveReference, ushort> _slots = watches.ToDictionary(
            watch => new LiveReference(watch.RoutineId, watch.Binding), watch => watch.Id, LiveReferenceComparer.Instance);

        public ushort? Slot(LiveReference reference, out int? bit)
        {
            bit = null;
            if (reference.Binding.Steps.LastOrDefault() is not BitStep step)
                return _slots.TryGetValue(reference, out var direct) ? direct : null;
            var parent = reference with { Binding = reference.Binding with { Steps = [.. reference.Binding.Steps.SkipLast(1)] } };
            if (!_slots.TryGetValue(parent, out var slot)) return null;
            bit = step.Bit;
            return slot;
        }

        public static string? Format(LiveScalar? value, int? bit) => bit is int index && value is { } scalar
            ? ((scalar.Signed & (1L << index)) != 0 ? "true" : "false") : value?.ToString();
    }

    private readonly NanoBootloaderPreferences _nanoBootloaders = new(NanoBootloaderPreferences.DefaultDirectory);

    internal bool IsNativeMonitorConnected => _rbpSession is not null;
    internal bool IsNativeRecovering => _rbpSession is { Monitor: null };
    internal bool NativeMonitorBusy => IsNativeRecovering || _rbpSession?.TransferringArchive == true;
    internal global::Rbp.Client.Diagnostics? NativeDiagnostics => _rbpSession?.Monitor?.Diagnostics;
    internal bool NativeSupportsProjectUpload => _rbpSession?.Monitor?.CanUpload == true;
    internal string? NativeConnectionDetail => _rbpSession?.Detail;
    internal bool IsNativeFlashing { get; private set; }
    internal string? NativeSerialPort => ReadNativeSerialPort(CurrentControllerPath);

    internal static string? ReadNativeSerialPort(string path) =>
        path.StartsWith("COM", StringComparison.OrdinalIgnoreCase) &&
        ushort.TryParse(path.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
            ? $"COM{number}" : null;

    internal static bool UsesNativeMonitor(ProjectBuildTarget? target) =>
        target is { System: BuildSystem.NativeCode } && NativeLadderCompiler.SupportsTarget(target.Board);

    internal async Task<string?> RememberNanoBootloaderAsync(LadderProject project, Guid targetId, bool oldBootloader)
    {
        if (!ReferenceEquals(Project, project) || _path is null) return null;
        try
        {
            await _nanoBootloaders.RememberAsync(project.Id, targetId, _savedRevision, oldBootloader);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"Could not remember the bootloader choice locally. {exception.Message}";
        }
    }

    internal void SetNativeFlashing(bool flashing)
    {
        IsNativeFlashing = flashing;
        PublishSimulation(Simulation);
    }
}
