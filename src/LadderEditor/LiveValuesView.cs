using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.VisualTree;
using LadderEditor.Core;

namespace LadderEditor;

internal interface ILiveValuesView
{
    IReadOnlyList<LiveReference> VisibleLiveReferences();
    void RefreshLiveValues();
}

internal static class LiveValueRows
{
    public static IEnumerable<ListBoxItem> InViewport(ListBox list)
    {
        if (list.Scroll is not ScrollViewer scroll || scroll.FindDescendantOfType<ScrollContentPresenter>() is not { } presenter)
            yield break;

        var viewport = new Rect(presenter.Bounds.Size);
        if (viewport.Height <= 0) yield break;
        foreach (var row in list.GetRealizedContainers().OfType<ListBoxItem>())
            if (row.TranslatePoint(default, presenter) is Point origin &&
                origin.Y < viewport.Bottom && origin.Y + row.Bounds.Height > viewport.Top)
                yield return row;
    }
}

internal sealed class LiveReferenceComparer : IEqualityComparer<LiveReference>
{
    public static LiveReferenceComparer Instance { get; } = new();

    public static LiveReference Scoped(LadderProject project, Guid routineId, OperandBinding binding)
    {
        if (routineId != Guid.Empty && IsGlobal(binding.TagId) &&
            binding.Steps.OfType<IndexStep>().All(step => step.IndexTagId is not Guid id || IsGlobal(id)))
            routineId = Guid.Empty;
        return new(routineId, binding);

        bool IsGlobal(Guid id) => id == Catalog.SystemTag.Id || project.GlobalTags.Any(tag => tag.Id == id);
    }

    public bool Equals(LiveReference? left, LiveReference? right) => ReferenceEquals(left, right) ||
        left is not null && right is not null && left.RoutineId == right.RoutineId &&
        left.Binding.TagId == right.Binding.TagId && left.Binding.Steps.SequenceEqual(right.Binding.Steps);

    public int GetHashCode(LiveReference reference)
    {
        var hash = new HashCode();
        hash.Add(reference.RoutineId);
        hash.Add(reference.Binding.TagId);
        foreach (var step in reference.Binding.Steps) hash.Add(step);
        return hash.ToHashCode();
    }
}
