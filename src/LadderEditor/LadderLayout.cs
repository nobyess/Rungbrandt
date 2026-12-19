using System.Globalization;
using Avalonia;
using Avalonia.Media;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed record RungShape(Rung Rung, int Number, Rect Band, Rect Gutter, Rect? CommentArea);
internal sealed record RungSlot(int Index, Point Marker, Rect Area);
internal sealed record Wire(Point Start, Point End);
internal sealed record InstanceReadout(string? Preset, string? Accumulated, bool UsesMilliseconds);
internal sealed record OperandReadout(string Name, string Text, int Line, bool ShowsValue, string? SavedValue,
    TypeMember? InstanceMember = null, bool Invalid = false)
{
    public InstructionField EditField => InstanceMember is null ? InstructionField.Operand : InstructionField.InstanceMember;

    // The default demand is a displayed tag value, not an explicit rung binding.
    public static OperandBinding? Binding(Instruction instruction, string operand) =>
        instruction.Operands.GetValueOrDefault(operand) ??
        (instruction.Definition == LeadLag.Name && operand == LeadLag.Demand &&
            instruction.Operands.GetValueOrDefault(LeadLag.Controller) is { Literal: null, Steps.Count: 0 } controller
            ? controller.WithMember(Catalog.LlDemandId) : null);
}

// Layout and live monitoring append the same instance members after the operand rows.
internal sealed record InstanceRows(string Header, Guid TypeId, IReadOnlyList<Guid> Members)
{
    private static readonly InstanceRows Pid = new(PidLoop.Loop, Catalog.PidLoopId, PidLoop.TuningMemberIds);
    private static readonly InstanceRows Llc = new(LeadLag.Controller, Catalog.LeadLagId,
        [Catalog.LlRunningId, Catalog.LlAvailableId, Catalog.LlLeadIndexId, Catalog.LlInsufficientId]);

    public static InstanceRows? For(string instruction) => instruction switch
    {
        PidLoop.Name => Pid,
        LeadLag.Name => Llc,
        _ => null
    };
}
internal sealed record InstructionShape(Instruction Instruction, Guid RungId, Rect Bounds, double Baseline, string Operand, string? Error,
    InstanceReadout? InstanceValues, bool Active, IReadOnlyList<OperandReadout> Operands, string? TagComment, Rect? TagCommentArea);
internal sealed record LadderHit(Rung Rung, LadderPath Path, int Index, Rect Area,
    Guid? Element = null, bool RungHeader = false, Point? InsertMarker = null);
internal sealed record BranchShape(LadderHit Hit, Branch Branch, Rect Bounds, IReadOnlyList<double> PathBaselines);
internal enum BranchTargetKind { InsertPath, AppendPath, Path }
internal sealed record BranchTarget(BranchShape Shape, BranchTargetKind Kind, int Index, bool OnRight, Point Marker,
    Rect Area, Rect Preview)
{
    public bool IsInsertion => Kind is BranchTargetKind.InsertPath or BranchTargetKind.AppendPath;
    public bool IsTopPath => Kind == BranchTargetKind.Path && Index == 0;
    public bool Matches(BranchTarget? other) => other is not null && Shape.Branch == other.Shape.Branch &&
        Kind == other.Kind && Index == other.Index && OnRight == other.OnRight;
}

internal sealed class LadderLayout
{
    private const double Gap = 28;
    private const double RailStart = 62;
    private const double RailEnd = 22;
    private const double RungInset = 12;
    private const double RungNumberHeight = 28;
    private const double CommentTop = 3;
    private const double DefaultCommentHeight = 16;
    private const double CommentHitPadding = 3;
    private const double TagCommentGap = 3;
    private const double TagCommentPadding = 4;
    private const double PreferredTagCommentWidth = 232;
    private const double BranchInset = 12;
    private const double PathSpacing = 57;
    private const double CornerHitRadius = 14;
    private const double PathHitRadius = 8;
    private const double InstructionHeight = 45;
    private const double LadderControlExtraHeight = 4;
    internal const double OperandNameWidth = 100;
    internal const double OperandLineHeight = 16;
    internal const int SequencerColumns = 16;
    private const double InstanceExtraHeight = OperandLineHeight;
    private readonly record struct LayoutSize(double Width, double Height, double Headroom);
    private readonly Dictionary<Guid, LayoutSize> _paths = [];
    private readonly Dictionary<Guid, LayoutSize> _elements = [];
    private readonly Dictionary<Guid, (string Text, string? Error, InstanceReadout? InstanceValues, bool Active,
        IReadOnlyList<OperandReadout> Rows, string? TagComment)> _operands = [];
    private readonly HashSet<Guid> _coilBranches = [];

    public double MinimumWidth { get; }
    public double Width { get; }
    public double Height { get; }
    public double LeftRail => RailStart;
    public double RightRail => Width - RailEnd;
    public IReadOnlyList<Wire> Rails { get; }
    public List<Wire> Wires { get; } = [];
    public List<Point> Joins { get; } = [];
    public List<RungShape> Rungs { get; } = [];
    public List<RungSlot> RungSlots { get; } = [];
    public List<LadderHit> Hits { get; } = [];
    public List<InstructionShape> Instructions { get; } = [];
    public List<BranchShape> Branches { get; } = [];
    public List<BranchTarget> BranchTargets { get; } = [];

    internal static string? DefaultOperandText(Instruction instruction, OperandDefinition operand) =>
        (instruction.Definition, operand.Name) switch
        {
            (ShiftRegisterOutput.Name, ShiftRegisterOutput.BitCount) =>
                ShiftRegisterOutput.DefaultBitCount.ToString(CultureInfo.InvariantCulture),
            (ShiftRegisterInput.Name, ShiftRegisterInput.BitCount) =>
                ShiftRegisterInput.DefaultBitCount.ToString(CultureInfo.InvariantCulture),
            (LeadLag.Name, LeadLag.Demand) => "Controller.Demand",
            _ => operand.Optional ? "Unassigned" : null
        };

    public LadderLayout(LadderProject project, Routine routine, double viewportWidth)
    {
        foreach (var rung in routine.Rungs) Measure(rung.Body);
        var widestPath = routine.Rungs.Select(rung => _paths[rung.Body.Id].Width).DefaultIfEmpty().Max();
        MinimumWidth = RailStart + RailEnd + Math.Max(244, widestPath);
        Width = Math.Max(viewportWidth, MinimumWidth);
        var top = RungInset;
        for (var i = 0; i < routine.Rungs.Count; i++)
        {
            AddRungSlot(i, top);
            var rung = routine.Rungs[i];
            Rect? commentArea = null;
            var commentExtraHeight = 0d;
            if (!string.IsNullOrWhiteSpace(rung.Comment))
            {
                var comment = FormatComment(rung, Brushes.Transparent);
                var hitWidth = Math.Min(comment.MaxTextWidth, Math.Max(32, comment.Width + 2 * CommentHitPadding));
                commentArea = new Rect((LeftRail + RightRail - hitWidth) / 2, top + CommentTop, hitWidth, comment.Height);
                commentExtraHeight = Math.Max(0, comment.Height - DefaultCommentHeight);
            }
            var measured = _paths[rung.Body.Id];
            var extraTop = commentExtraHeight + measured.Headroom;
            var bandHeight = measured.Height + 83 + extraTop;
            var baseline = top + 46 + extraTop;
            var gutter = new Rect(8, baseline - RungNumberHeight / 2, 43, RungNumberHeight);
            var rungHeader = new Rect(gutter.X, top, gutter.Width, bandHeight);
            Rungs.Add(new(rung, i + 1, new(0, top, Width, bandHeight), gutter, commentArea));
            Hits.Add(new(rung, rung.Body, rung.Body.Elements.Count, rungHeader, RungHeader: true));
            Place(rung, rung.Body, LeftRail, RightRail, baseline);
            top += bandHeight;
        }
        AddRungSlot(routine.Rungs.Count, top);
        Height = Math.Max(120, top + RungInset);
        Rails = Rungs.Count == 0 ? [] :
        [
            new(new(LeftRail, RungInset), new(LeftRail, top)),
            new(new(RightRail, RungInset), new(RightRail, top))
        ];

        (LayoutSize Size, bool HasCoil) Measure(LadderPath path)
        {
            var width = Gap;
            var depth = 0d;
            var headroom = 0d;
            var hasCoil = false;
            foreach (var element in path.Elements)
            {
                LayoutSize size;
                if (element is Branch branch)
                {
                    var children = branch.Paths.Select(Measure).ToArray();
                    // The first path shares the parent baseline. Later paths need their own space above the wire.
                    size = new(children.Max(child => child.Size.Width) + 2 * BranchInset,
                        children.Sum(child => child.Size.Height) + children.Skip(1).Sum(child => child.Size.Headroom) +
                        (children.Length - 1) * PathSpacing, children[0].Size.Headroom);
                    if (children.Any(child => child.HasCoil))
                    {
                        _coilBranches.Add(branch.Id);
                        hasCoil = true;
                    }
                }
                else
                {
                    var instruction = (Instruction)element;
                    var definition = Catalog.Instruction(instruction.Definition);
                    hasCoil |= definition?.IsCoil == true;
                    var display = new List<OperandReadout>();
                    var operandLine = 0;
                    var rows = InstanceRows.For(instruction.Definition);
                    string? error = definition is null ? "Unknown instruction" : null;
                    foreach (var operand in definition?.Operands ?? [])
                    {
                        var binding = OperandReadout.Binding(instruction, operand.Name);
                        var isShiftData = (instruction.Definition, operand.Name) is
                            (ShiftRegisterOutput.Name, ShiftRegisterOutput.Data) or
                            (ShiftRegisterInput.Name, ShiftRegisterInput.Destination);
                        var header = operand.Name == rows?.Header;
                        var showsValue = (operand.Numeric || isShiftData || rows is not null && !header && !operand.WholeArray ||
                            instruction.Definition is "OSF" or "HYS") &&
                            binding is { Literal: null };
                        var text = binding is not null ? TagReferences.Display(project, routine, binding) : DefaultOperandText(instruction, operand);
                        var operandError = binding is not null ? TagReferences.Validate(project, routine, binding, operand) :
                            text is null ? "Operand required" : null;
                        error ??= operandError;
                        // Leave room for Reverse above Output without shifting live readout indices.
                        if (instruction.Definition == "HYS" && operand.Name == "Output") operandLine++;
                        display.Add(new(operand.Name, text ?? "Select operand", header ? -1 : operandLine,
                            showsValue, showsValue ? TagReferences.ReadScalarValue(project, routine, binding!) : null,
                            Invalid: operandError is not null));
                        if (!header) operandLine += showsValue ? 2 : 1;
                        if ((instruction.Definition, operand.Name) is (ShiftRegisterOutput.Name, ShiftRegisterOutput.BitCount) or
                            (ShiftRegisterInput.Name, ShiftRegisterInput.BitCount)) operandLine++;
                    }
                    // Leave room for rotation and timing without adding slots to the live readout.
                    if (instruction.Definition == LeadLag.Name) operandLine += 1 + LeadLagTime.Rows.Length;
                    if (rows is not null && Catalog.Structure(project, rows.TypeId) is { } instanceType)
                    {
                        var instance = instruction.Operands.GetValueOrDefault(rows.Header);
                        foreach (var id in rows.Members)
                        {
                            var member = instanceType.Members.First(field => field.Id == id);
                            // LLC status is only meaningful after a scan. In particular, zero is a real lead index.
                            var value = instance is null || instruction.Definition == LeadLag.Name ? null :
                                TagReferences.ReadScalarValue(project, routine, instance.WithMember(id));
                            display.Add(new(member.Name, "", operandLine++, false, value, member));
                        }
                    }
                    var label = string.Join(", ", display.Select(row => row.Text));
                    InstanceReadout? readout = null;
                    if (InstanceValueFields.For(definition) is { } fields)
                    {
                        var values = fields.Resolve(project, routine, instruction);
                        readout = new(values?.Read(InstructionField.Preset), values?.Read(InstructionField.Accumulated),
                            fields.UsesMilliseconds);
                    }
                    var active = BooleanOperandValue.For(project, routine, instruction) is { } boolean &&
                        (instruction.Definition == "XIO" ? !boolean.Value : boolean.Value);
                    var tagComment = error is null && definition is { Operands.Length: 1 } &&
                        instruction.Operands.TryGetValue(definition.Operands[0].Name, out var reference)
                            ? TagReferences.Description(project, routine, reference) : null;
                    _operands.Add(instruction.Id, (label, error, readout, active, display, tagComment));
                    var usesOperandRows = definition?.HasOperandRows == true;
                    var ladderControl = definition?.IsLadderControl == true;
                    var minimum = usesOperandRows ? 180 : definition?.HasInstance == true ? 156 : ladderControl ? 126 : 72;
                    var labelLength = usesOperandRows ? display.Max(row => row.Text.Length) : label.Length;
                    var headerSpace = usesOperandRows ? OperandNameWidth : definition?.HasInstance == true ? 56 : ladderControl ? 44 : 14;
                    var extraHeight = usesOperandRows ? (operandLine - 1) * OperandLineHeight + 8 :
                        readout is not null ? InstanceExtraHeight : ladderControl ? LadderControlExtraHeight : 0;
                    // Allow for full time and tuning values alongside labels, and both SRO checkboxes.
                    if (instruction.Definition is LeadLag.Name or PidLoop.Name or ShiftRegisterOutput.Name) minimum = 200;
                    if (instruction.Definition == Sequencer.Name)
                    {
                        minimum = 216;
                        var dotRows = Sequencer.Settings(instruction).Length > SequencerColumns ? 2 : 1;
                        extraHeight = InstanceExtraHeight + (1 + dotRows) * OperandLineHeight;
                    }
                    var instructionWidth = Math.Clamp(labelLength * 6.8 + headerSpace, minimum, 310);
                    var tagCommentHeight = 0d;
                    if (tagComment is not null)
                    {
                        var comment = FormatTagComment(tagComment, PreferredTagCommentWidth, Brushes.Transparent);
                        instructionWidth = Math.Max(instructionWidth, Math.Ceiling(comment.Width) + 2 * TagCommentPadding);
                        comment.MaxTextWidth = instructionWidth - 2 * TagCommentPadding;
                        tagCommentHeight = Math.Ceiling(comment.Height) + TagCommentGap;
                    }
                    size = new(instructionWidth, extraHeight, tagCommentHeight);
                }
                _elements.Add(element.Id, size);
                width += size.Width + Gap;
                depth = Math.Max(depth, size.Height);
                headroom = Math.Max(headroom, size.Headroom);
            }

            var measured = _paths[path.Id] = new(width, depth, headroom);
            return (measured, hasCoil);
        }
    }

    public FormattedText FormatComment(Rung rung, IBrush brush) =>
        new(rung.Comment, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface.Default, 12, brush)
        {
            MaxTextWidth = RightRail - LeftRail - 2 * RungInset,
            TextAlignment = TextAlignment.Center,
            Trimming = TextTrimming.None
        };

    public Point CommentOrigin(RungShape rung) => new(LeftRail + RungInset, rung.Band.Top + CommentTop);

    internal static FormattedText FormatTagComment(string comment, double width, IBrush brush) =>
        new(comment, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface.Default, 11, brush)
        {
            MaxTextWidth = width,
            TextAlignment = TextAlignment.Center,
            Trimming = TextTrimming.None
        };

    private void AddRungSlot(int index, double y) =>
        RungSlots.Add(new(index, new Point(LeftRail, y), new Rect(LeftRail - 10, y - 10, 20, 20)));

    private void Place(Rung rung, LadderPath path, double start, double end, double baseline)
    {
        var elements = path.Elements;
        var spare = end - start - _paths[path.Id].Width;
        var rightGroupStart = elements.Count;
        while (rightGroupStart > 0 && IsOutput(elements[rightGroupStart - 1])) rightGroupStart--;

        for (var i = 0; i < rightGroupStart; i++)
            if (_coilBranches.Contains(elements[i].Id)) rightGroupStart = i;

        var priorEnd = start;
        for (var i = 0; i < elements.Count; i++)
        {
            var element = elements[i];
            var width = _elements[element.Id].Width;
            var left = priorEnd + Gap;
            if (rightGroupStart == i) left += spare;
            if (rightGroupStart == elements.Count && i == elements.Count - 1 && element is Branch) width += spare;
            var right = left + width;
            AddGap(rung, path, i, priorEnd, left, baseline);
            if (element is Branch branch)
            {
                var branchY = baseline;
                var lastY = baseline;
                var baselines = new List<double>(branch.Paths.Count);
                foreach (var child in branch.Paths)
                {
                    if (baselines.Count > 0) branchY += _paths[child.Id].Headroom;
                    baselines.Add(branchY);
                    Place(rung, child, left + BranchInset, right - BranchInset, branchY);
                    WireLine(left, branchY, left + BranchInset, branchY);
                    WireLine(right - BranchInset, branchY, right, branchY);
                    Joins.Add(new(left, branchY));
                    Joins.Add(new(right, branchY));
                    lastY = branchY;
                    branchY += _paths[child.Id].Height + PathSpacing;
                }
                WireLine(left, baseline, left, lastY);
                WireLine(right, baseline, right, lastY);
                var leftRail = new LadderHit(rung, path, i, new(left - 6, baseline - 8, 16, lastY - baseline + 16), branch.Id);
                Hits.Add(leftRail);
                Hits.Add(new(rung, path, i, new(right - 10, baseline - 8, 16, lastY - baseline + 16), branch.Id));
                var shape = new BranchShape(leftRail, branch, new(left, baseline, width, lastY - baseline), baselines);
                Branches.Add(shape);
                var previewBottom = lastY + 20 + _paths[branch.Paths[^1].Id].Height;
                var gapTop = baseline;
                for (var slot = 0; slot < baselines.Count; slot++)
                {
                    var pathY = baselines[slot];
                    var pathSize = _paths[branch.Paths[slot].Id];
                    var radius = slot == 0 ? CornerHitRadius : PathHitRadius;
                    AddBranchTargets(shape, BranchTargetKind.Path, slot, pathY, pathY - radius, pathY + radius,
                        new Rect(left - 4, pathY - 26 - pathSize.Headroom, width + 8, pathSize.Height + 46 + pathSize.Headroom));
                    if (slot > 0)
                    {
                        var y = pathY - pathSize.Headroom - PathSpacing / 2;
                        AddBranchTargets(shape, BranchTargetKind.InsertPath, slot, y, gapTop, pathY - radius,
                            new Rect(left, y, width, 0));
                    }
                    gapTop = pathY + radius;
                }
                AddBranchTargets(shape, BranchTargetKind.AppendPath, baselines.Count, lastY + 17, gapTop, lastY + 28,
                    new Rect(left, lastY, width, previewBottom + 6 - lastY));
            }
            else
            {
                var op = (Instruction)element;
                var size = _elements[op.Id];
                var bounds = new Rect(left, baseline - 25, width, InstructionHeight + size.Height);
                var (text, error, readout, active, rows, comment) = _operands[op.Id];
                Rect? commentArea = comment is null ? null : new Rect(left + TagCommentPadding, bounds.Top - size.Headroom,
                    width - 2 * TagCommentPadding, size.Headroom - TagCommentGap);
                Instructions.Add(new(op, rung.Id, bounds, baseline, text, error, readout, active, rows, comment, commentArea));
                Hits.Add(new(rung, path, i, bounds, op.Id));
            }
            priorEnd = right;
        }
        AddGap(rung, path, elements.Count, priorEnd, end, baseline);
    }

    private void AddBranchTargets(BranchShape shape, BranchTargetKind kind, int index, double markerY, double top, double bottom, Rect preview)
    {
        BranchTargets.Add(new(shape, kind, index, false, new(shape.Bounds.Left, markerY),
            new(shape.Bounds.Left - 10, top, 20, bottom - top), preview));
        BranchTargets.Add(new(shape, kind, index, true, new(shape.Bounds.Right, markerY),
            new(shape.Bounds.Right - 10, top, 20, bottom - top), preview));
    }

    private bool IsOutput(LadderElement element) => _coilBranches.Contains(element.Id) ||
        element is Instruction instruction && Catalog.Instruction(instruction.Definition)?.Output == true;

    private void AddGap(Rung rung, LadderPath path, int index, double start, double end, double y)
    {
        WireLine(start, y, end, y);
        Hits.Add(new(rung, path, index, new(start, y - 9, end - start, 18), InsertMarker: new((start + end) / 2, y)));
    }

    private void WireLine(double x1, double y1, double x2, double y2) => Wires.Add(new(new(x1, y1), new(x2, y2)));
}
