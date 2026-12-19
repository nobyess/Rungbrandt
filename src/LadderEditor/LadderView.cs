using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed partial class LadderView : UserControl, IProjectView, ILiveValuesView
{
    private readonly MainWindow _host;
    private readonly Guid _routineId;
    private readonly LadderSurface _canvas = new();
    private readonly Canvas _valueOverlay = new() { IsVisible = false };
    private readonly ScrollViewer _scroll;
    private readonly Grid _layout = Ui.Grid("*", "Auto,*,Auto");
    private readonly Border _inspector = new();
    private readonly InstructionRibbon _ribbon;
    private readonly Border _onlineEditBar;
    private readonly TextBlock _onlineEditLabel = Ui.Text("", true);
    private readonly Button _verifyEdit;
    private readonly Button _applyEdit;
    private readonly Button _cancelEdit;
    private Guid _rung;
    private Guid _sequence;
    private int _anchor = -1;
    private int _end = -1;
    private int _slot;
    private bool _rungHeader;
    private int? _rungSlot;
    private int _selectionVersion;
    private HashSet<Guid> _selected = [];
    private BranchTarget? _branchTarget;
    private PickerPopup? _picker;
    private (TextBox Input, Guid Instruction, InstructionEditField Field)? _valueEdit;
    private (object? Connection, Guid? LiveRevision, bool EditingLocked, bool MonitorBusy) _liveValueContext;
    private Rung[] _watchedRungs = [];
    private LadderLiveValues? _liveValues;

    private OnlineRungDraft? Draft => _host.OnlineDraft is { } draft && draft.RoutineId == _routineId ? draft : null;
    private LadderProject Document => Draft?.Project ?? _host.Project;
    private Routine Routine => Document.Routines.Single(routine => routine.Id == _routineId);

    public LadderView(MainWindow host, Guid routineId)
    {
        _host = host;
        _routineId = routineId;
        _ribbon = new(_host.Favorites, ExecuteRibbonCommand, OpenInstructionPicker, _host.Status);
        _canvas.Picked += (hit, extend, edit) =>
        {
            Pick(hit, extend, edit);
            if (hit.RungHeader) _ribbon.ShowRungTools();
        };
        _canvas.MomentaryButtonPressed += _host.PressMomentaryButton;
        _canvas.MomentaryButtonReleased += _host.ReleaseMomentaryButton;
        _canvas.SwitchClicked += async (hit, instruction) =>
        {
            if (Catalog.Instruction(instruction.Definition)?.BooleanOperand is { } operand)
                await ToggleInstructionAsync(hit, instruction, operand, instruction.Operands.GetValueOrDefault(operand.Name), _host.LiveConnection);
        };
        _canvas.InstructionContextRequested += async (hit, instruction, position, field) =>
            await OpenInstructionMenuAsync(hit, instruction, position, field);
        _canvas.RungContextRequested += OpenRungMenu;
        _canvas.RungCommentEditRequested += async rung => await OpenRungCommentAsync(rung);
        _canvas.RungEditRequested += rung =>
        {
            if (_host.Controller is not null) StageRung(rung);
        };
        _canvas.RungSlotPicked += (index, activate) =>
        {
            PickRungSlot(index, activate);
            if (!activate) _ribbon.ShowRungTools();
        };
        _canvas.RungSlotContextRequested += async (index, position) => await OpenRungSlotMenuAsync(index, position);
        _canvas.WireContextRequested += async (hit, position) => await OpenWireMenuAsync(hit, position);
        _canvas.BranchTargetPicked += (target, activate) =>
        {
            PickBranchTarget(target, activate);
            if (!activate && IsSelectedBranchTarget(target)) _ribbon.ShowRungTools();
        };
        _canvas.BranchContextRequested += async (target, position) => await OpenBranchMenuAsync(target, position);
        _canvas.BranchResizeRequested += ResizeBranch;
        _canvas.InstructionPickerRequested += OpenInstructionPicker;
        _canvas.DeletePressed += Delete;
        _canvas.CopyPressed += async cut => await CopySelectionAsync(cut);
        _canvas.PastePressed += async () => await PasteSelectionAsync();
        DetachedFromVisualTree += (_, _) =>
        {
            _pendingZoomOffset = null;
            ClosePicker();
            CloseValueEditor();
        };
        _zoomLayer.Child = new Grid { Children = { _canvas, _valueOverlay } };
        _scroll = new ScrollViewer
        {
            // The canvas spans every rung. Reveal the active field or cursor instead of the whole canvas on focus.
            BringIntoViewOnFocusChange = false,
            Content = _zoomLayer, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        _scroll.AddHandler(PointerWheelChangedEvent, OnZoomWheel, RoutingStrategies.Tunnel);
        _scroll.PropertyChanged += (_, args) =>
        {
            if (args.Property == ScrollViewer.ViewportProperty) UpdateZoom();
            if (args.Property == ScrollViewer.OffsetProperty || args.Property == ScrollViewer.ViewportProperty)
                _host.QueueWatchRefresh();
        };

        _verifyEdit = Ui.Button("Verify", async () => await _host.VerifyOnlineEditAsync());
        _applyEdit = Ui.Button("Apply", async () => await _host.ApplyOnlineEditAsync());
        ShellStyle.PrimaryAction(_applyEdit);
        _cancelEdit = Ui.Button("Cancel", _host.CancelOnlineEdit);
        _onlineEditBar = ShellStyle.EditBar(new WrapPanel
        {
            ItemSpacing = 10, LineSpacing = 5,
            Children = { _onlineEditLabel, Ui.Row(_verifyEdit, _applyEdit, _cancelEdit) }
        }, top: true);

        _layout.Place(new StackPanel { Children = { _ribbon, _onlineEditBar } }, 0);
        _layout.Place(_scroll, 0, 1);
        _layout.Place(_inspector, 0, 2);
        Content = _layout;
        Refresh();
    }

    internal bool ShowsInstructionRibbon => _ribbon.IsVisible;
    internal InstructionDefinition? SelectedInstruction { get; private set; }

    internal bool FocusCanvas() => _canvas.Focus();

    private (Rung? Rung, LadderPath? Path) Location()
    {
        var rung = Routine.Rungs.Find(rung => rung.Id == _rung);
        return (rung, rung is null ? null : ProjectRules.Paths(rung.Body).FirstOrDefault(path => path.Id == _sequence));
    }

    public void Refresh()
    {
        ClosePicker();
        CloseValueEditor();
        _branchTarget = null;
        _rungSlot = null;
        var (rung, path) = Location();
        if (rung is null || path is null)
        {
            rung ??= Routine.Rungs.FirstOrDefault();
            SetLocation(rung, rung?.Body, rung?.Body.Elements.Count ?? 0);
            _rungHeader = rung is not null;
        }
        else if (_selected.Count > 0)
        {
            var indices = path.Elements.Select((element, index) => (element, index))
                .Where(pair => _selected.Contains(pair.element.Id)).Select(pair => pair.index).ToArray();
            _anchor = indices.Length > 0 ? indices[0] : -1;
            _end = indices.Length > 0 ? indices[^1] : -1;
            if (_end >= 0) _slot = _end + 1;
            _selected.IntersectWith(path.Elements.Select(element => element.Id));
        }
        _canvas.SetDocument(Document, Routine, _host.ProjectDiagnostics
            .Where(diagnostic => diagnostic.Level == DiagnosticLevel.Error && diagnostic.Routine?.Id == _routineId)
            .Select(diagnostic => diagnostic.Rung?.Id).OfType<Guid>());
        UpdateZoom();
        _liveValues = null;
        ShowSimulation();
        RefreshLiveValues();
        _host.QueueWatchRefresh();
        RefreshSelection();
    }

    internal void ShowSimulation()
    {
        var draft = Draft;
        _canvas.SetOnlineDraft(draft?.RungId, draft?.Remove == true);
        var canEditOffline = !_host.OnlineEditingLocked;
        Guid? editableRung = draft is not null && _host.CanEditRung(_routineId, draft.RungId) ? draft.RungId : null;
        _ribbon.IsVisible = canEditOffline || editableRung.HasValue;
        _canvas.SetInsertionMarkers(canEditOffline, editableRung);
        _canvas.SetLadderControlsAvailable(draft is null && _host.CanPressMomentaryButton,
            _host.IsControllerConnected ? _host.CanWriteLiveValues : !_host.OnlineEditingLocked);
        UpdateOnlineEditBar();
        var snapshot = _host.IsProjectOnline && !_host.Downloading ? _host.Simulation : null;
        _canvas.SetOnlineRun(snapshot?.Mode == SimulatorMode.Run && !_host.IsNativeRecovering);
        var context = (_host.LiveConnection, snapshot?.Revision, _host.OnlineEditingLocked, _host.NativeMonitorBusy);
        if (_liveValueContext == context) return;
        _liveValueContext = context;
        CloseValueEditor();
        RefreshLiveValues();
        RefreshSelection();
    }

    public IReadOnlyList<LiveReference> VisibleLiveReferences()
    {
        if (!_host.IsProjectOnline || _host.Downloading) return [];
        var rungs = _canvas.VisibleRungs(_scroll.Offset.Y / ZoomScale, _scroll.Viewport.Height / ZoomScale);
        if (_liveValues is null || !_watchedRungs.SequenceEqual(rungs))
        {
            _watchedRungs = rungs;
            _liveValues = new(Document, _routineId, rungs);
        }
        return _liveValues.References;
    }

    public void RefreshLiveValues()
    {
        var snapshot = _host.IsProjectOnline && !_host.Downloading ? _host.Simulation : null;
        if (snapshot is null)
        {
            _canvas.SetSimulation(null);
            return;
        }
        VisibleLiveReferences();
        _canvas.SetSimulation(snapshot with
        {
            Instructions = _liveValues!.Readouts(reference => _host.WatchedValue(reference, forDisplay: true))
        });
    }

    private void UpdateOnlineEditBar()
    {
        var draft = Draft;
        _onlineEditBar.IsVisible = draft is not null;
        if (draft is null) return;
        var number = Routine.Rungs.FindIndex(item => item.Id == draft.RungId) + 1;
        _onlineEditLabel.Text = draft.Remove ? $"Remove rung {number:000}" : $"Editing rung {number:000}";
        _verifyEdit.IsEnabled = _host.CanSubmitOnlineEdit;
        _applyEdit.IsEnabled = _host.CanSubmitOnlineEdit && draft.Verified is not null;
        _cancelEdit.IsEnabled = _host.CanCancelOnlineEdit;
    }

    private void SetLocation(Rung? rung, LadderPath? path, int slot)
    {
        _rung = rung?.Id ?? Guid.Empty;
        _sequence = path?.Id ?? Guid.Empty;
        _slot = slot;
        _anchor = _end = -1;
        _selected = [];
        _branchTarget = null;
        _rungSlot = null;
        _rungHeader = false;
    }

    private void Pick(LadderHit hit, bool extend, InstructionEditField? edit)
    {
        if (hit.Path.Id != _sequence || !extend || _anchor < 0 || hit.Element is null)
            SetLocation(hit.Rung, hit.Path, hit.Index);

        _rungHeader = hit.RungHeader;
        if (hit.Element is not null)
        {
            if (_anchor < 0) _anchor = hit.Index;
            _end = hit.Index;
            var (first, count) = SelectionRange();
            _selected = hit.Path.Elements.Skip(first).Take(count).Select(element => element.Id).ToHashSet();
            _slot = first + count;
        }
        RefreshSelection();
        if (edit is not { } target || extend || hit.Path.Elements[hit.Index] is not Instruction instruction ||
            Catalog.Instruction(instruction.Definition) is not { } definition) return;
        var field = target.Field;
        if (definition.Name == Sequencer.Name && field is InstructionField.SequencerLength or InstructionField.SequencerLoop)
            EditSequencerField(hit, instruction, field);
        else if (definition.Name == LeadLag.Name && field is InstructionField.LeadLagRotation or InstructionField.LeadLagTime)
            EditLeadLagField(hit, instruction, target);
        else if (definition.Name == "HYS" && field == InstructionField.HysteresisReverse)
        {
            if (!IsCurrentPath(hit.Rung, hit.Path) || !hit.Path.Elements.Contains(instruction)) return;
            var reverse = instruction.Hysteresis?.Reverse != true;
            _host.EditRung(_routineId, hit.Rung.Id, () => instruction.Hysteresis = new HysteresisSettings(reverse),
                "Updated HYS Reverse.");
        }
        else if (field is InstructionField.ActiveLow or InstructionField.HoldLast)
            ToggleShiftRegisterOption(hit, instruction, field);
        else if (field == InstructionField.Operand && definition.Operands.ElementAtOrDefault(target.OperandIndex) is { } operand)
            OpenPicker(instruction, operand, target.OperandIndex, definition.HasOperandRows
                ? _canvas.OperandRowBounds(instruction.Id, target.OperandIndex) ?? hit.Area : hit.Area);
        else if (field == InstructionField.Value && definition.Operands.ElementAtOrDefault(target.OperandIndex) is { } scalarOperand &&
            OperandReadout.Binding(instruction, scalarOperand.Name) is { Literal: null } scalarTag)
            OpenScalarValueEditor(instruction, scalarTag, target);
        else if (field == InstructionField.InstanceMember && definition.Name == PidLoop.Name &&
            instruction.Operands.GetValueOrDefault(PidLoop.Loop) is { Literal: null } loop)
        {
            var member = target.OperandIndex - definition.Operands.Length;
            if (member >= 0 && member < PidLoop.TuningMemberIds.Count)
                OpenScalarValueEditor(instruction, loop.WithMember(PidLoop.TuningMemberIds[member]), target);
        }
        else if (field is InstructionField.Preset or InstructionField.Accumulated && InstanceValueFields.For(definition) is { } fields)
            OpenInstanceValueEditor(instruction, fields, field);
    }

    private (int Index, int Count) SelectionRange() => _anchor < 0 || _end < 0
        ? (_slot, 0) : (Math.Min(_anchor, _end), Math.Abs(_anchor - _end) + 1);

    private int? PathInsertionIndex(LadderPath? path) =>
        path is not null && !_rungHeader && !_rungSlot.HasValue && _branchTarget is null
            ? Math.Clamp(_slot, 0, path.Elements.Count) : null;

    private string RungInsertionHint => _host.OnlineEditingLocked
        ? "Double-click this cursor or press Enter to stage a new rung."
        : "Double-click this cursor or press Enter to add a rung.";

    private static string BranchInsertionHint(BranchTargetKind kind) => kind == BranchTargetKind.AppendPath
        ? "Double-click the + or press Enter to add a path below."
        : "Double-click the + or press Enter to insert a path here.";

    private void RefreshSelection()
    {
        _selectionVersion++;
        SelectedInstruction = null;
        var (rung, path) = Location();
        var index = PathInsertionIndex(path);
        var target = _branchTarget;
        var editable = rung is not null && _host.CanEditRung(_routineId, rung.Id);
        var canChangeRungs = !_host.OnlineEditingLocked || _host.CanStartOnlineEdit;
        _canvas.Select(_rung, _sequence, index ?? -1, _selected, target, _rungSlot);
        UpdateRibbon(editable && index.HasValue, editable, canChangeRungs, target?.Kind);
        var selected = path?.Elements.Where(element => _selected.Contains(element.Id)).ToList() ?? [];

        _inspector.IsVisible = !_rungHeader;
        if (_rungHeader)
        {
            _inspector.Child = null;
            return;
        }

        Control content;
        string? deleteTip = null;
        var canEditDisplayedValue = false;
        if (_rungSlot.HasValue)
            content = Ui.Text(canChangeRungs ? $"{RungInsertionHint} Ctrl+V pastes a copied rung here." : "Rung insertion point.");
        else if (target is not null)
        {
            if (!target.IsInsertion) deleteTip = "Delete the selected branch path and its contents";
            content = Ui.Text(target.Kind switch
            {
                _ when !editable => target.IsInsertion ? "Branch insertion point." : "Branch path selected.",
                BranchTargetKind.InsertPath or BranchTargetKind.AppendPath => BranchInsertionHint(target.Kind),
                BranchTargetKind.Path when target.Shape.Branch.Paths.Count == 2 =>
                    "Deleting this path folds the remaining path into the rung.",
                _ => "Deleting this path removes all instructions on it."
            });
        }
        else if (selected.Count == 1 && selected[0] is Instruction instruction && Catalog.Instruction(instruction.Definition) is { } definition)
        {
            SelectedInstruction = definition;
            deleteTip = $"Delete the selected {definition.Name} instruction";
            var row = new WrapPanel { ItemSpacing = 6, LineSpacing = 4 };
            var name = Ui.Text(definition.Name, true);
            row.Children.Add(name);
            if (definition.HasOperandRows)
            {
                var details = string.Join(Environment.NewLine, definition.Operands.Select(operand =>
                    $"{operand.Name} · {OperandText(instruction, operand)}"));
                ToolTip.SetTip(name, editable ? $"{details}{Environment.NewLine}F2 to choose an operand." : details);
            }
            // Match the timer bar. Keep one identifying tag and leave the fields on the block.
            var primary = definition.Operands.Length == 1 ? definition.Operands[0] :
                definition.Operands.FirstOrDefault(operand => operand.Access == OperandAccess.Instance) ??
                definition.Operands.FirstOrDefault(operand => operand.Name is "Destination" or "Output");
            if (primary is not null)
            {
                var tag = Ui.Text(OperandText(instruction, primary));
                tag.MaxWidth = 350;
                ToolTip.SetTip(tag, tag.Text);
                row.Children.Add(tag);
            }
            if (definition.IsMomentaryButton)
                row.Children.Add(Ui.Text("Hold the ladder button in Run. Rung power passes while its tag is true."));
            var editHint = InstructionEditHint(instruction, definition, editable, out canEditDisplayedValue);
            if (editHint is not null)
            {
                var hint = Ui.Text(editHint);
                hint.TextWrapping = TextWrapping.Wrap;
                ShellStyle.Muted(hint);
                row.Children.Add(hint);
            }
            content = row;
        }
        else if (selected.Count == 1 && selected[0] is Branch)
        {
            deleteTip = "Delete the selected branch and all its paths";
            content = Ui.Text(editable ? "Double-click a rail gap to add a path. Drag a top junction to resize the branch." : "Branch selected.");
        }
        else if (selected.Count > 0)
        {
            deleteTip = "Delete the selected ladder elements";
            content = Ui.Text($"{selected.Count} selected", true);
        }
        else
            content = Ui.Text(rung is null ? "Select a rung cursor on the left rail." :
                editable ? "Select a wire to insert. Shift-click instructions to select a range." :
                "Select an instruction to inspect it. Shift-click instructions to select a range.");

        if (content is TextBlock text) text.TextWrapping = TextWrapping.Wrap;
        Button? remove = null;
        if (editable && deleteTip is not null)
        {
            var version = _selectionVersion;
            remove = ShellStyle.DeleteButton("Delete", deleteTip, () =>
            {
                if (version != _selectionVersion || !_host.CanEditRung(_routineId, _rung)) return;
                Delete();
                _canvas.Focus();
            });
        }
        _inspector.Child = remove is not null || canEditDisplayedValue
            ? ShellStyle.EditBar(content, remove)
            : ShellStyle.Band(content, new Thickness(10, 6), new Thickness(0, 1, 0, 0));
    }

    private string OperandText(Instruction instruction, OperandDefinition operand) =>
        OperandReadout.Binding(instruction, operand.Name) is { } binding
            ? TagReferences.Display(Document, Routine, binding)
            : LadderLayout.DefaultOperandText(instruction, operand) ?? "Unassigned";

    private string? InstructionEditHint(Instruction instruction, InstructionDefinition definition, bool editable,
        out bool canEditDisplayedValue)
    {
        if (InstanceValueFields.For(definition) is { } fields &&
            instruction.Operands.TryGetValue(fields.Operand.Name, out var instance))
        {
            canEditDisplayedValue = false;
            if (fields.Resolve(Document, Routine, instruction) is not { } values)
                return "PRE and ACC are unavailable for this reference.";
            var preset = fields.Member(instance, InstructionField.Preset);
            if (!CanEditValue(preset, reportError: false))
            {
                if (_host.IsControllerConnected) return _host.LiveValueWriteError(Document, preset);
                return Draft is not null ? "Reconnect to edit live values." : null;
            }
            canEditDisplayedValue = true;
            if (!editable) return "Double-click PRE or ACC to edit the live value.";
            const string hint = "Double-click the tag, PRE or ACC to edit.";
            return !_host.IsControllerConnected && instance.Steps.OfType<IndexStep>().Any(step => step.IndexTagId.HasValue)
                ? $"{TagReferences.Display(Document, Routine, values.Reference)} · {hint}" : hint;
        }

        canEditDisplayedValue = HasEditableDisplayedValue(instruction, definition);
        return (editable, canEditDisplayedValue) switch
        {
            (true, _) when definition.Name == Sequencer.Name => "Double-click the tag or Length to edit. Click Loop to toggle.",
            (true, _) when definition.Name == LeadLag.Name => "Click Rotation or double-click a time to edit.",
            (true, _) when definition.Name == "HYS" => "Double-click to edit. Click Reverse to toggle.",
            (true, true) => "Double-click an operand or writable value to edit.",
            (true, false) => "Double-click an operand to edit it.",
            (false, true) => "Double-click a writable value to edit it.",
            _ => null
        };
    }

    private bool HasEditableDisplayedValue(Instruction instruction, InstructionDefinition definition)
    {
        if (!definition.HasOperandRows) return false;

        for (var index = 0; index < definition.Operands.Length; index++)
        {
            var binding = OperandReadout.Binding(instruction, definition.Operands[index].Name);
            if (binding is { Literal: null } && HasEditableValue(binding, index)) return true;
        }
        return definition.Name == PidLoop.Name && instruction.Operands.GetValueOrDefault(PidLoop.Loop) is { Literal: null } loop &&
            PidLoop.TuningMemberIds.Select((member, index) => HasEditableValue(loop.WithMember(member), definition.Operands.Length + index)).Any(editable => editable);

        bool HasEditableValue(OperandBinding binding, int index) => _canvas.NumericOperandValue(instruction.Id, index) is not null &&
            CanEditValue(binding, reportError: false);
    }

    private void UpdateRibbon(bool canInsert, bool editable, bool canChangeRungs, BranchTargetKind? branchTarget)
    {
        var online = _host.OnlineEditingLocked;
        _ribbon.SetSearchEnabled(canInsert);
        _ribbon.SetCommand(InstructionRibbon.AddRung, canChangeRungs && _rungSlot.HasValue,
            online ? "Stage Rung" : InstructionRibbon.AddRung);
        _ribbon.SetCommand(InstructionRibbon.DeleteRung, canChangeRungs && _rungHeader,
            online ? "Stage Removal" : InstructionRibbon.DeleteRung);
        _ribbon.SetCommand(InstructionRibbon.AddBranch, canInsert);
        _ribbon.SetCommand(InstructionRibbon.InsertPath, editable && branchTarget == BranchTargetKind.InsertPath);
        _ribbon.SetCommand(InstructionRibbon.ExtendPath, editable && branchTarget == BranchTargetKind.AppendPath);
        _ribbon.SetCommand(InstructionRibbon.DeletePath, editable && branchTarget == BranchTargetKind.Path);
        foreach (var instruction in Catalog.Instructions)
            _ribbon.SetCommand(instruction.Name, canInsert);
    }

    private void ExecuteRibbonCommand(string command)
    {
        switch (command)
        {
            case InstructionRibbon.AddRung:
                AddRung();
                break;
            case InstructionRibbon.DeleteRung when _rungHeader:
            case InstructionRibbon.DeletePath when _branchTarget?.Kind == BranchTargetKind.Path:
                Delete();
                break;
            case InstructionRibbon.AddBranch:
                AddBranch();
                break;
            case InstructionRibbon.InsertPath when _branchTarget?.Kind == BranchTargetKind.InsertPath:
            case InstructionRibbon.ExtendPath when _branchTarget?.Kind == BranchTargetKind.AppendPath:
                AddPath();
                break;
            default:
                if (Catalog.Instruction(command) is { } definition) Insert(definition);
                break;
        }
    }

    private string? NormalizeInstanceValue(string? text, bool usesMilliseconds)
    {
        int number;
        var valid = usesMilliseconds ? TimerValues.TryParseMilliseconds(text, out number)
            : int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out number);
        if (valid)
            return number.ToString(CultureInfo.InvariantCulture);
        _host.Status(usesMilliseconds ? "Enter a whole number from 0 to 2147483647 milliseconds."
            : "Enter a whole number from -2147483648 to 2147483647.");
        return null;
    }

    private void SaveInstanceValue(InstanceValues values, string path, InstructionField field, string value) =>
        _host.Edit(() => values.Set(field, value), $"Updated {path}.{InstanceMemberName(field)}.");

    private static string InstanceMemberName(InstructionField field) => field == InstructionField.Preset ? "PRE" : "ACC";

    private void OpenInstanceValueEditor(Instruction instruction, InstanceValueFields fields, InstructionField field)
    {
        if (!instruction.Operands.TryGetValue(fields.Operand.Name, out var binding)) return;
        var reference = fields.Member(binding, field);
        if (!CanEditValue(reference)) return;
        var routine = Routine;
        var path = TagReferences.Display(Document, routine, binding);
        string? value;
        Action<string>? save = null;
        if (!_host.IsControllerConnected)
        {
            if (fields.Resolve(Document, routine, instruction) is not { } values) return;
            path = TagReferences.Display(Document, routine, values.Reference);
            value = values.Read(field);
            save = written => SaveInstanceValue(values, path, field, written);
        }
        else
        {
            value = _host.WatchedValue(LiveReferenceComparer.Scoped(Document, _routineId, reference));
        }

        var suffix = fields.UsesMilliseconds ? " (ms)" : "";
        OpenValueEditor(instruction.Id, new(field), $"{path}.{InstanceMemberName(field)}{suffix}", value, reference,
            text => NormalizeInstanceValue(text, fields.UsesMilliseconds), save);
    }

    private void OpenScalarValueEditor(Instruction instruction, OperandBinding binding, InstructionEditField field)
    {
        if (!CanEditValue(binding)) return;
        var routine = Routine;
        if (TagReferences.ResolveValueTarget(Document, routine, binding) is not { } target ||
            Catalog.Scalar(target.Resolved.Type.TypeId) is not { } type) return;

        var path = TagReferences.Display(Document, routine, binding);
        var value = _host.IsControllerConnected
            ? _host.WatchedValue(LiveReferenceComparer.Scoped(Document, _routineId, binding))
            : _canvas.NumericOperandValue(instruction.Id, field.OperandIndex);
        if (bool.TryParse(value, out var boolean)) value = boolean ? "1" : "0";
        OpenValueEditor(instruction.Id, field, path, value, binding, Normalize, Save);

        string? Normalize(string? text)
        {
            if (!Catalog.TryNormalizeValue(type, text?.Trim() ?? "", out var normalized) || normalized is null)
            {
                _host.Status($"Enter a valid {type.Name} value.");
                return null;
            }
            if (TimerValues.WriteError(target.Reference.Steps, normalized) is not { } restriction) return normalized;
            _host.Status(restriction);
            return null;
        }

        void Save(string written)
        {
            if (type.Kind == ValueKind.Boolean)
            {
                // A BOOL can address one bit of an integer. Preserve the rest of the word.
                if (BooleanOperandValue.For(Document, routine, target.Reference) is { } bit && bit.Value != bool.Parse(written))
                    _host.Edit(bit.Toggle, $"Updated {path}.");
                return;
            }
            _host.Edit(() => target.Root.Value.AtPath(target.Reference.Steps, create: true)!.Scalar = written, $"Updated {path}.");
        }
    }

    private bool CanEditValue(OperandBinding binding, bool reportError = true)
    {
        if (!_host.IsControllerConnected) return !_host.OnlineEditingLocked &&
            !Sequencer.IsStatus(binding) && !LeadLag.IsStatus(binding);
        if (_host.LiveValueWriteError(Document, binding) is { } restriction)
        {
            if (reportError) _host.Status(restriction);
            return false;
        }
        if (_host.CanWriteLiveValues) return true;
        if (reportError)
            _host.Status(_host.NativeMonitorBusy ? "Wait for RBP monitoring to resume." :
                "Connect to a matching project to edit live values.");
        return false;
    }

    private void OpenValueEditor(Guid instructionId, InstructionEditField field, string label, string? value, OperandBinding? reference,
        Func<string?, string?> normalize, Action<string>? save)
    {
        if (value is null)
        {
            _host.Status("The tag value is unavailable.");
            return;
        }

        ClosePicker();
        CloseValueEditor();
        var connection = _host.LiveConnection;
        var input = Ui.Field(value);
        input.FontFamily = LadderSurface.OperandTypeface.FontFamily;
        input.FontSize = 12;
        input.ClipToBounds = true;
        input.MinHeight = input.MinWidth = 0;
        input.Padding = new Thickness(3, 0);
        input.TextAlignment = Avalonia.Media.TextAlignment.Right;
        input.VerticalContentAlignment = VerticalAlignment.Center;
        ScrollViewer.SetVerticalScrollBarVisibility(input, ScrollBarVisibility.Disabled);
        AutomationProperties.SetName(input, $"Edit {label}");
        ToolTip.SetTip(input, label);
        input.KeyDown += async (_, args) =>
        {
            if (args.Key == Key.Enter)
            {
                args.Handled = true;
                await ApplyAsync();
            }
            else if (args.Key == Key.Escape)
            {
                args.Handled = true;
                Dismiss();
            }
        };
        input.LostFocus += (_, args) =>
        {
            if (_valueEdit?.Input == input && args.NewFocusedElement is not (Menu or MenuItem)) CloseValueEditor();
        };
        _valueEdit = (input, instructionId, field);
        PositionValueEditor(reveal: true);
        _valueOverlay.Children.Add(input);
        _valueOverlay.IsVisible = true;
        _canvas.SetValueEdit((instructionId, field));
        input.Focus();
        input.SelectAll();

        async Task ApplyAsync()
        {
            if (_valueEdit?.Input != input || input.IsReadOnly || connection != _host.LiveConnection ||
                normalize(input.Text) is not { } written) return;
            if (connection is null || reference is null)
            {
                save?.Invoke(written);
                Dismiss();
                return;
            }

            input.IsReadOnly = true;
            var error = await _host.WriteLiveValueAsync(_routineId, reference, written);
            if (_valueEdit?.Input != input) return;
            _host.Status(error ?? $"Wrote {written} to {label}.");
            if (error is null) Dismiss();
            else input.IsReadOnly = false;
        }

        void Dismiss()
        {
            CloseValueEditor();
            _canvas.Focus();
        }
    }

    private void PositionValueEditor(bool reveal = false)
    {
        if (_valueEdit is not { } edit) return;
        if (_canvas.ValueEditorBounds(edit.Instruction, edit.Field) is not { } bounds) return;
        edit.Input.Width = bounds.Width;
        edit.Input.Height = bounds.Height;
        Canvas.SetLeft(edit.Input, bounds.X);
        Canvas.SetTop(edit.Input, bounds.Y);
        if (reveal) _canvas.BringIntoView(bounds);
    }

    private void CloseValueEditor()
    {
        if (_valueEdit is not { } edit) return;
        _valueEdit = null;
        _valueOverlay.Children.Remove(edit.Input);
        _valueOverlay.IsVisible = false;
        _canvas.SetValueEdit(null);
    }

    private void OpenPicker(Instruction instruction, OperandDefinition operand, int operandIndex, Rect anchor)
    {
        var (rung, path) = Location();
        if (rung is null || path is null || !_host.CanEditRung(_routineId, rung.Id))
        {
            _host.Status(_host.ProgramEditUnavailableMessage("Right-click the rung number and choose Edit Rung to change its operands."));
            return;
        }
        if (operand.LiteralOnly)
        {
            OpenBitCountEditor(rung, path, instruction, operand, operandIndex);
            return;
        }
        ClosePicker();
        var routine = Routine;
        var current = instruction.Operands.GetValueOrDefault(operand.Name);
        var picker = new TagPicker(_canvas, anchor, Document, routine, operand, current, binding =>
        {
            if (!IsCurrentPath(rung, path) || !path.Elements.Contains(instruction)) return;
            if (binding is null)
                _host.EditRung(_routineId, rung.Id, () => instruction.Operands.Remove(operand.Name), $"Cleared {instruction.Definition} operand");
            else
                _host.EditRung(_routineId, rung.Id, () => instruction.Operands[operand.Name] = binding, $"Updated {instruction.Definition} operand");
        }, CreateTag);
        ShowPicker(picker);

        async void CreateTag(Tag tag, bool global)
        {
            if (!IsCurrentPath(rung, path) || !path.Elements.Contains(instruction)) return;
            if (Draft is { } draft)
            {
                if (await _host.CreateOnlineTagAsync(global ? null : _routineId, tag) && Draft == draft &&
                    IsCurrentPath(rung, path) && path.Elements.Contains(instruction))
                    _host.EditRung(_routineId, rung.Id, () => instruction.Operands[operand.Name] = new(tag.Id, []),
                        $"Bound {instruction.Definition} to live tag {tag.Name}.");
                return;
            }
            var tags = global ? Document.GlobalTags : routine.PrivateTags;
            _host.Edit(() =>
            {
                tags.Add(tag);
                instruction.Operands[operand.Name] = new(tag.Id, []);
            }, $"Created {(global ? "global" : "private")} tag {tag.Name}");
        }
    }

    private void OpenInstructionPicker()
    {
        if (Location().Rung is not { } rung || !_host.CanEditRung(_routineId, rung.Id)) return;
        if (_canvas.SelectedWireBounds() is not { } bounds) return;
        ClosePicker();
        CloseValueEditor();
        _canvas.BringIntoView(bounds);
        var selectionVersion = _selectionVersion;
        Dispatcher.UIThread.Post(() =>
        {
            if (selectionVersion != _selectionVersion || TopLevel.GetTopLevel(_canvas) != _host ||
                _canvas.SelectedWireBounds() is not { } anchor) return;
            ClosePicker();
            ShowPicker(new InstructionPicker(_canvas, anchor, Catalog.Instructions, instruction =>
            {
                if (selectionVersion == _selectionVersion) Insert(instruction);
            }));
        }, DispatcherPriority.Loaded);
    }

    private void ShowPicker(PickerPopup picker)
    {
        _picker = picker;
        picker.Closed += (_, _) =>
        {
            _layout.Children.Remove(picker);
            if (_picker == picker) _picker = null;
        };
        _layout.Children.Add(picker);
        picker.IsOpen = true;
    }

    private void ClosePicker()
    {
        if (_picker is { } picker) picker.IsOpen = false;
    }

    private void Insert(InstructionDefinition definition)
    {
        var (rung, path) = Location();
        if (rung is null || path is null || PathInsertionIndex(path) is not int index) return;
        InsertElements(rung, path, index,
            [new Instruction { Definition = definition.Name }], $"Inserted {definition.Name}");
    }

    private void InsertElements(Rung rung, LadderPath path, int index, IReadOnlyCollection<LadderElement> elements, string message)
    {
        _host.EditRung(_routineId, rung.Id, () =>
        {
            path.Elements.InsertRange(index, elements);
            SetLocation(rung, path, index + elements.Count);
            _selected.UnionWith(elements.Select(element => element.Id));
        }, message);
        _canvas.Focus();
    }

    private void AddRung()
    {
        if (_rungSlot is int index) InsertRung(Routine, index, new Rung(), "Added rung");
    }

    private void PickRungSlot(int index, bool activate = false)
    {
        if (activate)
        {
            AddRung();
            return;
        }
        ClosePicker();
        CloseValueEditor();
        SetLocation(null, null, 0);
        _rungSlot = index;
        RefreshSelection();
    }

    private void InsertRung(Routine routine, int index, Rung rung, string message)
    {
        if (_host.OnlineEditingLocked)
        {
            StageRung(rung, insertAt: index);
            return;
        }
        _host.Edit(() =>
        {
            routine.Rungs.Insert(index, rung);
            SetLocation(rung, rung.Body, 0);
        }, message);
        _canvas.Focus();
        Reveal(rung.Id);
    }

    private void StageRung(Rung rung, int? insertAt = null, bool remove = false)
    {
        if (!_host.BeginOnlineRungEdit(_routineId, rung, insertAt, remove)) return;
        var candidate = Routine.Rungs.Single(item => item.Id == rung.Id);
        SetLocation(candidate, candidate.Body, 0);
        _rungHeader = remove;
        RefreshSelection();
        _canvas.Focus();
        Reveal(candidate.Id);
    }

    private void AddBranch()
    {
        var (rung, path) = Location();
        if (rung is null || path is null || PathInsertionIndex(path) is not int insertionIndex) return;
        var (start, count) = SelectionRange();
        var index = count > 0 ? Math.Clamp(start, 0, path.Elements.Count) : insertionIndex;
        count = Math.Clamp(count, 0, path.Elements.Count - index);
        var branch = new Branch();
        _host.EditRung(_routineId, rung.Id, () =>
        {
            branch.Paths[0].Elements.AddRange(path.Elements.GetRange(index, count));
            path.Elements.RemoveRange(index, count);
            path.Elements.Insert(index, branch);
            SetLocation(rung, branch.Paths[count == 0 ? 0 : 1], 0);
        }, count == 0 ? "Inserted branch" : "Wrapped selection in a branch");
    }

    private void AddPath()
    {
        if (_branchTarget is { IsInsertion: true } target) ApplyBranchTarget(target);
    }

    private void PickBranchTarget(BranchTarget target, bool activate = false)
    {
        if (activate)
        {
            ApplyBranchTarget(target);
            return;
        }
        if (!IsCurrentBranch(target.Shape)) return;
        ClosePicker();
        CloseValueEditor();
        var hit = target.Shape.Hit;
        SetLocation(hit.Rung, hit.Path, hit.Index);
        _branchTarget = target;
        RefreshSelection();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        if (e.Source == _canvas && e.Key == Key.F2 && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = TryOpenOperandMenu();
            return;
        }
        if (e.Key != Key.Escape || (_branchTarget is null && !_rungSlot.HasValue)) return;
        _branchTarget = null;
        _rungSlot = null;
        RefreshSelection();
        e.Handled = true;
    }

    private bool TryOpenOperandMenu()
    {
        var (rung, path) = Location();
        if (SelectedInstruction is not { HasOperandRows: true } definition ||
            rung is null || path is null || !_host.CanEditRung(_routineId, rung.Id)) return false;
        var instruction = path.Elements.OfType<Instruction>().FirstOrDefault(item => _selected.Contains(item.Id));
        if (instruction is null || _canvas.InstructionBounds(instruction.Id) is not { } bounds) return false;

        var version = _selectionVersion;
        var items = definition.Operands.Select((operand, index) =>
        {
            var item = new MenuItem { Header = $"{operand.Name} · {OperandText(instruction, operand)}" };
            item.Click += (_, _) =>
            {
                if (version == _selectionVersion && _canvas.OperandRowBounds(instruction.Id, index) is { } anchor)
                    OpenPicker(instruction, operand, index, anchor);
            };
            return item;
        });
        OpenCanvasMenu(bounds.TopLeft, Ui.ContextMenuItems(items));
        return true;
    }

    private void ApplyBranchTarget(BranchTarget target)
    {
        if (!IsSelectedBranchTarget(target)) return;
        if (target.IsInsertion)
        {
            var message = target.Kind == BranchTargetKind.AppendPath ? "Added branch path" : "Inserted branch path";
            InsertPath(target, new LadderPath(), message);
            return;
        }
        RemoveBranchPath(target, "Removed branch path");
    }

    private void RemoveBranchPath(BranchTarget target, string message)
    {
        var branch = target.Shape.Branch;
        var hit = target.Shape.Hit;
        _host.EditRung(_routineId, hit.Rung.Id, () =>
        {
            branch.Paths.RemoveAt(target.Index);
            if (branch.Paths.Count == 1)
            {
                hit.Path.Elements.RemoveAt(hit.Index);
                hit.Path.Elements.InsertRange(hit.Index, branch.Paths[0].Elements);
            }
            SetLocation(hit.Rung, hit.Path, hit.Index);
        }, message);
        _canvas.Focus();
    }

    private void InsertPath(BranchTarget target, LadderPath added, string message)
    {
        _host.EditRung(_routineId, target.Shape.Hit.Rung.Id, () =>
        {
            target.Shape.Branch.Paths.Insert(target.Index, added);
            SetLocation(target.Shape.Hit.Rung, added, 0);
        }, message);
        _canvas.Focus();
        Dispatcher.UIThread.Post(() =>
        {
            if (_sequence == added.Id && _canvas.FirstSlotBounds(added.Id) is { } bounds) _canvas.BringIntoView(bounds);
        }, DispatcherPriority.Loaded);
    }

    private bool IsSelectedBranchTarget(BranchTarget target) =>
        target.Matches(_branchTarget) && IsCurrentBranch(target.Shape);

    private bool IsCurrentPath(Rung rung, LadderPath path)
    {
        var routine = Document.Routines.Find(routine => routine.Id == _routineId);
        return routine?.Rungs.Contains(rung) == true && ProjectRules.Paths(rung.Body).Contains(path);
    }

    private bool IsCurrentBranch(BranchShape shape) => IsCurrentPath(shape.Hit.Rung, shape.Hit.Path) &&
        shape.Hit.Path.Elements.ElementAtOrDefault(shape.Hit.Index) == shape.Branch;

    private void ResizeBranch(BranchResize resize)
    {
        if (!IsCurrentBranch(resize.Shape)) return;
        var hit = resize.Shape.Hit;
        var index = resize.BranchIndex;
        _host.EditRung(_routineId, hit.Rung.Id, () =>
        {
            resize.Apply();
            SetLocation(hit.Rung, hit.Path, index);
        }, resize.Edge == BranchEdge.Split ? "Moved branch split" : "Moved branch join");
        if (_canvas.TopPathTarget(resize.Shape.Branch, resize.Edge) is { } target)
            PickBranchTarget(target);
    }

    private async Task OpenBranchMenuAsync(BranchTarget target, Point position)
    {
        PickBranchTarget(target);
        if (!IsSelectedBranchTarget(target)) return;
        var editable = _host.CanEditRung(_routineId, target.Shape.Hit.Rung.Id);
        var pathClipboard = new List<MenuItem>();
        if (!target.IsInsertion)
        {
            var cut = new MenuItem { Header = "Cut", IsEnabled = editable, InputGesture = new(Key.X, KeyModifiers.Control) };
            cut.Click += async (_, _) => await CopyBranchPathAsync(target, cut: true);
            var copy = new MenuItem { Header = "Copy", InputGesture = new(Key.C, KeyModifiers.Control) };
            copy.Click += async (_, _) => await CopyBranchPathAsync(target, cut: false);
            pathClipboard.AddRange([cut, copy]);
        }
        var item = new MenuItem
        {
            IsEnabled = editable,
            InputGesture = new(target.IsInsertion ? Key.Enter : Key.Delete),
            Header = target.Kind switch
            {
                BranchTargetKind.InsertPath => "Insert Path Here",
                BranchTargetKind.AppendPath => "Add Path Below",
                _ => "Remove Path"
            }
        };
        item.Click += (_, _) => ApplyBranchTarget(target);
        if (target.IsInsertion && editable) ToolTip.SetTip(item, BranchInsertionHint(target.Kind));

        var branchClipboard = new List<MenuItem>();
        if (target.IsTopPath)
        {
            var hit = target.Shape.Hit;
            var branch = new List<LadderElement> { target.Shape.Branch };
            var cut = new MenuItem { Header = "Cut Branch", IsEnabled = editable };
            cut.Click += async (_, _) => await CopyElementsAsync(hit.Rung, hit.Path, hit.Index, branch, cut: true);
            var copy = new MenuItem { Header = "Copy Branch" };
            copy.Click += async (_, _) => await CopyElementsAsync(hit.Rung, hit.Path, hit.Index, branch, cut: false);
            branchClipboard.AddRange([cut, copy]);
        }

        var paste = new MenuItem { Header = "Paste Here", IsEnabled = editable, InputGesture = new(Key.V, KeyModifiers.Control) };
        paste.Click += async (_, _) => await PasteAtBranchTargetAsync(target);
        pathClipboard.Add(paste);
        await OpenClipboardMenuAsync(position, paste, target.IsInsertion ? [item] : [], pathClipboard, branchClipboard,
            target.IsInsertion ? [] : [item]);
    }

    private void Delete()
    {
        if (_branchTarget is { } target)
        {
            if (!target.IsInsertion) ApplyBranchTarget(target);
            return;
        }
        var (rung, path) = Location();
        if (rung is null || path is null) return;
        if (_rungHeader)
        {
            RemoveRung(rung, "Deleted rung");
            return;
        }

        var (start, count) = SelectionRange();
        if (count == 0) return;
        RemoveElements(rung, path, start, count, "Deleted ladder selection");
    }

    private void RemoveRung(Rung rung, string message)
    {
        var routine = Document.Routines.Find(candidate => candidate.Id == _routineId);
        if (routine is null) return;
        var index = routine.Rungs.IndexOf(rung);
        if (index < 0) return;
        if (_host.OnlineEditingLocked)
        {
            StageRung(rung, remove: true);
            return;
        }
        _host.Edit(() =>
        {
            routine.Rungs.RemoveAt(index);
            var next = routine.Rungs.ElementAtOrDefault(Math.Min(index, routine.Rungs.Count - 1));
            SetLocation(next, next?.Body, 0);
        }, message);
    }

    private void RemoveElements(Rung rung, LadderPath path, int start, int count, string message)
    {
        _host.EditRung(_routineId, rung.Id, () =>
        {
            path.Elements.RemoveRange(start, count);
            SetLocation(rung, path, start);
        }, message);
    }

    private async Task OpenInstructionMenuAsync(LadderHit hit, Instruction instruction, Point position, InstructionEditField? field)
    {
        ClosePicker();
        if (hit.Path.Id != _sequence || !_selected.Contains(instruction.Id))
            Pick(hit, extend: false, edit: null);
        else
            RefreshSelection();

        var (start, count) = SelectionRange();
        var elements = hit.Path.Elements.GetRange(start, count);
        var description = DescribeElements(elements);
        var editable = _host.CanEditRung(_routineId, hit.Rung.Id);
        var cut = new MenuItem { Header = "Cut", IsEnabled = editable, InputGesture = new(Key.X, KeyModifiers.Control) };
        cut.Click += async (_, _) => await CopyElementsAsync(hit.Rung, hit.Path, start, elements, cut: true);
        var copy = new MenuItem { Header = "Copy", InputGesture = new(Key.C, KeyModifiers.Control) };
        copy.Click += async (_, _) => await CopyElementsAsync(hit.Rung, hit.Path, start, elements, cut: false);
        var remove = new MenuItem { Header = "Remove", IsEnabled = editable, InputGesture = new(Key.Delete) };
        remove.Click += (_, _) =>
        {
            if (IsCurrentRange(hit.Rung, hit.Path, start, elements))
                RemoveElements(hit.Rung, hit.Path, start, count, $"Removed {description}");
        };

        var referenceActions = new List<MenuItem>();
        var actions = new List<MenuItem>();
        var definition = Catalog.Instruction(instruction.Definition);
        var toggleOperand = definition?.BooleanOperand;
        if (definition?.Name is "OSF" or "HYS" && field is { Field: InstructionField.Operand or InstructionField.Value } row &&
            definition.Operands.ElementAtOrDefault(row.OperandIndex) is { } fieldOperand && fieldOperand.TypeId == Catalog.Bool)
            toggleOperand = fieldOperand;
        if (count == 1 && definition is { IsMomentaryButton: false } && toggleOperand is { } operand)
        {
            var connection = _host.LiveConnection;
            var binding = instruction.Operands.GetValueOrDefault(operand.Name);
            var restriction = binding is null ? null : connection is not null
                ? _host.LiveValueWriteError(Document, binding)
                : Sequencer.IsStatus(binding) || LeadLag.IsStatus(binding) || MomentaryButton.OwnsTag(Document, binding.TagId)
                    ? TagReferences.ValueWriteError(Document, binding) : null;
            var toggle = new MenuItem
            {
                Header = "Toggle",
                IsEnabled = restriction is null && (connection is null
                    ? !_host.OnlineEditingLocked && SavedToggleValue(operand, binding) is not null
                    : binding is not null && _host.CanWriteLiveValues)
            };
            if (restriction is not null) ToolTip.SetTip(toggle, restriction);
            toggle.Click += async (_, _) => await ToggleInstructionAsync(hit, instruction, operand, binding, connection);
            actions.Add(toggle);
        }
        if (field is { Field: InstructionField.Operand } label &&
            definition?.Operands.ElementAtOrDefault(label.OperandIndex) is { } clickedOperand &&
            OperandReadout.Binding(instruction, clickedOperand.Name) is { Literal: null } tag && tag.TagId != Guid.Empty)
        {
            AddReferenceAction("Cross Reference", _host.OpenOperandCrossReference);
            var editTag = new MenuItem { Header = "Edit Tag…", IsEnabled = _host.CanEditOperandTag(_routineId, tag) };
            editTag.Click += async (_, _) =>
            {
                if (IsCurrentOperand()) await _host.EditOperandTagAsync(_routineId, tag);
            };
            referenceActions.Add(editTag);
            AddReferenceAction("Show In List", _host.ShowOperandInList);

            bool IsCurrentOperand() => IsCurrentPath(hit.Rung, hit.Path) && hit.Path.Elements.Contains(instruction) &&
                OperandReadout.Binding(instruction, clickedOperand.Name) is { } current &&
                current.TagId == tag.TagId && current.Steps.SequenceEqual(tag.Steps);

            void AddReferenceAction(string header, Action<Guid, OperandBinding> open)
            {
                var item = new MenuItem { Header = header };
                item.Click += (_, _) =>
                {
                    if (IsCurrentOperand()) open(_routineId, tag);
                };
                referenceActions.Add(item);
            }
        }
        var paste = new MenuItem { Header = "Paste After", IsEnabled = editable, InputGesture = new(Key.V, KeyModifiers.Control) };
        paste.Click += async (_, _) =>
        {
            if (IsCurrentRange(hit.Rung, hit.Path, start, elements)) await PasteAtSlotAsync(hit.Rung, hit.Path, start + count);
        };
        await OpenClipboardMenuAsync(position, paste, referenceActions, actions, [cut, copy, paste], [remove]);
    }

    private async Task OpenWireMenuAsync(LadderHit hit, Point position)
    {
        ClosePicker();
        Pick(hit, extend: false, edit: null);
        var editable = _host.CanEditRung(_routineId, hit.Rung.Id);
        var insert = new MenuItem { Header = "Insert Instruction…", IsEnabled = editable, InputGesture = new(Key.Insert) };
        insert.Click += (_, _) => OpenInstructionPicker();
        var paste = new MenuItem { Header = "Paste Here", IsEnabled = editable, InputGesture = new(Key.V, KeyModifiers.Control) };
        paste.Click += async (_, _) => await PasteAtSlotAsync(hit.Rung, hit.Path, hit.Index);
        await OpenClipboardMenuAsync(position, paste, [insert], [paste]);
    }

    private BooleanOperandValue? SavedToggleValue(OperandDefinition operand, OperandBinding? binding) =>
        binding is not null && !Sequencer.IsStatus(binding) && !LeadLag.IsStatus(binding) &&
        TagReferences.Validate(Document, Routine, binding, operand) is null
            ? BooleanOperandValue.For(Document, Routine, binding) : null;

    private async Task ToggleInstructionAsync(LadderHit hit, Instruction instruction, OperandDefinition operand,
        OperandBinding? binding, object? connection)
    {
        var project = _host.Project;
        var routine = Document.Routines.Find(candidate => candidate.Id == _routineId);
        if (routine is null || !routine.Rungs.Contains(hit.Rung) || !ProjectRules.Paths(hit.Rung.Body).Contains(hit.Path) ||
            !hit.Path.Elements.Contains(instruction) || binding is null || instruction.Operands.GetValueOrDefault(operand.Name) != binding) return;

        if (connection != _host.LiveConnection)
        {
            _host.Status("The controller connection changed. Reopen the instruction menu to toggle the tag.");
            return;
        }

        if (connection is null)
        {
            if (TimerValues.WriteError(binding.Steps, null, toggle: true) is { } restriction)
            {
                _host.Status(restriction);
                return;
            }
            if (!_host.OnlineEditingLocked && !MomentaryButton.OwnsTag(Document, binding.TagId) && SavedToggleValue(operand, binding) is { } value)
                _host.Edit(value.Toggle, $"Toggled {TagReferences.Display(project, routine, value.Reference)}");
            return;
        }

        if (_host.Simulation is null)
        {
            _host.Status("Wait for the controller to connect, then try Toggle again.");
            return;
        }
        if (!_host.CanWriteLiveValues)
        {
            _host.Status(_host.NativeMonitorBusy ? "Wait for RBP monitoring to resume." :
                "Download the open project or open a matching project to toggle live tags.");
            return;
        }

        var reference = TagReferences.Display(project, routine, binding);
        var error = await _host.WriteLiveValueAsync(_routineId, binding, null, toggle: true);
        if (connection == _host.LiveConnection && ReferenceEquals(project, _host.Project))
            _host.Status(error ?? $"Toggled live tag {reference}");
    }

    private void OpenRungMenu(LadderHit hit, Point position)
    {
        ClosePicker();
        Pick(hit, extend: false, edit: null);
        var rung = hit.Rung;

        var copy = new MenuItem { Header = "Copy", InputGesture = new(Key.C, KeyModifiers.Control) };
        copy.Click += async (_, _) => await CopyRungAsync(rung, cut: false);
        var canEditComment = _host.CanEditRung(_routineId, rung.Id);
        var hasComment = !string.IsNullOrWhiteSpace(rung.Comment);
        var actions = new List<MenuItem>();
        var clipboard = new List<MenuItem>();
        MenuItem removal;
        if (_host.OnlineEditingLocked)
        {
            var edit = new MenuItem { Header = "Edit Rung", IsEnabled = _host.CanStartOnlineEdit };
            edit.Click += (_, _) => StageRung(rung);
            if (edit.IsEnabled) ToolTip.SetTip(edit, "Double-click the rung number to edit the rung.");
            actions.Add(edit);
            removal = new MenuItem { Header = "Stage Removal", IsEnabled = _host.CanStartOnlineEdit, InputGesture = new(Key.Delete) };
            removal.Click += (_, _) => StageRung(rung, remove: true);
        }
        else
        {
            var cut = new MenuItem { Header = "Cut", InputGesture = new(Key.X, KeyModifiers.Control) };
            cut.Click += async (_, _) => await CopyRungAsync(rung, cut: true);
            clipboard.Add(cut);
            removal = new MenuItem { Header = "Remove", InputGesture = new(Key.Delete) };
            removal.Click += (_, _) => RemoveRung(rung, "Removed rung");
        }
        clipboard.Add(copy);
        if (canEditComment || hasComment)
        {
            var comment = new MenuItem
            {
                Header = !canEditComment ? "View Comment…" : hasComment ? "Edit Comment…" : "Add Comment…"
            };
            comment.Click += async (_, _) => await OpenRungCommentAsync(rung);
            if (hasComment)
                ToolTip.SetTip(comment, canEditComment ? "Double-click the rung comment to edit it." :
                    "Double-click the rung comment to view it.");
            actions.Add(comment);
        }
        OpenCanvasMenu(position, Ui.ContextMenuItems(actions, clipboard, [removal]));
    }

    private async Task OpenRungSlotMenuAsync(int index, Point position)
    {
        PickRungSlot(index);
        var canChangeRungs = !_host.OnlineEditingLocked || _host.CanStartOnlineEdit;
        var add = new MenuItem
        {
            Header = _host.OnlineEditingLocked ? "Stage New Rung" : "Add Rung",
            IsEnabled = canChangeRungs,
            InputGesture = new(Key.Enter)
        };
        add.Click += (_, _) => AddRung();
        if (canChangeRungs) ToolTip.SetTip(add, RungInsertionHint);
        var paste = new MenuItem { Header = "Paste Here", IsEnabled = canChangeRungs, InputGesture = new(Key.V, KeyModifiers.Control) };
        paste.Click += async (_, _) => await PasteRungAtSlotAsync(index);
        await OpenClipboardMenuAsync(position, paste, [add], [paste]);
    }

    private async Task OpenClipboardMenuAsync(Point position, MenuItem paste, params IEnumerable<MenuItem>[] groups)
    {
        var selectionVersion = _selectionVersion;
        var canPaste = await CanPasteRungAsync();
        if (selectionVersion != _selectionVersion || TopLevel.GetTopLevel(_canvas) != _host) return;
        if (!canPaste) groups = groups.Select(group => group.Where(item => item != paste)).ToArray();
        OpenCanvasMenu(position, Ui.ContextMenuItems(groups));
    }

    private void OpenCanvasMenu(Point position, Control[] items)
    {
        if (items.Length == 0) return;
        var menu = new ContextMenu
        {
            // The zoom layer uses fractional coordinates. Round the popup to device
            // pixels so a subpixel height difference cannot trigger a scroll arrow.
            UseLayoutRounding = true,
            ItemsSource = items,
            Placement = PlacementMode.AnchorAndGravity,
            PlacementRect = new Rect(position, new Size(1, 1)),
            PlacementAnchor = PopupAnchor.BottomLeft,
            PlacementGravity = PopupGravity.BottomRight,
            PlacementConstraintAdjustment = PopupPositionerConstraintAdjustment.FlipY | PopupPositionerConstraintAdjustment.FlipX |
                PopupPositionerConstraintAdjustment.SlideY | PopupPositionerConstraintAdjustment.SlideX
        };
        menu.Open(_canvas);
    }

    private async Task<bool> CanPasteRungAsync()
    {
        if (_host.Clipboard is not { } clipboard) return false;
        try { return await LadderClipboard.HasRungAsync(clipboard); }
        catch (Exception exception) when (IsClipboardError(exception)) { return false; }
    }

    private Task CopyBranchPathAsync(BranchTarget target, bool cut)
    {
        if (target.IsInsertion || !IsSelectedBranchTarget(target) || cut && !_host.CanEditRung(_routineId, target.Shape.Hit.Rung.Id) ||
            target.Shape.Branch.Paths.ElementAtOrDefault(target.Index) is not { } path) return Task.CompletedTask;
        return CopyToClipboardAsync(new Rung { Body = path }, "branch path",
            cut ? message => RemoveBranchPath(target, message) : null);
    }

    internal bool CanCopySelection => _branchTarget is { } target ? !target.IsInsertion :
        Location() is { Rung: not null, Path: not null } && (_rungHeader || SelectionRange().Count > 0);

    internal bool CanPasteSelection => _rungSlot.HasValue
        ? !_host.OnlineEditingLocked || _host.CanStartOnlineEdit
        : !_rungHeader && Location() is { Rung: { } rung, Path: not null } && _host.CanEditRung(_routineId, rung.Id);

    internal Task CopySelectionAsync(bool cut)
    {
        if (_branchTarget is { } target) return CopyBranchPathAsync(target, cut);
        var (rung, path) = Location();
        if (rung is null || path is null) return Task.CompletedTask;
        if (_rungHeader) return CopyRungAsync(rung, cut);
        var (start, count) = SelectionRange();
        return count > 0 ? CopyElementsAsync(rung, path, start, path.Elements.GetRange(start, count), cut) : Task.CompletedTask;
    }

    private bool IsCurrentRange(Rung rung, LadderPath path, int start, IReadOnlyCollection<LadderElement> elements) =>
        start >= 0 && IsCurrentPath(rung, path) && path.Elements.Skip(start).Take(elements.Count).SequenceEqual(elements);

    private static string DescribeElements(IReadOnlyList<LadderElement> elements) => elements switch
    {
        [Instruction instruction] => instruction.Definition,
        [Branch] => "branch",
        _ => "ladder selection"
    };

    private Task CopyElementsAsync(Rung rung, LadderPath path, int start, List<LadderElement> elements, bool cut)
    {
        if (!IsCurrentRange(rung, path, start, elements) || cut && !_host.CanEditRung(_routineId, rung.Id)) return Task.CompletedTask;
        var source = new Rung { Body = new LadderPath { Elements = elements } };
        return CopyToClipboardAsync(source, DescribeElements(elements),
            cut ? message => RemoveElements(rung, path, start, elements.Count, message) : null);
    }

    private Task CopyRungAsync(Rung rung, bool cut) => IsCurrentPath(rung, rung.Body)
        ? CopyToClipboardAsync(rung, "rung", cut ? message => RemoveRung(rung, message) : null)
        : Task.CompletedTask;

    private async Task CopyToClipboardAsync(Rung source, string description, Action<string>? remove)
    {
        if (_host.Clipboard is not { } clipboard)
        {
            _host.Status("The clipboard is unavailable.");
            return;
        }

        var project = Document;
        var revision = project.Revision;
        try { await LadderClipboard.CopyRungAsync(clipboard, project, Routine, source); }
        catch (Exception exception) when (IsClipboardError(exception))
        {
            _host.Status($"Could not copy {description} to the clipboard.");
            return;
        }

        if (remove is not null && Document == project && project.Revision == revision)
            remove($"Cut {description}");
        else
            _host.Status($"Copied {description}");
    }

    private async Task PasteAtBranchTargetAsync(BranchTarget target)
    {
        if (!IsSelectedBranchTarget(target)) return;
        var selectionVersion = _selectionVersion;
        if (await ReadClipboardRungAsync() is not { } result || selectionVersion != _selectionVersion) return;

        var message = PasteMessage("path logic", result.NeedsBinding);
        if (target.IsInsertion)
        {
            InsertPath(target, result.Rung.Body, message);
            return;
        }

        var path = target.Shape.Branch.Paths[target.Index];
        PasteLogic(target.Shape.Hit.Rung, path, target.OnRight ? path.Elements.Count : 0, result.Rung, message);
    }

    private async Task PasteRungAtSlotAsync(int index)
    {
        if (_rungSlot != index) return;
        var routine = Routine;
        var selectionVersion = _selectionVersion;
        if (await ReadClipboardRungAsync() is not { } result || selectionVersion != _selectionVersion) return;
        InsertRung(routine, index, result.Rung, PasteMessage("rung", result.NeedsBinding));
    }

    internal Task PasteSelectionAsync()
    {
        if (_rungSlot is int index) return PasteRungAtSlotAsync(index);
        if (_rungHeader) return Task.CompletedTask;
        if (_branchTarget is { } target) return PasteAtBranchTargetAsync(target);
        var (rung, path) = Location();
        if (rung is null || path is null) return Task.CompletedTask;
        return PasteAtSlotAsync(rung, path, Math.Clamp(_slot, 0, path.Elements.Count));
    }

    private async Task PasteAtSlotAsync(Rung rung, LadderPath path, int index)
    {
        if (index < 0 || index > path.Elements.Count || !IsCurrentPath(rung, path)) return;
        var selectionVersion = _selectionVersion;
        if (await ReadClipboardRungAsync() is not { } result || selectionVersion != _selectionVersion) return;
        PasteLogic(rung, path, index, result.Rung, PasteMessage("logic", result.NeedsBinding));
    }

    private void PasteLogic(Rung rung, LadderPath path, int index, Rung source, string message)
    {
        if (source.Body.Elements.Count == 0)
        {
            _host.Status("The copied rung is empty.");
            return;
        }
        InsertElements(rung, path, index, source.Body.Elements, message);
    }

    private async Task<(Rung Rung, bool NeedsBinding)?> ReadClipboardRungAsync()
    {
        if (_host.Clipboard is not { } clipboard) return null;
        try
        {
            var (rung, needsBinding) = await LadderClipboard.ReadRungAsync(clipboard, Document, Routine);
            if (rung is not null) return (rung, needsBinding);
            _host.Status("The clipboard has no valid ladder rung.");
        }
        catch (Exception exception) when (IsClipboardError(exception))
        {
            _host.Status("Could not read a rung from the clipboard.");
        }
        return null;
    }

    private static string PasteMessage(string description, bool needsBinding) => needsBinding
        ? $"Pasted {description}. Choose tags for unbound operands." : $"Pasted {description}";

    private static bool IsClipboardError(Exception exception) => exception is ExternalException or JsonException or
        IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException;

    internal void ShowLocation(Guid rungId, Guid? instructionId)
    {
        if (Routine.Rungs.Find(item => item.Id == rungId) is not { } rung) return;
        var path = instructionId is Guid id ? ProjectRules.Paths(rung.Body)
            .FirstOrDefault(candidate => candidate.Elements.Any(item => item.Id == id)) ?? rung.Body : rung.Body;
        SetLocation(rung, path, 0);
        var index = path.Elements.FindIndex(item => item.Id == instructionId);
        if (index >= 0)
        {
            _selected.Add(path.Elements[index].Id);
            _anchor = _end = index;
            _slot = _end + 1;
        }
        else
            _rungHeader = true;
        RefreshSelection();
        Reveal(rung.Id, instructionId);
    }

    private void Reveal(Guid rung, Guid? instruction = null) => Dispatcher.UIThread.Post(() =>
    {
        if (_canvas.RungBounds(rung) is not { } bounds) return;
        // A cross-reference may open a cached routine at a new zoom level.
        // Use the updated scroll extent and give that navigation priority.
        _pendingZoomOffset = null;
        bounds = ScaledBounds(bounds);
        var offset = _scroll.Offset;
        var viewport = _scroll.Viewport;
        if (instruction is Guid id && _canvas.InstructionBounds(id) is { } selected)
        {
            selected = ScaledBounds(selected);
            if (selected.Left < offset.X || selected.Right > offset.X + viewport.Width)
                offset = offset.WithX(Math.Clamp(selected.Left - 5, 0, Math.Max(0, _scroll.Extent.Width - viewport.Width)));
            if (bounds.Height > viewport.Height) bounds = selected;
        }
        if (bounds.Top < offset.Y || bounds.Bottom > offset.Y + viewport.Height)
            offset = offset.WithY(Math.Clamp(bounds.Top - 5, 0, Math.Max(0, _scroll.Extent.Height - viewport.Height)));
        _scroll.Offset = offset;
    }, DispatcherPriority.Loaded);
}
