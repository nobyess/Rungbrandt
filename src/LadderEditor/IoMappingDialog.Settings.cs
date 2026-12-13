using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed partial class IoMappingDialog
{
    private sealed class SettingsEditor
    {
        private readonly IoPinSettings _original;
        private readonly ComboBox? _polarity;
        private readonly ComboBox? _pull;
        private readonly TextBox? _on;
        private readonly TextBox? _off;
        private readonly TextBox? _signalMin;
        private readonly TextBox? _signalMax;
        private readonly TextBox? _engineeringMin;
        private readonly TextBox? _engineeringMax;
        private readonly TextBox? _damping;
        private readonly TextBox? _ramp;
        private readonly OutputState? _stop;
        private readonly OutputState? _fault;

        public SettingsEditor(BoardPin pin, IoPinFunction function, IoPinSettings settings, TypeUse? tagType)
        {
            _original = settings;
            var digital = function is IoPinFunction.DigitalInput or IoPinFunction.DigitalOutput;
            if (digital)
            {
                _polarity = AddChoices("Polarity", ["Active high", "Active low"], settings.ActiveLow ? 1 : 0);
                if (function == IoPinFunction.DigitalInput)
                {
                    _pull = AddChoices("Pull resistor", !pin.SupportsPull ? ["Unavailable"] : pin.SupportsPullDown
                        ? ["None", "Pull-up", "Pull-down"] : ["None", "Pull-up"],
                        pin.SupportsPull && (pin.SupportsPullDown || settings.Pull != IoPull.Down) ? (int)settings.Pull : 0);
                    _pull.IsEnabled = pin.SupportsPull;
                    if (!pin.SupportsPull && settings.Pull != IoPull.None)
                    {
                        var previous = settings.Pull == IoPull.Up ? "pull-up" : "pull-down";
                        Content.Children.Add(new TextBlock
                        {
                            Text = $"Applying clears the previous {previous} setting. This pin has no internal pulls.",
                            TextWrapping = TextWrapping.Wrap
                        });
                    }
                    _on = AddNumber("On debounce (ms)", settings.OnDebounceMs);
                    _off = AddNumber("Off debounce (ms)", settings.OffDebounceMs);
                }
            }
            else
            {
                Content.Children.Add(Ui.Text("Scaling", true));
                if (IoConfiguration.SignalRange(pin, function) is { } signal)
                    Content.Children.Add(Field("Pin signal range (mV)", RangeValue("Pin signal range (mV)", $"{signal.MinMv:G} to {signal.MaxMv:G}")));
                _signalMin = AddNumber("Signal low (mV)", settings.SignalMin);
                _signalMax = AddNumber("Signal high (mV)", settings.SignalMax);
                var type = tagType is { IsArray: false } ? Catalog.Scalar(tagType.TypeId) : null;
                if (Catalog.IntegerRange(type) is { } limits)
                    Content.Children.Add(Field("Engineering type range",
                        RangeValue("Engineering type range", $"{type?.Name} · {limits.Minimum:N0} to {limits.Maximum:N0}")));
                _engineeringMin = AddNumber("Engineering low", settings.EngineeringMin);
                _engineeringMax = AddNumber("Engineering high", settings.EngineeringMax);
                if (function == IoPinFunction.AnalogInput) _damping = AddNumber("Damping (ms)", settings.DampingMs);
                else _ramp = AddNumber("Ramp (units/s)", settings.RampPerSecond);
            }
            if (IoConfiguration.Direction(function) == IoDirection.Output)
            {
                _stop = new("Stop", digital, settings.Stop);
                _fault = new("Fault", digital, settings.Fault);
                Content.Children.AddRange([_stop.Content, _fault.Content]);
            }
        }

        public StackPanel Content { get; } = new() { Spacing = 6 };

        private static TextBlock RangeValue(string label, string text)
        {
            var value = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(value, label);
            ShellStyle.Muted(value);
            return value;
        }

        public string? Read(out IoPinSettings settings)
        {
            settings = _original;
            if (!TryTime(_on, settings.OnDebounceMs, out var on) || !TryTime(_off, settings.OffDebounceMs, out var off) ||
                !TryTime(_damping, settings.DampingMs, out var damping))
                return "Enter whole, non-negative millisecond values.";
            if (!TryNumber(_signalMin, settings.SignalMin, out var signalMin) ||
                !TryNumber(_signalMax, settings.SignalMax, out var signalMax) ||
                !TryNumber(_engineeringMin, settings.EngineeringMin, out var engineeringMin) ||
                !TryNumber(_engineeringMax, settings.EngineeringMax, out var engineeringMax) ||
                !TryNumber(_ramp, settings.RampPerSecond, out var ramp))
                return "Enter valid numeric scaling and ramp values.";
            var stop = settings.Stop;
            var fault = settings.Fault;
            if (_stop is not null && !_stop.Read(out stop) || _fault is not null && !_fault.Read(out fault))
                return "Enter a valid output value for Stop and Fault.";
            settings = settings with
            {
                ActiveLow = _polarity?.SelectedIndex == 1,
                Pull = (IoPull)(_pull?.SelectedIndex ?? 0),
                OnDebounceMs = on, OffDebounceMs = off, DampingMs = damping,
                SignalMin = signalMin, SignalMax = signalMax,
                EngineeringMin = engineeringMin, EngineeringMax = engineeringMax,
                RampPerSecond = ramp, Stop = stop, Fault = fault
            };
            return null;
        }

        private ComboBox AddChoices(string label, string[] options, int selected)
        {
            var picker = Choices(label);
            picker.ItemsSource = options;
            picker.SelectedIndex = selected;
            Content.Children.Add(Field(label, picker));
            return picker;
        }

        private TextBox AddNumber(string label, double value)
        {
            var input = NumberField(label, value);
            Content.Children.Add(Field(label, input));
            return input;
        }
    }

    private sealed class OutputState
    {
        private readonly ComboBox? _digital;
        private readonly ComboBox? _mode;
        private readonly TextBox? _value;
        private readonly IoOutputBehavior _original;

        public OutputState(string label, bool digital, IoOutputBehavior behavior)
        {
            _original = behavior;
            Content = new StackPanel { Spacing = 5 };
            if (digital)
            {
                _digital = Choices($"{label} output");
                _digital.ItemsSource = new[] { "Off", "On", "Hold Last" };
                _digital.SelectedIndex = behavior.HoldLast ? 2 : behavior.Value == 0 ? 0 : 1;
                Content.Children.Add(Field(label, _digital));
            }
            else
            {
                _mode = Choices($"{label} output behavior");
                _mode.ItemsSource = new[] { "Use Value", "Hold Last" };
                _mode.SelectedIndex = behavior.HoldLast ? 1 : 0;
                _value = NumberField($"{label} output value", behavior.Value);
                var row = Field($"{label} value", _value);
                row.IsVisible = !behavior.HoldLast;
                _mode.SelectionChanged += (_, _) => row.IsVisible = _mode.SelectedIndex == 0;
                Content.Children.AddRange([Field(label, _mode), row]);
            }
        }

        public StackPanel Content { get; }

        public bool Read(out IoOutputBehavior behavior)
        {
            if (_digital is not null)
            {
                behavior = new(_digital.SelectedIndex == 2, _digital.SelectedIndex == 2
                    ? _original.Value : _digital.SelectedIndex);
                return true;
            }
            var hold = _mode?.SelectedIndex == 1;
            var value = _original.Value;
            var valid = hold || TryNumber(_value, value, out value);
            behavior = new(hold, value);
            return valid;
        }
    }

    private static TextBox NumberField(string label, double value)
    {
        var input = Ui.Field(value.ToString("G", CultureInfo.InvariantCulture));
        input.HorizontalAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetName(input, label);
        return input;
    }

    private static ComboBox Choices(string label)
    {
        var box = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(box, label);
        return box;
    }

    private static Grid Field(string label, Control control)
    {
        var field = Ui.Grid("*,1.35*");
        field.ColumnSpacing = 6;
        field.Place(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center }, 0);
        field.Place(control, 1);
        return field;
    }

    private static bool TryNumber(TextBox? field, double original, out double value)
    {
        value = original;
        return field is null || double.TryParse(field.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
            double.IsFinite(value);
    }

    private static bool TryTime(TextBox? field, int original, out int value)
    {
        value = original;
        return field is null || int.TryParse(field.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value >= 0;
    }
}
