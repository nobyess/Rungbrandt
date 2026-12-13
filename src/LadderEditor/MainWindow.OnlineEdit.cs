using System.Net;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed class OnlineRungDraft(LadderProject project, IPEndPoint endpoint, Guid baseRevision, Guid routineId, Guid rungId, int? index, bool remove)
{
    public LadderProject Project { get; set; } = project;
    public IPEndPoint Endpoint { get; } = endpoint;
    public Guid BaseRevision { get; set; } = baseRevision;
    public Guid RoutineId { get; } = routineId;
    public Guid RungId { get; } = rungId;
    public bool Remove { get; } = remove;
    public OnlineRungChange? Verified { get; set; }

    private Rung Rung => Project.Routines.Single(routine => routine.Id == RoutineId).Rungs.Single(rung => rung.Id == RungId);

    public OnlineRungChange MakeChange() => new(BaseRevision, Guid.NewGuid(), RoutineId, RungId, index,
        Remove ? null : Rung);

}

public sealed partial class MainWindow
{
    private sealed record PendingChange(IPEndPoint Endpoint, OnlineProjectChange Change, LadderProject Candidate);
    private PendingChange? _pendingOnlineChange;
    private bool _onlineEditBusy;

    internal OnlineRungDraft? OnlineDraft { get; private set; }
    internal bool OnlineEditingLocked => IsControllerConnected || IsNativeFlashing || _controllerConnectCancellation is not null ||
        OnlineDraft is not null || _pendingOnlineChange is not null;
    internal static bool SupportsOnlineProgramChangesFor(ProjectBuildTarget? target) =>
        SimulatorRuntime.SupportsOnlineProgramChanges && UsesBuiltInSimulator(target);
    private bool CanChangeLoadedProject => IsSimulatorTarget && SupportsOnlineProgramChangesFor(BuildCenter.ActiveTarget(Project));
    internal bool CanStartOnlineEdit => CanChangeLoadedProject && IsProjectOnline && !Downloading && !_uploading &&
        OnlineDraft is null && !_onlineEditBusy && _pendingOnlineChange is null;
    internal bool CanSubmitOnlineEdit => CanChangeLoadedProject && OnlineDraft is { } draft && Controller?.Endpoint.Equals(draft.Endpoint) == true &&
        IsProjectOnline && Simulation?.Revision == draft.BaseRevision && !_onlineEditBusy && _pendingOnlineChange is null;
    internal bool CanCancelOnlineEdit => OnlineDraft is not null && !_onlineEditBusy && _pendingOnlineChange is null;
    internal bool CanCreateOnlineTag => CanChangeLoadedProject && IsProjectOnline && !Downloading && !_uploading &&
        !_onlineEditBusy && _pendingOnlineChange is null && (OnlineDraft is null || CanSubmitOnlineEdit);

    internal bool IsDraftRung(Guid routineId, Guid rungId) =>
        OnlineDraft is { } draft && draft.RoutineId == routineId && draft.RungId == rungId;

    internal bool CanEditRung(Guid routineId, Guid rungId) =>
        !OnlineEditingLocked || CanChangeLoadedProject && OnlineDraft is { Remove: false } && IsDraftRung(routineId, rungId) &&
            !_onlineEditBusy && _pendingOnlineChange is null;

    internal string ProgramEditUnavailableMessage(string fallback) =>
        IsNativeMonitorConnected ? "Disconnect to edit the project, then flash the updated program." :
        IsSimulatorTarget && !SimulatorRuntime.SupportsOnlineProgramChanges ? SimulatorRuntime.OnlineProgramChangesDisabledMessage :
        Controller?.Identity?.ImageTarget is not null ? "Edit the project offline, then download it while the ESP32 is stopped." :
        fallback;

    internal bool BeginOnlineRungEdit(Guid routineId, Rung rung, int? insertAt = null, bool remove = false)
    {
        if (!CanStartOnlineEdit || Controller is not { } controller)
        {
            Status(ProgramEditUnavailableMessage(OnlineDraft is not null ? "Finish or cancel the pending rung edit first." :
                "Connect to the loaded project or download the open project to edit a rung online."));
            return false;
        }

        var project = ProjectFile.Deserialize(ProjectFile.Serialize(Project));
        if (insertAt is int index) project.Routines.Single(routine => routine.Id == routineId).Rungs.Insert(index, rung);
        OnlineDraft = new(project, controller.Endpoint, Simulation!.Revision, routineId, rung.Id, insertAt, remove);
        Refresh(false);
        Status("Edit the rung draft, then choose Verify and Apply.");
        return true;
    }

    internal void EditRung(Guid routineId, Guid rungId, Action change, string message)
    {
        if (!CanEditRung(routineId, rungId))
        {
            Status(ProgramEditUnavailableMessage("Right-click the rung number and choose Edit Rung to change its logic."));
            return;
        }
        if (OnlineDraft is not { } draft)
        {
            Edit(change, message);
            return;
        }

        var before = ProjectFile.Serialize(draft.Project);
        change();
        var error = ProjectRules.ShapeError(draft.Project);
        if (error is not null)
        {
            draft.Project = ProjectFile.Deserialize(before);
            draft.Verified = null;
            message = error;
        }
        else if (before != ProjectFile.Serialize(draft.Project))
        {
            draft.Verified = null;
        }
        Refresh(false);
        Status(message);
    }

    internal async Task VerifyOnlineEditAsync()
    {
        if (!CanSubmitOnlineEdit || OnlineDraft is not { } draft) return;
        draft.Verified = null;
        var change = draft.MakeChange();
        _onlineEditBusy = true;
        Refresh(false);
        try
        {
            var error = await SendControllerCommandAsync(ControllerCommand.VerifyOnlineChange, value: ProjectFile.SerializeOnlineChange(change));
            if (OnlineDraft != draft) return;
            if (error is null) draft.Verified = change;
            Status(error ?? "Rung verified. Choose Apply to activate the change.");
        }
        finally
        {
            _onlineEditBusy = false;
            Refresh(false);
        }
    }

    internal async Task ApplyOnlineEditAsync()
    {
        if (!CanSubmitOnlineEdit || OnlineDraft?.Verified is not { } change) return;
        await SubmitOnlineChangeAsync(change);
    }

    internal void CancelOnlineEdit()
    {
        if (!CanCancelOnlineEdit) return;
        OnlineDraft = null;
        Refresh(false);
        Status("Rung draft canceled.");
    }

    internal async Task<bool> CreateOnlineTagAsync(Guid? routineId, Tag tag)
    {
        if (!CanCreateOnlineTag || Simulation is not { } snapshot)
        {
            Status(ProgramEditUnavailableMessage("Reconnect to the active controller before creating a live tag."));
            return false;
        }
        return await SubmitOnlineChangeAsync(new OnlineTagCreation(snapshot.Revision, Guid.NewGuid(), routineId, tag.Id, tag.Name, tag.Type));
    }

    private async Task<bool> SubmitOnlineChangeAsync(OnlineProjectChange change)
    {
        if (!CanChangeLoadedProject || Controller is not { } controller) return false;
        var candidate = ProjectFile.Deserialize(ProjectFile.Serialize(Project));
        candidate.Revision = change.BaseRevision;
        change.ApplyTo(candidate);
        var pending = new PendingChange(controller.Endpoint, change, candidate);
        _pendingOnlineChange = pending;
        _onlineEditBusy = true;
        Refresh(false);
        try
        {
            var error = await SendControllerCommandAsync(ControllerCommand.ApplyOnlineChange, value: ProjectFile.SerializeOnlineChange(change));
            if (error is null) CompleteOnlineChange(pending);
            else if (_pendingOnlineChange == pending)
            {
                if (Controller == controller) _pendingOnlineChange = null;
                Status(Controller == controller ? error : $"{error} Reconnect to confirm the active revision.");
            }
            return Project.Revision == change.Revision;
        }
        finally
        {
            _onlineEditBusy = false;
            Refresh(false);
        }
    }

    private void ObserveOnlineRevision(SimulatorSnapshot? snapshot, IPEndPoint? endpoint)
    {
        if (snapshot is null || _pendingOnlineChange is not { } pending || endpoint?.Equals(pending.Endpoint) != true) return;
        if (snapshot.Revision == pending.Change.Revision) CompleteOnlineChange(pending);
        else if (!_onlineEditBusy)
        {
            _pendingOnlineChange = null;
            Refresh(false);
        }
    }

    private void CompleteOnlineChange(PendingChange pending)
    {
        if (_pendingOnlineChange != pending) return;
        _pendingOnlineChange = null;
        _undo.Push(ProjectFile.Serialize(Project));
        _redo.Clear();
        Project = pending.Candidate;
        if (pending.Change is OnlineTagCreation tag)
        {
            if (OnlineDraft is { } draft)
            {
                draft.Project.Revision = tag.BaseRevision;
                tag.ApplyTo(draft.Project);
                draft.BaseRevision = tag.Revision;
                draft.Verified = null;
            }
            Status($"Created live tag {tag.Name}.");
        }
        else
        {
            OnlineDraft = null;
            Status("Rung change applied.");
        }
        Refresh(true);
    }

    private void DiscardOnlineEdit()
    {
        OnlineDraft = null;
        _pendingOnlineChange = null;
    }
}
