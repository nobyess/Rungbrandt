using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed partial class TagsView
{
    private Window? _valueDialog;
    private TextBlock? _liveValuePreview;

    private const string InitialValueHelp = "Saved in the project and loaded at startup after download. Live changes do not overwrite it.";
    private const string InputValueHelp = "The hardware supplies this input’s value.";
    private const string ManagedValueHelp = "The instruction initializes this value.";

    private static bool HardwareInput(LadderProject project, IoDirection? scope) =>
        scope == IoDirection.Input && BuildCenter.ActiveTarget(project)?.Board is not null;

    private Control InitialCell(Row row)
    {
        if (row.Scalar is null) return Ui.Text("");
        var text = Ui.Text(row.InitialValue ?? "—");
        // Cover the entire cell so clicking its padding never falls through to the live editor.
        var cell = new Border { Child = text, Background = Brushes.Transparent };
        // Hover and double-click use the same explanation for a dash. A physical
        // input gets its own message because its value comes from the board.
        var help = row.InitialValue is not null ? $"{row.InitialValue}\n{InitialValueHelp}" :
            HardwareInput(_host.Project, row.Tag.IoScope) ? InputValueHelp : ManagedValueHelp;
        if (row.InitialValue is null) ShellStyle.Muted(text);
        ToolTip.SetTip(cell, help);
        cell.DoubleTapped += async (_, args) =>
        {
            args.Handled = true;
            if (row.InitialValue is null) _host.Status(help);
            else if (LiveMode) _host.Status("Disconnect to edit the initial value, or right-click to copy the live value.");
            else await EditValueAsync(row);
        };
        return cell;
    }

    private bool CanCopyInitialValue(Row row) =>
        _host.CanCopyLiveValueToProject && _liveContext == (_host.LiveConnection, true) &&
        _liveCells.TryGetValue(row, out var cell) && !string.IsNullOrWhiteSpace(cell.Value) &&
        cell.Value == row.FormatLiveValue(_host.WatchedValue(cell.Reference));

    private bool CanEditValue(Row row) => !SystemTags && row.Scalar is not null && (LiveMode
        ? LiveReady && _host.CanWriteLiveValues && _liveCells.ContainsKey(row) && _host.LiveValueWriteError(_host.Project, row.Reference) is null
        : !_host.OnlineEditingLocked && row.InitialValue is not null);

    private Routine ValueRoutine(LadderProject project) =>
        project.Routines.Find(item => item.Id == _page.RoutineId) ?? project.Routines[0];

    private async Task ToggleBooleanAsync(Row row)
    {
        if (!CanEditValue(row)) return;
        var project = _host.Project;
        var connection = _host.LiveConnection;
        var binding = row.Reference;
        var routine = ValueRoutine(project);
        var label = TagReferences.Display(project, routine, binding);
        if (connection is null)
        {
            if (TimerValues.WriteError(binding.Steps, null, toggle: true) is { } restriction)
            {
                _host.Status(restriction);
                return;
            }
            if (EditSavedBoolean(project, routine, binding, null, $"Toggled the initial value of {label}.") is { } failure) _host.Status(failure);
            return;
        }

        var error = await _host.WriteLiveValueAsync(_page.RoutineId, binding, null, toggle: true);
        if (ReferenceEquals(project, _host.Project) && connection == _host.LiveConnection)
            _host.Status(error ?? $"Toggled live value for {label}.");
    }

    private string? EditSavedBoolean(LadderProject project, Routine routine, OperandBinding binding, bool? value, string message)
    {
        if (BooleanOperandValue.For(project, routine, binding) is not { } boolean) return "This BOOL value is unavailable.";
        if (value is null || boolean.Value != value) _host.Edit(boolean.Toggle, message);
        return null;
    }

    private void RefreshValuePreview(LiveCell cell)
    {
        if (ReferenceEquals(_editingCell, cell) && _liveValuePreview is { } preview)
            preview.Text = cell.Value ?? "—";
    }

    private async Task EditValueAsync(Row row)
    {
        if (_valueDialog is not null || row.Scalar is not { } scalar || !CanEditValue(row)) return;

        var project = _host.Project;
        var projectRevision = project.Revision;
        var connection = _host.LiveConnection;
        var loadedRevision = _host.Simulation?.Revision;
        var live = connection is not null;
        var binding = row.Reference;
        var routine = ValueRoutine(project);
        var label = TagReferences.Display(project, routine, binding);
        var cell = live ? _liveCells[row] : null;
        var editable = cell is null ? row.InitialValue : row.FormatLiveValue(_host.WatchedValue(cell.Reference));
        var input = Ui.Field(editable ?? "", live ? "Enter a value" : "Default");
        var fieldLabel = live ? "New Live Value" : "Initial Value";
        AutomationProperties.SetName(input, fieldLabel);
        if (!live) ToolTip.SetTip(input, InitialValueHelp);
        var current = Ui.Text(cell?.Value ?? "—");
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var dialog = new Window
        {
            Title = live ? "Edit Live Value" : "Edit Initial Value",
            Width = 380, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            RequestedThemeVariant = _host.RequestedThemeVariant
        };
        ShellStyle.Apply(dialog);

        var cancel = Ui.Button("Cancel", () => dialog.Close());
        cancel.IsCancel = true;
        var apply = new Button { Content = live ? "Write" : "Apply", IsDefault = true };
        var toggle = new Button { Content = "Toggle" };
        var actions = Ui.Row();
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        if (live && scalar.Kind == ValueKind.Boolean) actions.Children.Add(toggle);
        actions.Children.AddRange([cancel, apply]);

        var content = new StackPanel { Spacing = 9 };
        content.Children.Add(new TextBlock { Text = label, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        if (live)
        {
            var values = Ui.Grid("*,*");
            values.ColumnSpacing = 8;
            values.Place(Ui.Labeled("Initial Value", Ui.Text(row.InitialValue ?? "—")), 0);
            values.Place(Ui.Labeled("Live Value", current), 1);
            content.Children.Add(values);
        }
        content.Children.AddRange([Ui.Labeled(fieldLabel, input), error, actions]);
        dialog.Content = ShellStyle.Section(content, new Thickness(16), new Thickness(0));
        dialog.Opened += (_, _) => { input.Focus(); input.SelectAll(); };

        var saving = false;
        dialog.Closing += (_, args) => args.Cancel = saving;
        apply.Click += async (_, _) => await SaveAsync(toggleValue: false);
        toggle.Click += async (_, _) => await SaveAsync(toggleValue: true);
        input.KeyDown += async (_, args) =>
        {
            if (args.Key != Key.Enter) return;
            args.Handled = true;
            await SaveAsync(toggleValue: false);
        };

        _valueDialog = dialog;
        _editingCell = cell;
        _liveValuePreview = live ? current : null;
        try
        {
            _host.QueueWatchRefresh();
            await dialog.ShowDialog(_host);
        }
        finally
        {
            _valueDialog = null;
            _editingCell = null;
            _liveValuePreview = null;
            _host.QueueWatchRefresh();
        }

        async Task SaveAsync(bool toggleValue)
        {
            if (saving) return;
            if (!ReferenceEquals(_host.Project, project) || project.Revision != projectRevision ||
                _host.LiveConnection != connection || (live ? !LiveReady || _host.Simulation?.Revision != loadedRevision : _host.OnlineEditingLocked))
            {
                ShowError("The project or connection changed. Reopen this value to edit it.");
                return;
            }

            var value = input.Text?.Trim() ?? "";
            if (!live)
            {
                if (!Catalog.TryNormalizeValue(scalar, value, out var savedValue))
                {
                    ShowError($"Enter a valid {scalar.Name} value.");
                    return;
                }
                if (TimerValues.WriteError(binding.Steps, savedValue ?? "0") is { } restriction)
                {
                    ShowError(restriction);
                    return;
                }
                var message = $"Updated the initial value of {label}.";
                if (row.BitStorage is not null)
                {
                    if (EditSavedBoolean(project, routine, binding, savedValue == "true", message) is { } bitError)
                    {
                        ShowError(bitError);
                        return;
                    }
                }
                else _host.Edit(() => row.Tag.Value.AtPath(row.Steps, create: true)!.Scalar = savedValue, message);
                dialog.Close();
                return;
            }
            if (!toggleValue && value.Length == 0)
            {
                ShowError($"Enter a valid {scalar.Name} value.");
                return;
            }

            saving = true;
            input.IsReadOnly = true;
            apply.IsEnabled = toggle.IsEnabled = cancel.IsEnabled = false;
            error.IsVisible = false;
            string? failure;
            try { failure = await _host.WriteLiveValueAsync(_page.RoutineId, binding, value, toggleValue); }
            finally
            {
                saving = false;
                input.IsReadOnly = false;
                apply.IsEnabled = toggle.IsEnabled = cancel.IsEnabled = true;
            }
            if (failure is not null)
            {
                ShowError(failure);
                return;
            }
            _host.Status($"Wrote live value for {label}.");
            dialog.Close();
        }

        void ShowError(string message)
        {
            error.Text = message;
            error.IsVisible = true;
        }
    }
}
