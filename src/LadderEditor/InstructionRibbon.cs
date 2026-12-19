using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed class InstructionRibbon : UserControl
{
    internal const string AddRung = "Add Rung";
    internal const string DeleteRung = "Delete Rung";
    internal const string AddBranch = "Add Branch";
    internal const string InsertPath = "Insert Path";
    internal const string ExtendPath = "Extend Path";
    internal const string DeletePath = "Delete Path";

    private sealed record Group(string Name, string[] Commands);
    private sealed record Category(string Name, Group[] Groups);
    private sealed record Tile(Button Button, TextBlock Label, bool InFavorites);
    private sealed record CommandState(bool Enabled, string? Label);

    internal static IReadOnlyList<string> DefaultFavorites { get; } = [AddRung, AddBranch, "XIC", "XIO", "OTE", "ONS", "TON", "MOV"];
    private static readonly Category[] Categories =
    [
        new("Favorites", []),
        new("Rung", [new("Rungs", [AddRung, DeleteRung]), new("Branches", [AddBranch, InsertPath, ExtendPath, DeletePath])]),
        new("Logic", [new("Contacts", ["XIC", "XIO"]), new("Coils", ["OTE", "OTL", "OTU", "TOG"]),
            new("Control", ["ONS", "OSF", MomentaryButton.Name, MaintainedSwitch.Name])]),
        new("Data", [new("Move", ["MOV", "CLR"]), new("Bitwise", ["POPCNT", "SHL", "SHR", "AND", "OR", "XOR", "NOT"])]),
        new("Compare", [new("Comparisons", ["EQU", "NEQ", "LES", "LEQ", "GRT", "GEQ", "LIM"])]),
        new("Math", [new("Arithmetic", ["ADD", "SUB", "MUL", "DIV", "MOD", "ABS"]),
            new("Limits", ["MIN", "MAX", "CLAMP"]), new("Scaling", ["SCP"])]),
        new("Timers", [new("Timing", ["TON", "TOFF", "RTO", "RES"])]),
        new("Counters", [new("Counting", ["CTU", "CTD", "RES"])]),
        new("Process", [new("Control", [PidLoop.Name, Sequencer.Name, LeadLag.Name, "HYS"])]),
        new("Interface", [new("Shift register", [ShiftRegisterOutput.Name, ShiftRegisterInput.Name])])
    ];
    private static readonly int RungIndex = Array.FindIndex(Categories, category => category.Name == "Rung");

    // The ladder must stay under the pointer between clicks, even when one tab wraps.
    private sealed class CommandTray : Panel
    {
        public WrapPanel? ReserveHeightFor { get; set; }

        protected override Size MeasureOverride(Size availableSize)
        {
            var size = base.MeasureOverride(availableSize);
            if (ReserveHeightFor is not { } other) return size;
            other.Measure(availableSize);
            return new Size(size.Width, Math.Max(size.Height, other.DesiredSize.Height));
        }
    }

    private readonly Dictionary<string, List<Tile>> _tiles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CommandState> _states = new(StringComparer.Ordinal);
    private readonly RibbonFavorites _favorites;
    private readonly Action<string> _execute;
    private readonly Action<string> _status;
    private readonly ToggleButton[] _tabs;
    private readonly WrapPanel[] _panels;
    private readonly CommandTray _commands = new();
    private readonly Button _search;
    private IReadOnlySet<string>? _renderedFavorites;
    private int _selected;

    public InstructionRibbon(RibbonFavorites favorites, Action<string> execute, Action search, Action<string> status)
    {
        _favorites = favorites;
        _execute = execute;
        _status = status;
        var categories = new WrapPanel { ItemSpacing = 3, LineSpacing = 2, ItemsAlignment = WrapPanelItemsAlignment.Center };
        AutomationProperties.SetName(categories, "Instruction categories");
        _tabs = new ToggleButton[Categories.Length];
        _panels = new WrapPanel[Categories.Length];

        for (var index = 0; index < Categories.Length; index++)
        {
            var category = Categories[index];
            var tabIndex = index;
            var caption = Ui.Text(category.Name);
            caption[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("SystemControlForegroundBaseHighBrush");
            var tab = new ToggleButton { Tag = category.Name, Content = index == 0
                ? Ui.Row(InstructionRibbonIcons.Create(category.Name), caption) : caption };
            tab.Classes.Add(ShellStyle.RibbonCategoryClass);
            AutomationProperties.SetName(tab, category.Name);
            tab.Click += (_, _) => SelectCategory(tabIndex);
            _tabs[index] = tab;
            categories.Children.Add(tab);

            var groups = new WrapPanel
            {
                ItemSpacing = 4, LineSpacing = 5, ItemsAlignment = WrapPanelItemsAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            foreach (var (group, groupIndex) in category.Groups.Select((value, position) => (value, position)))
                groups.Children.Add(CreateGroup(group, groupIndex + 1 < category.Groups.Length));
            _panels[index] = groups;
            // Hide the host so the tray can still measure the group's natural height.
            _commands.Children.Add(new Decorator { Child = groups, IsVisible = false });
        }
        categories.AddHandler(KeyDownEvent, (_, args) =>
        {
            var step = args.Key switch { Key.Left => -1, Key.Right => 1, _ => 0 };
            if (step == 0) return;
            SelectCategory((_selected + step + _tabs.Length) % _tabs.Length);
            _tabs[_selected].Focus();
            args.Handled = true;
        }, RoutingStrategies.Tunnel);

        const string searchLabel = "Insert…";
        _search = Ui.Button(searchLabel, search, "Search instructions at the selected wire (Insert)");
        var link = Ui.Text(searchLabel);
        link.TextDecorations = TextDecorations.Underline;
        _search.Content = link;
        AutomationProperties.SetName(_search, searchLabel);
        _search.Classes.Add(ShellStyle.RibbonSearchClass);
        // Balance the Insert link so the tabs share the routine title's center.
        var header = Ui.Grid("Auto,*,Auto");
        Grid.SetIsSharedSizeScope(header, true);
        header.ColumnDefinitions[0].SharedSizeGroup = header.ColumnDefinitions[2].SharedSizeGroup = "RibbonSides";
        header.Place(categories, 1);
        header.Place(_search, 2);
        Content = new StackPanel
        {
            Children =
            {
                ShellStyle.Band(header, new Thickness(8, 3, 8, 0), new Thickness(0, 0, 0, 1)),
                ShellStyle.RibbonBand(_commands, new Thickness(8, 4, 8, 3), new Thickness(0, 0, 0, 1))
            }
        };
        AttachedToVisualTree += (_, _) =>
        {
            _favorites.Changed += RefreshFavorites;
            RefreshFavorites();
        };
        DetachedFromVisualTree += (_, _) => _favorites.Changed -= RefreshFavorites;
        RefreshFavorites();
        SelectCategory(0);
    }

    public void ShowRungTools()
    {
        if (IsVisible && _selected != RungIndex)
            SelectCategory(RungIndex, _panels[_selected]);
    }

    private void SelectCategory(int index, WrapPanel? previous = null)
    {
        _tabs[_selected].IsChecked = false;
        _commands.Children[_selected].IsVisible = false;
        _commands.ReserveHeightFor = index == RungIndex ? previous : _panels[RungIndex];
        _selected = index;
        _tabs[index].IsChecked = true;
        _commands.Children[index].IsVisible = true;
    }

    public void SetSearchEnabled(bool enabled) => _search.IsEnabled = enabled;

    public void SetCommand(string command, bool enabled, string? label = null)
    {
        if (!_tiles.TryGetValue(command, out var tiles)) return;
        var state = new CommandState(enabled, label);
        _states[command] = state;
        foreach (var tile in tiles) ApplyState(tile, state);
    }

    private static void ApplyState(Tile tile, CommandState state)
    {
        tile.Button.IsEnabled = state.Enabled;
        if (state.Label is { } label && tile.Label.Text != label)
        {
            tile.Label.Text = label;
            AutomationProperties.SetName(tile.Button, label);
        }
    }

    private void RefreshFavorites()
    {
        var pinned = _favorites.Commands;
        if (ReferenceEquals(_renderedFavorites, pinned)) return;
        _renderedFavorites = pinned;
        var panel = _panels[0];
        panel.Children.Clear();
        foreach (var tiles in _tiles.Values) tiles.RemoveAll(tile => tile.InFavorites);

        var remaining = pinned.ToHashSet(StringComparer.Ordinal);
        var groups = Categories.Skip(1)
            .Select(category => new Group(category.Name,
                category.Groups.SelectMany(group => group.Commands).Where(remaining.Remove).ToArray()))
            .Where(group => group.Commands.Length > 0)
            .ToArray();
        for (var index = 0; index < groups.Length; index++)
            panel.Children.Add(CreateGroup(groups[index], index + 1 < groups.Length, inFavorites: true));
        if (groups.Length == 0)
            panel.Children.Add(new TextBlock { Text = "Right-click a ribbon command to add it to Favorites.",
                TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(5, 9) });
    }

    private Border CreateGroup(Group group, bool divider, bool inFavorites = false)
    {
        var buttons = new WrapPanel { ItemSpacing = 2, LineSpacing = 3, ItemsAlignment = WrapPanelItemsAlignment.Center };
        foreach (var command in group.Commands)
        {
            var description = Description(command);
            var button = Ui.Button(command, () => _execute(command), description);
            button.VerticalAlignment = VerticalAlignment.Stretch;
            button.Tag = command;
            button.Classes.Add(ShellStyle.RibbonToolClass);
            var label = new TextBlock
            {
                Text = command, FontFamily = LadderSurface.OperandTypeface.FontFamily, FontSize = 12,
                TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap
            };
            label[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("SystemControlForegroundBaseHighBrush");
            button.Content = new StackPanel
            {
                Spacing = 2,
                Children = { InstructionRibbonIcons.Create(command), label }
            };
            ToolTip.SetShowOnDisabled(button, true);
            AutomationProperties.SetName(button, command);
            if (!_tiles.TryGetValue(command, out var tiles)) _tiles.Add(command, tiles = []);
            var tile = new Tile(button, label, inFavorites);
            tiles.Add(tile);
            if (_states.TryGetValue(command, out var state)) ApplyState(tile, state);
            buttons.Children.Add(new Border { Child = button, Background = Brushes.Transparent, ContextMenu = FavoriteMenu(command) });
        }

        var section = ShellStyle.RibbonBand(buttons, new Thickness(5, 0), new Thickness(0, 0, divider ? 1 : 0, 0));
        AutomationProperties.SetName(section, group.Name);
        return section;
    }

    private ContextMenu FavoriteMenu(string command)
    {
        var action = new MenuItem();
        var menu = new ContextMenu { ItemsSource = Ui.ContextMenuItems([action]) };
        menu.Opening += (_, _) => action.Header = _favorites.Commands.Contains(command) ? "Remove from Favorites" : "Add to Favorites";
        action.Click += (_, _) =>
        {
            menu.Close();
            if (_favorites.SetFavorite(command, !_favorites.Commands.Contains(command)) is { } error) _status(error);
        };
        return menu;
    }

    private static string Description(string command) => command switch
    {
        AddRung => "Insert a rung at the selected left-rail cursor",
        DeleteRung => "Delete the selected rung",
        AddBranch => "Insert a branch at the selected wire or wrap the selected instructions",
        InsertPath => "Insert a parallel path at the selected gap",
        ExtendPath => "Add a parallel path below the last path",
        DeletePath => "Remove the selected branch path and its contents",
        _ => Catalog.Instruction(command)!.Description
    };
}
