using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed class ArduinoSetupDialog : Window
{
    private readonly ToolchainManager _tools;
    private readonly string? _target;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Button _recheck;
    private readonly TextBlock _status = Wrapped("Detecting Arduino tools…");
    private readonly StackPanel _environment = new();
    private readonly StackPanel _platforms = new();
    private readonly Expander _advanced = new() { Header = "Advanced Configuration", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly CheckBox _custom = new() { Content = "Use a custom Arduino CLI" };
    private readonly TextBox _executable = ShellStyle.PortField("Path to arduino-cli");
    private readonly TextBox _config = ShellStyle.PortField("CLI default (optional)");
    private readonly StackPanel _paths = new();
    private readonly TextBlock _error = Wrapped("");
    private readonly Button _apply;

    internal ArduinoSetupDialog(MainWindow host, string? fqbn)
    {
        _tools = host.Toolchains;
        _target = fqbn;
        Title = ArduinoTargets.SetupTitle;
        Width = 570;
        Height = 430;
        MinWidth = 400;
        MinHeight = 290;
        ShowInTaskbar = false;
        RequestedThemeVariant = host.RequestedThemeVariant;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShellStyle.Apply(this);

        _recheck = Ui.Button("Recheck", async () => await RefreshAsync(recheck: true),
            "Detect Arduino tools and installed platforms again.");
        var status = Ui.Grid("Auto,*");
        status.ColumnSpacing = 6;
        status.Place(ShellStyle.StatusDot(_status), 0);
        status.Place(_status, 1);
        var environment = SettingsLayout.Group(SettingsLayout.Row(status), _environment);
        var platforms = SettingsLayout.Card("Installed Platforms", SettingsLayout.Group(_platforms));
        platforms.Bind(IsVisibleProperty, _platforms.GetObservable(IsVisibleProperty));

        _apply = Ui.Button("Apply", async () => await RefreshAsync(apply: true));
        ShellStyle.PrimaryAction(_apply);
        ConfigureAdvanced();
        var close = Ui.Button("Close", Close);
        close.IsCancel = true;
        close.HorizontalAlignment = HorizontalAlignment.Right;
        var body = new StackPanel
        {
            Margin = new Thickness(10), Spacing = 9,
            Children = { SettingsLayout.Card("Arduino Environment", environment, _recheck), platforms, _advanced }
        };
        var layout = Ui.Grid("*", "*,Auto");
        layout.Place(new ScrollViewer { Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }, 0);
        layout.Place(ShellStyle.Section(close, new Thickness(12, 8), new Thickness(0, 1, 0, 0)), 0, 1);
        Content = layout;
        Opened += async (_, _) =>
        {
            await RefreshAsync();
            if (!_lifetime.IsCancellationRequested && FocusManager?.GetFocusedElement() is null) _recheck.Focus();
        };
        Closed += (_, _) =>
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
        };
    }

    private void ConfigureAdvanced()
    {
        var settings = _tools.Current.Settings;
        _custom.IsChecked = settings.Executable is not null;
        _executable.Text = settings.Executable;
        _config.Text = settings.ConfigFile;
        _paths.Children.Add(PathRow("Executable", _executable));
        _paths.Children.Add(PathRow("Configuration", _config));
        var hint = Wrapped("Apply checks the selected CLI and saves the setting for all projects on this computer.");
        ShellStyle.Muted(hint);
        ShellStyle.ShowControllerMode(_error, SimulatorMode.Fault);
        _advanced.Content = new StackPanel
        {
            Spacing = 5,
            Children = { _custom, _paths, _error, SettingsLayout.Columns(hint, _apply, "*,Auto", 300) }
        };
        ShellStyle.Disclosure(_advanced);
        _advanced.SizeChanged += (_, args) =>
        {
            if (_advanced.IsExpanded && args.NewSize.Height > args.PreviousSize.Height)
                Dispatcher.UIThread.Post(() => _advanced.BringIntoView(), DispatcherPriority.Loaded);
        };
        _custom.IsCheckedChanged += (_, _) => UpdateDraft();
        _executable.TextChanged += (_, _) => UpdateDraft();
        _config.TextChanged += (_, _) => UpdateDraft();
        UpdateDraft();
    }

    private Control PathRow(string label, TextBox path)
    {
        path.TextWrapping = TextWrapping.Wrap;
        path.MaxLines = 5;
        var browse = Ui.Button("Browse…", async () =>
        {
            try
            {
                var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = path == _executable ? "Choose Arduino CLI" : "Choose an Arduino CLI configuration"
                });
                if (files.FirstOrDefault()?.TryGetLocalPath() is not { } selected) return;
                if (path == _executable && selected != path.Text) _config.Text = "";
                path.Text = selected;
                path.Focus();
            }
            catch (Exception error) { ShowError(error.Message); }
        });
        AutomationProperties.SetName(path, $"Arduino CLI {label.ToLowerInvariant()}");
        AutomationProperties.SetName(browse, $"Browse for Arduino CLI {label.ToLowerInvariant()}");
        return SettingsLayout.Row(SettingsLayout.Field(label, SettingsLayout.Columns(path, browse, "*,Auto", 210)));
    }

    private ToolchainSettings Draft => _custom.IsChecked == true
        ? new(_executable.Text?.Trim() ?? "", string.IsNullOrWhiteSpace(_config.Text) ? null : _config.Text.Trim())
        : new();

    private void UpdateDraft()
    {
        _paths.IsVisible = _custom.IsChecked == true;
        _error.IsVisible = false;
        _apply.IsEnabled = Draft != _tools.Current.Settings;
    }

    private void ShowError(string message)
    {
        _error.Text = message;
        _error.IsVisible = true;
        _error.BringIntoView();
    }

    // Recheck always refreshes the saved configuration. A typed path runs only
    // on explicit Apply, and a failed override leaves the working session intact.
    private async Task RefreshAsync(bool recheck = false, bool apply = false)
    {
        var token = _lifetime.Token;
        var settings = apply ? Draft : _tools.Current.Settings;
        if (apply && settings.ValidationError() is { } invalid)
        {
            ShowError(invalid);
            return;
        }
        var session = apply ? _tools.Preview(settings) : _tools.Current;
        if (recheck) session.Reset();
        _recheck.IsEnabled = _advanced.IsEnabled = false;
        try
        {
            if (apply) _apply.Content = "Checking…";
            else
            {
                _platforms.IsVisible = false;
                _environment.Children.Clear();
                Status("Detecting Arduino tools…");
            }
            var inventory = await session.DiscoverAsync(token);
            if (token.IsCancellationRequested) return;
            if (apply)
            {
                if (settings.Executable is not null && inventory.Installations.Count == 0)
                {
                    ShowError(inventory.Error ?? "Check the path to Arduino CLI.");
                    return;
                }
                _tools.Save(session);
                UpdateDraft();
                _advanced.IsExpanded = false;
            }
            ShowInstallation(inventory);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (apply) ShowError(error.Message);
            else Status(error.Message, SimulatorMode.Fault);
        }
        finally
        {
            _apply.Content = "Apply";
            _recheck.IsEnabled = _advanced.IsEnabled = true;
        }
    }

    private void ShowInstallation(ToolchainDiscovery inventory)
    {
        _environment.Children.Clear();
        _platforms.Children.Clear();
        var target = _target is null ? null : _tools.Current.GetStatus(_target);
        var cli = inventory.ForSetup(target);
        _platforms.IsVisible = cli is not null;
        if (cli is null)
        {
            var manual = _tools.Current.Settings.Executable is not null;
            var missing = inventory.Error == ArduinoCliProvider.NoCli;
            Status(manual ? "Custom Arduino CLI unavailable" : missing ? "Arduino CLI was not found" : "Arduino CLI unavailable",
                SimulatorMode.Stop);
            var guide = new StackPanel { Spacing = 5 };
            if (!missing && inventory.Error is { } message)
                guide.Children.Add(Wrapped(message));
            guide.Children.Add(Wrapped(manual
                ? "Check the paths in Advanced Configuration or clear the custom setting to resume automatic detection."
                : "Install Arduino IDE 2 to build and download programs to hardware. You can use the simulator without Arduino software."));
            if (!manual) guide.Children.Add(QuickStartWindow.ArduinoIdeLink("Get Arduino IDE"));
            _environment.Children.Add(SettingsLayout.Row(guide, divider: true));
            return;
        }

        Status(cli.Source switch
        {
            "Manual" => "Using a custom Arduino CLI",
            "Arduino IDE 2" => "Arduino IDE 2 detected",
            _ => $"Arduino CLI detected · {cli.Source}"
        }, SimulatorMode.Run);
        _environment.Children.Add(SettingsLayout.Row(SettingsLayout.Field("Arduino CLI", Wrapped(cli.Version)), divider: true));
        var location = new SelectableTextBlock { Text = cli.Executable, TextWrapping = TextWrapping.Wrap };
        _environment.Children.Add(SettingsLayout.Row(SettingsLayout.Field("Location", location), divider: true));
        foreach (var core in cli.Cores)
        {
            var name = Wrapped(ArduinoTargets.PackageName(core.Id));
            ToolTip.SetTip(name, core.Id);
            _platforms.Children.Add(SettingsLayout.Row(SettingsLayout.Columns(name, Ui.Text(core.Version), "*,Auto", 250),
                divider: _platforms.Children.Count > 0));
        }
        if (cli.Cores.Count == 0 || target is { Ready: false })
        {
            var help = _target is null ? "Install a platform in Arduino IDE’s Boards Manager, then choose Recheck."
                : cli.Boards.Any(board => board.Fqbn == ArduinoCliToolchain.BaseId(_target))
                    ? target?.Error ?? "Check the board options and choose Build to try again."
                    : $"Install {ArduinoTargets.PackageName(_target)} in Arduino IDE’s Boards Manager, then choose Recheck.";
            var warning = Wrapped(help);
            ShellStyle.ShowControllerMode(warning, SimulatorMode.Stop);
            _platforms.Children.Add(SettingsLayout.Row(warning, divider: cli.Cores.Count > 0));
        }
    }

    private void Status(string text, SimulatorMode? mode = null)
    {
        _status.Text = text;
        ShellStyle.ShowControllerMode(_status, mode);
    }

    private static TextBlock Wrapped(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
}
