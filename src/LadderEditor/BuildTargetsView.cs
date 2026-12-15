using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed class BuildTargetsView : UserControl, IProjectView
{
    private readonly MainWindow _host;
    private readonly ListBox _list = new() { Padding = new Thickness(0) };
    private readonly TextBlock _empty = new()
    {
        Text = "Add a target to use the simulator or choose a board.",
        Margin = new Thickness(10),
        TextWrapping = TextWrapping.Wrap,
        IsHitTestVisible = false
    };
    private readonly Button _open;
    private readonly Button _remove;
    private readonly Border _actions;
    private Guid? _selected;
    private bool _refreshing;

    internal Button HeaderAction { get; }

    public BuildTargetsView(MainWindow host)
    {
        _host = host;
        HeaderAction = Ui.Button("+ Target", async () => await AddTargetAsync());
        AutomationProperties.SetName(HeaderAction, "Add target");
        AutomationProperties.SetName(_list, "Build targets");
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        _open = Ui.Button("Open Target", OpenTarget);
        _open.HorizontalAlignment = HorizontalAlignment.Left;
        ShellStyle.Command(_open, "Open Target", ShellIcon.Controller);
        _remove = ShellStyle.DeleteButton("Remove Target…", "Remove the selected target and its I/O mapping from the project",
            async () => await RemoveTargetAsync());
        _actions = ShellStyle.EditBar(_open, _remove);
        var body = Ui.Grid("*", "Auto,*,Auto");
        body.Place(ShellStyle.TableHeader(Columns(Ui.Text("Target"), Ui.Text("Platform"), Ui.Text("Environment"))), 0);
        body.Place(new Panel { Children = { _list, _empty } }, 0, 1);
        body.Place(_actions, 0, 2);
        Content = ShellStyle.Workspace(body);

        _list.SelectionChanged += (_, _) =>
        {
            if (_refreshing) return;
            _selected = (_list.SelectedItem as ListBoxItem)?.Tag as Guid?;
            UpdateButtons();
        };
        _list.DoubleTapped += (_, args) =>
        {
            if (args.Source is Visual source && source.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { Tag: Guid id } &&
                _selected == id) OpenTarget();
        };
        _list.KeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter || !_open.IsEnabled) return;
            OpenTarget();
            args.Handled = true;
        };
        Refresh();
    }

    public void Refresh()
    {
        var project = _host.Project;
        var items = project.BuildTargets.Select(TargetRow).ToArray();
        _refreshing = true;
        _list.ItemsSource = items;
        _list.SelectedItem = items.FirstOrDefault(item => (Guid)item.Tag! == _selected) ??
            items.FirstOrDefault(item => (Guid)item.Tag! == project.ActiveBuildTargetId) ?? items.FirstOrDefault();
        _selected = (_list.SelectedItem as ListBoxItem)?.Tag as Guid?;
        _refreshing = false;
        _empty.IsVisible = items.Length == 0;
        RefreshActions();
    }

    private bool CanManageTargets => _host.CanEditIoConfiguration && !_host.IsBuildingTarget;
    private bool CanOpenTarget => _selected.HasValue && (_selected == _host.Project.ActiveBuildTargetId || CanManageTargets);

    internal void RefreshActions()
    {
        foreach (var item in _list.Items.OfType<ListBoxItem>())
            if (item.Tag is Guid id) _host.UpdateTargetAvailability(item, id);
        if (_list.SelectedItem is ListBoxItem { IsEnabled: false })
            _list.SelectedItem = _list.Items.OfType<ListBoxItem>().FirstOrDefault(item => item.IsEnabled);
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        HeaderAction.IsEnabled = CanManageTargets;
        _actions.IsVisible = _selected.HasValue;
        _remove.IsEnabled = CanManageTargets && _selected.HasValue;
        _open.IsEnabled = CanOpenTarget;
    }

    private void OpenTarget()
    {
        if (CanOpenTarget && _selected is Guid id) _host.OpenBuildTarget(id);
    }

    private static ListBoxItem TargetRow(ProjectBuildTarget target)
    {
        var board = BuildCenter.Boards.FirstOrDefault(profile => profile.Target == target.Board)?.Name ??
            target.Board?.ProfileId ?? "Simulator";
        var environment = target.System != BuildCenter.DefaultSystem(target.Board) ? BuildCenter.SystemName(target.System)
            : target.Board is null ? "Built-in"
            : ArduinoTargets.Fqbn(target.Board) is not null ? ArduinoTargets.EnvironmentName : "Planned";
        var icon = target.Board is null ? ShellIcon.Simulator : ShellIcon.Controller;
        var row = new ListBoxItem
        {
            Content = Columns(ShellStyle.SidebarLabel(Ui.Text(target.Name, true), icon), Ui.Text(board), Ui.Text(environment)),
            Tag = target.Id,
            Padding = new Thickness(10, 3),
            MinHeight = 28,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(row, $"{target.Name}, {board}, {environment}");
        return row;
    }

    private static Grid Columns(Control target, Control platform, Control environment)
    {
        var grid = Ui.Grid("1.2*,1.15*,*");
        grid.ColumnSpacing = 8;
        grid.Place(target, 0);
        grid.Place(platform, 1);
        grid.Place(environment, 2);
        return grid;
    }

    private async Task AddTargetAsync()
    {
        if (!CanManageTargets) return;
        var project = _host.Project;
        var revision = project.Revision;
        var selected = project.BuildTargets.FirstOrDefault(target => target.Id == _selected) ?? BuildCenter.ActiveTarget(project);
        if (await TargetPickerDialog.ShowAsync(_host, selected) is not { } result || !CanManageTargets ||
            !ReferenceEquals(_host.Project, project) || project.Revision != revision) return;
        _host.EditBuildTargets(() =>
        {
            var target = BuildCenter.AddTarget(project, result.Name, BuildCenter.DefaultSystem(result.Board), result.Board);
            _selected = target.Id;
        }, $"Added {result.Name}.");
    }

    private async Task RemoveTargetAsync()
    {
        var project = _host.Project;
        if (!CanManageTargets || project.BuildTargets.FirstOrDefault(target => target.Id == _selected) is not { } target) return;
        var revision = project.Revision;
        var dialog = Dialog("Remove Target");
        var cancel = Cancel(dialog);
        cancel.IsDefault = true;
        var actions = Ui.Row(cancel, ShellStyle.DeleteButton("Remove", "Remove this target from the project", () => dialog.Close(true)));
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        dialog.Content = DialogBody(WrappedText($"Remove {target.Name} and its I/O mapping from the project?"), actions);
        if (!await dialog.ShowDialog<bool>(_host) || !CanManageTargets || !ReferenceEquals(_host.Project, project) ||
            project.Revision != revision) return;
        _host.EditBuildTargets(() => BuildCenter.RemoveTarget(project, target.Id), $"Removed {target.Name}.");
    }

    private Window Dialog(string title)
    {
        var dialog = new Window
        {
            Title = title, Width = 430, CanResize = false, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            RequestedThemeVariant = _host.RequestedThemeVariant
        };
        ShellStyle.Apply(dialog);
        return dialog;
    }

    private static Border DialogBody(params Control[] children)
    {
        var body = new StackPanel { Spacing = 10 };
        body.Children.AddRange(children);
        return ShellStyle.Section(body, new Thickness(16), new Thickness(0));
    }

    private static Button Cancel(Window dialog)
    {
        var button = Ui.Button("Cancel", () => dialog.Close());
        button.IsCancel = true;
        return button;
    }

    private static TextBlock WrappedText(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
}
