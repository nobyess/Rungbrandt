using LadderEditor.Core;

namespace LadderEditor;

internal enum BranchEdge { Split, Join }

internal sealed class BranchResize
{
    private readonly List<LadderElement> _parentElements;
    private readonly List<LadderElement> _topElements;

    public BranchShape Shape { get; }
    public BranchEdge Edge { get; }
    public bool IntoBranch { get; }
    public IReadOnlyList<LadderElement> Moved { get; }
    public int BranchIndex => _parentElements.IndexOf(Shape.Branch);

    public static bool CanSnap(BranchShape shape, BranchEdge edge, LadderHit slot)
    {
        if (slot.InsertMarker is null) return false;
        if (slot.Path == shape.Hit.Path)
            return edge == BranchEdge.Split ? slot.Index < shape.Hit.Index : slot.Index > shape.Hit.Index + 1;
        return slot.Path == shape.Branch.Paths[0] &&
            (edge == BranchEdge.Split ? slot.Index > 0 : slot.Index < slot.Path.Elements.Count);
    }

    public BranchResize(BranchShape shape, BranchEdge edge, LadderHit slot)
    {
        Shape = shape;
        Edge = edge;
        IntoBranch = slot.Path == shape.Hit.Path;
        _parentElements = [.. shape.Hit.Path.Elements];
        _topElements = [.. shape.Branch.Paths[0].Elements];

        var source = IntoBranch ? _parentElements : _topElements;
        var destination = IntoBranch ? _topElements : _parentElements;
        var index = shape.Hit.Index;
        var split = edge == BranchEdge.Split;
        var (first, end, insert) = (IntoBranch, split) switch
        {
            (true, true) => (slot.Index, index, 0),
            (true, false) => (index + 1, slot.Index, _topElements.Count),
            (false, true) => (0, slot.Index, index),
            (false, false) => (slot.Index, _topElements.Count, index + 1)
        };
        Moved = source.GetRange(first, end - first);
        source.RemoveRange(first, Moved.Count);
        destination.InsertRange(insert, Moved);
    }

    public void Apply()
    {
        var parent = Shape.Hit.Path.Elements;
        var top = Shape.Branch.Paths[0].Elements;
        parent.Clear();
        parent.AddRange(_parentElements);
        top.Clear();
        top.AddRange(_topElements);
    }
}
