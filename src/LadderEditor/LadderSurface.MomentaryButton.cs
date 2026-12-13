using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed partial class LadderSurface
{
    private (Guid InstructionId, IPointer Pointer)? _momentaryPress;
    private Window? _momentaryWindow;
    private DispatcherTimer? _mouseReleaseGuard;
    private bool _momentaryButtonAvailable;
    private bool _switchAvailable;

    public event Action<Guid>? MomentaryButtonPressed;
    public event Action<Guid>? MomentaryButtonReleased;
    public event Action<LadderHit, Instruction>? SwitchClicked;

    public void SetLadderControlsAvailable(bool momentary, bool maintained)
    {
        if (momentary == _momentaryButtonAvailable && maintained == _switchAvailable) return;
        _momentaryButtonAvailable = momentary;
        _switchAvailable = maintained;
        if (!momentary) EndMomentaryButtonPress();
        InvalidateVisual();
    }

    private bool CanPressMomentaryButton(InstructionShape shape) => _momentaryButtonAvailable && shape.Error is null;
    private bool CanToggleSwitch(InstructionShape shape) => _switchAvailable && shape.Error is null;

    private static Rect LadderControlBounds(InstructionShape shape)
    {
        var width = shape.Instruction.Definition == MaintainedSwitch.Name ? 58 : shape.Bounds.Width - 16;
        return new(shape.Bounds.Center.X - width / 2, shape.Baseline - 3, width, 19);
    }

    private bool TryPressLadderControl(PointerPressedEventArgs args, Point point)
    {
        if (At(point) is not { Element: Guid id } hit ||
            _layout?.Instructions.FirstOrDefault(shape => shape.Instruction.Id == id) is not { } control ||
            Catalog.Instruction(control.Instruction.Definition) is not { IsLadderControl: true } definition ||
            !LadderControlBounds(control).Contains(point)) return false;

        if (definition.IsMaintainedSwitch)
        {
            if (!CanToggleSwitch(control) || args.KeyModifiers.HasFlag(KeyModifiers.Shift)) return false;
            _lastClickedField = null;
            Focus();
            args.Handled = true;
            SwitchClicked?.Invoke(hit, control.Instruction);
            return true;
        }

        if (!CanPressMomentaryButton(control)) return false;

        _lastClickedField = null;
        args.Handled = true;
        if (_momentaryPress is not null) return true;

        Focus();
        args.Pointer.Capture(this);
        if (args.Pointer.Captured != this) return true;
        _momentaryPress = (control.Instruction.Id, args.Pointer);
        StartMouseReleaseGuard(args.Pointer);
        InvalidateVisual();
        MomentaryButtonPressed?.Invoke(control.Instruction.Id);
        return true;
    }

    private void EndMomentaryButtonPress()
    {
        if (_momentaryPress is not { } press) return;
        _momentaryPress = null;
        _mouseReleaseGuard?.Stop();
        if (press.Pointer.Captured == this) press.Pointer.Capture(null);
        InvalidateVisual();
        MomentaryButtonReleased?.Invoke(press.InstructionId);
    }

    private void StartMouseReleaseGuard(IPointer pointer)
    {
        if (!OperatingSystem.IsWindows() || pointer.Type != PointerType.Mouse ||
            TopLevel.GetTopLevel(this)?.TryGetPlatformHandle() is not { HandleDescriptor: "HWND", Handle: not 0 }) return;

        if (_mouseReleaseGuard is null)
        {
            _mouseReleaseGuard = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _mouseReleaseGuard.Tick += (_, _) =>
            {
                const int swapMouseButtons = 23;
                const int physicalLeft = 1;
                const int physicalRight = 2;
                var primaryButton = GetSystemMetrics(swapMouseButtons) == 0 ? physicalLeft : physicalRight;
                if (GetAsyncKeyState(primaryButton) >= 0) EndMomentaryButtonPress();
            };
        }
        _mouseReleaseGuard.Start();
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetSystemMetrics(int metric);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _momentaryWindow = TopLevel.GetTopLevel(this) as Window;
        if (_momentaryWindow is not null) _momentaryWindow.Deactivated += OnMomentaryWindowDeactivated;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        EndMomentaryButtonPress();
        if (_momentaryWindow is not null) _momentaryWindow.Deactivated -= OnMomentaryWindowDeactivated;
        _momentaryWindow = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnMomentaryWindowDeactivated(object? sender, EventArgs e) => EndMomentaryButtonPress();

    private void DrawLadderControl(DrawingContext context, InstructionShape shape, SimulatorInstructionState? live,
        IBrush background, IBrush foreground, IBrush subdued, IBrush accent, IBrush active, Pen outline, Pen wire, bool selected)
    {
        var bounds = shape.Bounds;
        var y = shape.Baseline;
        var maintained = shape.Instruction.Definition == MaintainedSwitch.Name;
        if (!selected)
        {
            var frame = bounds.Deflate(new Thickness(2, 3, 2, 2));
            context.DrawLine(wire, new(bounds.Left, y), new(frame.Left, y));
            context.DrawLine(wire, new(frame.Right, y), new(bounds.Right, y));
            context.DrawRectangle(background, outline, frame, 3, 3);
        }
        DrawText(context, shape.Instruction.Definition, 11, accent, new(bounds.Left + 8, y - 18), OperandTypeface);
        var (label, origin, _) = FormatOperand(shape, foreground);
        context.DrawText(label, origin);

        var button = LadderControlBounds(shape);
        if (maintained)
        {
            var state = shape.Error is not null ? null : live is null ? shape.Active : live.OperandValue;
            DrawMaintainedSwitch(context, button, state, CanToggleSwitch(shape), foreground, subdued, active, outline);
            return;
        }

        var enabled = CanPressMomentaryButton(shape);
        var pressed = _momentaryPress?.InstructionId == shape.Instruction.Id;
        var fill = live?.OperandValue == true ? active : Dim(pressed ? accent : subdued, enabled ? 0.22 : 0.09);
        var edge = pressed ? new Pen(accent, 1.5) : outline;
        context.DrawRectangle(fill, edge, button, 3, 3);
        var text = FormatText("Hold", 11, enabled ? foreground : subdued, OperandTypeface, 0);
        context.DrawText(text, new(button.Center.X - text.Width / 2, button.Center.Y - text.Height / 2));
    }

    private static void DrawMaintainedSwitch(DrawingContext context, Rect track, bool? state, bool enabled,
        IBrush foreground, IBrush subdued, IBrush active, Pen outline)
    {
        var ink = enabled ? foreground : subdued;
        var edge = enabled ? new Pen(subdued, outline.Thickness) : outline;
        var fill = state == true ? active : Dim(subdued, enabled ? 0.16 : 0.09);
        var radius = track.Height / 2;
        context.DrawRectangle(fill, edge, track, radius, radius);
        var labelCenter = track.Center.X;
        if (state is bool on)
        {
            var knob = new Point(on ? track.Right - radius : track.Left + radius, track.Center.Y);
            context.DrawEllipse(ink, null, knob, radius - 3, radius - 3);
            labelCenter += on ? -radius / 2 : radius / 2;
        }
        var text = FormatText(state switch { true => "ON", false => "OFF", null => "–" }, 11, ink, OperandTypeface, 0);
        context.DrawText(text, new(labelCenter - text.Width / 2, track.Center.Y - text.Height / 2));
    }
}
