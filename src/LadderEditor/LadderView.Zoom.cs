using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;

namespace LadderEditor;

internal sealed partial class LadderView
{
    // Keep the drawing, hit tests and inline input in the same logical coordinates.
    // Only the scroll viewer deals in scaled distances.
    private readonly LayoutTransformControl _zoomLayer = new() { UseLayoutRounding = false };
    private Vector? _pendingZoomOffset;
    internal double ZoomScale { get; private set; } = 1;
    internal bool CanZoom => !_canvas.IsPointerBusy;

    private void OnZoomWheel(object? sender, PointerWheelEventArgs args)
    {
        if (args.KeyModifiers != KeyModifiers.Control || args.Delta.Y == 0) return;
        args.Handled = true;
        _host.StepZoom(Math.Sign(args.Delta.Y), args.GetPosition(_scroll));
    }

    private Rect ScaledBounds(Rect bounds) => new(bounds.X * ZoomScale, bounds.Y * ZoomScale,
        bounds.Width * ZoomScale, bounds.Height * ZoomScale);

    internal void UpdateZoom(Point? pointer = null)
    {
        var viewport = _scroll.Viewport;
        var scale = LadderZoom.Scale(_host.ZoomChoice, viewport.Width, _canvas.MinimumWidth);
        var changed = scale != ZoomScale;
        var offset = _pendingZoomOffset ?? _scroll.Offset;
        var pivot = pointer ?? default;
        if (pointer is null && changed && _selected.Count == 1 &&
            _canvas.InstructionBounds(_selected.First()) is { } selected)
        {
            var center = ScaledBounds(selected).Center - offset;
            if (new Rect(viewport).Contains(center)) pivot = center;
        }
        if (viewport.Width > 0)
        {
            // The transform rounds its matrix. Bound a fitting layout to the actual
            // viewport so a fractional pixel cannot create a horizontal scrollbar.
            _zoomLayer.MaxWidth = _canvas.MinimumWidth * scale <= viewport.Width + 0.001
                ? viewport.Width : double.PositiveInfinity;
            var anchor = new Point((offset.X + pivot.X) / ZoomScale, (offset.Y + pivot.Y) / ZoomScale);
            var moved = _canvas.SetViewport(viewport.Width / scale, anchor);
            if (changed || moved != anchor)
                RestoreZoomOffset(new Vector(moved.X * scale - pivot.X, moved.Y * scale - pivot.Y));
        }
        if (changed)
        {
            ZoomScale = scale;
            _zoomLayer.LayoutTransform = new ScaleTransform(scale, scale);
            _host.QueueWatchRefresh();
        }
        PositionValueEditor();
        _host.UpdateZoomReadout(this);
    }

    private void RestoreZoomOffset(Vector offset)
    {
        // The new extent is only available after layout. Combine rapid wheel events.
        var queued = _pendingZoomOffset.HasValue;
        _pendingZoomOffset = offset;
        if (queued) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_pendingZoomOffset is { } latest) _scroll.Offset = latest;
            _pendingZoomOffset = null;
        }, DispatcherPriority.Loaded);
    }
}
