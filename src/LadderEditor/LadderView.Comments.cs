using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed partial class LadderView
{
    private async Task OpenRungCommentAsync(Rung rung)
    {
        if (!IsCurrentPath(rung, rung.Body)) return;

        ClosePicker();
        CloseValueEditor();
        var project = Document;
        var revision = project.Revision;
        var existing = rung.Comment;
        var number = Routine.Rungs.IndexOf(rung) + 1;
        var editable = _host.CanEditRung(_routineId, rung.Id);
        var input = new TextBox
        {
            Text = existing, PlaceholderText = "Enter a rung comment", AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap, IsReadOnly = !editable, MinHeight = 130
        };
        AutomationProperties.SetName(input, "Rung comment");
        ScrollViewer.SetVerticalScrollBarVisibility(input, ScrollBarVisibility.Auto);

        var dialog = new Window
        {
            Title = $"Rung {number:000} Comment", Width = 480, Height = 244, MinWidth = 320, MinHeight = 240,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            RequestedThemeVariant = _host.RequestedThemeVariant
        };
        ShellStyle.Apply(dialog);

        var cancel = Ui.Button(editable ? "Cancel" : "Close", () => dialog.Close());
        cancel.IsCancel = true;
        var actions = Ui.Row(cancel);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        if (editable)
        {
            var apply = Ui.Button("Apply", () => dialog.Close(input.Text ?? ""));
            ShellStyle.PrimaryAction(apply);
            actions.Children.Add(apply);
        }
        var content = Ui.Grid(rows: "*,Auto");
        content.RowSpacing = 10;
        content.Place(input, 0);
        content.Place(actions, 0, 1);
        dialog.Content = ShellStyle.Section(content, new Thickness(12), new Thickness(0));
        dialog.Opened += (_, _) =>
        {
            input.Focus();
            input.CaretIndex = input.Text?.Length ?? 0;
        };

        if (await dialog.ShowDialog<string?>(_host) is not { } result) return;
        var comment = string.IsNullOrWhiteSpace(result) ? "" : result.ReplaceLineEndings("\n");
        if (comment == (existing?.ReplaceLineEndings("\n") ?? "")) return;
        if (!ReferenceEquals(Document, project) || project.Revision != revision || rung.Comment != existing ||
            !IsCurrentPath(rung, rung.Body) || !_host.CanEditRung(_routineId, rung.Id))
        {
            _host.Status("The rung changed. Reopen the comment to edit it.");
            return;
        }

        _host.EditRung(_routineId, rung.Id, () => rung.Comment = comment, "Updated rung comment");
    }
}
