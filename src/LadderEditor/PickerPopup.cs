using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace LadderEditor;

internal abstract class PickerPopup : Popup
{
    protected PickerPopup(Control target, Rect? anchor)
    {
        PlacementTarget = target;
        PlacementRect = anchor;
        Placement = PlacementMode.AnchorAndGravity;
        PlacementAnchor = PopupAnchor.BottomLeft;
        PlacementGravity = PopupGravity.BottomRight;
        PlacementConstraintAdjustment = PopupPositionerConstraintAdjustment.FlipY | PopupPositionerConstraintAdjustment.SlideX |
            PopupPositionerConstraintAdjustment.SlideY;
        VerticalOffset = 5;
        ShouldUseOverlayLayer = true;
        IsLightDismissEnabled = true;
        OverlayDismissEventPassThrough = true;
    }

    protected void SetPanel(Control panel, double width, EventHandler<KeyEventArgs> handleKey)
    {
        var frame = ShellStyle.Section(panel, new Thickness(10), new Thickness(1));
        frame.Width = width;
        frame.CornerRadius = new CornerRadius(6);
        frame.AddHandler(KeyDownEvent, handleKey, RoutingStrategies.Tunnel);
        Child = frame;
    }

    protected void Complete(Action? action = null)
    {
        var target = PlacementTarget;
        IsOpen = false;
        action?.Invoke();
        if (target is not null && TopLevel.GetTopLevel(target) is not null) target.Focus();
    }
}
