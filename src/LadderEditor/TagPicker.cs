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

internal sealed class TagPicker : PickerPopup
{
    private sealed record TypeChoice(TypeUse Type, string Name)
    {
        public override string ToString() => Name;
    }

    private readonly LadderProject _project;
    private readonly Routine _routine;
    private readonly OperandDefinition _operand;
    private readonly Action<OperandBinding?> _apply;
    private readonly Action<Tag, bool> _createTag;
    private readonly TextBox _search;
    private readonly ListBox _choices = new() { Padding = new Thickness(0) };
    private readonly TextBlock _empty = Ui.Text("");
    private readonly Button _select;
    private readonly Grid _newTag;
    private readonly TypeUse? _defaultTagType;
    private readonly ComboBox? _newTagType;

    public TagPicker(Control target, Rect? anchor, LadderProject project, Routine routine, OperandDefinition operand,
        OperandBinding? current, Action<OperandBinding?> apply, Action<Tag, bool> createTag) : base(target, anchor)
    {
        _project = project;
        _routine = routine;
        _operand = operand;
        _apply = apply;
        _createTag = createTag;
        var reference = current is null ? "" : TagReferences.Display(project, routine, current);
        var prompt = (operand.AllowsLiteral, operand.IntegerOnly || operand.DintLiteral) switch
        {
            (true, true) => "Search tags or enter a whole number",
            (true, false) => "Search tags or enter a number",
            _ => "Search tags or enter a reference"
        };
        _search = Ui.Field(reference, prompt);
        var typeName = TagReferences.OperandTypeName(project, operand);
        var title = Ui.Grid("*,Auto");
        title.Place(Ui.Text($"Select {operand.Name.ToLowerInvariant()}", true), 0);
        title.Place(Ui.Text(typeName), 1);
        AutomationProperties.SetName(_search, prompt);
        AutomationProperties.SetName(_choices, "Matching tags");
        _choices.ItemTemplate = new FuncDataTemplate<TagChoice>((choice, _) => choice is null ? null : ChoiceRow(choice));
        _choices.AddHandler(PointerReleasedEvent, (_, args) =>
        {
            if (args.InitialPressMouseButton != MouseButton.Left || args.Source is not Visual source ||
                source.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.Content is not TagChoice choice)
                return;
            Pick(choice);
            args.Handled = true;
        }, RoutingStrategies.Bubble, handledEventsToo: true);

        var results = Ui.Grid();
        results.Place(_choices, 0);
        _empty.HorizontalAlignment = HorizontalAlignment.Center;
        _empty.VerticalAlignment = VerticalAlignment.Center;
        _empty.IsHitTestVisible = false;
        results.Place(_empty, 0);

        _select = Ui.Button("Select", Select);
        _newTag = Ui.Grid("*,Auto");
        _newTag.ColumnSpacing = 8;
        var types = TagReferences.TagCreationTypes(project, operand);
        _defaultTagType = operand.MaxArrayLength >= 2 ? types[1] :
            types.FirstOrDefault(type => type.TypeId == operand.TypeId) ?? types.FirstOrDefault();
        if (types.Count > 1)
        {
            var options = types.Select(type => new TypeChoice(type, operand.WholeArray
                ? $"{type.Length}" : Catalog.TypeName(project, type))).ToArray();
            _newTagType = new ComboBox
            {
                ItemsSource = options, SelectedItem = options.First(option => option.Type == _defaultTagType), MinWidth = 88
            };
            var label = operand.WholeArray ? "Array length" : "Data type";
            AutomationProperties.SetName(_newTagType, $"New tag {label.ToLowerInvariant()}");
            _newTag.Place(Ui.Row(Ui.Text(label, true), _newTagType), 0);
        }
        else if (_defaultTagType is { } fixedType)
            _newTag.Place(Ui.Text($"New {Catalog.TypeName(project, fixedType)} tag", true), 0);
        _newTag.Place(Ui.Row(
            Ui.Button("Create Global", () => CreateTag(global: true)),
            Ui.Button("Create Private", () => CreateTag(global: false))), 1);
        var clear = Ui.Button(operand.Name == LeadLag.Demand && operand.Optional ? "Use controller demand" : "Clear operand",
            () => Complete(() => _apply(null)));
        clear.IsVisible = current is not null;
        var actions = Ui.Grid("*,Auto");
        actions.Place(clear, 0);
        clear.HorizontalAlignment = HorizontalAlignment.Left;
        actions.Place(Ui.Row(Ui.Button("Cancel", () => Complete()), _select), 1);

        var panel = Ui.Grid("*", "Auto,Auto,208,Auto,Auto");
        panel.RowSpacing = 7;
        panel.Place(title, 0);
        panel.Place(_search, 0, 1);
        panel.Place(results, 0, 2);
        panel.Place(_newTag, 0, 3);
        panel.Place(actions, 0, 4);
        SetPanel(panel, 416, HandleKey);
        Opened += (_, _) =>
        {
            _search.Focus();
            _search.SelectAll();
        };
        _search.TextChanged += (_, _) => RefreshChoices();
        RefreshChoices();
    }

    private string Query => _search.Text?.Trim() ?? "";

    private Control ChoiceRow(TagChoice choice)
    {
        var grid = Ui.Grid("*,Auto,16");
        grid.ColumnSpacing = 8;
        grid.Place(Ui.Text(choice.Reference), 0);
        var detail = Ui.Text($"{choice.Scope} · {Catalog.TypeName(_project, choice.Type)}");
        detail.Opacity = 0.76;
        grid.Place(detail, 1);
        if (choice.BrowseSuffix is not null) grid.Place(Ui.Text("›"), 2);
        ToolTip.SetTip(grid, choice.Reference);
        return grid;
    }

    private void RefreshChoices()
    {
        var text = Query;
        var canBind = TagReferences.TryBind(_project, _routine, text, _operand, out _, out var error);
        var options = TagReferences.PickerChoices(_project, _routine, text, _operand);
        _choices.ItemsSource = options;
        _choices.SelectedIndex = -1;
        _newTag.IsVisible = TagTypeToCreate(text) is not null;
        _select.IsEnabled = canBind || options.Count > 0;
        _empty.IsVisible = options.Count == 0;
        _empty.Text = canBind ? "Press Enter or choose Select to use this reference." :
            text.IndexOfAny(['.', '[', ']']) >= 0 || _operand.DintLiteral && text.Length > 0 && !TagReferences.IsTagName(text)
                ? error : "No matching tags.";
    }

    private TypeUse? TagTypeToCreate(string name) => TagReferences.IsTagName(name) &&
        !_project.GlobalTags.Concat(_routine.PrivateTags).Any(tag => tag.IoScope is null && tag.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        ? (_newTagType?.SelectedItem as TypeChoice)?.Type ?? _defaultTagType : null;

    private void CreateTag(bool global)
    {
        var name = Query;
        if (TagTypeToCreate(name) is not { } type) return;
        var tag = new Tag { Name = name, Type = type };
        Complete(() => _createTag(tag, global));
    }

    private void Select()
    {
        if (_choices.SelectedItem is TagChoice selected) Pick(selected);
        else if (TagReferences.TryBind(_project, _routine, Query, _operand, out var binding, out _))
            Complete(() => _apply(binding));
        else if (_choices.Items.FirstOrDefault() is TagChoice first) Pick(first);
    }

    private void Pick(TagChoice choice)
    {
        if (choice.BrowseSuffix is { } suffix)
        {
            _search.Text = choice.Reference + suffix;
            _search.Focus();
            _search.CaretIndex = _search.Text.Length;
        }
        else if (TagReferences.TryBind(_project, _routine, choice.Reference, _operand, out var binding, out _))
            Complete(() => _apply(binding));
    }

    private void HandleKey(object? sender, KeyEventArgs args)
    {
        if (_newTagType?.IsDropDownOpen == true) return;
        if (args.Key == Key.Escape)
        {
            Complete();
            args.Handled = true;
        }
        else if (args.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is null &&
            source.FindAncestorOfType<ComboBox>(includeSelf: true) is null)
        {
            if (args.Key == Key.Enter)
            {
                Select();
                args.Handled = true;
            }
            else if ((args.Key is Key.Down or Key.Up) && _choices.ItemCount > 0)
            {
                var next = _choices.SelectedIndex + (args.Key == Key.Down ? 1 : -1);
                _choices.SelectedIndex = Math.Clamp(next, 0, _choices.ItemCount - 1);
                _choices.ScrollIntoView(_choices.SelectedIndex);
                args.Handled = true;
            }
        }
    }
}
