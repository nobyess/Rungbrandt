using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed partial class IoMappingDialog : Window
{
    internal static async Task ShowAsync(MainWindow host)
    {
        var project = host.Project;
        if (!host.CanEditIoConfiguration || BoardProfiles.Find(project.Target) is not { } profile) return;

        var revision = project.Revision;
        var dialog = new IoMappingDialog(host, project, profile) { RequestedThemeVariant = host.RequestedThemeVariant };
        ShellStyle.Apply(dialog);
        if (!await dialog.ShowDialog<bool>(host)) return;
        if (!host.CanEditIoConfiguration || host.Project != project || project.Revision != revision)
        {
            host.Status("The project changed. Open I/O Mapping again to apply changes.");
            return;
        }
        host.Edit(() => dialog.ApplyTo(project), "Saved I/O mapping.");
    }

    private sealed record TagChoice(Tag Tag, bool Assigned)
    {
        public override string ToString() => TagReferences.DisplayName(Tag);
    }

    private sealed record PinChoice(BoardPin? Pin)
    {
        public override string ToString() => Pin?.Label ?? "Unassigned";
    }

    private sealed record FunctionChoice(IoPinFunction Function)
    {
        public override string ToString() => IoConfiguration.FunctionName(Function);
    }

    private readonly BoardProfile _profile;
    private readonly bool _native;
    private readonly LadderProject _draft;
    private readonly ComboBox _tags = Choices("Tag");
    private readonly ComboBox _pins = Choices("Pin");
    private readonly ComboBox _functions = Choices("Function");
    private readonly ContentControl _parameters = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _note = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
    private readonly Control _notesField;
    private readonly Grid _pinFields;
    private readonly IoPinMapView? _pinMap;
    private readonly TextBlock _empty = new()
    {
        Text = "Add Input or Output tags on the Global Tags page.",
        TextWrapping = TextWrapping.Wrap
    };
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly Button _apply;
    private TagChoice? _selection;
    private SettingsEditor? _settings;
    private bool _refreshing;
    private bool _pinChanged;

    private IoMappingDialog(MainWindow host, LadderProject project, BoardProfile profile)
    {
        _profile = profile;
        _native = BuildCenter.ActiveTarget(project)?.System == BuildSystem.NativeCode;
        _draft = new()
        {
            Target = profile.Target,
            GlobalTags = [.. project.GlobalTags],
            IoBindings = [.. project.IoBindings],
            Routines = project.Routines
        };

        Title = "I/O Mapping";
        var screen = host.Screens.ScreenFromWindow(host);
        var availableWidth = screen is null ? 840 : screen.WorkingArea.Width / screen.Scaling - 24;
        var availableHeight = screen is null ? 520 : screen.WorkingArea.Height / screen.Scaling - 144;
        Width = Math.Min(profile.Pinout is null ? 460 : 840, availableWidth);
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var targetName = BuildCenter.ActiveTarget(project)?.Name;
        var summary = new TextBlock
        {
            Text = string.IsNullOrEmpty(targetName) || targetName == profile.Name ? profile.Name : $"{targetName} · {profile.Name}",
            TextWrapping = TextWrapping.Wrap
        };
        ShellStyle.Muted(summary);
        ShellStyle.Muted(_empty);
        var tagTemplate = new FuncDataTemplate<TagChoice>((choice, _) => choice is null ? null : TagRow(choice));
        _tags.ItemTemplate = tagTemplate;
        _tags.SelectionBoxItemTemplate = tagTemplate;
        _tags.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _tags.PlaceholderText = "No I/O tags";
        AutomationProperties.SetName(_note, "Pin notes");
        _notesField = Ui.Labeled("Pin notes", _note);

        _pinFields = Ui.Grid("*,*");
        _pinFields.ColumnSpacing = 9;
        _pinFields.Place(Ui.Labeled("Pin", _pins), 0);
        _pinFields.Place(Ui.Labeled("Function", _functions), 1);
        var form = new StackPanel
        {
            Spacing = 8,
            Children = { Ui.Labeled("Tag", _tags), _empty, _pinFields, _notesField, _parameters }
        };
        if (profile.Pinout is not null)
        {
            _pinMap = new(profile, _draft.IoBindings, _draft.GlobalTags, ChoosePin);
            // Leave space for the 310 DIP editor, framing and two tag callouts.
            Width = Math.Min(availableWidth, Math.Max(840, _pinMap.DrawingWidth + 370 + 2 * 135));
        }
        var cancel = Ui.Button("Cancel", () => Close(false));
        cancel.IsCancel = true;
        _apply = Ui.Button("Apply", () => { if (StageSelection()) Close(true); });
        _apply.IsDefault = true;
        ShellStyle.PrimaryAction(_apply);
        var actions = Ui.Row(cancel, _apply);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var body = new StackPanel
        {
            Spacing = 9,
            Children =
            {
                summary, PickerLayout(form, Math.Clamp(availableHeight, 180, 900)), _error, actions
            }
        };
        Content = ShellStyle.Section(body, new Thickness(14), new Thickness(0));

        _tags.SelectionChanged += (_, _) => SelectTag();
        _pins.SelectionChanged += (_, _) =>
        {
            if (_refreshing) return;
            _pinChanged = true;
            LoadFunctions(SelectedFunction, ReadCurrentSettings());
        };
        _functions.SelectionChanged += (_, _) => { if (!_refreshing) LoadParameters(); };
        RefreshTags();
        Opened += (_, _) => _tags.Focus();
    }

    private Control PickerLayout(Control form, double maxHeight)
    {
        if (_pinMap is null) return ScrollPicker(form, Math.Min(420, maxHeight));
        var mapCard = ShellStyle.Card(new StackPanel
        {
            Spacing = 8, Children = { Ui.Text("Pin map", bold: true), _pinMap }
        }, new Thickness(8));
        if (Width < 690)
            return ScrollPicker(new StackPanel { Spacing = 10, Children = { form, mapCard } }, maxHeight);

        var columns = Ui.Grid("*,310");
        columns.ColumnSpacing = 12;
        columns.Place(ScrollPicker(mapCard, maxHeight), 0);
        columns.Place(ScrollPicker(form, maxHeight), 1);
        return columns;
    }

    private static ScrollViewer ScrollPicker(Control content, double maxHeight) => new()
    {
        Content = content, MaxHeight = maxHeight,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };

    private void ApplyTo(LadderProject project)
    {
        project.IoBindings.Clear();
        project.IoBindings.AddRange(_draft.IoBindings);
    }

    private BoardPin? SelectedPin => (_pins.SelectedItem as PinChoice)?.Pin;
    private IoPinFunction? SelectedFunction => (_functions.SelectedItem as FunctionChoice)?.Function;
    private IoBinding? Binding => _selection?.Tag is { } tag ? _draft.IoBindings.Find(binding => binding.GlobalTagId == tag.Id) : null;

    private static Control TagRow(TagChoice choice)
    {
        var name = Ui.Text(choice.ToString());
        ShellStyle.ColorIoTagName(name, choice.Tag.IoScope!.Value);
        var row = Ui.Grid("*,Auto");
        row.ColumnSpacing = 8;
        row.Place(name, 0);
        if (choice.Assigned)
        {
            var check = Ui.Text("✓");
            AutomationProperties.SetName(check, "Assigned to a pin");
            ToolTip.SetTip(check, "Assigned to a pin");
            row.Place(check, 1);
        }
        return row;
    }

    private void RefreshTags(TagChoice? selection = null)
    {
        var assigned = _draft.IoBindings.Where(binding => binding.Pin.HasValue).Select(binding => binding.GlobalTagId).ToHashSet();
        var choices = _draft.GlobalTags.Where(tag => tag.IoScope.HasValue)
            .OrderBy(tag => tag.IoScope).ThenBy(tag => tag.Name, StringComparer.OrdinalIgnoreCase)
            .Select(tag => new TagChoice(tag, assigned.Contains(tag.Id))).ToArray();
        _selection = choices.FirstOrDefault(choice => choice.Tag == selection?.Tag) ?? choices.FirstOrDefault();
        _refreshing = true;
        _tags.ItemsSource = choices;
        _tags.SelectedItem = _selection;
        _refreshing = false;
        _tags.IsEnabled = _pinFields.IsVisible = _apply.IsEnabled = _selection is not null;
        _empty.IsVisible = _selection is null;
        LoadPins();
    }

    private void SelectTag()
    {
        if (_refreshing || _tags.SelectedItem is not TagChoice next || next == _selection) return;
        if (StageSelection()) RefreshTags(next);
        else
        {
            _refreshing = true;
            _tags.SelectedItem = _selection;
            _refreshing = false;
        }
    }

    private void LoadPins()
    {
        if (_selection is not { } choice)
        {
            _notesField.IsVisible = false;
            RefreshPinMap();
            return;
        }
        var binding = Binding;
        var occupied = _draft.IoBindings.Where(binding => binding.GlobalTagId != choice.Tag.Id && binding.Pin.HasValue)
            .Select(binding => binding.Pin!.Value).ToHashSet();
        var pins = _profile.Pins.Where(pin => !occupied.Contains(pin.Number) && pin.Functions.Any(MatchesSelection))
            .OrderBy(pin => pin.Number).Select(pin => new PinChoice(pin)).Prepend(new(null)).ToArray();

        _refreshing = true;
        _pins.ItemsSource = pins;
        _pins.SelectedItem = pins.FirstOrDefault(choice => choice.Pin?.Number == binding?.Pin);
        _pins.PlaceholderText = "Select a pin";
        _refreshing = false;
        _pinChanged = false;
        LoadFunctions(binding?.Function);
    }

    private bool MatchesSelection(IoPinFunction function) =>
        _selection is { } choice && IoConfiguration.MatchesTag(function, choice.Tag) &&
        (!_native || NativeLadderCompiler.SupportsPinFunction(function));

    private void LoadFunctions(IoPinFunction? current, IoPinSettings? settings = null)
    {
        var options = SelectedPin?.Functions.Where(MatchesSelection).Select(function => new FunctionChoice(function)).ToArray() ?? [];
        _refreshing = true;
        _functions.ItemsSource = options;
        _functions.SelectedItem = options.FirstOrDefault(choice => choice.Function == current) ?? options.FirstOrDefault();
        _functions.IsEnabled = options.Length > 1;
        _refreshing = false;
        LoadParameters(SelectedFunction == current ? settings : null);
        RefreshPinMap();
    }

    private PinChoice? AvailablePin(int number) =>
        _pins.Items.OfType<PinChoice>().FirstOrDefault(choice => choice.Pin?.Number == number);

    private TagChoice? AssignedTag(int number)
    {
        var binding = _draft.IoBindings.Find(item => item.Pin == number && item.GlobalTagId != _selection?.Tag.Id);
        return binding is null ? null : _tags.Items.OfType<TagChoice>().FirstOrDefault(choice => choice.Tag.Id == binding.GlobalTagId);
    }

    private void ChoosePin(int number)
    {
        if (AssignedTag(number) is { } tag) _tags.SelectedItem = tag;
        else if (AvailablePin(number) is { } pin) _pins.SelectedItem = pin;
    }

    private void RefreshPinMap()
    {
        if (_pinMap is null) return;
        IEnumerable<IoBinding> bindings = _draft.IoBindings;
        if (_pinChanged && _selection is { Tag: var tag })
        {
            bindings = bindings.Where(item => item.GlobalTagId != tag.Id);
            if (SelectedPin is { } pin && SelectedFunction is { } function)
                bindings = bindings.Append(new(tag.Id, IoConfiguration.Direction(function), pin.Label)
                {
                    Pin = pin.Number, Function = function
                });
        }
        _pinMap.Refresh(bindings, SelectedPin?.Number, number => AvailablePin(number) is not null || AssignedTag(number) is not null);
    }

    private void LoadParameters(IoPinSettings? retainedSettings = null)
    {
        Message(null);
        var pin = SelectedPin;
        _note.Text = pin?.Note ?? (_native && _selection?.Tag.Type.TypeId != Catalog.Bool
            ? "Native Code maps digital pins to BOOL tags."
            : pin is null && !_pinChanged && Binding?.Pin.HasValue == true
                ? "The saved pin is unavailable. Choose a compatible pin or Unassigned." : "");
        _notesField.IsVisible = !string.IsNullOrEmpty(_note.Text);
        _settings = null;
        if (pin is not null && SelectedFunction is { } function)
        {
            var binding = Binding;
            var settings = retainedSettings ?? (binding?.Function == function ? binding.Settings : null) ??
                IoConfiguration.Defaults(pin, function);
            _settings = new(pin, function, settings, _selection?.Tag.Type);
        }
        _parameters.Content = _settings?.Content;
    }

    private IoPinSettings? ReadCurrentSettings() =>
        _settings is { } editor && editor.Read(out var settings) is null ? settings : null;

    private bool StageSelection()
    {
        if (_selection is not { Tag: var tag }) return false;
        if (SelectedPin is not { } pin || SelectedFunction is not { } function || _settings is null)
        {
            if (_pinChanged) IoConfiguration.Unmap(_draft, tag.Id);
            return true;
        }

        if (_settings.Read(out var settings) is { } error) return Message(error);
        var binding = Binding;
        if (binding?.Pin == pin.Number && binding.Function == function &&
            (binding.Settings ?? IoConfiguration.Defaults(pin, function)) == settings) return true;
        if (IoConfiguration.MappingError(_draft, pin, function, tag, settings) is { } mappingError)
            return Message(mappingError);

        IoConfiguration.Assign(_draft, pin, function, tag, settings);
        return true;
    }

    private bool Message(string? message)
    {
        _error.Text = message;
        _error.IsVisible = message is not null;
        return false;
    }
}
