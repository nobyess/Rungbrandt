using System.Text;
using Avalonia.Controls;
using LadderEditor.Core;

namespace LadderEditor;

public sealed partial class MainWindow
{
    private const string SimulatorDownloadNextStep = "Click OK to run the simulator and monitor the project.";

    private sealed record ProjectDownload(string? Document, byte[]? Image, IReadOnlyList<string> Warnings,
        TargetBuildSummary? Summary);

    private static Task<ProjectDownload> PrepareProjectDownloadAsync(ControllerConnection connection, LadderProject project,
        CancellationToken cancellationToken = default)
    {
        var document = ProjectFile.Serialize(project);
        var identity = connection.Identity;
        return Task.Run(() =>
        {
            var snapshot = ProjectFile.Deserialize(document);
            var buildTarget = BuildCenter.ActiveTarget(snapshot);
            if (identity is { ImageTarget: { } target })
            {
                if (snapshot.Target != target.Profile)
                {
                    var name = BoardProfiles.Find(target.Profile)?.Name ?? target.Profile.ProfileId;
                    throw new InvalidDataException($"Select {name} profile revision {target.Profile.Revision} before downloading to this controller.");
                }
                var result = BuildCenter.PrepareEsp32Download(snapshot, target.MaximumBytes, identity.BytecodeVersion,
                    includeProject: identity.SupportsProjectUpload);
                return new ProjectDownload(null, result.Payload, result.Warnings, Summary(result, BuildSystem.VmLimited));
            }

            var simulator = BuildCenter.PrepareSimulatorDownload(snapshot, ControllerProtocol.MaximumProjectDownloadBytes);
            return new ProjectDownload(Encoding.UTF8.GetString(simulator.Payload), null, simulator.Warnings,
                Summary(simulator, BuildSystem.VmAdvanced));

            TargetBuildSummary? Summary(BuildResult result, BuildSystem system) => buildTarget is not null && buildTarget.System == system
                ? result.Summarize(system, BuildCenter.InputFingerprint(snapshot, buildTarget), DateTimeOffset.UtcNow)
                : null;
        }, cancellationToken);
    }

    private static Task<string?> SendProjectDownloadAsync(ControllerConnection connection, ProjectDownload download, Guid expectedRevision) =>
        download.Image is { } image ? connection.DownloadImageAsync(expectedRevision, image) :
            connection.ExecuteAsync(ControllerCommand.Download, value: download.Document, targetId: expectedRevision);

    internal bool HasDownloadWarnings(IReadOnlyList<string> buildWarnings) => buildWarnings.Count != 0 ||
        ProjectDiagnostics.Any(diagnostic => diagnostic.Level == DiagnosticLevel.Warning &&
            (diagnostic.TargetId is null || diagnostic.TargetId == Project.ActiveBuildTargetId));

    private async Task<ProjectDownload?> PrepareConfirmedDownloadAsync(Window owner, ControllerConnection connection,
        LadderProject project, Func<bool> isCurrent, CancellationToken cancellationToken = default)
    {
        if (project.Revision == _blankRevision)
        {
            _blankRevision = null;
            Refresh(tree: false);
        }
        Status("Building project…");
        ProjectDownload? download = null;
        var build = await OperationProgressDialog.BuildAsync(owner, project.Name, async progress =>
        {
            progress.Report("Building the project for the selected controller…");
            var prepared = await PrepareProjectDownloadAsync(connection, project);
            await progress.CheckpointAsync();
            if (!isCurrent()) return "The project or controller changed. Review it before downloading again.";

            RecordDownloadBuild(project, prepared);
            download = prepared;
            return null;
        }, cancellationToken);

        if (build == OperationProgressResult.Failed) Status("Build failed.");
        else if (build == OperationProgressResult.Canceled) Status("Build canceled.");
        else Status("Build complete.");
        if (build != OperationProgressResult.Accepted || download is null || !isCurrent() || cancellationToken.IsCancellationRequested)
            return null;
        var message = IsBuiltInSimulatorConnection(connection)
            ? $"Download {project.Name} to the simulator? This replaces its program and tag values. " +
              "Click OK after the download to start the simulator."
            : $"Download {project.Name} to {connection.Endpoint}? This takes the controller offline for the download, " +
              "replaces its program and tag values, and leaves it in Stop.";
        if (await DownloadConfirmationDialog.ConfirmAsync(this, owner, message, HasDownloadWarnings(download.Warnings), cancellationToken))
            return download;
        Status("Download canceled.");
        return null;
    }

    private void RecordDownloadBuild(LadderProject project, ProjectDownload download)
    {
        if (project.ActiveBuildTargetId is Guid targetId && download.Summary is { } summary)
            RecordBuildSummary(project, targetId, summary);
    }

    private async Task<(SimulatorSnapshot Snapshot, bool RunSimulator)?> ReconcileProjectAsync(Window owner, ControllerConnection connection,
        SimulatorSnapshot snapshot, CancellationToken cancellationToken, bool downloadToSimulator)
    {
        var localProject = Project;
        var localRevision = Project.Revision;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = lifetime.Token;
        InvalidDataException? connectionFailure = null;
        var transferring = false;
        var runSimulator = false;
        var keepAlive = KeepAliveAsync();
        bool transferred;
        try
        {
            var choice = downloadToSimulator ? ProjectMismatchChoice.Download :
                await ProjectMismatchDialog.ShowAsync(owner, "Project Mismatch", Options, UploadAsync, token);
            transferred = !token.IsCancellationRequested && (choice == ProjectMismatchChoice.Upload ||
                choice == ProjectMismatchChoice.Download && await DownloadAsync());
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            transferred = false;
        }
        catch (Exception exception) when (IsFileError(exception) && exception is not InvalidDataException)
        {
            throw new InvalidDataException(exception.Message, exception);
        }
        finally
        {
            lifetime.Cancel();
            await keepAlive;
        }
        if (connectionFailure is not null) throw connectionFailure;
        return transferred && !cancellationToken.IsCancellationRequested ? (snapshot, runSimulator) : null;

        ProjectMismatchOptions Options()
        {
            var blocked = TransferRestriction();
            var uploadError = blocked ?? (snapshot.Revision == Guid.Empty ? "The controller has no program to upload." : null)
                ?? (connection.Identity?.SupportsProjectUpload != true ? "This controller does not support project uploads." : null);
            var loaded = snapshot.Revision == Guid.Empty ? "The controller has no project loaded." :
                "The controller program differs from the open project.";
            var description = $"{loaded}\n\nChoose Download to build {localProject.Name} for {connection.Endpoint}.";
            return new(description, uploadError, blocked);
        }

        string? TransferRestriction() => Project != localProject || Project.Revision != localRevision
            ? "The open project changed. Close this dialog and connect again."
            : OnlineDraft is not null || _pendingOnlineChange is not null || _onlineEditBusy
                ? "Finish or cancel the pending online edit before transferring a project." : null;

        async Task<string?> UploadAsync(Window dialog)
        {
            if (Options().UploadRestriction is { } unavailable) return unavailable;
            var expected = snapshot;
            try
            {
                if (!await CanReplaceAsync(dialog)) return "Upload canceled. The open project is still loaded.";
            }
            catch (Exception exception) when (IsFileError(exception)) { return exception.Message; }

            return await TransferAsync(async () =>
            {
                snapshot = await connection.ReadAsync();
                token.ThrowIfCancellationRequested();
                if (ProgramChanged(expected, snapshot))
                    return "The controller program changed. Review the current state before uploading.";
                var reply = await connection.UploadAsync();
                token.ThrowIfCancellationRequested();
                if (reply.Project is not { } document) return reply.Error ?? "The controller returned an empty upload.";
                LadderProject uploaded;
                try { uploaded = ProjectFile.Deserialize(document); }
                catch (Exception exception) when (IsFileError(exception))
                {
                    return $"Could not open the controller project. {exception.Message}";
                }
                if (UploadedProjectTargetError(connection.Identity!, uploaded) is { } targetError) return targetError;
                snapshot = await connection.ReadAsync();
                token.ThrowIfCancellationRequested();
                if (ProgramChanged(expected, snapshot) || uploaded.Revision != snapshot.Revision || !MatchesControllerProject(snapshot, uploaded))
                    return "The uploaded project does not match the current controller program. Review the controller before trying again.";
                if (TransferRestriction() is { } restricted) return restricted;

                LoadUploadedProject(uploaded);
                return null;
            });
        }

        async Task<bool> DownloadAsync()
        {
            if (TransferRestriction() is { } unavailable) throw new InvalidDataException(unavailable);
            var expected = snapshot;
            var prepared = await PrepareConfirmedDownloadAsync(owner, connection, localProject,
                () => TransferRestriction() is null, token);
            if (prepared is null || token.IsCancellationRequested) return false;
            var result = await OperationProgressDialog.DownloadAsync(owner, localProject.Name, progress => TransferAsync(async () =>
            {
                progress.Report("Checking the controller state…");
                snapshot = await connection.ReadAsync();
                await CheckpointAsync(progress);
                if (ProgramChanged(expected, snapshot) || expected.Mode != snapshot.Mode)
                    return "The controller program or mode changed. Review the current state before downloading.";
                if (TransferRestriction() is { } restricted) return restricted;

                if (snapshot.Mode != SimulatorMode.Stop)
                {
                    var command = snapshot.Mode == SimulatorMode.Fault ? ControllerCommand.ClearFault : ControllerCommand.Stop;
                    progress.Report("Putting the controller in Stop…");
                    var error = await connection.ExecuteAsync(command);
                    if (error is not null) return error;
                    await CheckpointAsync(progress);
                    snapshot = await connection.ReadAsync();
                    if (ProgramChanged(expected, snapshot) || snapshot.Mode != SimulatorMode.Stop)
                        return "The controller state changed before the download. Review the current state and try again.";
                    if (TransferRestriction() is { } changed) return changed;
                }

                await CheckpointAsync(progress);
                progress.Report("Downloading the project…");
                var downloadFailure = await SendProjectDownloadAsync(connection, prepared, snapshot.Revision);
                if (downloadFailure is not null) return downloadFailure;
                await CheckpointAsync(progress);
                progress.Report("Verifying the downloaded project…");
                snapshot = await connection.ReadAsync();
                token.ThrowIfCancellationRequested();
                if (!MatchesControllerProject(snapshot, localProject))
                    return "The controller did not confirm that it loaded the open project. Review the current state before retrying.";
                if (IsBuiltInSimulatorConnection(connection)) progress.SuccessNextStep = SimulatorDownloadNextStep;
                return null;
            }, progress), token);
            if (result == OperationProgressResult.Canceled) Status("Download canceled.");
            if (result == OperationProgressResult.Failed) Status("Download failed.");
            runSimulator = result == OperationProgressResult.Accepted && IsBuiltInSimulatorConnection(connection);
            return result is OperationProgressResult.Completed or OperationProgressResult.Accepted;
        }

        async Task CheckpointAsync(OperationProgress progress)
        {
            transferring = false;
            try { await progress.CheckpointAsync(); }
            finally { transferring = true; }
        }

        async Task<string?> TransferAsync(Func<Task<string?>> transfer, OperationProgress? progress = null)
        {
            if (token.IsCancellationRequested) return "The connection attempt ended.";
            if (TransferRestriction() is { } restricted) return restricted;
            transferring = true;
            try { return await transfer(); }
            catch (Exception exception) when (IsConnectionError(exception) &&
                !(exception is OperationCanceledException && progress?.StopRequested == true))
            {
                Abort(exception, "The controller did not confirm the project transfer. Reconnect to check the loaded program.");
                return exception.Message;
            }
            finally { transferring = false; }
        }

        async Task KeepAliveAsync()
        {
            // Leave time for scheduling and network delays before the ESP32's three-second idle timeout.
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try
            {
                while (await timer.WaitForNextTickAsync(token))
                    if (!transferring) await connection.ReadAsync();
            }
            catch (Exception exception) when (IsConnectionError(exception))
            {
                Abort(exception, "The controller stopped responding during project transfer.");
            }
        }

        void Abort(Exception exception, string context)
        {
            if (token.IsCancellationRequested) return;
            connectionFailure = new InvalidDataException(ConnectionMessage(exception, context), exception);
            lifetime.Cancel();
        }
    }
}
