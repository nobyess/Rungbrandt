using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace LadderEditor;

internal static class DownloadConfirmationDialog
{
    private enum Choice { Cancel, Download, Diagnostics }

    internal static async Task<bool> ConfirmAsync(MainWindow host, Window owner, string message, bool hasWarnings,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return false;
        var dialog = new Window
        {
            Title = "Download to controller?", Width = 450, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            RequestedThemeVariant = owner.RequestedThemeVariant
        };
        ShellStyle.Apply(dialog);

        var prompt = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
        var content = new StackPanel { Spacing = 12, Children = { new ScrollViewer { Content = prompt, MaxHeight = 290 } } };
        if (hasWarnings)
        {
            var link = new HyperlinkButton
            {
                Content = "here", Padding = new Thickness(0), MinHeight = 0, MinWidth = 0,
                VerticalAlignment = VerticalAlignment.Center
            };
            ShellStyle.LinkColor(link);
            AutomationProperties.SetName(link, "View project diagnostics");
            link.Click += (_, _) => dialog.Close(Choice.Diagnostics);
            var warning = Ui.Row(Ui.Text("Warnings exist. Click"), link, Ui.Text("to view diagnostics."));
            warning.Spacing = 4;
            warning.HorizontalAlignment = HorizontalAlignment.Center;
            content.Children.Add(warning);
        }

        var cancel = Ui.Button("Cancel", () => dialog.Close(Choice.Cancel));
        cancel.IsCancel = cancel.IsDefault = true;
        var download = Ui.Button("Download", () => dialog.Close(Choice.Download));
        ShellStyle.PrimaryAction(download);
        var actions = Ui.Row(download, cancel);
        actions.HorizontalAlignment = HorizontalAlignment.Center;
        content.Children.Add(actions);
        dialog.Content = ShellStyle.Section(content, new Thickness(18), new Thickness(0));
        dialog.Opened += (_, _) => cancel.Focus();

        var closed = false;
        dialog.Closed += (_, _) => closed = true;
        using var registration = cancellationToken.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (!closed) dialog.Close(Choice.Cancel);
        }));
        var choice = await dialog.ShowDialog<Choice>(owner);
        if (cancellationToken.IsCancellationRequested) return false;
        if (choice == Choice.Diagnostics) host.OpenPage(new(PageKind.Diagnostics));
        return choice == Choice.Download;
    }
}
