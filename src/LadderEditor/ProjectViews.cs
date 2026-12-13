using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed class ProjectView : UserControl, IProjectView
{
    private readonly MainWindow _host;
    private readonly TextBox _name = Ui.Field("", "Enter a project name");
    private readonly TextBox _description = new()
    {
        AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinLines = 5, MaxLines = 5,
        VerticalContentAlignment = VerticalAlignment.Top,
        PlaceholderText = "Add a project description"
    };
    private readonly ComboBox _arithmetic = new()
    {
        ItemsSource = new[] { "Legacy (truncate)", "Nearest even" },
        HorizontalAlignment = HorizontalAlignment.Stretch
    };
    private readonly TextBlock _example = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _nameError = Ui.Text("Enter a project name.");
    private readonly Button _revert;
    private readonly Button _apply;
    private (string Name, string? Description, ArithmeticVersion Arithmetic)? _committed;

    internal Control HeaderAction { get; }

    public ProjectView(MainWindow host)
    {
        _host = host;
        AutomationProperties.SetName(_name, "Project name");
        AutomationProperties.SetName(_arithmetic, "Arithmetic version");
        _description.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        ShellStyle.ShowControllerMode(_nameError, SimulatorMode.Fault);
        _revert = Ui.Button("Revert", Revert, "Discard unapplied project changes");
        _apply = Ui.Button("Apply", Apply);
        ShellStyle.PrimaryAction(_apply);
        HeaderAction = Ui.Row(_revert, _apply);

        var nameField = new StackPanel { Spacing = 4, Children = { _name, _nameError } };
        var details = SettingsLayout.Group(
            SettingsLayout.Row(SettingsLayout.Field("Project name", nameField)),
            SettingsLayout.Row(SettingsLayout.Field("Description", _description, VerticalAlignment.Top), divider: true));
        AutomationProperties.SetName(_description, "Project description");
        var note = new TextBlock
        {
            Text = "Changing this version can affect existing rungs on all build targets.",
            TextWrapping = TextWrapping.Wrap
        };
        ShellStyle.Muted(note);
        var version = new StackPanel { Spacing = 5, Children = { _arithmetic, _example } };
        var arithmetic = SettingsLayout.Group(
            SettingsLayout.Row(SettingsLayout.Field("Version", version, VerticalAlignment.Top)),
            SettingsLayout.Row(note, divider: true));
        var form = new StackPanel
        {
            Spacing = 9,
            Children =
            {
                SettingsLayout.Card("Project Details", details),
                SettingsLayout.Card("Arithmetic", arithmetic)
            }
        };
        ShellStyle.BuildPageColumn(form);
        Content = ShellStyle.Workspace(new ScrollViewer
        {
            Content = form, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        });
        _name.TextChanged += (_, _) => RefreshEditingState();
        _description.TextChanged += (_, _) => RefreshEditingState();
        _arithmetic.SelectionChanged += (_, _) => RefreshEditingState();
        Refresh();
    }

    private string NameDraft => _name.Text?.Trim() ?? "";
    private string? DescriptionDraft => string.IsNullOrWhiteSpace(_description.Text) ? null : _description.Text;
    private ArithmeticVersion ArithmeticDraft => _arithmetic.SelectedIndex == 1 ? ArithmeticVersion.NearestEven : ArithmeticVersion.Legacy;

    public void Refresh()
    {
        var project = _host.Project;
        if (_committed != (project.Name, project.Description, project.Arithmetic)) Revert();
        else RefreshEditingState();
    }

    private void Revert()
    {
        var project = _host.Project;
        _committed = (project.Name, project.Description, project.Arithmetic);
        _name.Text = project.Name;
        _description.Text = project.Description ?? "";
        _arithmetic.SelectedIndex = project.Arithmetic == ArithmeticVersion.NearestEven ? 1 : 0;
        RefreshEditingState();
    }

    internal void RefreshEditingState()
    {
        var editable = !_host.OnlineEditingLocked;
        var name = NameDraft;
        _name.IsReadOnly = _description.IsReadOnly = !editable;
        _arithmetic.IsEnabled = editable;
        _example.Text = ArithmeticDraft == ArithmeticVersion.NearestEven
            ? "Rounds ties to even. For a DINT, 7 ÷ 2.0 gives 4."
            : "Truncates toward zero. For a DINT, 7 ÷ 2.0 gives 3.";
        _nameError.IsVisible = name.Length == 0;
        var changed = _committed != (name, DescriptionDraft, ArithmeticDraft);
        _revert.IsEnabled = changed;
        _apply.IsEnabled = editable && changed && name.Length > 0;
    }

    private void Apply()
    {
        var name = NameDraft;
        var description = DescriptionDraft;
        var arithmetic = ArithmeticDraft;
        if (name.Length == 0 || _host.OnlineEditingLocked) return;
        _host.Edit(() =>
        {
            _host.Project.Name = name;
            _host.Project.Description = description;
            _host.Project.Arithmetic = arithmetic;
        }, "Project changes applied. Save the project to keep them.");
    }
}

internal sealed class RoutinesView : UserControl, IProjectView
{
    private readonly MainWindow _host;
    private readonly ListBox _list = new();
    private readonly Border _details;
    private readonly TextBox _name = Ui.Field("", "Routine name");
    private readonly Button _rename;
    private readonly Button _up;
    private readonly Button _down;
    private readonly Button _remove;
    private Guid _selected;
    private bool _refreshing;

    internal Button HeaderAction { get; }

    public RoutinesView(MainWindow host)
    {
        _host = host;
        HeaderAction = Ui.Button("+ Routine", Add);
        var layout = Ui.Grid("*", "*,Auto");
        layout.Place(_list, 0);
        _name.Width = 138;
        AutomationProperties.SetName(_name, "Routine name");
        _rename = Ui.Button("Rename", () =>
        {
            if (Selected is { } routine)
                _host.Edit(() => routine.Name = _name.Text?.Trim() ?? "", "Renamed routine", tree: true);
        });
        ShellStyle.Command(_rename, "Rename", ShellIcon.Edit);
        _up = ShellStyle.IconButton(ShellIcon.MoveUp, "Move Up", () => Move(-1));
        _down = ShellStyle.IconButton(ShellIcon.MoveDown, "Move Down", () => Move(1));
        var open = Ui.Button("Open Ladder", () => _host.OpenPage(new(PageKind.Ladder, _selected)));
        ShellStyle.Command(open, "Open Ladder", ShellIcon.Routine);
        _remove = ShellStyle.DeleteButton("Delete", "Delete the selected routine", () =>
        {
            var routines = _host.Project.Routines;
            if (routines.Count > 1 && Selected is { } routine)
                _host.Edit(() => routines.Remove(routine), $"Deleted {routine.Name}", tree: true);
        });
        var actions = new WrapPanel
        {
            ItemSpacing = 6, LineSpacing = 5, Children = { _name, _rename, Ui.Row(_up, _down), open }
        };
        _details = ShellStyle.EditBar(actions, _remove);
        layout.Place(_details, 0, 1);
        Content = layout;
        _list.SelectionChanged += (_, _) =>
        {
            if (_refreshing) return;
            _selected = (_list.SelectedItem as ListBoxItem)?.Tag is Guid id ? id : Guid.Empty;
            ShowDetails();
        };
        _list.DoubleTapped += (_, _) => { if (_selected != Guid.Empty) _host.OpenPage(new(PageKind.Ladder, _selected)); };
        Refresh();
    }

    public void Refresh()
    {
        _refreshing = true;
        var items = _host.Project.Routines.Select((routine, index) => new ListBoxItem
        {
            Content = Ui.Row(Ui.Text($"{index + 1:00}"), Ui.Text(routine.Name, true),
                Ui.Text(routine.Rungs.Count == 1 ? "· 1 rung" : $"· {routine.Rungs.Count} rungs")),
            Tag = routine.Id, Padding = new Thickness(10, 3), MinHeight = 26
        }).ToList();
        _list.ItemsSource = items;
        _list.SelectedItem = items.Find(item => (Guid)item.Tag! == _selected) ?? items.FirstOrDefault();
        _selected = (_list.SelectedItem as ListBoxItem)?.Tag is Guid selected ? selected : Guid.Empty;
        _refreshing = false;
        ShowDetails();
    }

    private Routine? Selected => _host.Project.Routines.Find(routine => routine.Id == _selected);

    private void ShowDetails()
    {
        var selected = Selected;
        _details.IsVisible = selected is not null;
        _name.Text = selected?.Name;
        RefreshEditingState();
    }

    internal void RefreshEditingState()
    {
        var editable = !_host.OnlineEditingLocked;
        var index = _list.SelectedIndex;
        var count = _host.Project.Routines.Count;
        HeaderAction.IsEnabled = editable;
        _name.IsReadOnly = !editable;
        _rename.IsEnabled = editable && index >= 0;
        _up.IsEnabled = editable && index > 0;
        _down.IsEnabled = editable && index >= 0 && index < count - 1;
        _remove.IsEnabled = editable && index >= 0 && count > 1;
        const string locked = "Disconnect to edit routines.";
        ToolTip.SetTip(_up, !editable ? locked : index == 0 ? "This routine is already first." : "Move Up");
        ToolTip.SetTip(_down, !editable ? locked : index == count - 1 ? "This routine is already last." : "Move Down");
        ToolTip.SetTip(_remove, !editable ? locked : count == 1 ? "A project needs at least one routine." : "Delete the selected routine");
    }

    private void Move(int step)
    {
        var routines = _host.Project.Routines;
        var index = routines.FindIndex(routine => routine.Id == _selected);
        var other = index + step;
        if (index < 0 || other < 0 || other >= routines.Count) return;
        _host.Edit(() => (routines[index], routines[other]) = (routines[other], routines[index]), "Changed routine execution order", tree: true);
    }

    private void Add()
    {
        if (_host.OnlineEditingLocked) return;
        var routines = _host.Project.Routines;
        var name = Ui.UniqueName("Routine", routines.Select(routine => routine.Name));
        var added = new Routine { Name = name, Rungs = [new Rung()] };
        _host.Edit(() => { routines.Add(added); _selected = added.Id; }, $"Added {name}", tree: true);
        _host.OpenPage(new(PageKind.Ladder, added.Id));
    }
}

internal sealed class ModulesView : UserControl
{
    public ModulesView()
    {
        var emptyState = Ui.Text("Modules are not supported at this time");
        emptyState.Margin = new Thickness(12);
        emptyState.TextAlignment = TextAlignment.Center;
        ShellStyle.Muted(emptyState);
        Content = emptyState;
    }
}

internal sealed class DiagnosticsView : UserControl, IProjectView
{
    private static readonly Thickness RowPadding = new(10, 4);
    private readonly MainWindow _host;
    private readonly StackPanel _rows = new();
    private readonly TextBlock _empty = Ui.Text("No diagnostics.");

    public DiagnosticsView(MainWindow host)
    {
        _host = host;
        var layout = Ui.Grid("*", "Auto,*");
        layout.Place(ShellStyle.TableHeader(Columns(Ui.Text("Level"), Ui.Text("Location"), Ui.Text("Message"))), 0);
        layout.Place(new ScrollViewer { Content = _rows }, 0, 1);
        _empty.Margin = new Thickness(10);
        _empty.VerticalAlignment = VerticalAlignment.Top;
        ShellStyle.Muted(_empty);
        layout.Place(_empty, 0, 1);
        Content = layout;
        Refresh();
    }

    public void Refresh()
    {
        _rows.Children.Clear();
        foreach (var diagnostic in _host.ProjectDiagnostics.OrderBy(item => item.Level != DiagnosticLevel.Warning))
            _rows.Children.Add(DiagnosticRow(diagnostic));
        _empty.IsVisible = _rows.Children.Count == 0;
    }

    private Control DiagnosticRow(Diagnostic diagnostic)
    {
        var location = Location(diagnostic);
        var level = Ui.Text(diagnostic.Level.ToString(), bold: true);
        var source = Ui.Text(location ?? "");
        if (location is not null) ToolTip.SetTip(source, location);
        var message = Ui.Text(diagnostic.Message);
        message.TextWrapping = TextWrapping.Wrap;
        message.TextTrimming = TextTrimming.None;
        var cells = Columns(level, source, message);
        if (location is null) return new Border { Child = cells, Padding = RowPadding, MinHeight = 25 };

        var button = Ui.Button("", () => _host.ShowDiagnostic(diagnostic));
        button.Classes.Add(ShellStyle.InlineActionClass);
        button.Content = cells;
        button.Padding = RowPadding;
        button.BorderThickness = new Thickness(0);
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetName(button, $"{diagnostic.Level}, {location}, {diagnostic.Message}");
        return button;
    }

    private string? Location(Diagnostic diagnostic)
    {
        if (diagnostic is { Routine: { } routine, Rung: { } rung })
        {
            var index = routine.Rungs.IndexOf(rung);
            if (index >= 0) return $"{routine.Name} · Rung {index + 1:000}";
        }
        return diagnostic.TargetId is Guid targetId
            ? _host.Project.BuildTargets.FirstOrDefault(target => target.Id == targetId)?.Name
            : null;
    }

    private static Grid Columns(Control level, Control location, Control message)
    {
        var grid = Ui.Grid("70,*,3*");
        grid.ColumnSpacing = 8;
        grid.ColumnDefinitions[1].MaxWidth = 220;
        grid.Place(level, 0);
        grid.Place(location, 1);
        grid.Place(message, 2);
        return grid;
    }
}
