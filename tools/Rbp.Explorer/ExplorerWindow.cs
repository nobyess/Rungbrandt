using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using LadderEditor;
using Rbp.Client;

namespace Rbp.Explorer;

internal enum LinkType { Simulator, Serial, StandardTcp }

public sealed class ExplorerWindow : Window
{
    private readonly ComboBox _transport = new()
    {
        ItemsSource = new[] { "Simulator", "USB serial", "Standard TCP" }, SelectedIndex = 0, Width = 134
    };
    private readonly ComboBox _port = new() { PlaceholderText = "Choose port", Width = 142 };
    private readonly TextBox _local = ShellStyle.PortField(readOnly: true);
    private readonly TextBox _host = ShellStyle.PortField("IP or host name");
    private readonly TextBox _tcpPort = ShellStyle.PortField("Port");
    private readonly StackPanel _address;
    private readonly TextBlock _role = Ui.Text("");
    private RbpTcpEndpoint? _tcp;
    private readonly Button _connect;
    private readonly Button _refresh;
    private readonly TextBlock _link = Ui.Text("", bold: true);
    private readonly TextBlock _message = Ui.Text("");
    private readonly DiagnosticsPanel _details = new();
    private readonly TagTable _tags = new();
    private readonly DispatcherTimer _refreshValues = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private CancellationTokenSource? _stop;
    private bool _online;
    private LinkType Link => (LinkType)_transport.SelectedIndex;
    private const int LocalPort = 47633;
    private const string TcpNotice = "No encryption or authentication. Use only on an isolated network.";

    public ExplorerWindow()
    {
        Title = "RBP Explorer";
        Width = 985;
        Height = 660;
        MinWidth = 795;
        MinHeight = 430;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        using var icon = typeof(ExplorerWindow).Assembly.GetManifestResourceStream("Rbp.Explorer.ico")!;
        Icon = new WindowIcon(icon);
        ShellStyle.Apply(this);
        _connect = Ui.Button("", Toggle);
        _connect.MinWidth = 112;
        _connect.HorizontalContentAlignment = HorizontalAlignment.Center;
        _refresh = ShellStyle.IconButton(ShellIcon.Refresh, "Refresh USB ports", RefreshPorts);
        _transport.SelectionChanged += (_, _) => EndpointChanged();
        _port.SelectionChanged += (_, _) => UpdateControls();
        _local.Text = $"127.0.0.1:{LocalPort}";
        _local.Width = 142;
        _host.Width = 148;
        _tcpPort.Width = 58;
        _tcpPort.Text = RbpTcpEndpoint.DefaultPort.ToString(CultureInfo.InvariantCulture);
        _address = Ui.Row(_host, Ui.Text(":"), _tcpPort);
        _address.Spacing = 4;
        _host.TextChanging += (_, _) => TcpChanged();
        _tcpPort.TextChanging += (_, _) => TcpChanged();
        _address.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || _stop != null || !_connect.IsEnabled) return;
            e.Handled = true;
            Toggle();
        };
        AutomationProperties.SetName(_host, "Controller IP address or host name");
        AutomationProperties.SetName(_tcpPort, "Standard TCP port");
        ToolTip.SetTip(_host, "Controller IP address or host name");
        ToolTip.SetTip(_tcpPort, $"RBP port (default {RbpTcpEndpoint.DefaultPort})");
        AutomationProperties.SetName(_local, "Simulator endpoint");
        AutomationProperties.SetName(_transport, "Connection type");
        AutomationProperties.SetName(_port, "RBP serial port");
        ToolTip.SetTip(_port, "115200 baud · 8 data bits · no parity · 1 stop bit");

        var toolbar = Ui.Grid("Auto,Auto,Auto,*,Auto,Auto");
        toolbar.ColumnSpacing = 8;
        toolbar.Place(ShellStyle.SidebarLabel(Ui.Text("RBP Explorer", bold: true), ShellIcon.Explorer), 0);
        _transport.Margin = new Thickness(12, 0, 0, 0);
        toolbar.Place(_transport, 1);
        toolbar.Place(new Grid { Children = { _port, _local, _address } }, 2);
        var commands = Ui.Row(_refresh, _connect);
        toolbar.Place(commands, 3);
        toolbar.Place(Ui.Row(ShellStyle.StatusDot(_link), _link), 4);
        var theme = ShellStyle.IconButton(ShellIcon.Theme, "Switch light and dark theme", () =>
            RequestedThemeVariant = ActualThemeVariant == ThemeVariant.Dark ? ThemeVariant.Light : ThemeVariant.Dark);
        theme.Margin = new Thickness(6, 0, 0, 0);
        toolbar.Place(theme, 5);

        var workspace = Ui.Grid("*,246");
        workspace.Place(_tags, 0);
        workspace.Place(_details, 1);
        var footer = Ui.Grid("*,Auto");
        footer.ColumnSpacing = 12;
        _message.TextTrimming = TextTrimming.None;
        _message.TextWrapping = TextWrapping.Wrap;
        _message.MaxLines = 3;
        footer.Place(_message, 0);
        footer.Place(_role, 1);
        var page = Ui.Grid("*", "Auto,*,Auto");
        page.Place(ShellStyle.Band(toolbar, new Thickness(12, 9), new Thickness(0, 0, 0, 1)), 0);
        page.Place(workspace, 0, 1);
        page.Place(ShellStyle.Band(footer, new Thickness(12, 8), new Thickness(0, 1, 0, 0)), 0, 2);
        Content = page;
        _refreshValues.Tick += (_, _) => _tags.RefreshValues();
        Closed += (_, _) =>
        {
            _stop?.Cancel();
            _refreshValues.Stop();
        };
        EndpointChanged();
    }

    private void EndpointChanged()
    {
        var tcp = Link == LinkType.StandardTcp;
        _address.IsVisible = tcp;
        _local.IsVisible = Link == LinkType.Simulator;
        _port.IsVisible = _refresh.IsVisible = Link == LinkType.Serial;
        _role.Text = tcp ? "RBP 1.0  ·  Read-only  ·  Unencrypted" : "RBP 1.0  ·  Read-only";
        ShellStyle.ShowStatus(_role, false, tcp, false);
        ToolTip.SetTip(_role, tcp ? TcpNotice : null);
        _details.Reset();
        _tags.Reset(Link);
        ShowLink("Disconnected");
        if (tcp) TcpChanged();
        else if (Link == LinkType.Serial) RefreshPorts();
        else Message("The simulator shares tags only with applications on this PC.");
        UpdateControls();
    }

    private void TcpChanged()
    {
        if (Link != LinkType.StandardTcp || _stop != null) return;
        _tcp = null;
        string host = _host.Text?.Trim() ?? "";
        if (!ushort.TryParse(_tcpPort.Text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port == 0)
            Message("Enter a TCP port from 1 to 65535.", error: true);
        else
        {
            try
            {
                if (host.Length != 0) _tcp = new RbpTcpEndpoint(host, port);
                Message(TcpNotice);
            }
            catch (ArgumentException)
            {
                Message("Enter the controller IP address or host name. Enter the port separately.", error: true);
            }
        }
        UpdateControls();
    }

    private void RefreshPorts()
    {
        var last = _port.SelectedItem as string;
        try
        {
            var ports = Connection.SerialPorts();
            _port.ItemsSource = ports;
            _port.SelectedItem = ports.FirstOrDefault(p => p == last);
            Message(ports.Length == 0 ? "No serial ports found. Plug in your board and refresh the port list."
                : "Choose the USB port for your RBP controller. Connecting can restart the board.");
        }
        catch (Exception e)
        {
            _port.ItemsSource = null;
            Message($"Could not list serial ports. {e.Message}", error: true);
        }
        UpdateControls();
    }

    private void UpdateControls()
    {
        bool idle = _stop == null;
        _refresh.IsEnabled = _transport.IsEnabled = _port.IsEnabled = _address.IsEnabled = idle;
        _connect.IsEnabled = idle ? Link switch
        {
            LinkType.Serial => _port.SelectedItem != null,
            LinkType.StandardTcp => _tcp != null,
            _ => true
        } : !_stop!.IsCancellationRequested;
        ShellStyle.Command(_connect, idle ? "Connect" : _online ? "Disconnect" : "Cancel",
            idle ? ShellIcon.Connect : ShellIcon.Disconnect);
        ShellStyle.PrimaryAction(_connect, idle);
    }

    private void Toggle()
    {
        if (_stop != null)
        {
            _stop.Cancel();
            UpdateControls();
        }
        else if (_connect.IsEnabled) _ = WatchAsync();
    }

    private async Task WatchAsync()
    {
        using var stop = _stop = new CancellationTokenSource();
        var endpoint = Link switch
        {
            LinkType.StandardTcp => _tcp!.Host.Contains(':') ? $"[{_tcp.Host.Trim('[', ']')}]:{_tcp.Port}" : $"{_tcp.Host}:{_tcp.Port}",
            LinkType.Serial => (string)_port.SelectedItem!,
            _ => _local.Text!
        };
        _tags.Reset(Link);
        _tags.Empty("Discovering tags…", $"Waiting for {endpoint} to identify its project and tag directory.");
        _details.Reset();
        _refreshValues.Start();
        ShowLink("Connecting…", waiting: true);
        Message($"Opening {endpoint}…");
        UpdateControls();
        try
        {
            var updates = Link switch
            {
                LinkType.StandardTcp => RbpMonitor.WatchAsync(_tcp!, stop.Token),
                LinkType.Serial => RbpMonitor.WatchAsync(endpoint, stop.Token),
                _ => RbpMonitor.WatchAsync(LocalPort, stop.Token)
            };
            await foreach (var update in updates)
            {
                stop.Token.ThrowIfCancellationRequested();
                if (update.OfflineReason is { } reason)
                {
                    _online = false;
                    _tags.Stale();
                    _details.Offline();
                    ShowLink("Reconnecting…", waiting: true);
                    Message($"Values are stale. Retrying {endpoint}…", detail: reason);
                    UpdateControls();
                }
                else if (update.Directory is { } directory)
                {
                    _online = true;
                    _tags.Publish(directory);
                    ShowLink("Connected");
                    Message($"{endpoint}  ·  {directory.Length:N0} published {(directory.Length == 1 ? "tag" : "tags")}" +
                        $"  ·  Up to {update.Peer!.Batch} per read");
                    UpdateControls();
                }
                _details.Apply(update);
                if (update.Batch is { } batch) _tags.Accept(batch);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception e)
        {
            if (e is RbpMonitorException monitor) _details.Counters(monitor.Metrics);
            ShowLink("Disconnected", error: true);
            if (Link == LinkType.Simulator && e.InnerException is System.Net.Sockets.SocketException)
                Message("Cannot reach the simulator. Go online and choose Start sharing, then connect again.", true, e.Message);
            else if (Link == LinkType.StandardTcp && e.InnerException is System.Net.Sockets.SocketException or TimeoutException)
                Message($"Cannot reach {endpoint}. Check the address, port and Standard TCP setting.", true, e.Message);
            else Message($"{endpoint}  ·  {e.Message}", error: true);
            _tags.ShowHelp(Link);
        }
        finally
        {
            _refreshValues.Stop();
            _online = false;
            _stop = null;
            _tags.Stale();
            _details.Offline();
            if (stop.IsCancellationRequested)
            {
                ShowLink("Disconnected");
                Message("Disconnected. Connect again to refresh the directory and values.");
                _tags.ShowHelp(Link);
            }
            UpdateControls();
        }
    }

    private void ShowLink(string text, bool waiting = false, bool error = false)
    {
        _link.Text = text;
        ShellStyle.ShowStatus(_link, _online && !error, waiting, error);
    }

    private void Message(string text, bool error = false, string? detail = null)
    {
        _message.Text = text;
        ToolTip.SetTip(_message, detail ?? text);
        ShellStyle.ShowStatus(_message, false, false, error);
    }
}
