using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using LadderEditor.Core;

namespace LadderEditor;

internal enum InstructionField
{
    Operand, Preset, Accumulated, Value, InstanceMember, ActiveLow, HoldLast, SequencerLength, SequencerLoop,
    LeadLagRotation, LeadLagTime, HysteresisReverse
}
internal readonly record struct InstructionEditField(InstructionField Field, int OperandIndex = 0);

internal sealed partial class LadderSurface : TemplatedControl, Avalonia.Rendering.ICustomHitTest
{
    private sealed record JunctionDrag(IPointer Pointer, BranchTarget Junction, Point Origin, IReadOnlyList<LadderHit> Slots)
    {
        private readonly double _left = Slots.Count == 0 ? Junction.Marker.X :
            Math.Min(Junction.Marker.X, Slots.Min(slot => slot.Area.Left));
        private readonly double _right = Slots.Count == 0 ? Junction.Marker.X :
            Math.Max(Junction.Marker.X, Slots.Max(slot => slot.Area.Right));
        public BranchShape Shape => Junction.Shape;
        public BranchEdge Edge => Junction.OnRight ? BranchEdge.Join : BranchEdge.Split;
        public bool Moved { get; set; }
        public LadderHit? Target { get; set; }
        public BranchResize? Resize { get; set; }

        public LadderHit? SnapTarget(Point position)
        {
            const double verticalTolerance = 36;
            const double horizontalTolerance = 60;
            const double snapBias = 8;
            if (position.X < _left || position.X > _right ||
                Math.Abs(position.Y - Junction.Marker.Y) > verticalTolerance) return null;

            // The original corner is a no-op. Measure from the wire span so even a long
            // gap before a right-aligned coil is usable along its entire length.
            var x = position.X;
            var best = Math.Min(horizontalTolerance, Math.Abs(x - Junction.Marker.X));
            LadderHit? closest = null;
            foreach (var slot in Slots)
            {
                var distance = Math.Abs(x - Math.Clamp(x, slot.Area.Left, slot.Area.Right));
                if (slot == Target) distance -= snapBias;
                if (distance >= best) continue;
                closest = slot;
                best = distance;
            }
            return closest;
        }
    }

    internal static readonly Typeface OperandTypeface = new(new FontFamily("Consolas, monospace"));
    private static readonly StyledProperty<IBrush?> DiagnosticFillProperty =
        AvaloniaProperty.Register<LadderSurface, IBrush?>("DiagnosticFill");
    private static readonly StyledProperty<IBrush?> RungSelectionFillProperty =
        AvaloniaProperty.Register<LadderSurface, IBrush?>("RungSelectionFill");
    private const double MinimumLabelHitWidth = 32;
    private const double LabelHitHeight = 16;
    private const double LabelHitPadding = 3;
    private LadderProject? _project;
    private Routine? _routine;
    private LadderLayout? _layout;
    private SimulatorSnapshot? _simulation;
    private bool _onlineRun;
    private Guid? _onlineDraftRung;
    private bool _onlineDraftRemoval;
    private (bool AllRungs, Guid? DraftRung) _insertionMarkers = (true, null);
    private static readonly SimulatorInstructionState UnavailableReadout = new(false, null, null);
    private (Guid Instruction, InstructionEditField Field)? _editingValueField;
    private double _viewportWidth;
    private LadderHit? _hover;
    private RungSlot? _hoveredRungSlot;
    private BranchTarget? _hoveredBranchTarget;
    private BranchTarget? _selectedBranchTarget;
    private JunctionDrag? _junctionDrag;
    private (Guid Instruction, InstructionEditField Field)? _lastClickedField;
    private (Guid RungId, bool IsComment)? _lastClickedRungHeading;
    private Guid _selectedPath;
    private Guid _selectedRung;
    private HashSet<Guid> _diagnosticRungs = [];
    private int? _selectedRungSlot;
    private int _slot = -1;
    private double? _verticalColumn;
    private IReadOnlySet<Guid> _selection = new HashSet<Guid>();

    public event Action<LadderHit, bool, InstructionEditField?>? Picked;
    public event Action<LadderHit, Instruction, Point, InstructionEditField?>? InstructionContextRequested;
    public event Action<LadderHit, Point>? RungContextRequested;
    public event Action<Rung>? RungEditRequested;
    public event Action<Rung>? RungCommentEditRequested;
    public event Action<int, bool>? RungSlotPicked;
    public event Action<int, Point>? RungSlotContextRequested;
    public event Action<LadderHit, Point>? WireContextRequested;
    public event Action<BranchTarget, bool>? BranchTargetPicked;
    public event Action<BranchTarget, Point>? BranchContextRequested;
    public event Action<BranchResize>? BranchResizeRequested;
    public event Action? DeletePressed;
    public event Action<bool>? CopyPressed;
    public event Action? PastePressed;
    public event Action? InstructionPickerRequested;

    static LadderSurface() => AffectsRender<LadderSurface>(BackgroundProperty, ForegroundProperty, DiagnosticFillProperty, RungSelectionFillProperty);

    public LadderSurface()
    {
        Focusable = true;
        this[!BackgroundProperty] = new DynamicResourceExtension("SystemControlBackgroundAltHighBrush");
        this[!ForegroundProperty] = new DynamicResourceExtension("SystemControlForegroundBaseHighBrush");
        this[!DiagnosticFillProperty] = new DynamicResourceExtension(ShellStyle.DiagnosticFill);
        this[!RungSelectionFillProperty] = new DynamicResourceExtension(ShellStyle.RungSelectionFill);
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
        LostFocus += (_, _) => EndMomentaryButtonPress();
    }

    public void SetDocument(LadderProject project, Routine routine, IEnumerable<Guid> diagnosticRungs)
    {
        EndMomentaryButtonPress();
        _project = project;
        _routine = routine;
        _diagnosticRungs = diagnosticRungs.ToHashSet();
        Relayout();
    }

    public void SetSimulation(SimulatorSnapshot? snapshot)
    {
        if (ReferenceEquals(_simulation, snapshot)) return;
        _simulation = snapshot;
        InvalidateVisual();
    }

    public void SetOnlineRun(bool running)
    {
        if (_onlineRun == running) return;
        _onlineRun = running;
        InvalidateVisual();
    }

    public void SetValueEdit((Guid Instruction, InstructionEditField Field)? field)
    {
        _editingValueField = field;
        InvalidateVisual();
    }

    public void SetOnlineDraft(Guid? rungId, bool removal)
    {
        if (_onlineDraftRung == rungId && _onlineDraftRemoval == removal) return;
        _onlineDraftRung = rungId;
        _onlineDraftRemoval = removal;
        InvalidateVisual();
    }

    public void SetInsertionMarkers(bool allRungs, Guid? draftRung)
    {
        if (_insertionMarkers == (allRungs, draftRung)) return;
        _insertionMarkers = (allRungs, draftRung);
        InvalidateVisual();
    }

    private bool ShowsInsertionMarker(Guid rungId) =>
        _insertionMarkers.AllRungs || _insertionMarkers.DraftRung == rungId;

    private SimulatorInstructionState? LiveReadout(InstructionShape shape) =>
        _simulation is { } snapshot ? snapshot.Instructions.GetValueOrDefault(shape.Instruction.Id) ?? UnavailableReadout :
            _onlineDraftRung == shape.RungId && !_onlineDraftRemoval ? UnavailableReadout : null;

    public Rung[] VisibleRungs(double top, double height) => height > 0 && _layout is { } layout
        ? layout.Rungs.Where(rung => rung.Band.Bottom > top && rung.Band.Top < top + height).Select(rung => rung.Rung).ToArray()
        : [];

    internal double MinimumWidth => _layout?.MinimumWidth ?? 0;
    internal bool IsPointerBusy => _junctionDrag is not null || _momentaryPress is not null;

    // Stretch the rails to fill spare space. A right-aligned output can move
    // within its rung as a result, so keep the pointer on the same instruction.
    internal Point SetViewport(double width, Point anchor)
    {
        _viewportWidth = width;
        if (_layout is not { } previous || Math.Abs(Math.Max(width, previous.MinimumWidth) - previous.Width) < 0.001)
            return anchor;
        Relayout();
        var hit = previous.Instructions.FirstOrDefault(shape =>
            shape.Bounds.Contains(anchor) || shape.TagCommentArea?.Contains(anchor) == true);
        if (hit is not null && InstructionBounds(hit.Instruction.Id) is { } moved)
            return new Point(anchor.X + moved.X - hit.Bounds.X, anchor.Y + moved.Y - hit.Bounds.Y);
        var rung = previous.Rungs.FirstOrDefault(shape => shape.Band.Contains(anchor));
        return rung is not null && RungBounds(rung.Rung.Id) is { } band
            ? anchor.WithY(anchor.Y + band.Bottom - rung.Band.Bottom) : anchor;
    }

    public void Select(Guid rung, Guid path, int slot, IReadOnlySet<Guid> selection, BranchTarget? branchTarget, int? rungSlot)
    {
        _selectedRung = rung;
        _selectedRungSlot = rungSlot;
        _selectedPath = path;
        _slot = slot;
        _selection = selection;
        _selectedBranchTarget = branchTarget;
        _verticalColumn = null;
        InvalidateVisual();
    }

    public Rect? RungBounds(Guid id) => _layout?.Rungs.FirstOrDefault(rung => rung.Rung.Id == id)?.Band;
    internal Rect? InstructionBounds(Guid id) =>
        _layout?.Instructions.FirstOrDefault(shape => shape.Instruction.Id == id)?.Bounds;
    public Rect? FirstSlotBounds(Guid path) => WireMarker(path, 0) is Point marker ? MarkerBounds(marker) : null;
    public Rect? SelectedWireBounds() =>
        _selectedBranchTarget is null && WireMarker(_selectedPath, _slot) is Point marker ? MarkerBounds(marker) : null;

    private LadderHit? WireHit(Guid path, int index) => _layout?.Hits
        .FirstOrDefault(hit => hit.Path.Id == path && hit.Index == index && hit.InsertMarker.HasValue);

    private Point? WireMarker(Guid path, int index) => WireHit(path, index)?.InsertMarker;

    private static Rect MarkerBounds(Point marker) => new(marker.X - 10, marker.Y - 14, 20, 28);

    public BranchTarget? TopPathTarget(Branch branch, BranchEdge edge) =>
        _layout?.BranchTargets.FirstOrDefault(target => target.IsTopPath && target.Shape.Branch == branch &&
            target.OnRight == (edge == BranchEdge.Join));

    private void Relayout()
    {
        if (_project is null || _routine is null) return;
        EndJunctionDrag();
        _layout = new LadderLayout(_project, _routine, _viewportWidth);
        _hover = null;
        _hoveredRungSlot = null;
        _hoveredBranchTarget = null;
        UpdateFaceplateToolTip(null, default);
        Cursor = null;
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) => _layout is { } layout
        ? new Size(layout.Width, layout.Height) : default;

    public bool HitTest(Point point) => new Rect(Bounds.Size).Contains(point);

    private LadderHit? At(Point point) => _layout?.Hits.FirstOrDefault(hit =>
        hit.Area.Contains(point) && (!hit.RungHeader || point.Y < hit.Area.Bottom));

    private LadderHit? RungCommentAt(Point point) => _layout is { } layout &&
        layout.Rungs.FirstOrDefault(rung => rung.CommentArea is Rect area && area.Contains(point)) is { } rung
            ? RungHeaderHit(layout, rung) : null;

    private BranchTarget? BranchTargetAt(Point point) => _layout?.BranchTargets.FirstOrDefault(target => target.Area.Contains(point));
    private RungSlot? RungSlotAt(Point point) =>
        _layout is { } layout && Math.Abs(point.X - layout.LeftRail) <= 10
            ? layout.RungSlots.FirstOrDefault(slot => slot.Area.Contains(point)) : null;

    private Rect? InstanceValueEditorBounds(Guid instructionId, InstructionField field)
    {
        if (_layout?.Instructions.FirstOrDefault(shape => shape.Instruction.Id == instructionId) is not { InstanceValues: not null } shape)
            return null;
        return new Rect(shape.Bounds.Left + 45, InstanceRowTop(shape, field) - 1, shape.Bounds.Width - 53, LabelHitHeight);
    }

    public Rect? OperandRowBounds(Guid instructionId, int index)
    {
        if (_layout?.Instructions.FirstOrDefault(shape => shape.Instruction.Id == instructionId) is not { } shape ||
            index < 0 || index >= shape.Operands.Count) return null;
        var (text, origin) = FormatOperandRow(shape, index, LiveReadout(shape), Brushes.Transparent);
        return new Rect(origin, new Size(text.Width, LabelHitHeight));
    }

    public Rect? ValueEditorBounds(Guid instructionId, InstructionEditField field)
    {
        if (field.Field is InstructionField.Preset or InstructionField.Accumulated)
            return InstanceValueEditorBounds(instructionId, field.Field);
        if (_layout?.Instructions.FirstOrDefault(shape => shape.Instruction.Id == instructionId) is not { } shape) return null;
        if (field.Field == InstructionField.SequencerLength)
            return SequencerLengthBounds(shape);
        if (field.Field is InstructionField.LeadLagRotation or InstructionField.LeadLagTime)
            return LeadLagSettingBounds(shape, field);
        if (field.OperandIndex < 0 || field.OperandIndex >= shape.Operands.Count) return null;
        var row = shape.Operands[field.OperandIndex];
        if (field.Field == InstructionField.Value && !row.ShowsValue) return null;
        var width = OperandLineWidth(shape, row.Line, field.Field == InstructionField.Value);
        var line = field.Field == InstructionField.Value ? row.Line + 1 : row.Line;
        return new Rect(shape.Bounds.Right - 10 - width, OperandLineTop(shape, line) - 1, width, LabelHitHeight);
    }

    public string? NumericOperandValue(Guid instructionId, int index)
    {
        if (_layout?.Instructions.FirstOrDefault(shape => shape.Instruction.Id == instructionId) is not { } shape ||
            index < 0 || index >= shape.Operands.Count) return null;
        return OperandValue(shape, index, LiveReadout(shape));
    }

    private InstructionEditField? FieldAt(Guid id, Point point)
    {
        if (_layout?.Instructions.FirstOrDefault(shape => shape.Instruction.Id == id) is not { } shape) return null;
        if (Catalog.Instruction(shape.Instruction.Definition)?.HasOperandRows == true)
        {
            if (ShiftRegisterFieldAt(shape, point) is { } option) return new(option);
            if (shape.Instruction.Definition == LeadLag.Name && LeadLagSettingAt(shape, point) is { } setting)
                return setting;
            if (shape.Instruction.Definition == "HYS" && HitsHysteresisReverse(shape, point))
                return new(InstructionField.HysteresisReverse);
            var liveReadout = LiveReadout(shape);
            for (var index = 0; index < shape.Operands.Count; index++)
            {
                var row = shape.Operands[index];
                var (text, position) = FormatOperandRow(shape, index, liveReadout, Brushes.Transparent);
                if (HitsLabel(text, position, TextAlignment.Right)) return new(row.EditField, index);
                if (row.ShowsValue)
                {
                    var (value, valueOrigin) = FormatOperandValue(shape, index, liveReadout, Brushes.Transparent);
                    if (HitsLabel(value, valueOrigin, TextAlignment.Right)) return new(InstructionField.Value, index);
                }
            }
            return null;
        }
        var (label, origin, alignment) = FormatOperand(shape, Brushes.Transparent);
        if (HitsLabel(label, origin, alignment)) return new(InstructionField.Operand);
        if (shape.Instruction.Definition == Sequencer.Name)
            return SequencerFieldAt(shape, point) is { } field ? new(field) : null;
        if (shape.InstanceValues is not { } values ||
            point.X < shape.Bounds.Left + 8 || point.X > shape.Bounds.Right - 8) return null;
        var live = LiveReadout(shape);
        var preset = live is null ? values.Preset : live.Preset;
        var accumulated = live is null ? values.Accumulated : live.Accumulated;
        if (preset is not null && HitsInstanceRow(InstructionField.Preset)) return new(InstructionField.Preset);
        if (accumulated is not null && HitsInstanceRow(InstructionField.Accumulated)) return new(InstructionField.Accumulated);
        return null;

        bool HitsInstanceRow(InstructionField field)
        {
            var top = InstanceRowTop(shape, field) - 1;
            return point.Y >= top && point.Y < top + LadderLayout.OperandLineHeight;
        }

        bool HitsLabel(FormattedText text, Point position, TextAlignment textAlignment)
        {
            var width = Math.Max(MinimumLabelHitWidth, text.Width + LabelHitPadding * 2);
            var left = textAlignment switch
            {
                TextAlignment.Center => position.X + (text.Width - width) / 2,
                TextAlignment.Right => position.X + text.Width + LabelHitPadding - width,
                _ => position.X - LabelHitPadding
            };
            var target = new Rect(left, position.Y - 1, width, LabelHitHeight).Intersect(shape.Bounds);
            return target.Contains(point) && point.Y < target.Bottom;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var point = e.GetPosition(this);
        if (_momentaryPress is { } press)
        {
            if (press.Pointer == e.Pointer && e.Pointer.Type == PointerType.Mouse && !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                EndMomentaryButtonPress();
            return;
        }
        if (_junctionDrag is { } drag)
        {
            if (drag.Pointer == e.Pointer) UpdateJunctionDrag(drag, point);
            return;
        }
        UpdateHover(point);
    }

    private void UpdateHover(Point point)
    {
        var rungSlot = RungSlotAt(point);
        var target = rungSlot is null ? BranchTargetAt(point) : null;
        var hit = rungSlot is null ? target?.Shape.Hit ?? At(point) ?? RungCommentAt(point) : null;
        UpdateFaceplateToolTip(hit?.Element, point);
        if (_hover == hit && _hoveredBranchTarget == target && _hoveredRungSlot == rungSlot) return;
        _hover = hit;
        _hoveredRungSlot = rungSlot;
        _hoveredBranchTarget = target;
        Cursor = target?.IsTopPath == true ? new Cursor(StandardCursorType.SizeWestEast) :
            hit is not null || rungSlot is not null ? new Cursor(StandardCursorType.Hand) : null;
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hover = null;
        _hoveredRungSlot = null;
        _hoveredBranchTarget = null;
        UpdateFaceplateToolTip(null, default);
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var previousRungHeading = _lastClickedRungHeading;
        _lastClickedRungHeading = null;
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
        var point = e.GetPosition(this);
        if (TryPressLadderControl(e, point)) return;
        if (RungSlotAt(point) is { } rungSlot)
        {
            _lastClickedField = null;
            Focus();
            RungSlotPicked?.Invoke(rungSlot.Index, e.ClickCount == 2 && _selectedRungSlot == rungSlot.Index);
            e.Handled = true;
            return;
        }
        var extend = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (!extend && BranchTargetAt(point) is { } target && _layout is { } layout)
        {
            _lastClickedField = null;
            Focus();
            if (target.IsTopPath)
            {
                var edge = target.OnRight ? BranchEdge.Join : BranchEdge.Split;
                var slots = layout.Hits.Where(hit => BranchResize.CanSnap(target.Shape, edge, hit)).ToArray();
                _junctionDrag = new(e.Pointer, target, point, slots);
                _hoveredBranchTarget = null;
                e.Pointer.Capture(this);
                Cursor = new Cursor(StandardCursorType.SizeWestEast);
                InvalidateVisual();
            }
            else
                BranchTargetPicked?.Invoke(target, e.ClickCount == 2 && target.IsInsertion && target.Matches(_selectedBranchTarget));
            e.Handled = true;
            return;
        }

        var commentHit = RungCommentAt(point);
        var hit = commentHit ?? At(point);
        (Guid Instruction, InstructionEditField Field)? clicked = !extend && hit?.Element is Guid id && FieldAt(id, point) is { } field
            ? (id, field) : null;
        var sameField = clicked == _lastClickedField;
        var singleClick = clicked?.Field.Field is InstructionField.ActiveLow or InstructionField.HoldLast or
            InstructionField.SequencerLoop or InstructionField.LeadLagRotation or InstructionField.HysteresisReverse;
        var edit = singleClick ? e.ClickCount == 1 || !sameField : e.ClickCount == 2 && sameField;
        _lastClickedField = clicked;
        if (hit is null) return;
        Focus();
        if (!extend && hit.RungHeader) _lastClickedRungHeading = (hit.Rung.Id, commentHit is not null);
        Picked?.Invoke(hit, extend, edit ? clicked?.Field : null);
        if (e.ClickCount == 2 && _lastClickedRungHeading is { } heading && heading == previousRungHeading)
        {
            if (heading.IsComment) RungCommentEditRequested?.Invoke(hit.Rung);
            else RungEditRequested?.Invoke(hit.Rung);
        }
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        var position = e.GetPosition(this);
        if (_momentaryPress?.Pointer == e.Pointer)
        {
            EndMomentaryButtonPress();
            UpdateHover(position);
            e.Handled = true;
            return;
        }
        if (e.InitialPressMouseButton == MouseButton.Left && _junctionDrag is { } drag && drag.Pointer == e.Pointer)
        {
            UpdateJunctionDrag(drag, position);
            EndJunctionDrag();
            if (drag.Resize is { } resize) BranchResizeRequested?.Invoke(resize);
            else if (!drag.Moved) BranchTargetPicked?.Invoke(drag.Junction, false);
            UpdateHover(position);
            e.Handled = true;
            return;
        }
        if (e.InitialPressMouseButton != MouseButton.Right) return;
        if (RungSlotAt(position) is { } rungSlot)
        {
            _lastClickedField = null;
            Focus();
            RungSlotContextRequested?.Invoke(rungSlot.Index, position);
            e.Handled = true;
            return;
        }
        if (BranchTargetAt(position) is { } target)
        {
            _lastClickedField = null;
            Focus();
            BranchContextRequested?.Invoke(target, position);
            e.Handled = true;
            return;
        }
        if ((At(position) ?? RungCommentAt(position)) is not { } hit) return;
        var instruction = hit.Element is not null ? hit.Path.Elements[hit.Index] as Instruction : null;
        if (!hit.RungHeader && instruction is null && !hit.InsertMarker.HasValue) return;

        _lastClickedField = null;
        Focus();
        if (hit.RungHeader) RungContextRequested?.Invoke(hit, position);
        else if (instruction is not null) InstructionContextRequested?.Invoke(hit, instruction, position, FieldAt(instruction.Id, position));
        else WireContextRequested?.Invoke(hit, position);
        e.Handled = true;
    }

    private void UpdateJunctionDrag(JunctionDrag drag, Point position)
    {
        drag.Moved |= Math.Abs(position.X - drag.Origin.X) >= 5 || Math.Abs(position.Y - drag.Origin.Y) >= 5;
        var target = drag.Moved ? drag.SnapTarget(position) : null;
        if (target == drag.Target) return;

        drag.Target = target;
        drag.Resize = target is null ? null : new BranchResize(drag.Shape, drag.Edge, target);
        InvalidateVisual();
    }

    private void EndJunctionDrag()
    {
        if (_junctionDrag is not { } drag) return;
        _junctionDrag = null;
        if (drag.Pointer.Captured == this) drag.Pointer.Capture(null);
        Cursor = null;
        InvalidateVisual();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_momentaryPress?.Pointer == e.Pointer) EndMomentaryButtonPress();
        if (_junctionDrag?.Pointer == e.Pointer) EndJunctionDrag();
    }

    private void MoveInsertionCursor(bool down)
    {
        if (_layout is not { } layout) return;
        var branch = _selectedBranchTarget is { } selected ? layout.BranchTargets.FirstOrDefault(selected.Matches) : null;
        var origin = branch?.Marker ?? WireMarker(_selectedPath, _slot) ??
            layout.Rungs.FirstOrDefault(shape => shape.Rung.Id == _selectedRung)?.Gutter.Center;

        var stops = layout.RungSlots.Select(slot => (slot.Marker, Index: (int?)slot.Index, Branch: (BranchTarget?)null))
            .Concat(layout.BranchTargets.Where(target => target.IsInsertion && target.OnRight == (branch?.OnRight == true))
                .Select(target => (target.Marker, Index: (int?)null, Branch: (BranchTarget?)target)));
        var ordered = down ? stops.OrderBy(stop => Order(stop.Marker)) : stops.OrderByDescending(stop => Order(stop.Marker));
        var next = ordered.FirstOrDefault(stop => origin is not Point point ||
            Order(stop.Marker).CompareTo(Order(point)) * (down ? 1 : -1) > 0);

        if (next.Index is int rungSlot)
            NavigateToRungSlot(layout.RungSlots[rungSlot]);
        else if (next.Branch is { } branchSlot)
        {
            BranchTargetPicked?.Invoke(branchSlot, false);
            this.BringIntoView(MarkerBounds(branchSlot.Marker).Intersect(new Rect(Bounds.Size)));
        }

        static (double Y, double X) Order(Point point) => (point.Y, point.X);
    }

    private void MoveAlongPath(bool right)
    {
        if (_layout is not { } layout || _selectedRungSlot.HasValue || _selectedBranchTarget is { IsInsertion: true }) return;
        var rung = layout.Rungs.FirstOrDefault(shape => shape.Rung.Id == _selectedRung);
        if (rung is null) return;

        LadderHit? next;
        if (_selectedBranchTarget is { } junction)
        {
            var path = junction.Shape.Branch.Paths[junction.Index];
            next = right == junction.OnRight ? OutsideBranchWire(junction.Shape, right) : EdgeWire(path, right);
        }
        else if (_slot < 0)
            next = right ? WireHit(_selectedPath, 0) : null;
        else if (_selection.Count > 0)
        {
            var first = layout.Hits.Where(hit => hit.Path.Id == _selectedPath && hit.Element is Guid id && _selection.Contains(id))
                .Select(hit => hit.Index).DefaultIfEmpty(_slot).Min();
            next = WireHit(_selectedPath, right ? _slot : first);
        }
        else if (!right && _slot == 0 && _selectedPath == rung.Rung.Body.Id)
            next = RungHeaderHit(layout, rung);
        else
        {
            var index = right ? _slot : _slot - 1;
            var element = layout.Hits.FirstOrDefault(hit => hit.Path.Id == _selectedPath && hit.Index == index && hit.Element.HasValue);
            if (element is not null)
                next = element.Path.Elements[index] is Branch branch ? EdgeWire(branch.Paths[0], right) : element;
            else
                next = FindEnclosingBranch(layout, rung, _selectedPath) is { } parent ? OutsideBranchWire(parent.Shape, right) : null;
        }

        if (next is not null) NavigateTo(rung, next);
    }

    private LadderHit? EdgeWire(LadderPath path, bool fromLeft) => WireHit(path.Id, fromLeft ? 0 : path.Elements.Count);

    private LadderHit? OutsideBranchWire(BranchShape branch, bool right) =>
        WireHit(branch.Hit.Path.Id, branch.Hit.Index + (right ? 1 : 0));

    private void MoveVertically(bool down)
    {
        if (_layout is not { } layout) return;
        if (_selectedRungSlot is int slot)
        {
            if (layout.Rungs.ElementAtOrDefault(down ? slot : slot - 1) is { } adjacentRung &&
                RungHeaderHit(layout, adjacentRung) is { } header)
                NavigateTo(adjacentRung, header);
            return;
        }

        var rungIndex = layout.Rungs.FindIndex(shape => shape.Rung.Id == _selectedRung);
        if (rungIndex < 0 || _selectedBranchTarget is { IsInsertion: true })
        {
            MoveInsertionCursor(down);
            return;
        }
        if (_slot < 0 && _selectedBranchTarget is null)
        {
            NavigateToRungSlot(layout.RungSlots[rungIndex + (down ? 1 : 0)]);
            return;
        }

        var rung = layout.Rungs[rungIndex];
        var step = down ? 1 : -1;
        var branchTarget = _selectedBranchTarget is { } selection ? layout.BranchTargets.FirstOrDefault(selection.Matches) : null;
        var activePath = branchTarget?.Shape.Branch.Paths.ElementAtOrDefault(branchTarget.Index)?.Id ?? _selectedPath;
        var nextPath = FindEnclosingBranch(layout, rung, activePath) is { } parent
            ? parent.Shape.Branch.Paths.ElementAtOrDefault(parent.PathIndex + step) : null;
        if (nextPath is null)
        {
            if (layout.Rungs.ElementAtOrDefault(rungIndex + step) is not { } adjacent) return;
            rung = adjacent;
            nextPath = rung.Rung.Body;
        }

        var column = _verticalColumn ?? SelectionColumn(layout, branchTarget);
        var next = layout.Hits.Where(hit => hit.Path == nextPath &&
                (hit.InsertMarker.HasValue || hit.Element.HasValue && hit.Path.Elements[hit.Index] is Instruction))
            .MinBy(hit => Math.Abs((hit.InsertMarker ?? hit.Area.Center).X - column));
        if (next is null) return;
        NavigateTo(rung, next);
        _verticalColumn = column;
    }

    private static (BranchShape Shape, int PathIndex)? FindEnclosingBranch(LadderLayout layout, RungShape rung, Guid path)
    {
        foreach (var shape in layout.Branches)
        {
            if (shape.Hit.Rung != rung.Rung) continue;
            var index = shape.Branch.Paths.FindIndex(candidate => candidate.Id == path);
            if (index >= 0) return (shape, index);
        }
        return null;
    }

    private double SelectionColumn(LadderLayout layout, BranchTarget? branchTarget)
    {
        if (branchTarget is not null) return branchTarget.Marker.X;
        if (_selection.Count > 0 && layout.Hits.FirstOrDefault(hit => hit.Path.Id == _selectedPath &&
                hit.Index == _slot - 1 && hit.Element is Guid id && _selection.Contains(id)) is { } selected)
        {
            var branch = layout.Branches.FirstOrDefault(shape => shape.Branch.Id == selected.Element);
            return branch?.Bounds.Center.X ?? selected.Area.Center.X;
        }
        return WireMarker(_selectedPath, _slot)?.X ?? layout.LeftRail;
    }

    private void NavigateTo(RungShape rung, LadderHit next)
    {
        var bounds = next.RungHeader ? rung.Gutter : next.InsertMarker is Point marker ? MarkerBounds(marker) : next.Area;
        Picked?.Invoke(next, false, null);
        this.BringIntoView(bounds.Intersect(new Rect(Bounds.Size)));
    }

    private void NavigateToRungSlot(RungSlot slot)
    {
        RungSlotPicked?.Invoke(slot.Index, false);
        this.BringIntoView(MarkerBounds(slot.Marker).Intersect(new Rect(Bounds.Size)));
    }

    private static LadderHit? RungHeaderHit(LadderLayout layout, RungShape rung) =>
        layout.Hits.FirstOrDefault(hit => hit.RungHeader && hit.Rung == rung.Rung);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        if (_momentaryPress is not null && e.Key == Key.Escape)
        {
            EndMomentaryButtonPress();
            e.Handled = true;
        }
        else if (_junctionDrag is not null && e.Key == Key.Escape)
        {
            EndJunctionDrag();
            e.Handled = true;
        }
        else if (_junctionDrag is null && (e.Key is Key.Up or Key.Down) && (e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift))
        {
            var down = e.Key == Key.Down;
            if (e.KeyModifiers == KeyModifiers.Shift && !_selectedRungSlot.HasValue) MoveInsertionCursor(down);
            else MoveVertically(down);
            e.Handled = true;
        }
        else if (e.KeyModifiers == KeyModifiers.None && _junctionDrag is null && e.Key is Key.Left or Key.Right)
        {
            MoveAlongPath(e.Key == Key.Right);
            e.Handled = true;
        }
        else if (e.Key == Key.Insert && e.KeyModifiers == KeyModifiers.None && _junctionDrag is null && SelectedWireBounds().HasValue)
        {
            InstructionPickerRequested?.Invoke();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None && _junctionDrag is null)
        {
            if (_selectedRungSlot is int index)
                RungSlotPicked?.Invoke(index, true);
            else if (_selectedBranchTarget is { IsInsertion: true } target)
                BranchTargetPicked?.Invoke(target, true);
            else
                return;
            e.Handled = true;
        }
        else if (e.Key == Key.Delete)
        {
            DeletePressed?.Invoke();
            e.Handled = true;
        }
        else if (e.KeyModifiers == KeyModifiers.Control && e.Key is Key.C or Key.X)
        {
            CopyPressed?.Invoke(e.Key == Key.X);
            e.Handled = true;
        }
        else if (e.Key == Key.V && e.KeyModifiers == KeyModifiers.Control)
        {
            PastePressed?.Invoke();
            e.Handled = true;
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_layout is not { } layout) return;
        var dark = ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
        var background = Background ?? (dark ? Brushes.Black : Brushes.White);
        var foreground = Foreground ?? (dark ? Brushes.WhiteSmoke : Brushes.Black);
        var accent = this.TryFindResource("SystemControlHighlightAccentBrush", out var accentResource) && accentResource is IBrush brush
            ? brush : Brushes.DodgerBlue;
        var subdued = Dim(foreground, 0.62);
        var outline = new Pen(Dim(foreground, 0.2), 1);
        var conductor = new Pen(Dim(foreground, 0.72), 1.35);
        var runGreen = dark ? Brushes.MediumSeaGreen : Brushes.ForestGreen;
        var railPen = _onlineRun ? new Pen(runGreen, 3) : conductor;
        var highlight = new Pen(accent, 1.5);
        var blockOutline = new Pen(outline.Brush, highlight.Thickness);
        var accentColor = (accent as ISolidColorBrush)?.Color ?? Colors.DodgerBlue;
        var cursorColor = Color.FromRgb(accentColor.R, accentColor.G, accentColor.B);
        var cursor = (Outline: new Pen(new SolidColorBrush(cursorColor), 1), SelectedGlyph: new Pen(ContrastingGlyph(cursorColor), 1.5));
        var error = dark ? Brushes.LightCoral : Brushes.Firebrick;
        var diagnosticFill = GetValue(DiagnosticFillProperty) ?? Brushes.Firebrick;
        var diagnosticText = diagnosticFill is ISolidColorBrush solidFill ? ContrastingGlyph(solidFill.Color) : foreground;
        var rungSelectionFill = GetValue(RungSelectionFillProperty) ?? Brushes.DodgerBlue;
        var rungSelectionText = rungSelectionFill is ISolidColorBrush selectionBrush ? ContrastingGlyph(selectionBrush.Color) : foreground;
        var rungSelectionBand = Dim(accent, 0.11);
        var active = Dim(dark ? Brushes.SeaGreen : Brushes.PaleGreen, 0.76);
        context.FillRectangle(background, new Rect(Bounds.Size));

        foreach (var shape in layout.Rungs)
        {
            var gutter = shape.Gutter;
            var selected = shape.Rung.Id == _selectedRung;
            var hasDiagnostic = _diagnosticRungs.Contains(shape.Rung.Id);
            if (selected) context.FillRectangle(rungSelectionBand, shape.Band);
            if (hasDiagnostic)
                context.DrawRectangle(diagnosticFill, selected ? highlight : null, gutter, 3, 3);
            else if (selected)
                context.DrawRectangle(rungSelectionFill, null, gutter, 3, 3);
            var rungNumberBrush = hasDiagnostic ? diagnosticText : selected ? rungSelectionText : subdued;
            var number = FormatText($"{shape.Number:000}", 11, rungNumberBrush, OperandTypeface, 0);
            // Center the visible digits vertically within the badge.
            var numberCenterY = number.Height + number.OverhangAfter - number.Extent / 2;
            context.DrawText(number, new(gutter.Center.X - number.Width / 2, gutter.Center.Y - numberCenterY));
            if (_onlineDraftRung == shape.Rung.Id)
                context.FillRectangle(_onlineDraftRemoval ? error : accent, new Rect(gutter.X, gutter.Y + 2, 3, gutter.Height - 4));
            if (shape.CommentArea.HasValue)
                context.DrawText(layout.FormatComment(shape.Rung, subdued), layout.CommentOrigin(shape));
            context.DrawLine(outline, new(7, shape.Band.Bottom), new(53, shape.Band.Bottom));
        }

        foreach (var wire in layout.Wires) context.DrawLine(conductor, wire.Start, wire.End);
        foreach (var rail in layout.Rails) context.DrawLine(railPen, rail.Start, rail.End);
        foreach (var join in layout.Joins) context.DrawEllipse(conductor.Brush, null, join, 2, 2);

        foreach (var rungSlot in layout.RungSlots)
        {
            var selected = rungSlot.Index == _selectedRungSlot;
            if (_insertionMarkers.AllRungs && (selected || rungSlot == _hoveredRungSlot || layout.Rungs.Count == 0))
                DrawPlus(context, background, cursor.Outline, rungSlot.Marker, selected ? cursor.SelectedGlyph : null);
            else
                context.DrawEllipse(subdued, null, rungSlot.Marker, 2, 2);
        }

        foreach (var hit in layout.Hits)
        {
            if (hit.Element is Guid id && _selection.Contains(id) && hit.Area.Width <= 16)
                context.DrawRectangle(Dim(accent, 0.15), highlight, hit.Area, 2, 2);
            var selected = _selectedBranchTarget is null && _selection.Count == 0 && hit.Path.Id == _selectedPath && hit.Index == _slot;
            if (_junctionDrag is null && hit.InsertMarker is Point marker && (hit == _hover || selected) &&
                ShowsInsertionMarker(hit.Rung.Id))
                DrawPlus(context, background, cursor.Outline, marker, selected ? cursor.SelectedGlyph : null);
        }

        foreach (var shape in layout.Instructions)
        {
            var live = LiveReadout(shape);
            var bounds = shape.Bounds;
            var definition = Catalog.Instruction(shape.Instruction.Definition);
            var coil = definition?.IsCoil == true;
            var oneShot = shape.Instruction.Definition == "ONS";
            var x = bounds.Center.X;
            var y = shape.Baseline;
            var selected = _selection.Contains(shape.Instruction.Id);
            var textBrush = shape.Error is null ? foreground : error;
            var pen = selected ? highlight : conductor;
            if (selected || _hover?.Element == shape.Instruction.Id)
                context.DrawRectangle(Dim(accent, selected ? 0.12 : 0.065), selected ? highlight : null, bounds, 4, 4);
            if (shape.TagComment is { } tagComment && shape.TagCommentArea is { } commentArea)
                context.DrawText(LadderLayout.FormatTagComment(tagComment, commentArea.Width, subdued), commentArea.TopLeft);

            var block = bounds.Deflate(new Thickness(2, 4, 2, 2));
            if (definition is null or { IsLadderControl: true } or { HasOperandRows: true } or { HasInstance: true })
            {
                if (!selected)
                {
                    context.DrawLine(conductor, new(bounds.Left, y), new(block.Left, y));
                    context.DrawLine(conductor, new(block.Right, y), new(bounds.Right, y));
                    context.DrawRectangle(background, blockOutline, block, 3, 3);
                }
                DrawText(context, shape.Instruction.Definition, 11, accent, new(block.Left + 8, y - 18), OperandTypeface);
                if (definition?.HasOperandRows == true || shape.InstanceValues is not null || shape.Instruction.Definition == Sequencer.Name)
                    context.DrawLine(outline, new(block.Left + 8, y - 1), new(block.Right - 8, y - 1));
            }
            if (definition?.IsLadderControl == true)
            {
                DrawLadderControl(context, shape, live, textBrush, subdued, accent, active, blockOutline);
                continue;
            }

            if (definition?.HasOperandRows == true)
            {
                if (shape.Instruction.Definition is ShiftRegisterOutput.Name or ShiftRegisterInput.Name)
                    DrawShiftRegisterOptions(context, shape, foreground, accent, cursor.SelectedGlyph);
                if (shape.Instruction.Definition == LeadLag.Name)
                    DrawLeadLagSettings(context, shape, foreground, subdued, outline);
                if (shape.Instruction.Definition == "HYS")
                    DrawCheckboxRow(context, shape, HysteresisReverseLine(shape), "Reverse",
                        shape.Instruction.Hysteresis?.Reverse == true, subdued, new Pen(Dim(foreground, 0.48), 1),
                        accent, cursor.SelectedGlyph);
                if (shape.Operands.FirstOrDefault(row => row.InstanceMember is not null) is { } firstMember)
                {
                    var dividerY = OperandLineTop(shape, firstMember.Line) - 2;
                    context.DrawLine(outline, new(block.Left + 8, dividerY), new(block.Right - 8, dividerY));
                }
                for (var index = 0; index < shape.Operands.Count; index++)
                {
                    var row = shape.Operands[index];
                    var insufficient = row.InstanceMember?.Id == Catalog.LlInsufficientId && OperandValue(shape, index, live) == "1";
                    var ink = row.Invalid || insufficient ? error : foreground;
                    var (text, position) = FormatOperandRow(shape, index, live, ink);
                    if (row.Line >= 0)
                        DrawText(context, row.Name, 11, insufficient ? error : subdued, new(block.Left + 8, position.Y), OperandTypeface);
                    if (_editingValueField != (shape.Instruction.Id, new InstructionEditField(row.EditField, index)))
                        context.DrawText(text, position);
                    if (row.ShowsValue &&
                        _editingValueField != (shape.Instruction.Id, new InstructionEditField(InstructionField.Value, index)))
                    {
                        var (value, valueOrigin) = FormatOperandValue(shape, index, live, subdued);
                        context.DrawText(value, valueOrigin);
                    }
                }
                continue;
            }

            var (label, origin, alignment) = FormatOperand(shape, textBrush);
            if (alignment != TextAlignment.Center)
            {
                context.DrawText(label, origin);
                if (shape.Instruction.Definition == Sequencer.Name)
                    DrawSequencer(context, shape, live, foreground, subdued, accent, runGreen, cursor.SelectedGlyph);
                else if (shape.InstanceValues is { } values)
                {
                    DrawInstanceValue("PRE", InstructionField.Preset, live is null ? values.Preset : live.Preset, values.UsesMilliseconds);
                    DrawInstanceValue("ACC", InstructionField.Accumulated, live is null ? values.Accumulated : live.Accumulated, values.UsesMilliseconds);
                }
                continue;

                void DrawInstanceValue(string name, InstructionField field, string? value, bool usesMilliseconds)
                {
                    DrawText(context, name, 11, subdued, new(block.Left + 8, InstanceRowTop(shape, field)), OperandTypeface);
                    if (_editingValueField == (shape.Instruction.Id, new InstructionEditField(field))) return;
                    var (text, position) = FormatInstanceValue(shape, field, value, usesMilliseconds, foreground);
                    context.DrawText(text, position);
                }
            }

            context.DrawText(label, origin);
            var highlighted = live?.OperandValue is bool tagValue
                ? (shape.Instruction.Definition == "XIO" ? !tagValue : tagValue)
                : live?.Active ?? shape.Active;
            var halfSymbol = oneShot ? 18 : 9;
            if (highlighted)
            {
                if (coil) context.DrawEllipse(active, null, new(x, y), 8, 7);
                else context.FillRectangle(active, new Rect(x - halfSymbol, y - 7, 2 * halfSymbol, 14));
            }
            context.DrawLine(pen, new(bounds.Left, y), new(x - halfSymbol, y));
            context.DrawLine(pen, new(x + halfSymbol, y), new(bounds.Right, y));
            if (coil)
            {
                DrawCoil(context, pen, x, y, -1);
                DrawCoil(context, pen, x, y, 1);
                var marker = shape.Instruction.Definition switch { "OTL" => "L", "OTU" => "U", "TOG" => "TOG", _ => null };
                if (marker is not null)
                {
                    var glyph = FormatText(marker, marker.Length == 1 ? 10 : 8, foreground, OperandTypeface, 0);
                    context.DrawText(glyph, new(x - glyph.Width / 2, y - glyph.Height / 2));
                }
            }
            else if (oneShot)
            {
                context.DrawRectangle(null, pen, new Rect(x - halfSymbol, y - 8, 2 * halfSymbol, 16), 2, 2);
                var glyph = FormatText("ONS", 10, foreground, OperandTypeface, 0);
                context.DrawText(glyph, new(x - glyph.Width / 2, y - glyph.Height / 2));
            }
            else
            {
                context.DrawLine(pen, new(x - 9, y - 7), new(x - 9, y + 7));
                context.DrawLine(pen, new(x + 9, y - 7), new(x + 9, y + 7));
                if (shape.Instruction.Definition == "XIO") context.DrawLine(pen, new(x - 7, y + 8), new(x + 7, y - 8));
            }
        }
        DrawBranchControls(context, layout, background, foreground, accent, highlight, error, cursor);
    }

    private void DrawBranchControls(DrawingContext context, LadderLayout layout, IBrush background, IBrush foreground, IBrush accent,
        Pen highlight, IBrush removal, (Pen Outline, Pen SelectedGlyph) cursor)
    {
        var previewPen = new Pen(Dim(accent, 0.85), 1.5, DashStyle.Dash);
        if (_junctionDrag is { } drag)
        {
            foreach (var slot in drag.Slots)
            {
                if (slot != drag.Target && slot.InsertMarker is { } point)
                    context.DrawEllipse(background, highlight, point, 3, 3);
            }
            DrawJunction(context, background, highlight, drag.Junction.Marker);
            if (drag.Resize is not { } resize || drag.Target?.InsertMarker is not Point marker) return;

            foreach (var element in resize.Moved)
            {
                var bounds = element is Branch
                    ? layout.Branches.First(branch => branch.Branch == element).Bounds.Inflate(5)
                    : layout.Instructions.First(shape => shape.Instruction == element).Bounds;
                context.DrawRectangle(Dim(accent, 0.12), previewPen, bounds, 3, 3);
            }
            var guide = new Pen(accent, 2, DashStyle.Dash);
            var bottom = new Point(marker.X, drag.Shape.Bounds.Bottom);
            context.DrawLine(guide, marker, bottom);
            if (resize.IntoBranch)
            {
                // The top wire already spans the gap. Extend just the parallel paths.
                foreach (var y in drag.Shape.PathBaselines.Skip(1))
                {
                    var join = new Point(marker.X, y);
                    context.DrawLine(guide, new Point(drag.Junction.Marker.X, y), join);
                    context.DrawEllipse(accent, null, join, 3, 3);
                }
            }
            else
                context.DrawEllipse(accent, null, bottom, 3, 3);
            context.DrawEllipse(accent, null, marker, 5, 5);
            var label = FormatText(resize.IntoBranch ? "Top path only" : "Shared by all paths", 11, foreground, null, 0);
            var labelX = marker.X + label.Width + 24 <= layout.RightRail ? marker.X + 14 : marker.X - label.Width - 24;
            var labelBounds = new Rect(labelX, marker.Y + 28, label.Width, label.Height);
            // Move the caption below the extension if it would cover a block such as a timer.
            var caption = labelBounds.Inflate(4);
            if (layout.Instructions.Any(item => item.Bounds.Intersects(caption) || item.TagCommentArea?.Intersects(caption) == true))
                labelBounds = labelBounds.WithY(resize.IntoBranch ? bottom.Y + 10 : marker.Y + 14);
            context.DrawRectangle(background, highlight, labelBounds.Inflate(4), 3, 3);
            context.DrawText(label, labelBounds.TopLeft);
            return;
        }

        var active = _selectedBranchTarget is { } selection ? layout.BranchTargets.FirstOrDefault(selection.Matches) : null;
        if (active is { IsInsertion: true } insertion)
        {
            if (ShowsInsertionMarker(insertion.Shape.Hit.Rung.Id))
            {
                var preview = insertion.Preview;
                context.DrawLine(previewPen, preview.BottomLeft, preview.BottomRight);
                if (insertion.Kind == BranchTargetKind.AppendPath)
                {
                    context.DrawLine(previewPen, preview.TopLeft, preview.BottomLeft);
                    context.DrawLine(previewPen, preview.TopRight, preview.BottomRight);
                }
            }
        }
        else if (active is not null)
            context.DrawRectangle(Dim(removal, 0.10), new Pen(removal, 1.5, DashStyle.Dash), active.Preview, 3, 3);

        foreach (var target in layout.BranchTargets)
        {
            var selected = target == active;
            if (!selected && target != _hoveredBranchTarget &&
                !(target.IsTopPath && _selection.Contains(target.Shape.Branch.Id))) continue;

            if (target.IsInsertion)
            {
                if (ShowsInsertionMarker(target.Shape.Hit.Rung.Id))
                    DrawPlus(context, background, cursor.Outline, target.Marker, selected ? cursor.SelectedGlyph : null);
                continue;
            }

            var fill = selected ? removal : background;
            var pen = selected ? new Pen(removal, cursor.Outline.Thickness) : cursor.Outline;
            if (target.IsTopPath)
                DrawJunction(context, fill, pen, target.Marker);
            else
                context.DrawEllipse(fill, pen, target.Marker, 5, 5);
        }
    }

    private void UpdateFaceplateToolTip(Guid? id, Point point)
    {
        string? tip = null;
        if (id is Guid instructionId && _layout?.Instructions.FirstOrDefault(shape => shape.Instruction.Id == instructionId) is { } shape)
        {
            tip = shape.Instruction.Definition switch
            {
                LeadLag.Name => LeadLagToolTip(shape, point),
                "HYS" when HitsHysteresisReverse(shape, point) =>
                    "When reversed, Output turns on at or below Low and off at or above High.",
                Sequencer.Name => SequencerFieldAt(shape, point) switch
                {
                    InstructionField.SequencerLength => $"Double-click to set the number of steps from 1 to {Sequencer.MaximumLength}.",
                    InstructionField.SequencerLoop => "Wrap between the last and first steps.",
                    _ => null
                },
                _ => ShiftRegisterToolTip(shape, point)
            };
        }
        if (!Equals(ToolTip.GetTip(this), tip)) ToolTip.SetTip(this, tip);
    }

    private static int HysteresisReverseLine(InstructionShape shape) => shape.Operands[^1].Line - 1;

    private static bool HitsHysteresisReverse(InstructionShape shape, Point point)
    {
        var top = OperandLineTop(shape, HysteresisReverseLine(shape)) - 1;
        return point.X >= shape.Bounds.Left + 8 && point.X <= shape.Bounds.Right - 8 &&
            point.Y >= top && point.Y < top + LadderLayout.OperandLineHeight;
    }

    private static void DrawCheckboxRow(DrawingContext context, InstructionShape shape, int line, string label,
        bool value, IBrush subdued, Pen border, IBrush accent, Pen glyph)
    {
        var top = OperandLineTop(shape, line);
        DrawText(context, label, 11, subdued, new(shape.Bounds.Left + 10, top), OperandTypeface);
        DrawCheckbox(context, new Rect(shape.Bounds.Right - 21, top + 1.5, 11, 11), value, border, accent, glyph);
    }

    private static void DrawCheckbox(DrawingContext context, Rect box, bool? value, Pen border, IBrush accent, Pen glyph)
    {
        context.DrawRectangle(value == false ? null : accent, value == false ? border : null, box, 2, 2);
        if (value == true)
        {
            var joint = new Point(box.Left + 4.5, box.Top + 8);
            context.DrawLine(glyph, new(box.Left + 2.5, box.Top + 6), joint);
            context.DrawLine(glyph, joint, new(box.Left + 8.5, box.Top + 3.5));
        }
        else if (value is null)
            context.DrawLine(glyph, new(box.Left + 2.5, box.Center.Y), new(box.Right - 2.5, box.Center.Y));
    }

    private static void DrawPlus(DrawingContext context, IBrush background, Pen outline, Point at, Pen? selectedGlyph)
    {
        const double radius = 8;
        const double arm = 4;
        context.DrawEllipse(selectedGlyph is null ? background : outline.Brush, outline, at, radius, radius);
        var glyph = selectedGlyph ?? outline;
        context.DrawLine(glyph, at + new Point(-arm, 0), at + new Point(arm, 0));
        context.DrawLine(glyph, at + new Point(0, -arm), at + new Point(0, arm));
    }

    private static void DrawJunction(DrawingContext context, IBrush background, Pen pen, Point at)
    {
        context.DrawRectangle(background, pen, new Rect(at.X - 4, at.Y - 4, 8, 8), 2, 2);
    }

    private static void DrawCoil(DrawingContext context, Pen pen, double x, double y, int side)
    {
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            path.BeginFigure(new(x + side * 4, y - 8), false);
            path.QuadraticBezierTo(new(x + side * 14, y), new(x + side * 4, y + 8));
            path.EndFigure(false);
        }
        context.DrawGeometry(null, pen, geometry);
    }

    private static IBrush Dim(IBrush brush, double opacity) => brush is ISolidColorBrush solid
        ? new SolidColorBrush(solid.Color, opacity * solid.Opacity) : brush;

    private static IBrush ContrastingGlyph(Color fill)
    {
        var luminance = 0.2126 * Linear(fill.R) + 0.7152 * Linear(fill.G) + 0.0722 * Linear(fill.B);
        return luminance > 0.179 ? Brushes.Black : Brushes.White;

        static double Linear(byte channel)
        {
            var value = channel / 255.0;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
    }

    private static (FormattedText Label, Point Origin, TextAlignment Alignment) FormatOperand(InstructionShape shape, IBrush brush)
    {
        var definition = Catalog.Instruction(shape.Instruction.Definition);
        var bounds = shape.Bounds;
        if (definition is { HasInstance: true } or { IsLadderControl: true })
        {
            var tag = FormatText(shape.Operand, 12, brush, OperandTypeface, bounds.Width - (definition.IsLadderControl ? 44 : 56));
            return (tag, new(bounds.Right - 10 - tag.Width, shape.Baseline - 18), TextAlignment.Right);
        }
        if (definition is not null)
        {
            var tag = FormatText(shape.Operand, 12, brush, OperandTypeface, bounds.Width - 8);
            return (tag, new(bounds.Center.X - tag.Width / 2, shape.Baseline - 23), TextAlignment.Center);
        }
        return (FormatText(shape.Operand, 12, brush, OperandTypeface, bounds.Width - 20),
            new(bounds.Left + 10, shape.Baseline - 2), TextAlignment.Left);
    }

    private static double InstanceRowTop(InstructionShape shape, InstructionField field) =>
        OperandLineTop(shape, field == InstructionField.Preset ? 0 : 1);

    private static (FormattedText Text, Point Origin) FormatOperandRow(InstructionShape shape, int index,
        SimulatorInstructionState? live, IBrush brush)
    {
        var row = shape.Operands[index];
        var value = row.InstanceMember is null ? row.Text : OperandValue(shape, index, live) ?? "—";
        return FormatOperandLine(shape, value, row.Line, brush);
    }

    private static string? OperandValue(InstructionShape shape, int index, SimulatorInstructionState? live)
    {
        var row = shape.Operands[index];
        var value = live is null ? row.SavedValue : live.NumericValues?.ElementAtOrDefault(index);
        return bool.TryParse(value, out var boolean) ? boolean ? "1" : "0" : value;
    }

    private static (FormattedText Text, Point Origin) FormatOperandValue(InstructionShape shape, int index,
        SimulatorInstructionState? live, IBrush brush) =>
        FormatOperandLine(shape, OperandValue(shape, index, live) ?? "—", shape.Operands[index].Line + 1, brush, valueOnly: true);

    private static double OperandLineWidth(InstructionShape shape, int line, bool valueOnly) =>
        shape.Bounds.Width - (valueOnly ? 20 : line < 0 ? 56 : LadderLayout.OperandNameWidth);

    private static (FormattedText Text, Point Origin) FormatOperandLine(InstructionShape shape, string value, int line,
        IBrush brush, bool valueOnly = false)
    {
        var text = FormatText(value, 12, brush, OperandTypeface, OperandLineWidth(shape, line, valueOnly));
        return (text, new(shape.Bounds.Right - 10 - text.Width, OperandLineTop(shape, line)));
    }

    private static double OperandLineTop(InstructionShape shape, int line) =>
        line < 0 ? shape.Baseline - 18 : shape.Baseline + 2 + line * LadderLayout.OperandLineHeight;

    private static (FormattedText Text, Point Origin) FormatInstanceValue(InstructionShape shape, InstructionField field,
        string? value, bool usesMilliseconds, IBrush brush)
    {
        var text = FormatText(value is null ? "—" : usesMilliseconds ? $"{value} ms" : value, 12, brush, OperandTypeface, 0);
        return (text, new(shape.Bounds.Right - 10 - text.Width, InstanceRowTop(shape, field)));
    }

    private static void DrawText(DrawingContext context, string text, double size, IBrush brush, Point at, Typeface? typeface = null)
    {
        context.DrawText(FormatText(text, size, brush, typeface, 0), at);
    }

    private static FormattedText FormatText(string text, double size, IBrush brush, Typeface? typeface, double limit)
    {
        var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            typeface ?? Typeface.Default, size, brush);
        if (limit > 0)
        {
            formatted.MaxTextWidth = limit;
            formatted.MaxLineCount = 1;
            formatted.Trimming = TextTrimming.CharacterEllipsis;
        }
        return formatted;
    }
}
