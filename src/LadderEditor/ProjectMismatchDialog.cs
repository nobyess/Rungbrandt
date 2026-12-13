using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace LadderEditor;

internal enum ProjectMismatchChoice { Cancel, Upload, Download }
internal sealed record ProjectMismatchOptions(string Description, string? UploadRestriction, string? DownloadRestriction);

internal static class ProjectMismatchDialog
{
    public static async Task<ProjectMismatchChoice> ShowAsync(Window owner, string title, Func<ProjectMismatchOptions> options,
        Func<Window, Task<string?>>? upload, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return ProjectMismatchChoice.Cancel;

        var dialog = new Window
        {
            Title = title, Width = 520, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            RequestedThemeVariant = owner.RequestedThemeVariant
        };
        ShellStyle.Apply(dialog);
        var description = WrappedText();
        description.TextAlignment = TextAlignment.Center;
        var error = WrappedText();
        error.FontWeight = FontWeight.SemiBold;
        error.IsVisible = false;
        var progress = new StackPanel
        {
            Spacing = 5, IsVisible = false,
            Children = { Ui.Text("Uploading project…"), new ProgressBar { IsIndeterminate = true } }
        };
        var uploadButton = new Button { IsVisible = upload is not null };
        ShellStyle.Command(uploadButton, "Upload", ShellIcon.Upload);
        var downloadButton = Ui.Button("Download", () => dialog.Close(ProjectMismatchChoice.Download));
        ShellStyle.Command(downloadButton, "Download", ShellIcon.Download);
        var cancel = Ui.Button("Cancel", () => dialog.Close(ProjectMismatchChoice.Cancel));
        cancel.IsCancel = true;
        cancel.IsDefault = true;
        var actions = Ui.Row(uploadButton, downloadButton, cancel);
        actions.HorizontalAlignment = HorizontalAlignment.Center;

        var busy = false;
        var finishing = false;
        var closed = false;
        dialog.Closing += (_, args) => args.Cancel = busy && !finishing;
        dialog.Closed += (_, _) => closed = true;
        dialog.Opened += (_, _) => cancel.Focus();
        if (upload is not null) uploadButton.Click += async (_, _) => await UploadAsync(upload);

        dialog.Content = ShellStyle.Section(new StackPanel
        {
            Spacing = 10,
            Children = { new ScrollViewer { Content = description, MaxHeight = 300 }, error, progress, actions }
        }, new Thickness(18), new Thickness(0));
        RefreshOptions();
        using var registration = cancellationToken.Register(() => Dispatcher.UIThread.Post(() => Finish(ProjectMismatchChoice.Cancel)));
        return await dialog.ShowDialog<ProjectMismatchChoice>(owner);

        async Task UploadAsync(Func<Window, Task<string?>> transfer)
        {
            if (!uploadButton.IsEnabled || busy || closed || cancellationToken.IsCancellationRequested) return;
            busy = true;
            uploadButton.IsEnabled = downloadButton.IsEnabled = cancel.IsEnabled = false;
            error.IsVisible = false;
            progress.IsVisible = true;
            try
            {
                var failure = await transfer(dialog);
                if (closed) return;
                if (cancellationToken.IsCancellationRequested) Finish(ProjectMismatchChoice.Cancel);
                else if (failure is null) Finish(ProjectMismatchChoice.Upload);
                else ShowError(failure);
            }
            catch (Exception exception)
            {
                if (closed) return;
                if (cancellationToken.IsCancellationRequested) Finish(ProjectMismatchChoice.Cancel);
                else ShowError(exception.Message);
            }
            finally
            {
                busy = false;
                if (!closed)
                {
                    progress.IsVisible = false;
                    RefreshOptions();
                }
            }
        }

        void Finish(ProjectMismatchChoice choice)
        {
            if (closed) return;
            finishing = true;
            try { dialog.Close(choice); }
            finally { finishing = false; }
        }

        void ShowError(string message)
        {
            error.Text = message;
            error.IsVisible = true;
        }

        void RefreshOptions()
        {
            var current = options();
            description.Text = current.Description;
            SetAvailability(uploadButton, current.UploadRestriction);
            SetAvailability(downloadButton, current.DownloadRestriction);
            cancel.IsEnabled = true;
        }
    }

    private static void SetAvailability(Button button, string? restriction)
    {
        button.IsEnabled = restriction is null;
        ToolTip.SetShowOnDisabled(button, true);
        ToolTip.SetTip(button, restriction);
        AutomationProperties.SetHelpText(button, restriction);
    }

    private static TextBlock WrappedText() => new() { TextWrapping = TextWrapping.Wrap };
}
