using LadderEditor.Core;

namespace LadderEditor;

public sealed partial class MainWindow
{
    private sealed record ButtonPress(object Connection, Guid Revision, Func<bool, CancellationToken, Task<string?>> SetHeld,
        CancellationToken CommandToken = default)
    {
        public CancellationTokenSource Released { get; } = new();
    }

    private static readonly TimeSpan ButtonRefreshInterval = TimeSpan.FromMilliseconds(MomentaryButton.LeaseMilliseconds / 4);
    private readonly Dictionary<Guid, ButtonPress> _buttonPresses = [];

    internal bool CanPressMomentaryButton => CanWriteLiveValues && Simulation?.Mode == SimulatorMode.Run &&
        !_onlineEditBusy && _changingControllerMode is null && (
            _rbpSession is { Monitor.CanPress: true, ButtonSlots.Count: > 0 } ||
            Controller?.Identity is { } identity &&
            identity.BytecodeVersion >= (identity.ImageTarget is null ? 6 : Esp32ProgramImage.MomentaryButtonBytecodeVersion));

    internal void PressMomentaryButton(Guid instructionId)
    {
        if (!CanPressMomentaryButton || Simulation is not { } snapshot || _buttonPresses.ContainsKey(instructionId)) return;

        ButtonPress press;
        if (_rbpSession is { Monitor: { CanPress: true } monitor } rbp && rbp.ButtonSlots.TryGetValue(instructionId, out var button))
        {
            var lease = (uint)Random.Shared.NextInt64(1, (long)uint.MaxValue + 1);
            press = new(monitor, snapshot.Revision,
                (held, beforeSend) => SendRbpCommandAsync(rbp, monitor, ct => monitor.SetButtonAsync(button, held, lease, beforeSend, ct),
                    held ? "button press" : "button release", beforeSend), monitor.Closed);
        }
        else if (Controller is { } controller)
        {
            var lease = Guid.NewGuid();
            press = new(controller, snapshot.Revision,
                (held, beforeSend) => controller.SetMomentaryButtonAsync(snapshot.Revision, instructionId, lease, held, beforeSend));
        }
        else return;

        _buttonPresses.Add(instructionId, press);
        _ = HoldMomentaryButtonAsync(instructionId, press);
    }

    internal void ReleaseMomentaryButton(Guid instructionId)
    {
        if (_buttonPresses.Remove(instructionId, out var press)) press.Released.Cancel();
    }

    private void ReleaseMomentaryButtons()
    {
        foreach (var instructionId in _buttonPresses.Keys.ToArray()) ReleaseMomentaryButton(instructionId);
    }

    private async Task HoldMomentaryButtonAsync(Guid instructionId, ButtonPress press)
    {
        var connection = press.Connection;
        var released = press.Released.Token;
        var first = true;
        try
        {
            while ((first || !released.IsCancellationRequested) && CanPressMomentaryButton && LiveConnection == connection &&
                Simulation?.Revision == press.Revision)
            {
                // Cancel an unsent RBP press if the user releases during a slow poll.
                var error = await press.SetHeld(true, first && connection is not RbpEditorMonitor ? default : released);
                first = false;
                if (error is not null)
                {
                    if (!released.IsCancellationRequested) Status(error);
                    break;
                }
                await Task.Delay(ButtonRefreshInterval, released);
            }
        }
        catch (OperationCanceledException) when (released.IsCancellationRequested || press.CommandToken.IsCancellationRequested) { }
        catch (Exception error) when (IsConnectionError(error))
        {
            if (!press.CommandToken.IsCancellationRequested)
                HandleButtonConnectionError(connection, error, "The momentary button connection was interrupted.");
        }
        finally
        {
            if (_buttonPresses.GetValueOrDefault(instructionId) == press) _buttonPresses.Remove(instructionId);
            press.Released.Dispose();
            if (LiveConnection == connection && Simulation?.Revision == press.Revision &&
                !NativeMonitorBusy && !press.CommandToken.IsCancellationRequested)
            {
                try
                {
                    if (await press.SetHeld(false, default) is { } error && LiveConnection == connection)
                        Status(error);
                }
                catch (Exception error) when (IsConnectionError(error))
                {
                    if (!press.CommandToken.IsCancellationRequested)
                        HandleButtonConnectionError(connection, error, "The controller did not confirm button release.");
                }
            }
        }
    }

    private void HandleButtonConnectionError(object connection, Exception error, string context)
    {
        if (LiveConnection != connection) return;
        DisconnectController(ConnectionMessage(error, context));
    }
}
