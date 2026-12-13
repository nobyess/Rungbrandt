using System.Diagnostics;
using System.Text.Json;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed class SimulatorSession : IDisposable
{
    private static readonly TimeSpan ScanPeriod = TimeSpan.FromMilliseconds(20);
    private const long CheckpointMilliseconds = 1000;
    private readonly CancellationTokenSource _stop = new();
    private readonly SimulatorStorage _storage;
    private readonly Task _loop;

    public SimulatorSession(string storagePath)
    {
        _storage = new SimulatorStorage(storagePath);
        try
        {
            try { Runtime = new SimulatorRuntime(_storage.Load(), _storage.Save); }
            catch (Exception exception) when (IsStorageError(exception) || exception is JsonException)
            {
                RestoreError = $"Could not restore the simulator. {exception.Message}";
                Runtime = new SimulatorRuntime(null, _storage.Save);
            }
            Transport = new SimulatorTransport(Runtime);
            _loop = Task.Run(ScanAsync);
        }
        catch
        {
            _storage.Dispose();
            throw;
        }
    }

    public SimulatorRuntime Runtime { get; }
    public SimulatorTransport Transport { get; }
    public string? RestoreError { get; }
    public volatile string? CheckpointError;

    private async Task ScanAsync()
    {
        using var timer = new PeriodicTimer(ScanPeriod);
        var clock = Stopwatch.StartNew();
        var previous = clock.ElapsedMilliseconds;
        var nextCheckpoint = previous + CheckpointMilliseconds;
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                var now = clock.ElapsedMilliseconds;
                Runtime.Scan(TimeSpan.FromMilliseconds(now - previous));
                previous = now;
                if (now >= nextCheckpoint)
                {
                    Checkpoint();
                    nextCheckpoint = now + CheckpointMilliseconds;
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private void Checkpoint()
    {
        try
        {
            Runtime.Checkpoint();
            CheckpointError = null;
        }
        catch (Exception exception) when (IsStorageError(exception))
        {
            CheckpointError = $"Could not save simulator state. {exception.Message}";
        }
    }

    private static bool IsStorageError(Exception exception) => exception is IOException or InvalidDataException or UnauthorizedAccessException;

    public void Dispose()
    {
        Transport.Dispose();
        _stop.Cancel();
        _loop.GetAwaiter().GetResult();
        Runtime.Stop();
        Checkpoint();
        _storage.Dispose();
        _stop.Dispose();
    }
}
