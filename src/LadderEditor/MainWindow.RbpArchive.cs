using Avalonia.Controls;
using LadderEditor.Core;
using RbpConnection = global::Rbp.Client.Connection;
using RbpPeer = global::Rbp.Client.Peer;

namespace LadderEditor;

public sealed partial class MainWindow
{
    private static string UploadedRbpStatus(LadderProject project) =>
        $"Uploaded {project.Name} and went online. Use Save or Save As to keep a project file.";

    private static async Task<(LadderProject Project, NativeLadderBuild Build)> RecoverRbpProjectAsync(byte[] bytes, string expectedBuild,
        RbpPeer peer, LadderProject original, ProjectBuildTarget target, string address, bool usb, CancellationToken token)
    {
        // Unpack and rebuild a separate document. Neither a bad transfer nor a
        // mismatched controller should change the user's current project.
        var snapshot = ProjectFile.Serialize(original);
        var (uploaded, build) = await Task.Run(() =>
            RbpProjectArchive.UnpackAndVerify(bytes, expectedBuild, ProjectFile.Deserialize(snapshot)), token);
        var recovered = BuildCenter.ActiveTarget(uploaded);
        if (recovered is null || recovered.Board != target.Board || peer.Project != uploaded.Id.ToString("N") ||
            !BuildCenter.SupportsRbpProjectUpload(recovered) || !BuildCenter.UsesNativeProject(recovered) ||
            !usb && (original.Id != uploaded.Id || recovered.Id != target.Id || !BuildCenter.UsesRbpSecureTcp(recovered)))
            throw new InvalidDataException("The stored project does not match the selected board or paired target.");
        BuildCenter.SetControllerPath(uploaded, address);
        if (usb) recovered.DownloadPath = address;
        return (uploaded, build);
    }

    private async Task ResolveRbpArchiveAsync(ProjectBuildTarget target, string address, string? port,
        RbpConnection link, RbpPeer peer, string running, Func<bool> current, Func<bool> sameSelection,
        Func<bool> beginDownload, Func<LadderProject, NativeLadderBuild, Task> attach, CancellationToken token)
    {
        if (_workspace.Content is not BuildCenterView view || view.DisplayedTargetId != target.Id)
            OpenBuildTarget(target.Id);
        if (_buildTargetView is not { } buildCenter || !current()) return;

        // Keep the exact session open while the operator considers the choice
        // or saves local changes. Reopening a USB port can restart the board.
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
        var keepAlive = KeepAliveAsync();
        try
        {
            await buildCenter.ResolveNativeConnectionMismatchAsync(target, port, UploadAsync,
                () => { waiting.Cancel(); return beginDownload(); }, sameSelection, token);
        }
        finally
        {
            waiting.Cancel();
            await keepAlive;
        }

        async Task KeepAliveAsync()
        {
            try
            {
                while (!waiting.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(8), waiting.Token);
                    await link.StatusAsync(token);
                }
            }
            catch (Exception ex) when (IsConnectionError(ex) || IsFileError(ex))
            {
                // The upload callback will independently verify the live session.
            }
        }

        async Task<string?> UploadAsync(Window owner)
        {
            if (!await CanReplaceAsync(owner)) return "Upload canceled. The open project is unchanged.";
            if (!current()) return "The controller connection changed. Connect again to upload.";
            waiting.Cancel();
            await keepAlive;
            if (await link.ReadBuildIdAsync(token) != running)
                return "The running program changed. Reconnect before uploading.";
            var bytes = await link.ReadProjectArchiveAsync(RbpProjectArchive.MaximumCompressedBytes, token);
            if (!current()) return "The controller connection changed. The open project is unchanged.";
            var (uploaded, recovered) = await RecoverRbpProjectAsync(bytes, running, peer, Project, target, address, port != null, token);
            if (!current() || recovered.BuildId != running)
                return "The controller or project changed. Reconnect before uploading.";
            // Attach verifies the build again and binds all slots before replacing the document.
            await attach(uploaded, recovered);
            return null;
        }
    }

    private async Task UploadConnectedRbpProjectAsync(RbpSession session)
    {
        if (session.Monitor is not { CanUpload: true } monitor || BuildCenter.ActiveTarget(Project) is not { } target) return;
        var original = Project;
        var revision = original.Revision;
        var token = session.Token;
        _uploading = true;
        PublishSimulation(Simulation);
        try
        {
            if (!await CanReplaceAsync() || !Current()) return;
            session.TransferringArchive = true;
            ReleaseMomentaryButtons();
            PublishSimulation(Simulation);
            Status("Uploading the editable project from controller flash…");
            var bytes = await monitor.ReadArchiveAsync(session.BuildId, token);
            if (!Current()) return;
            var (uploaded, _) = await RecoverRbpProjectAsync(bytes, session.BuildId, monitor.Peer, original, target,
                session.Address, session.Usb, token);
            if (!Current()) return;
            LoadProject(uploaded, path: null, savedRevision: Guid.Empty);
            session.VerifiedRevision = uploaded.Revision;
            PublishSimulation(RbpSnapshot(session));
            QueueWatchRefresh();
            Status(UploadedRbpStatus(uploaded));
        }
        catch (Exception error) when (IsConnectionError(error) || IsFileError(error))
        {
            if (!Current()) return;
            var message = ConnectionMessage(error, "Upload failed. The open project is unchanged.");
            if (monitor.Closed.IsCancellationRequested) DisconnectController(message);
            else Status(message);
        }
        finally
        {
            session.TransferringArchive = false;
            _uploading = false;
            PublishSimulation(Simulation);
        }

        bool Current() => !token.IsCancellationRequested && _rbpSession == session && session.Monitor == monitor &&
            original == Project && original.Revision == revision && BuildCenter.ActiveTarget(Project) == target;
    }
}
