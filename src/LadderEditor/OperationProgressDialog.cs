using System.Collections.Concurrent;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace LadderEditor;

internal enum OperationProgressResult { Canceled, Failed, Completed, Accepted }

internal sealed class OperationProgress(Window window, CancellationToken cancellationToken) : IProgress<string>
{
    private Task? _stopDecision;
    private bool _stopRequested;

    public Window Window { get; } = window;
    public string? SuccessNextStep { get; set; }
    internal ConcurrentQueue<string> Lines { get; } = new();
    internal bool StopRequested => Volatile.Read(ref _stopRequested) || cancellationToken.IsCancellationRequested;

    public void Report(string message) => Lines.Enqueue(message);

    public async Task CheckpointAsync()
    {
        while (Volatile.Read(ref _stopDecision) is { } decision) await decision.ConfigureAwait(false);
        if (StopRequested) throw new OperationCanceledException();
    }

    internal void SetDecision(Task? decision) => Volatile.Write(ref _stopDecision, decision);
    internal void RequestStop() => Volatile.Write(ref _stopRequested, true);
}

internal static class OperationProgressDialog
{
    public static Task<OperationProgressResult> BuildAsync(Window owner, string targetName,
        Func<OperationProgress, Task<string?>> build, CancellationToken cancellationToken = default, bool offerDownload = true) =>
        ShowAsync(owner, targetName, build, isBuild: true, cancellationToken, offerDownload);

    public static Task<OperationProgressResult> DownloadAsync(Window owner, string targetName,
        Func<OperationProgress, Task<string?>> download, CancellationToken cancellationToken = default) =>
        ShowAsync(owner, targetName, download, isBuild: false, cancellationToken);

    private static async Task<OperationProgressResult> ShowAsync(Window owner, string targetName,
        Func<OperationProgress, Task<string?>> run, bool isBuild, CancellationToken cancellationToken, bool offerDownload = false)
    {
        if (cancellationToken.IsCancellationRequested) return OperationProgressResult.Canceled;

        var name = isBuild ? "Build" : "Download";
        var action = isBuild ? "building" : "downloading";
        var dialog = new Window
        {
            Title = name, Width = 720, Height = 450, MinWidth = 420, MinHeight = 250,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            RequestedThemeVariant = owner.RequestedThemeVariant
        };
        ShellStyle.Apply(dialog);

        var header = new TextBlock
        {
            Text = $"{(isBuild ? "Building" : "Downloading to")} {targetName}…", FontSize = 15,
            FontWeight = FontWeight.SemiBold, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap
        };
        var output = new TextBox
        {
            IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            FontFamily = LadderSurface.OperandTypeface.FontFamily
        };
        ScrollViewer.SetVerticalScrollBarVisibility(output, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(output, ScrollBarVisibility.Disabled);
        AutomationProperties.SetName(output, $"{name} output");

        var finished = false;
        var result = OperationProgressResult.Canceled;
        var progress = new OperationProgress(dialog, cancellationToken);
        Window? confirm = null;
        TaskCompletionSource? stopDecision = null;
        var accept = Ui.Button(offerDownload ? "Download" : "OK", () =>
        {
            result = OperationProgressResult.Accepted;
            dialog.Close();
        });
        accept.IsVisible = false;
        accept.MinWidth = 68;
        accept.HorizontalContentAlignment = HorizontalAlignment.Center;
        ShellStyle.PrimaryAction(accept);
        var cancel = new Button
        {
            Content = "Cancel", IsDefault = true, IsCancel = true, MinWidth = 68,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        cancel.Click += (_, _) =>
        {
            if (finished) dialog.Close();
            else RequestStopConfirmation();
        };
        var actions = Ui.Row(accept, cancel);
        actions.HorizontalAlignment = HorizontalAlignment.Center;

        var content = Ui.Grid("*", "Auto,*,Auto");
        content.RowSpacing = 8;
        content.Place(header, 0);
        content.Place(output, 0, 1);
        content.Place(actions, 0, 2);
        dialog.Content = ShellStyle.Section(content, new Thickness(12), new Thickness(0));
        dialog.Opened += (_, _) => cancel.Focus();
        dialog.Closing += (_, args) =>
        {
            if (finished) return;
            args.Cancel = true;
            RequestStopConfirmation();
        };

        var transcript = new StringBuilder();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        timer.Tick += (_, _) => Flush();
        using var registration = cancellationToken.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (confirm?.IsVisible == true) confirm.Close(false);
            if (!dialog.IsVisible) return;
            if (finished)
            {
                result = OperationProgressResult.Canceled;
                dialog.Close();
            }
            else ShowStopping();
        }));
        var dismissed = dialog.ShowDialog(owner);
        timer.Start();

        string? failure = null;
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            await progress.CheckpointAsync();
            failure = await run(progress);
        }
        catch (OperationCanceledException) when (progress.StopRequested) { }
        catch (Exception exception) { failure = exception.Message; }

        // Hold completion at the same boundary as other steps while the confirmation is open.
        try { await progress.CheckpointAsync(); }
        catch (OperationCanceledException) when (progress.StopRequested) { }
        timer.Stop();
        if (failure is not null) progress.Report(failure);
        finished = true;
        if (progress.StopRequested)
        {
            dialog.Close();
        }
        else
        {
            var succeeded = failure is null;
            var nextStep = progress.SuccessNextStep ?? (isBuild, offerDownload) switch
            {
                (true, true) => "Click Download to review and confirm the transfer.",
                (true, false) => "Click OK to return to Program & Deploy.",
                _ => "Click OK to connect and monitor."
            };
            Flush(succeeded ? $"{name} successful. {nextStep}" : $"{name} failed.");
            result = succeeded ? OperationProgressResult.Completed : OperationProgressResult.Failed;
            header.Text = succeeded ? $"{name} complete for {targetName}" : $"{name} failed for {targetName}";
            accept.IsVisible = succeeded;
            cancel.IsVisible = offerDownload || !succeeded;
            cancel.Content = succeeded ? "Cancel" : "Close";
            if (cancel.IsVisible) cancel.Focus();
            else
            {
                accept.IsDefault = true;
                accept.Focus();
            }
        }

        await dismissed;
        return result;

        void RequestStopConfirmation()
        {
            if (finished || progress.StopRequested || stopDecision is not null) return;
            // Queue the nested window outside the Closing event, but pause the next step now.
            var decision = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            stopDecision = decision;
            progress.SetDecision(decision.Task);
            Dispatcher.UIThread.Post(async () => await ConfirmStopAsync(decision));
        }

        async Task ConfirmStopAsync(TaskCompletionSource decision)
        {
            try
            {
                if (progress.StopRequested) return;
                var prompt = new Window
                {
                    Title = $"Cancel {name.ToLowerInvariant()}?", Width = 410, CanResize = false,
                    SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    ShowInTaskbar = false, RequestedThemeVariant = dialog.RequestedThemeVariant
                };
                confirm = prompt;
                ShellStyle.Apply(prompt);
                var keepGoing = Ui.Button($"Keep {action}", () => prompt.Close(false));
                keepGoing.IsCancel = keepGoing.IsDefault = true;
                var stop = Ui.Button("Stop after this step", () => prompt.Close(true));
                ShellStyle.PrimaryAction(stop);
                var message = "The current step will finish, then the window will close.";
                if (!isBuild) message += " Changes already sent to the controller will stay in place.";
                prompt.Content = ShellStyle.Confirmation(message, 235, stop, keepGoing);
                prompt.Opened += (_, _) => keepGoing.Focus();
                if (await prompt.ShowDialog<bool>(dialog))
                {
                    progress.RequestStop();
                    ShowStopping();
                }
            }
            finally
            {
                confirm = null;
                stopDecision = null;
                progress.SetDecision(null);
                decision.SetResult();
            }
        }

        void ShowStopping()
        {
            header.Text = "Stopping after the current step…";
            cancel.IsEnabled = false;
        }

        void Flush(string? summary = null)
        {
            var previousLength = transcript.Length;
            while (progress.Lines.TryDequeue(out var line)) transcript.AppendLine(line);
            if (summary is null && transcript.Length == previousLength) return;

            var scroll = output.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            var following = output.SelectionStart == output.SelectionEnd && (scroll is null ||
                scroll.Offset.Y + scroll.Viewport.Height >= scroll.Extent.Height - 2);
            var text = transcript.ToString();
            if (summary is not null)
            {
                text = text.TrimEnd();
                text = text.Length == 0 ? summary : $"{text}{Environment.NewLine}{Environment.NewLine}{summary}";
            }
            output.Text = text;
            if (following && scroll is not null)
                Dispatcher.UIThread.Post(scroll.ScrollToEnd, DispatcherPriority.Background);
        }
    }
}
