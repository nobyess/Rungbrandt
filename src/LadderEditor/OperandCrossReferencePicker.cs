using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.VisualTree;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed class OperandCrossReferencePicker : UserControl
{
    private sealed record Choice(Routine Routine, TagChoice Tag, bool ScopedIndex)
    {
        public Guid Scope => Tag.Scope == "Private" || ScopedIndex ? Routine.Id : Guid.Empty;
        public string ScopeLabel => Tag.Scope switch
        {
            "Private" => $"Private · {Routine.Name}",
            _ when ScopedIndex => $"Index · {Routine.Name}",
            "System" => "System",
            _ => "Global"
        };
    }

    private sealed class SuggestionsPopup(Control target) : PickerPopup(target, null)
    {
        public void SetSuggestions(Control panel, EventHandler<KeyEventArgs> handleKey) =>
            SetPanel(panel, 416, handleKey);
    }

    private readonly Func<LadderProject> _project;
    private readonly Action<Guid, OperandBinding> _select;
    private readonly TextBox _search = Ui.Field("", "Type a tag or operand");
    private readonly ListBox _choices = new() { Padding = new Thickness(0), MaxHeight = 208 };
    private readonly TextBlock _empty = Ui.Text("No matching tags.");
    private readonly SuggestionsPopup _popup;
    private Guid _routineId;
    private string _committed = "";
    private (Guid RoutineId, string Prefix)? _browseScope;
    private bool _updatingText;

    public OperandCrossReferencePicker(Func<LadderProject> project, Action<Guid, OperandBinding> select)
    {
        _project = project;
        _select = select;
        AutomationProperties.SetName(_search, "Operand");
        AutomationProperties.SetName(_choices, "Matching tags");
        _choices.ItemTemplate = new FuncDataTemplate<Choice>((choice, _) => choice is null ? null : ChoiceRow(choice));
        _choices.AddHandler(PointerReleasedEvent, (_, args) =>
        {
            if (args.InitialPressMouseButton != MouseButton.Left || args.Source is not Visual source ||
                source.FindAncestorOfType<Button>(includeSelf: true) is not null ||
                source.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.Content is not Choice choice)
                return;
            Pick(choice);
            args.Handled = true;
        }, RoutingStrategies.Bubble, handledEventsToo: true);

        var suggestions = Ui.Grid();
        _empty.Margin = new Thickness(4);
        suggestions.Place(_choices, 0);
        suggestions.Place(_empty, 0);
        _popup = new SuggestionsPopup(_search);
        _popup.SetSuggestions(suggestions, HandleKey);
        _popup.Closed += (_, _) =>
        {
            _browseScope = null;
            UpdateText(_committed);
        };
        _search.PropertyChanged += (_, args) =>
        {
            if (args.Property == TextBox.TextProperty && !_updatingText && _search.IsFocused)
                ShowChoices();
        };
        _search.AddHandler(KeyDownEvent, HandleKey, RoutingStrategies.Tunnel);
        DetachedFromVisualTree += (_, _) => _popup.IsOpen = false;
        Content = new Grid { Children = { _search, _popup } };
    }

    internal void SetSelection(Guid routineId, OperandBinding binding)
    {
        var project = _project();
        var routine = project.Routines.Find(item => item.Id == routineId);
        _routineId = routineId;
        _committed = routine is null ? "" : TagReferences.Display(project, routine, binding);
        _popup.IsOpen = false;
        UpdateText(_committed);
    }

    internal void ClearSelection()
    {
        _committed = "";
        _routineId = Guid.Empty;
        _popup.IsOpen = false;
        UpdateText("");
    }

    private string Query => _search.Text?.Trim() ?? "";

    private void UpdateText(string text)
    {
        _updatingText = true;
        _search.Text = text;
        _search.CaretIndex = text.Length;
        _updatingText = false;
    }

    private Control ChoiceRow(Choice choice)
    {
        var row = Ui.Grid("*,Auto,Auto");
        row.ColumnSpacing = 8;
        var label = Ui.Text(choice.Tag.Reference);
        if (choice.Tag.Scope == "Input") ShellStyle.ColorIoTagName(label, IoDirection.Input);
        else if (choice.Tag.Scope == "Output") ShellStyle.ColorIoTagName(label, IoDirection.Output);
        row.Place(label, 0);
        var detail = Ui.Text($"{choice.ScopeLabel} · {Catalog.TypeName(_project(), choice.Tag.Type)}");
        detail.Opacity = 0.76;
        row.Place(detail, 1);
        if (choice.Tag.BrowseSuffix is not null)
        {
            var browse = Ui.Button("›", () => Browse(choice), "Browse members, elements, or bits");
            browse.Focusable = false;
            AutomationProperties.SetName(browse, $"Browse {choice.Tag.Reference}");
            row.Place(browse, 2);
        }
        ToolTip.SetTip(row, choice.Tag.Reference);
        return row;
    }

    private void ShowChoices()
    {
        var project = _project();
        var query = Query;
        if (_browseScope is { } browse && !query.StartsWith(browse.Prefix, StringComparison.OrdinalIgnoreCase))
            _browseScope = null;
        var choices = project.Routines.Where(routine => _browseScope is null || _browseScope.Value.RoutineId == routine.Id)
            .OrderByDescending(routine => routine.Id == _routineId)
            .SelectMany(routine => TagReferences.PickerChoices(project, routine, query)
                .Select(tag => new Choice(routine, tag, HasPrivateIndex(project, routine, tag))))
            .DistinctBy(choice => (choice.Scope, UnqualifyGlobal(choice.Tag.Reference)))
            .OrderByDescending(choice => SameName(choice.Tag.Reference, query))
            .ThenBy(choice => choice.Tag.Reference, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        _choices.ItemsSource = choices;
        _choices.SelectedIndex = -1;
        _choices.IsVisible = choices.Length > 0;
        _empty.IsVisible = choices.Length == 0;
        _popup.IsOpen = true;
    }

    private static bool HasPrivateIndex(LadderProject project, Routine routine, TagChoice choice) =>
        choice.Scope != "Private" && routine.PrivateTags.Count > 0 && choice.Reference.Contains('[') &&
        TagReferences.TryParseReference(project, routine, choice.Reference, out var binding, out _) &&
        binding!.Steps.OfType<IndexStep>().Any(step => routine.PrivateTags.Exists(tag => tag.Id == step.IndexTagId));

    private static string UnqualifyGlobal(string reference) => reference.StartsWith("Global.", StringComparison.OrdinalIgnoreCase)
        ? reference[7..].ToUpperInvariant() : reference.ToUpperInvariant();

    private static bool SameName(string candidate, string query) => candidate.Equals(query, StringComparison.OrdinalIgnoreCase);

    private void Browse(Choice choice)
    {
        if (choice.Tag.BrowseSuffix is not { } suffix) return;
        _routineId = choice.Routine.Id;
        var text = choice.Tag.Reference + suffix;
        _browseScope = choice.Scope == Guid.Empty ? null : (choice.Routine.Id, text);
        UpdateText(text);
        _search.Focus();
        ShowChoices();
    }

    private void Pick(Choice choice)
    {
        var project = _project();
        if (!TagReferences.TryParseReference(project, choice.Routine, choice.Tag.Reference, out var binding, out _)) return;
        SetSelection(choice.Routine.Id, binding!);
        _search.Focus();
        _select(choice.Routine.Id, binding!);
    }

    private void HandleKey(object? sender, KeyEventArgs args)
    {
        if (!_popup.IsOpen)
        {
            if (args.Key != Key.Down) return;
            ShowChoices();
        }
        switch (args.Key)
        {
            case Key.Escape:
                _popup.IsOpen = false;
                _search.Focus();
                break;
            case Key.Tab:
                _popup.IsOpen = false;
                return;
            case Key.Down or Key.Up when _choices.ItemCount > 0:
                MoveSelection(args.Key == Key.Down ? 1 : -1);
                break;
            case Key.Right when _choices.SelectedItem is Choice { Tag.BrowseSuffix: not null } choice &&
                _search.CaretIndex == _search.Text?.Length:
                Browse(choice);
                break;
            case Key.Enter when _choices.SelectedItem is Choice selected:
                Pick(selected);
                break;
            case Key.Enter when _choices.ItemCount > 0:
                var exact = _choices.Items.OfType<Choice>().Where(item => SameName(item.Tag.Reference, Query)).ToArray();
                if (exact.Length == 1) Pick(exact[0]);
                else if (_choices.ItemCount == 1) Pick((Choice)_choices.Items[0]!);
                else MoveSelection(1);
                break;
            default:
                return;
        }
        args.Handled = true;
    }

    private void MoveSelection(int change)
    {
        _choices.SelectedIndex = Math.Clamp(_choices.SelectedIndex + change, 0, _choices.ItemCount - 1);
        _choices.ScrollIntoView(_choices.SelectedIndex);
    }
}
