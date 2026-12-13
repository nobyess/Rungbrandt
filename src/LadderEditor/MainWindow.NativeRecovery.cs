using System.Net;
using System.Net.Sockets;

namespace LadderEditor;

public sealed partial class MainWindow
{
    private void HandleNativeMonitorFailure(NativeSession native, Exception error, string detail)
    {
        if (_nativeSession != native || native.Recovery is not null || native.TransferringArchive) return;
        if (IsTransientNativeFailure(error))
            _ = RecoverNativeMonitorAsync(native, detail);
        else
            DisconnectController(detail);
    }

    private async Task RecoverNativeMonitorAsync(NativeSession native, string detail)
    {
        using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        native.Recovery = recovery;
        native.SuspendCommands();
        native.Values.Clear();
        native.Offset = 0;
        native.Diagnostics = null;
        var prior = native.Monitor;
        var buildId = prior.BuildId;
        var previousScans = prior.Status.ScanCount;
        Status($"{detail} Reconnecting to {prior.Port}…");
        PublishSimulation(Simulation);
        NativeMonitorConnection? reopened = null;
        try
        {
            if (native.UsesWifi)
            {
                try { await prior.ReidentifyAsync(buildId, recovery.Token); }
                catch (Exception exception) when (!recovery.IsCancellationRequested && IsTransientNativeFailure(exception))
                {
                    prior.Dispose();
                    // Keep the explicit IP and port from the verified session.
                    reopened = await ReconnectNativeWifiAsync(IPEndPoint.Parse(prior.Port), buildId, recovery.Token);
                }
            }
            else
            {
                // Reopening a USB serial port can reset a Nano. Probe on its existing handle.
                while (true)
                {
                    try
                    {
                        await prior.ReidentifyAsync(buildId, recovery.Token);
                        break;
                    }
                    catch (Exception exception) when (!recovery.IsCancellationRequested && IsTransientNativeFailure(exception))
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(350), recovery.Token);
                    }
                }
            }

            if (_nativeSession != native) return;
            recovery.Token.ThrowIfCancellationRequested();
            native.Monitor = reopened ?? prior;
            reopened = null;
            native.NextDiagnosticsAt = 0;
            native.Recovery = null;
            native.ResumeCommands();
            PublishSimulation(NativeSnapshot(native));
            QueueWatchRefresh();
            var scans = native.Monitor.Status.ScanCount;
            var restarted = unchecked(scans - previousScans) > int.MaxValue ? " The controller scan count restarted." : "";
            Status($"Reconnected to {native.Monitor.Port}.{restarted}");
        }
        catch (Exception exception) when (IsConnectionError(exception) || IsFileError(exception) || exception is FormatException)
        {
            if (_nativeSession != native) return;
            var failure = recovery.IsCancellationRequested
                ? $"Recovery timed out at {prior.Port}. {detail}"
                : ConnectionMessage(exception, $"Could not recover the native monitor at {prior.Port}.");
            DisconnectController(failure);
        }
        finally
        {
            reopened?.Dispose();
            if (native.Recovery == recovery) native.Recovery = null;
        }
    }

    private static bool IsTransientNativeFailure(Exception exception) =>
        exception is not NativeProgramMismatchException &&
        exception is TimeoutException or IOException or SocketException or InvalidDataException or OperationCanceledException;
}
