using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed class TargetPickerDialog : Window
{
    internal sealed record Selection(string Name, ControllerTarget? Board);

    // Only a project profile can create a target. The simulator has a profile with a null board.
    private sealed record Entry(string Name, string? Fqbn, BuildBoardDefinition? Profile,
        string Status, string Hint, ToolchainInstallation? Installation = null)
    {
        internal string BoardId => Fqbn is null ? "—" : ArduinoCliToolchain.BaseId(Fqbn);
        internal BoardSearch Search { get; } = new(Name, Fqbn, Profile?.Target);
        internal bool IsHeading => Status.Length == 0;
        internal bool IsOtherBoard => Profile is null || Profile.Target is not null && Fqbn is null;
        internal string Group => Profile is null ? "Discovered" : Profile.Target is null ? "" :
            Fqbn is null ? "Planned" : ArduinoCliToolchain.UsesEsp32Core(Fqbn)
                ? $"Espressif {BoardProfiles.Find(Profile.Target)?.Chip}" : "Arduino AVR";
        internal string? MatchedModel { get; init; }
    }

    private readonly ToolchainSession _session;
    private readonly HashSet<string> _names;
    private const string SearchLabel = "Search boards, brands or models";
    private readonly TextBox _search = Ui.Field("", SearchLabel);
    private readonly CheckBox _includeOther = new() { Content = "Include other boards" };
    private readonly BoardPreview _preview = new();
    private readonly TextBlock _count = Ui.Text("");
    private readonly ListBox _boards = new() { Padding = new Thickness(0) };
    private readonly TextBlock _hint = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Expander _details = new()
    {
        Header = "Board details", HorizontalAlignment = HorizontalAlignment.Stretch, IsVisible = false
    };
    private readonly TextBox _name = Ui.Field("", "Use board name");
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly Button _add;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _inspection;
    private Entry[] _catalog = [];
    private bool _filtering;

    internal static Task<Selection?> ShowAsync(MainWindow host, ProjectBuildTarget? selected) =>
        new TargetPickerDialog(host, selected?.Board).ShowDialog<Selection?>(host);

    private TargetPickerDialog(MainWindow host, ControllerTarget? selected)
    {
        _session = host.Toolchains.Current;
        _names = host.Project.BuildTargets.Select(target => target.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Title = "Add Target";
        var screen = host.Screens.ScreenFromWindow(host);
        Width = screen is null ? 920 : Math.Min(920, screen.WorkingArea.Width / screen.Scaling - 24);
        Height = screen is null ? 640 : Math.Min(640, screen.WorkingArea.Height / screen.Scaling - 64);
        MinWidth = 440;
        MinHeight = 340;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        RequestedThemeVariant = host.RequestedThemeVariant;
        ShellStyle.Apply(this);

        AutomationProperties.SetName(_search, SearchLabel);
        ToolTip.SetTip(_includeOther, "Show planned targets and other boards detected by Arduino.");
        _includeOther.IsChecked = selected is not null && ArduinoTargets.Fqbn(selected) is null;
        AutomationProperties.SetName(_boards, "Board catalog");
        ShellStyle.Muted(_count);
        ShellStyle.Muted(_hint);
        ShellStyle.Disclosure(_details);
        ScrollViewer.SetHorizontalScrollBarVisibility(_boards, ScrollBarVisibility.Disabled);
        _boards.ItemTemplate = new FuncDataTemplate<Entry>((entry, _) =>
        {
            if (entry is null) return null;
            if (entry.IsHeading)
            {
                var title = Ui.Text(entry.Name, bold: true);
                title.FontSize = 12;
                ShellStyle.Muted(title);
                return ShellStyle.Section(title, new Thickness(10, 4), new Thickness(0, 0, 0, 1));
            }
            var row = Columns(entry.Name, entry.BoardId, entry.Status);
            ToolTip.SetTip(row, entry.Fqbn is null ? entry.Name : $"{entry.Name} · {entry.Fqbn}");
            AutomationProperties.SetName(row, $"{entry.Name}, {entry.Status}, {entry.BoardId}");
            return row;
        });
        _boards.ContainerPrepared += (_, args) =>
        {
            if (args.Container is not ListBoxItem row) return;
            var heading = _boards.Items[args.Index] is Entry { IsHeading: true };
            row.IsEnabled = row.Focusable = !heading;
            row.Padding = heading ? new Thickness(0) : new Thickness(10, 3);
            row.MinHeight = heading ? 24 : 28;
            row.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        };
        var table = Ui.Grid("*", "Auto,*");
        table.Place(ShellStyle.TableHeader(Columns("Board", "Board ID", "Status")), 0);
        table.Place(_boards, 0, 1);
        var info = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new StackPanel { Spacing = 4, Children = { _hint, _details } }
        };
        var body = Ui.Grid("*", "Auto,*,Auto");
        body.Margin = new Thickness(10);
        body.RowSpacing = 8;
        var filters = Ui.Row(_includeOther, _count);
        filters.Spacing = 14;
        body.Place(SettingsLayout.Columns(_search, filters, "*,Auto", 390), 0);
        var catalog = Ui.Grid("*,Auto");
        catalog.Place(table, 0);
        _preview.Width = 235;
        _preview.Margin = new Thickness(10, 0, 0, 0);
        catalog.Place(_preview, 1);
        body.Place(catalog, 0, 1);
        body.Place(info, 0, 2);
        body.SizeChanged += (_, args) =>
        {
            info.MaxHeight = args.NewSize.Height * .42;
            _preview.IsVisible = args.NewSize.Width >= 760 && _boards.SelectedItem is Entry;
            _search.PlaceholderText = args.NewSize.Width >= 480 ? SearchLabel : "Search boards";
        };

        var cancel = Ui.Button("Cancel", () => Close());
        cancel.IsCancel = true;
        _add = Ui.Button("Add", Add);
        _add.IsDefault = true;
        ShellStyle.PrimaryAction(_add);
        var actions = Ui.Row(cancel, _add);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var footer = new StackPanel
        {
            Spacing = 8, Children = { SettingsLayout.Field("Name (optional)", _name), _error, actions }
        };
        ShellStyle.ShowControllerMode(_error, SimulatorMode.Fault);
        var layout = Ui.Grid("*", "*,Auto");
        layout.Place(ShellStyle.Workspace(body), 0);
        layout.Place(ShellStyle.Section(footer, new Thickness(12, 8), new Thickness(0, 1, 0, 0)), 0, 1);
        Content = layout;

        _search.TextChanged += (_, _) => FilterBoards();
        _includeOther.IsCheckedChanged += (_, _) => FilterBoards((_boards.SelectedItem as Entry)?.Profile);
        _search.KeyDown += (_, args) =>
        {
            if (args.Key is not (Key.Up or Key.Down) || _boards.ItemCount == 0) return;
            var step = args.Key == Key.Down ? 1 : -1;
            var next = _boards.SelectedIndex + step;
            if (next >= 0 && next < _boards.ItemCount && _boards.Items[next] is Entry { IsHeading: true }) next += step;
            if (next >= 0 && next < _boards.ItemCount) _boards.SelectedIndex = next;
            _boards.ScrollIntoView(_boards.SelectedIndex);
            args.Handled = true;
        };
        _boards.SelectionChanged += (_, _) => { if (!_filtering) UpdateSelection(); };
        _details.Expanding += async (_, _) => await InspectAsync();
        _details.Collapsing += (_, _) => _inspection?.Cancel();
        _name.TextChanged += (_, _) => _error.IsVisible = false;
        Opened += async (_, _) =>
        {
            _search.Focus();
            await LoadBoardsAsync(selected);
        };
        Closed += (_, _) =>
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
        };
    }

    private static Grid Columns(string board, string id, string status)
    {
        var row = Ui.Grid("*,1.2*,114");
        row.ColumnSpacing = 8;
        var name = Ui.Text(board);
        var boardId = Ui.Text(id);
        row.Place(name, 0);
        row.Place(boardId, 1);
        row.Place(Ui.Text(status), 2);
        row.SizeChanged += (_, args) =>
        {
            // At compact widths the ID stays searchable and available in the tooltip.
            boardId.IsVisible = args.NewSize.Width >= 550;
            Grid.SetColumnSpan(name, boardId.IsVisible ? 1 : 2);
        };
        return row;
    }

    private async Task LoadBoardsAsync(ControllerTarget? selected)
    {
        // Leave shared discovery running if this dialog closes. Built-ins work immediately, even offline.
        var catalog = _session.DiscoverAsync();
        var initial = BuildCenter.Boards.FirstOrDefault(board => board.Target == ArduinoTargets.Family(selected));
        if (!catalog.IsCompleted) Populate(null, initial);
        var token = _lifetime.Token;
        try
        {
            var result = await catalog.WaitAsync(token);
            if (!token.IsCancellationRequested)
                Populate(result, (_boards.SelectedItem as Entry)?.Profile ?? initial);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void Populate(ToolchainDiscovery? inventory, BuildBoardDefinition? preferred)
    {
        var installed = (inventory?.Installations ?? [])
            .SelectMany(cli => cli.Boards.Select(board => (Board: board, Installation: cli)))
            .DistinctBy(item => item.Board.Fqbn)
            .ToDictionary(item => item.Board.Fqbn);
        var builtIn = BuildCenter.Boards.Where(board => board.Target == ArduinoTargets.Family(board.Target))
            .Select(Profile).OrderBy(entry => entry.Profile!.Target is null ? 0 : entry.Fqbn is null ? 3 :
                ArduinoCliToolchain.UsesEsp32Core(entry.Fqbn) ? 2 : 1);
        // Keep a shared recipe available to every layout, including the two Mega designs.
        var mapped = ArduinoTargets.MappedIds.ToHashSet();
        var discovered = installed.Values.Where(item => !mapped.Contains(item.Board.Fqbn))
            .OrderBy(item => item.Board.Name, StringComparer.OrdinalIgnoreCase)
            .Select(item => new Entry(item.Board.Name, item.Board.Fqbn, null, "Discovered",
                "Arduino recognizes this board. A Rungbrandt profile is required to add it as a target.", item.Installation));
        _catalog = [.. builtIn, .. discovered];
        FilterBoards(preferred);

        Entry Profile(BuildBoardDefinition profile)
        {
            if (profile.Target is null)
                return new(profile.Name, null, profile, "Built-in", "The simulator runs in Rungbrandt without Arduino software.");
            if (ArduinoTargets.Fqbn(profile.Target) is not { } fqbn)
                return new(profile.Name, null, profile, "Planned", "You can add this target for planning. Build and download are unavailable.");
            var hint = ArduinoTargets.Hint(profile.Target);
            string Describe(string statusText) => hint.Length == 0 ? statusText : $"{hint}\n{statusText}";
            if (inventory is null)
                return new(profile.Name, fqbn, profile, "Checking…", Describe("Checking installed Arduino packages…"));
            installed.TryGetValue(ArduinoCliToolchain.BaseId(fqbn), out var match);
            var status = _session.GetStatus(fqbn);
            var package = ArduinoTargets.PackageName(fqbn);
            if (status is { Ready: true })
                return new(profile.Name, fqbn, profile, "Supported", Describe($"{package} {status.PackageVersion} · {status.Installation!.Source}"),
                    status.Installation);
            var setup = inventory.Installations.Count == 0 ? "Open Edit → Arduino Setup for installation help."
                : match.Board is null ? $"Install {package} in the Arduino IDE Boards Manager before building."
                : "Check the board package in Edit → Arduino Setup before building.";
            return new(profile.Name, fqbn, profile, "Setup required", Describe($"You can add this target now. {setup}"), match.Installation);
        }
    }

    private void FilterBoards(BuildBoardDefinition? preferred = null)
    {
        var terms = BoardSearch.Terms(_search.Text);
        var rows = new List<Entry>();
        var group = "";
        var count = 0;
        Entry? selected = null;
        foreach (var entry in _catalog)
        {
            if (_includeOther.IsChecked != true && entry.IsOtherBoard) continue;
            if (!entry.Search.Matches(terms, out var model)) continue;
            if (group != entry.Group)
            {
                group = entry.Group;
                rows.Add(new(group, null, null, "", ""));
            }
            var row = model is null ? entry : entry with { MatchedModel = model };
            if (selected is null || preferred is not null && row.Profile == preferred) selected = row;
            rows.Add(row);
            count++;
        }
        _filtering = true;
        _boards.ItemsSource = rows;
        _boards.SelectedItem = selected;
        _filtering = false;
        _count.Text = count == 1 ? "1 result" : $"{count:N0} results";
        if (selected is not null) _boards.ScrollIntoView(_boards.SelectedIndex <= 1 ? 0 : _boards.SelectedIndex);
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        _inspection?.Cancel();
        _details.IsExpanded = false;
        var entry = _boards.SelectedItem as Entry;
        _details.IsVisible = entry?.Installation is not null;
        _hint.Text = entry?.MatchedModel is { } model ? $"{model} · {entry.Hint}" :
            entry?.Hint ?? (_includeOther.IsChecked == true ? "No matching boards." :
                "No matching boards. Select Include other boards to search the full catalog.");
        _preview.IsVisible = Bounds.Width >= 780 && entry is not null;
        if (entry is not null)
            _preview.Update(entry.Name, entry.Status, entry.Profile?.Target, entry.Profile is { Target: null });
        _add.IsEnabled = _name.IsEnabled = entry?.Profile is not null;
        _error.IsVisible = false;
    }

    private async Task InspectAsync()
    {
        if (_boards.SelectedItem is not Entry { Installation: { } installation, Fqbn: { } fqbn }) return;
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _inspection = probe;
        var text = new TextBlock { Text = "Checking board properties…", TextWrapping = TextWrapping.Wrap };
        _details.Content = text;
        try
        {
            var details = await _session.GetBoardDetailsAsync(installation, fqbn, probe.Token);
            if (probe.IsCancellationRequested) return;
            var labels = new List<string> { details.Name, details.Fqbn, details.Version };
            if (details.Maintainer is { } maintainer) labels.Add(maintainer);
            if (details.Architecture is { } architecture) labels.Add(architecture);
            if (details.Mcu is { } mcu) labels.Add(mcu);
            if (long.TryParse(details.CpuFrequency, out var hz)) labels.Add($"{hz / 1_000_000d:0.###} MHz");
            if (details.MaximumFlashBytes is int flash) labels.Add($"{flash:N0} bytes flash");
            if (details.MaximumRamBytes is int ram) labels.Add($"{ram:N0} bytes RAM");
            text.Text = string.Join(Environment.NewLine, details.Options.Prepend(string.Join(" · ", labels)));
        }
        catch (OperationCanceledException) when (probe.IsCancellationRequested) { }
        catch (Exception error) { if (!probe.IsCancellationRequested) text.Text = error.Message; }
        finally { if (_inspection == probe) _inspection = null; }
    }

    private void Add()
    {
        if (_boards.SelectedItem is not Entry { Profile: { } profile }) return;
        var label = _name.Text?.Trim();
        if (string.IsNullOrEmpty(label))
            label = _names.Contains(profile.Name) ? Ui.UniqueName(profile.Name + " ", _names) : profile.Name;
        if (_names.Contains(label))
        {
            _error.Text = "Choose a name that is unique in this project.";
            _error.IsVisible = true;
            _name.Focus();
            return;
        }
        Close(new Selection(label, profile.Target));
    }
}
