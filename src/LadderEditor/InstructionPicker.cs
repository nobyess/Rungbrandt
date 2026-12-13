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

internal sealed class InstructionPicker : PickerPopup
{
    private readonly TextBox _search = Ui.Field("", "Search instructions");
    private readonly ListBox _choices = new() { Padding = new Thickness(0) };
    private readonly TextBlock _empty = Ui.Text("No matching instructions.");
    private readonly Button _insert;
    private readonly IEnumerable<InstructionDefinition> _instructions;
    private readonly Action<InstructionDefinition> _apply;

    public InstructionPicker(Control target, Rect anchor, IEnumerable<InstructionDefinition> instructions,
        Action<InstructionDefinition> apply) : base(target, anchor)
    {
        _instructions = instructions;
        _apply = apply;
        AutomationProperties.SetName(_search, "Search instructions");
        AutomationProperties.SetName(_choices, "Matching instructions");
        _choices.ItemTemplate = new FuncDataTemplate<InstructionDefinition>((instruction, _) =>
        {
            if (instruction is null) return null;
            var row = Ui.Grid("52,*");
            row.Place(Ui.Text(instruction.Name, true), 0);
            row.Place(Ui.Text(instruction.Description), 1);
            return row;
        });
        _choices.AddHandler(PointerReleasedEvent, (_, args) =>
        {
            if (args.InitialPressMouseButton != MouseButton.Left || args.Source is not Visual source ||
                source.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.Content is not InstructionDefinition instruction)
                return;
            Pick(instruction);
            args.Handled = true;
        }, RoutingStrategies.Bubble, handledEventsToo: true);

        var results = Ui.Grid();
        results.Place(_choices, 0);
        _empty.HorizontalAlignment = HorizontalAlignment.Center;
        _empty.VerticalAlignment = VerticalAlignment.Center;
        _empty.IsHitTestVisible = false;
        results.Place(_empty, 0);
        _insert = Ui.Button("Insert", Select);
        var actions = Ui.Row(Ui.Button("Cancel", () => Complete()), _insert);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var panel = Ui.Grid("*", "Auto,Auto,156,Auto");
        panel.RowSpacing = 7;
        panel.Place(Ui.Text("Insert instruction", true), 0);
        panel.Place(_search, 0, 1);
        panel.Place(results, 0, 2);
        panel.Place(actions, 0, 3);
        SetPanel(panel, 336, HandleKey);

        Opened += (_, _) => _search.Focus();
        _search.TextChanged += (_, _) => RefreshChoices();
        RefreshChoices();
    }

    private void RefreshChoices()
    {
        var query = _search.Text?.Trim() ?? "";
        const StringComparison match = StringComparison.OrdinalIgnoreCase;
        var options = _instructions
            .Where(instruction => instruction.Name.Contains(query, match) || instruction.Description.Contains(query, match))
            .OrderBy(instruction => instruction.Name.Equals(query, match) ? 0 : instruction.Name.StartsWith(query, match) ? 1 : 2)
            .ToArray();
        _choices.ItemsSource = options;
        _choices.SelectedIndex = -1;
        _empty.IsVisible = options.Length == 0;
        _insert.IsEnabled = options.Length > 0;
    }

    private void Select()
    {
        if ((_choices.SelectedItem ?? _choices.Items.FirstOrDefault()) is InstructionDefinition instruction)
            Pick(instruction);
    }

    private void Pick(InstructionDefinition instruction) => Complete(() => _apply(instruction));

    private void HandleKey(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape)
        {
            Complete();
            args.Handled = true;
        }
        else if (args.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is null)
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
