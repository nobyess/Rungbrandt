using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LadderEditor.Core;

namespace LadderEditor;

internal enum PageKind { Project, Ladder, GlobalTags, PrivateTags, SystemTags, Types, Routines, CrossReference, Diagnostics, BuildCenter, BuildTarget, Modules }
internal readonly record struct Page(PageKind Kind, Guid RoutineId = default, Guid TargetId = default);
internal interface IProjectView { void Refresh(); }

public sealed partial class MainWindow : Window
{
    private const double FrameInset = 8;

    private readonly ListBox _navigation = new()
    {
        Padding = new Thickness(5, 3), BorderThickness = new Thickness(0), Background = Brushes.Transparent
    };
    private readonly Dictionary<Guid, Button> _routineTagButtons = [];
    private readonly Dictionary<Guid, (Border Dot, ListBoxItem Item)> _routineDiagnosticIndicators = [];
    private readonly ContentControl _workspace = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly Dictionary<Page, Control> _pages = [];
    private readonly HashSet<Page> _stalePages = [];
    private BuildCenterView? _buildTargetView;
    private readonly CancellationTokenSource _toolDiscoveryLifetime = new();
    private readonly TextBlock _pageTitle = new()
    {
        FontSize = 16, FontWeight = FontWeight.SemiBold, TextAlignment = TextAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Border _workspaceHeader;
    private readonly Button _backButton;
    private readonly List<Page> _backHistory = [];
    private readonly StackPanel _headerNavigation;
    private readonly Border _headerRule;
    private readonly LadderZoomControls _ladderZoom;
    internal int? ZoomChoice { get; private set; }
    private readonly Button _showPrivateTags;
    private readonly Button _showLadder;
    private readonly Border _workspaceHeaderAction = new()
    {
        Margin = new Thickness(12, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Center
    };
    private Page? _activePage;
    private (IPointer Pointer, ListBoxItem Row, Point Position)? _navigationPress;
    private readonly TextBlock _sidebarController = Ui.Text("Offline", bold: true);
    private readonly TextBlock _sidebarControllerMode = Ui.Text("", bold: true);
    private readonly Button _sidebarControllerHeader;
    private readonly Button _sidebarControllerToggle;
    private readonly Control _sidebarChevron;
    private readonly Border _sidebarActions;
    private readonly Button _sidebarModeCommand;
    private readonly Button _sidebarDisconnect;
    private readonly StatusHistoryPopup _statusHistory;
    private readonly Button _diagnostics;
    private readonly TextBlock _warningCount = Ui.Text("0");
    private readonly TextBlock _errorCount = Ui.Text("0");
    private readonly RecentProjects _recentProjects;
    private readonly MenuItem _recentProjectsMenu = new() { Header = "Recent _Projects" };
    private readonly MenuItem _undoItem;
    private readonly MenuItem _redoItem;
    private readonly Stack<string> _undo = new();
    private readonly Stack<string> _redo = new();
    private readonly List<(KeyGesture Gesture, MenuItem Item, Action Action)> _shortcuts = [];
    private string? _path;
    private Guid _savedRevision;
    private (Guid Id, ControllerNetworkSettings Settings)[] _savedTargetNetworks = [];
    private string? _savedControllerPath;
    private (Guid Id, string? Path)[] _savedDownloadPaths = [];
    private (Guid Id, DateTimeOffset BuiltAt, string Fingerprint)[] _savedBuildVersions = [];
    private bool _fileAction;
    private long _wifiDraftVersion;
    private bool _closeConfirmed;
    private QuickStartWindow? _quickStart;
    private Guid? _blankRevision;
    private TextBox? _clipboardTextBox;
    private (LadderProject Project, Guid Revision, Diagnostic[] Items)? _projectDiagnostics;

    internal LadderProject Project { get; private set; } = LadderProject.Create();
    internal IReadOnlyList<Diagnostic> ProjectDiagnostics
    {
        get
        {
            var project = OnlineDraft?.Project ?? Project;
            var items = DiagnosticsFor(project);
            // Defer the starter wire's error marker until the first edit or build.
            // Build and Run still use full validation.
            return project.Revision == _blankRevision && _path is null &&
                items is [{ Level: DiagnosticLevel.Error, Rung.Body.Elements.Count: 0 }] ? [] : items;
        }
    }

    private IReadOnlyList<Diagnostic> DiagnosticsFor(LadderProject project)
    {
        if (_projectDiagnostics is { } cache && cache.Project == project && cache.Revision == project.Revision)
            return cache.Items;

        var items = ProjectRules.Diagnostics(project).ToArray();
        _projectDiagnostics = (project, project.Revision, items);
        return items;
    }
    internal RibbonFavorites Favorites { get; }
    internal ToolchainManager Toolchains { get; }
    internal bool CanEditIoConfiguration => !OnlineEditingLocked;
    internal bool IsBuildingTarget => _buildTargetView?.IsBuilding == true;
    private bool Dirty => Project.Revision != _savedRevision || !TargetNetworks().SequenceEqual(_savedTargetNetworks) ||
        Project.ControllerPath != _savedControllerPath || !DownloadPaths().SequenceEqual(_savedDownloadPaths) ||
        !BuildSummaryVersions().SequenceEqual(_savedBuildVersions) || _buildTargetView?.HasPendingWifiSettings == true;

    public MainWindow(string? path = null) : this(path, SimulatorStorage.DefaultPath, RibbonFavorites.DefaultPath,
        RecentProjects.DefaultPath, ToolchainSettingsStore.DefaultPath, FirstRunNotice.DefaultPath, LadderZoomSettings.DefaultPath,
        ThemeSettings.DefaultPath) { }

    internal MainWindow(string? path, string simulatorStoragePath) : this(path, simulatorStoragePath,
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(simulatorStoragePath))!, "ribbon-favorites.json"),
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(simulatorStoragePath))!, "recent-projects.json"),
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(simulatorStoragePath))!, "build-tools.json"),
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(simulatorStoragePath))!, "first-run-notice.txt"),
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(simulatorStoragePath))!, "ladder-zoom.json"),
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(simulatorStoragePath))!, "theme.txt")) { }

    private MainWindow(string? path, string simulatorStoragePath, string ribbonFavoritesPath, string recentProjectsPath,
        string toolchainSettingsPath, string noticePath, string zoomSettingsPath, string themeSettingsPath)
    {
        var themeSettings = new ThemeSettings(themeSettingsPath);
        var theme = themeSettings.Load();
        ApplyTheme(theme);
        _simulatorStoragePath = simulatorStoragePath;
        Favorites = new(ribbonFavoritesPath);
        _recentProjects = new(recentProjectsPath);
        Toolchains = new(toolchainSettingsPath);
        var zoomSettings = new LadderZoomSettings(zoomSettingsPath);
        var initialZoom = zoomSettings.Load();
        ZoomChoice = initialZoom;
        using (var icon = typeof(MainWindow).Assembly.GetManifestResourceStream("LadderEditor.XicContact.ico"))
        {
            if (icon is not null) Icon = new WindowIcon(icon);
        }

        Width = 1280;
        Height = 800;
        MinWidth = 790;
        MinHeight = 490;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShellStyle.Apply(this);
        // The Edit menu temporarily takes focus from text fields.
        Styles.Add(new Style(selector => selector.OfType<TextBox>())
        {
            Setters = { new Setter(TextBox.ClearSelectionOnLostFocusProperty, false) }
        });
        _navigation.Classes.Add(ShellStyle.NavigationClass);
        KeyboardNavigation.SetTabNavigation(_navigation, KeyboardNavigationMode.Continue);

        var file = new MenuItem
        {
            Header = "_File",
            ItemsSource = new object[]
            {
                Item("_New Project", () => RunFileAction(NewProjectAsync), Key.N),
                Item("_Open…", () => RunFileAction(OpenAsync), Key.O),
                _recentProjectsMenu,
                new Separator(),
                Item("_Save", () => RunFileAction(async () => { await SaveAsync(false); }), Key.S),
                Item("Save _As…", () => RunFileAction(async () => { await SaveAsync(true); }), Key.S, KeyModifiers.Control | KeyModifiers.Shift),
                new Separator(),
                Item("E_xit", Close)
            }
        };
        RefreshRecentProjectsMenu();
        _undoItem = Item("_Undo", () => Restore(_undo, _redo, "Undone"), Key.Z);
        _redoItem = Item("_Redo", () => Restore(_redo, _undo, "Redone"), Key.Y);
        var copy = Item("_Copy", async () => await EditClipboardAsync(paste: false));
        var paste = Item("_Paste", async () => await EditClipboardAsync(paste: true));
        copy.InputGesture = new(Key.C, KeyModifiers.Control);
        paste.InputGesture = new(Key.V, KeyModifiers.Control);
        var edit = new MenuItem
        {
            Header = "_Edit", ItemsSource = new object[] { _undoItem, _redoItem, new Separator(), copy, paste,
                new Separator(), Item($"_{ArduinoTargets.SetupTitle}…", OpenArduinoSetup) }
        };
        edit.SubmenuOpened += (_, _) =>
        {
            var text = ClipboardTextBox;
            var ladder = _workspace.Content as LadderView;
            copy.IsEnabled = text?.CanCopy ?? ladder?.CanCopySelection == true;
            paste.IsEnabled = text?.CanPaste ?? ladder?.CanPasteSelection == true;
        };
        var examples = new MenuItem
        {
            Header = "_Examples",
            ItemsSource = BuiltInExamples.All.Select(example =>
                Item(example.Name, () => OpenExample(example))).ToArray()
        };
        var quickStart = Item("_Quick Start…", ShowQuickStart);
        var instructionHelp = Item("", ShowContextHelp);
        var help = new MenuItem
        {
            Header = "_Help",
            ItemsSource = new object[]
            {
                quickStart,
                Item("_Manual…", async () => await OpenManualAsync()),
                instructionHelp,
                examples,
                new Separator(),
                Item("_About Rungbrandt…", async () => await new AboutDialog(this).ShowDialog(this))
            }
        };
        help.SubmenuOpened += (_, _) =>
        {
            var instruction = SelectedInstruction;
            quickStart.InputGesture = instruction is null ? new KeyGesture(Key.F1) : null;
            instructionHelp.IsVisible = instruction is not null;
            if (instruction is null) return;
            instructionHelp.Header = $"{instruction.Name} Help…";
            instructionHelp.InputGesture = new KeyGesture(Key.F1);
        };
        var menu = new Menu { ItemsSource = new[] { file, edit, help } };
        menu.Closed += (_, _) =>
        {
            if (ClipboardTextBox is not { } text) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!menu.IsOpen && ClipboardTextBox == text && FocusManager?.GetFocusedElement() is (Menu or MenuItem))
                    text.Focus();
            }, DispatcherPriority.Input);
        };

        _navigation.AddHandler(KeyDownEvent, (_, args) =>
        {
            if (args.Key != Key.Enter || IsNavigationButton(args.Source)) return;
            OpenNavigationSelection();
            args.Handled = true;
        }, RoutingStrategies.Tunnel);
        _controllerConnectionControls = BuildControllerConnectionControls();
        var sidebar = Ui.Grid("*", "Auto,Auto,*");
        var controllerHeader = Ui.Grid("*,Auto");
        _sidebarController.TextWrapping = TextWrapping.Wrap;
        _sidebarController.MaxLines = 2;
        _sidebarControllerHeader = ShellStyle.SidebarControllerHeader(
            ShellStyle.SidebarLabel(_sidebarController, ShellIcon.Controller), OpenControllerTarget);
        _sidebarModeCommand = Ui.Button("Run", async () => await ToggleControllerModeAsync());
        ToolTip.SetShowOnDisabled(_sidebarModeCommand, true);
        _sidebarDisconnect = Ui.Button("Disconnect", async () =>
        {
            if (IsControllerConnected) await ToggleControllerConnectionAsync();
        });
        ShellStyle.Command(_sidebarDisconnect, "Disconnect", ShellIcon.Disconnect);
        _sidebarActions = ShellStyle.SidebarControllerActions(_sidebarControllerHeader, _sidebarModeCommand, _sidebarDisconnect);
        _sidebarChevron = ShellStyle.DownChevron(_sidebarControllerMode);
        _sidebarControllerToggle = ShellStyle.SidebarControllerHeader(Ui.Row(_sidebarControllerMode, _sidebarChevron),
            () => SetSidebarActionsExpanded(!_sidebarActions.IsVisible));
        _sidebarControllerToggle.Padding = new Thickness(5, 6, 9, 6);
        SetSidebarActionsExpanded(false);
        controllerHeader.Place(_sidebarControllerHeader, 0);
        controllerHeader.Place(_sidebarControllerToggle, 1);
        sidebar.Place(controllerHeader, 0);
        sidebar.Place(_sidebarActions, 0, 1);
        sidebar.Place(_navigation, 0, 2);
        var splitter = new GridSplitter
        {
            Width = 5, ResizeDirection = GridResizeDirection.Columns, ResizeBehavior = GridResizeBehavior.CurrentAndNext,
            HorizontalAlignment = HorizontalAlignment.Right, Background = Brushes.Transparent
        };
        var split = Ui.Grid("226,*");
        Grid.SetIsSharedSizeScope(split, true);
        split.ColumnDefinitions[0].MinWidth = 208;
        split.ColumnDefinitions[0].MaxWidth = 480;
        split.Place(ShellStyle.Sidebar(sidebar), 0);
        var workspace = Ui.Grid("*", "Auto,*");
        sidebar.RowDefinitions[0].SharedSizeGroup = workspace.RowDefinitions[0].SharedSizeGroup = "PaneHeaders";
        var header = Ui.Grid("Auto,*,Auto", "*,Auto");
        header.MinHeight = 29;
        header.ColumnDefinitions[0].SharedSizeGroup = header.ColumnDefinitions[2].SharedSizeGroup = "HeaderSides";
        _backButton = Ui.Button("Back", GoBack);
        ShellStyle.Command(_backButton, "Back", ShellIcon.Back);
        ToolTip.SetShowOnDisabled(_backButton, true);
        _headerRule = ShellStyle.VerticalRule();
        _showLadder = Ui.Button("Ladder", () => SwitchRoutinePage(PageKind.Ladder), "Open this routine’s ladder");
        ShellStyle.Command(_showLadder, "Ladder", ShellIcon.Routine);
        _showLadder.IsVisible = false;
        _ladderZoom = new LadderZoomControls(choice => ChangeZoom(choice), direction => StepZoom(direction))
        {
            VerticalAlignment = VerticalAlignment.Center, IsVisible = false
        };
        _headerNavigation = Ui.Row(_backButton, _headerRule, _ladderZoom, _showLadder);
        _headerNavigation.Spacing = 8;
        _headerNavigation.Margin = new Thickness(0, 0, 12, 0);
        _headerNavigation.HorizontalAlignment = HorizontalAlignment.Left;
        _showPrivateTags = Ui.Button("Private Tags", () => SwitchRoutinePage(PageKind.PrivateTags));
        ShellStyle.Command(_showPrivateTags, "Private Tags", ShellIcon.Tag);
        header.Place(_headerNavigation, 0);
        header.Place(_pageTitle, 1);
        header.Place(_workspaceHeaderAction, 2);
        _workspaceHeader = ShellStyle.Band(header, new Thickness(FrameInset), new Thickness(0));
        _workspaceHeader.SizeChanged += (_, _) => ArrangeWorkspaceHeader();
        Grid.SetIsSharedSizeScope(_workspaceHeader, true);
        workspace.Place(_workspaceHeader, 0);
        workspace.Place(_workspace, 0, 1);
        split.Place(workspace, 1);
        split.Place(splitter, 0);

        _diagnostics = Ui.Button("", () => OpenPage(new(PageKind.Diagnostics)));
        _diagnostics.Content = Ui.Row(ShellStyle.DiagnosticCount(_warningCount, DiagnosticLevel.Warning),
            ShellStyle.DiagnosticCount(_errorCount, DiagnosticLevel.Error));
        var statusButton = new Button();
        _statusHistory = new StatusHistoryPopup(statusButton);
        _controllerSummary.TextWrapping = TextWrapping.Wrap;
        _controllerSummary.MaxLines = 2;
        var status = Ui.Grid("*,Auto,Auto");
        status.ColumnSpacing = 10;
        status.Place(statusButton, 0);
        status.Place(_statusHistory, 0);
        status.Place(_controllerSummary, 1);
        status.Place(_diagnostics, 2);
        // Leave room for messages even when a target has a long custom name.
        status.SizeChanged += (_, args) => _controllerSummary.MaxWidth = args.NewSize.Width / 2;
        var root = Ui.Grid("*", "Auto,*,Auto");
        var menuRow = Ui.Grid("*,Auto");
        menuRow.Place(menu, 0);
        menuRow.Place(ShellStyle.ThemeSwitcher(theme, choice =>
        {
            ApplyTheme(choice);
            themeSettings.Save(choice);
        }), 1);
        root.Place(ShellStyle.Band(menuRow, new Thickness(4, 1, FrameInset, 1), new Thickness(0, 0, 0, 1)), 0);
        root.Place(split, 0, 1);
        const double statusDivider = 1;
        var statusPadding = new Thickness(10, FrameInset - statusDivider, FrameInset, FrameInset);
        root.Place(ShellStyle.Band(status, statusPadding, new Thickness(0, statusDivider, 0, 0)), 0, 2);
        Content = root;
        AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);
        AddHandler(GotFocusEvent, (_, args) =>
        {
            if (args.Source is not (Menu or MenuItem)) _clipboardTextBox = args.Source as TextBox;
        }, handledEventsToo: true);
        AddHandler(PointerPressedEvent, TrackNavigationPress, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, ActivateNavigationClick, RoutingStrategies.Bubble, handledEventsToo: true);
        Opened += async (_, _) =>
        {
            var notice = new FirstRunNotice(noticePath);
            if (!notice.IsAcknowledged)
            {
                if (!await new AboutDialog(this, firstRun: true).ShowDialog<bool>(this))
                {
                    Close();
                    return;
                }
                if (!notice.TryAcknowledge())
                    Status("Could not save your acknowledgment. The beta warning will appear again next time.");
            }
            FocusWorkspace();
            _ = DiscoverBuildToolsAsync();
        };
        Deactivated += (_, _) => ReleaseMomentaryButtons();
        Closed += (_, _) =>
        {
            _toolDiscoveryLifetime.Cancel();
            _toolDiscoveryLifetime.Dispose();
            DisconnectController();
            _simulator?.Dispose();
            if (ZoomChoice != initialZoom) zoomSettings.Save(ZoomChoice);
        };
        _controllerMonitor.Tick += (_, _) => RefreshSimulation();

        Closing += (_, args) =>
        {
            if (_closeConfirmed || !Dirty && !_fileAction) return;
            args.Cancel = true;
            if (_fileAction) return;
            RunFileAction(async () =>
            {
                if (!await CanReplaceAsync()) return;
                _closeConfirmed = true;
                Close();
            });
        };

        try
        {
            if (path is null) StartBlankProject(Project);
            else Reset(ProjectFile.Deserialize(File.ReadAllText(path)), Path.GetFullPath(path));
        }
        catch (Exception exception) when (IsFileError(exception))
        {
            StartBlankProject(LadderProject.Create());
            Status($"Could not open the project. {exception.Message}");
        }
    }

    private static void ApplyTheme(EditorTheme theme) => Application.Current!.RequestedThemeVariant = theme switch
    {
        EditorTheme.Light => ThemeVariant.Light,
        EditorTheme.Dark => ThemeVariant.Dark,
        _ => ThemeVariant.Default
    };

    private InstructionDefinition? SelectedInstruction => (_workspace.Content as LadderView)?.SelectedInstruction;

    private void ShowContextHelp()
    {
        if (SelectedInstruction is { } instruction) _ = OpenManualAsync(instruction);
        else ShowQuickStart();
    }

    private async Task OpenManualAsync(InstructionDefinition? instruction = null)
    {
        var manual = new FileInfo(Path.Combine(AppContext.BaseDirectory, "Help", "manual.html"));
        try
        {
            if (!manual.Exists)
            {
                Status($"Manual not found at {manual.FullName}.");
                return;
            }
            var file = instruction is null ? manual : ManualHelp.TopicLink(manual, instruction);
            if (!await Launcher.LaunchFileInfoAsync(file))
                Status($"Open the manual in a browser from {file.FullName}.");
        }
        catch (Exception error) when (IsFileError(error) || error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Status($"Could not open the manual. {error.Message}");
        }
    }

    private void ShowQuickStart()
    {
        if (_quickStart is not null)
        {
            _quickStart.Activate();
            return;
        }
        _quickStart = new QuickStartWindow(this, OpenExample);
        _quickStart.Closed += (_, _) => _quickStart = null;
        _quickStart.Show(this);
    }

    private void OpenExample(BuiltInExamples.Example example) => RunFileAction(async () =>
    {
        if (!await CanReplaceAsync()) return;
        Reset(BuiltInExamples.Load(example.Name), null);
        Status("Choose Simulator → Build & Download. Click OK after the download to start the simulator. Open Main to watch the ladder.");
    });

    private MenuItem Item(object header, Action action, Key key = Key.None, KeyModifiers modifiers = KeyModifiers.Control)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        if (key != Key.None)
        {
            item.InputGesture = new KeyGesture(key, modifiers);
            _shortcuts.Add((item.InputGesture, item, action));
        }
        return item;
    }

    private void OnShortcut(object? sender, KeyEventArgs args)
    {
        if (_workspace.Content is LadderView && (args.KeyModifiers == KeyModifiers.Control ||
            args.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && args.Key == Key.OemPlus))
        {
            switch (args.Key)
            {
                case Key.OemPlus or Key.Add: StepZoom(1); args.Handled = true; return;
                case Key.OemMinus or Key.Subtract: StepZoom(-1); args.Handled = true; return;
                case Key.D0 or Key.NumPad0: ChangeZoom(100); args.Handled = true; return;
            }
        }
        if (args.Key == Key.F1 && args.KeyModifiers == KeyModifiers.None)
        {
            args.Handled = true;
            ShowContextHelp();
            return;
        }
        if ((args.Key is Key.Z or Key.Y) && args.Source is TextBox) return;
        foreach (var shortcut in _shortcuts)
        {
            if (!shortcut.Item.IsEnabled || !shortcut.Gesture.Matches(args)) continue;
            shortcut.Action();
            args.Handled = true;
            break;
        }
    }

    internal void StepZoom(int direction, Point? pointer = null)
    {
        if (_workspace.Content is LadderView ladder)
            ChangeZoom(LadderZoom.Step(ladder.ZoomScale, direction), pointer);
    }

    private void ChangeZoom(int? choice, Point? pointer = null)
    {
        if (ZoomChoice == choice || _workspace.Content is not LadderView { CanZoom: true } ladder) return;
        ZoomChoice = choice;
        ladder.UpdateZoom(pointer);
    }

    internal void UpdateZoomReadout(LadderView ladder)
    {
        if (_workspace.Content == ladder) _ladderZoom.Update(ZoomChoice, LadderZoom.Percent(ladder.ZoomScale));
    }

    private TextBox? ClipboardTextBox => _clipboardTextBox is { IsEffectivelyVisible: true } text && GetTopLevel(text) == this
        ? text : null;

    private async Task EditClipboardAsync(bool paste)
    {
        if (ClipboardTextBox is { } text)
        {
            if (paste) text.Paste();
            else text.Copy();
        }
        else if (_workspace.Content is LadderView ladder)
        {
            if (paste) await ladder.PasteSelectionAsync();
            else await ladder.CopySelectionAsync(cut: false);
        }
    }

    private void FocusWorkspace()
    {
        if (FocusManager?.GetFocusedElement() is Visual current && GetTopLevel(current) == this) return;
        if (_workspace.Content is not LadderView ladder || !ladder.FocusCanvas()) _navigation.Focus();
    }

    private void TrackNavigationPress(object? sender, PointerPressedEventArgs args)
    {
        if (args.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
        _navigationPress = null;
        if (args.Source is Visual source && source.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { IsEnabled: true, Tag: Page } row &&
            _navigation.Items.Contains(row) && !IsNavigationButton(source))
            _navigationPress = (args.Pointer, row, args.GetPosition(_navigation));
    }

    private void ActivateNavigationClick(object? sender, PointerReleasedEventArgs args)
    {
        if (_navigationPress is not { } press || press.Pointer != args.Pointer || args.InitialPressMouseButton != MouseButton.Left) return;
        _navigationPress = null;
        if (!_navigation.Items.Contains(press.Row) || !new Rect(press.Row.Bounds.Size).Contains(args.GetPosition(press.Row))) return;
        var difference = args.GetPosition(_navigation) - press.Position;
        var tapSize = this.GetPlatformSettings()?.GetTapSize(args.Pointer.Type) ?? new Size(4, 4);
        if (Math.Abs(difference.X) <= tapSize.Width / 2 && Math.Abs(difference.Y) <= tapSize.Height / 2 && press.Row.Tag is Page page)
            OpenPage(page);
    }

    private static bool IsNavigationButton(object? source) =>
        source is Visual visual && visual.FindAncestorOfType<Button>(includeSelf: true) is not null;

    private void RefreshNavigation()
    {
        var previous = (_navigation.SelectedItem as ListBoxItem)?.Tag as Page?;
        var selected = previous ?? _activePage;
        var items = new List<ListBoxItem>();
        _routineTagButtons.Clear();
        _routineDiagnosticIndicators.Clear();
        void AddItem(string name, ShellIcon icon, Page? page = null, int depth = 0)
        {
            var label = Ui.Text(name, bold: page is null);
            label.TextWrapping = TextWrapping.Wrap;
            label.TextTrimming = TextTrimming.None;
            var content = ShellStyle.SidebarLabel(label, icon);
            var item = new ListBoxItem
            {
                Tag = page,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                IsEnabled = page.HasValue
            };
            if (page is { Kind: PageKind.Ladder } routinePage)
            {
                var tagsPage = routinePage with { Kind = PageKind.PrivateTags };
                var tags = ShellStyle.SidebarShortcut(ShellIcon.Tag, $"Private Tags · {name}", "Private Tags",
                    () => OpenPage(tagsPage));
                ShellStyle.ShowSidebarShortcut(tags, _activePage == tagsPage);
                _routineTagButtons.Add(routinePage.RoutineId, tags);
                var diagnostic = ShellStyle.RoutineDiagnosticDot();
                _routineDiagnosticIndicators.Add(routinePage.RoutineId, (diagnostic, item));
                var row = Ui.Grid("*,Auto,Auto");
                row.ColumnSpacing = 6;
                row.Place(content, 0);
                row.Place(diagnostic, 1);
                row.Place(tags, 2);
                content = row;
            }
            content.Margin = new Thickness(depth * 14, 0, 0, 0);
            item.Content = content;
            AutomationProperties.SetName(item, name);
            items.Add(item);
        }

        AddItem("Cross Reference", ShellIcon.CrossReference, new(PageKind.CrossReference));
        items.Add(ShellStyle.SidebarDivider());
        AddItem("Project", ShellIcon.Project, new(PageKind.Project));
        AddItem("Global Tags", ShellIcon.Tag, new(PageKind.GlobalTags));
        AddItem("Routines", ShellIcon.Folder, new(PageKind.Routines));
        foreach (var routine in Project.Routines)
            AddItem(routine.Name, ShellIcon.Routine, new(PageKind.Ladder, routine.Id), depth: 1);
        AddItem("Data Types", ShellIcon.Types, new(PageKind.Types));
        AddItem("Modules", ShellIcon.Module, new(PageKind.Modules));
        items.Add(ShellStyle.SidebarDivider());
        AddItem("Build and Connect", ShellIcon.Io, new(PageKind.BuildCenter));
        foreach (var target in Project.BuildTargets)
            AddItem(target.Name, UsesBuiltInSimulator(target) ? ShellIcon.Simulator : ShellIcon.Controller,
                new(PageKind.BuildTarget, TargetId: target.Id), depth: 1);

        _navigation.ItemsSource = items;
        if (selected is { } page) _navigation.SelectedItem = FindNavigationItem(page);
    }

    private void OpenNavigationSelection()
    {
        if (_navigation.SelectedItem is ListBoxItem { IsEnabled: true, Tag: Page page }) OpenPage(page);
    }

    private ListBoxItem? FindNavigationItem(Page page)
    {
        if (page.Kind == PageKind.PrivateTags) page = page with { Kind = PageKind.Ladder };
        return _navigation.Items.OfType<ListBoxItem>().FirstOrDefault(item => item.Tag is Page candidate && candidate == page);
    }

    private void SwitchRoutinePage(PageKind destination)
    {
        if (_activePage is not { Kind: PageKind.Ladder or PageKind.PrivateTags } active) return;
        var page = active with { Kind = destination };
        OpenPage(page);
        if (destination == PageKind.PrivateTags)
            Dispatcher.UIThread.Post(() =>
            {
                if (_activePage == page) _showLadder.Focus();
            }, DispatcherPriority.Loaded);
    }

    private void OpenControllerTarget()
    {
        if (IsControllerConnected && Project.ActiveBuildTargetId is Guid active) OpenBuildTarget(active);
        else OpenPage(new(PageKind.BuildCenter));
    }

    private string? TargetAccessMessage(Guid id)
    {
        if (id == Project.ActiveBuildTargetId || (!IsControllerConnected && !IsConnectingController)) return null;
        var name = BuildCenter.ActiveTarget(Project)?.Name ?? "the controller";
        return IsControllerConnected
            ? $"Disconnect from {name} to open another target."
            : $"Connecting to {name}. Wait for the connection attempt to finish.";
    }

    internal void UpdateTargetAvailability(ListBoxItem row, Guid id)
    {
        var message = TargetAccessMessage(id);
        row.IsEnabled = message is null;
        ToolTip.SetShowOnDisabled(row, true);
        ToolTip.SetTip(row, message);
        AutomationProperties.SetHelpText(row, message ?? "");
    }

    private string? OpenTargetRestriction(Guid id) =>
        IsBuildingTarget && _buildTargetView?.DisplayedTargetId != id
            ? "Wait for the target build to finish before opening another target."
            : TargetAccessMessage(id);

    internal void OpenBuildTarget(Guid id) => Navigate(new(PageKind.BuildTarget, TargetId: id));

    private void DisplayBuildTarget(Guid id, int backIndex)
    {
        if (Project.BuildTargets.FirstOrDefault(target => target.Id == id) is not { } target) return;
        if (OpenTargetRestriction(id) is { } restriction)
        {
            Status(restriction);
            if (_activePage is { } activePage) _navigation.SelectedItem = FindNavigationItem(activePage);
            return;
        }
        if (Project.ActiveBuildTargetId != id && CanEditIoConfiguration)
            EditBuildTargets(() => BuildCenter.Activate(Project, id), $"Selected {target.Name}.");
        var detail = _buildTargetView ??= new BuildCenterView(this);
        detail.ShowTarget(id);
        DisplayPage(new(PageKind.BuildTarget, TargetId: id), detail, cached: false, backIndex);
    }

    internal void RefreshBuildTargetsPage()
    {
        UpdateBackButton();
        if (_workspace.Content is BuildTargetsView targets) targets.RefreshActions();
    }

    internal async Task DiscoverBuildToolsAsync()
    {
        if (_toolDiscoveryLifetime.IsCancellationRequested) return;
        var token = _toolDiscoveryLifetime.Token;
        var session = Toolchains.Current;
        try { await session.DiscoverAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        if (!token.IsCancellationRequested && session == Toolchains.Current)
            _buildTargetView?.RefreshBuildTools();
    }

    internal void OpenArduinoSetup() => RunFileAction(async () =>
    {
        if (IsBuildingTarget || IsNativeFlashing) return;
        var target = BuildCenter.ActiveTarget(Project);
        var fqbn = UsesNativeMonitor(target) ? BuildCenterView.NativeFqbn(target!) : null;
        await new ArduinoSetupDialog(this, fqbn).ShowDialog(this);
        if (Toolchains.Current.NeedsDiscovery) _ = DiscoverBuildToolsAsync();
        else _buildTargetView?.RefreshBuildTools();
    });

    private int PreviousPageIndex() => _backHistory.FindLastIndex(page =>
        page != _activePage && PageExists(page) &&
        (page.Kind != PageKind.BuildTarget || OpenTargetRestriction(page.TargetId) is null));

    private void GoBack()
    {
        var index = PreviousPageIndex();
        if (index >= 0) Navigate(_backHistory[index], index);
    }

    private void UpdateBackButton()
    {
        var index = PreviousPageIndex();
        _backButton.IsEnabled = index >= 0;
        var tip = index >= 0 ? $"Back to {PageTitle(_backHistory[index])}" : "No previous page";
        if (!Equals(ToolTip.GetTip(_backButton), tip)) ToolTip.SetTip(_backButton, tip);
    }

    internal void OpenPage(Page page) => Navigate(page);

    private void Navigate(Page page, int backIndex = -1)
    {
        if (page.Kind == PageKind.BuildTarget)
        {
            DisplayBuildTarget(page.TargetId, backIndex);
            return;
        }
        if (!PageExists(page)) return;
        var content = _pages.GetValueOrDefault(page);
        var cached = content is not null;
        if (content is null)
        {
            content = page.Kind switch
            {
                PageKind.Project => new ProjectView(this),
                PageKind.Ladder => new LadderView(this, page.RoutineId),
                PageKind.GlobalTags or PageKind.PrivateTags or PageKind.SystemTags => new TagsView(this, page),
                PageKind.Types => new TypesView(this),
                PageKind.Routines => new RoutinesView(this),
                PageKind.Modules => new ModulesView(),
                PageKind.CrossReference => new OperandCrossReferenceView(this),
                PageKind.Diagnostics => new DiagnosticsView(this),
                PageKind.BuildCenter => new BuildTargetsView(this),
                _ => throw new ArgumentOutOfRangeException(nameof(page))
            };
            _pages.Add(page, content);
        }
        DisplayPage(page, content, cached, backIndex);
    }

    private bool PageExists(Page page) => page.Kind == PageKind.BuildTarget || page.TargetId != Guid.Empty
        ? Project.BuildTargets.Any(target => target.Id == page.TargetId)
        : page.RoutineId == Guid.Empty || Project.Routines.Any(routine => routine.Id == page.RoutineId);

    private void DisplayPage(Page page, Control content, bool cached, int backIndex)
    {
        if (_activePage != page)
        {
            // Record successful page changes only. Going back also consumes any
            // intervening pages that can no longer be opened.
            if (backIndex >= 0)
                _backHistory.RemoveRange(backIndex, _backHistory.Count - backIndex);
            else if (_activePage is { } previous && PageExists(previous))
                _backHistory.Add(previous);
            ReleaseMomentaryButtons();
            ShowRoutineTagsShortcut(_activePage, false);
            _activePage = page;
            ShowRoutineTagsShortcut(page, true);
            _workspace.Content = content;
            if (_stalePages.Remove(page) && content is IProjectView view) view.Refresh();
            else if (cached)
            {
                RefreshVisibleControllerView();
                LiveView?.RefreshLiveValues();
            }
            UpdateWorkspaceHeader();
            QueueWatchRefresh();
        }
        _navigation.SelectedItem = FindNavigationItem(page);
        // At startup, Opened gives the workspace focus after the beta notice closes.
        if (IsVisible && content is LadderView ladder)
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_workspace.Content, ladder)) ladder.FocusCanvas();
            }, DispatcherPriority.Loaded);
    }

    private void ShowRoutineTagsShortcut(Page? page, bool active)
    {
        if (page is { Kind: PageKind.PrivateTags, RoutineId: var routineId } &&
            _routineTagButtons.TryGetValue(routineId, out var button))
            ShellStyle.ShowSidebarShortcut(button, active);
    }

    private string? PageTitle(Page? page)
    {
        var routine = page is { Kind: PageKind.Ladder or PageKind.PrivateTags } scoped
            ? Project.Routines.Find(item => item.Id == scoped.RoutineId) : null;
        return page?.Kind switch
        {
            PageKind.Project => "Project",
            PageKind.Ladder => $"Routine · {routine?.Name}",
            PageKind.PrivateTags => $"Private Tags · {routine?.Name}",
            PageKind.Routines => "Routines · Execution order",
            PageKind.GlobalTags => "Global Tags",
            PageKind.Types => "Data Types",
            PageKind.Modules => "Modules",
            PageKind.CrossReference => "Operand Cross Reference",
            PageKind.SystemTags => "System Tags",
            PageKind.BuildCenter => "Build and Connect",
            PageKind.BuildTarget => Project.BuildTargets.FirstOrDefault(target => target.Id == page.Value.TargetId)?.Name,
            PageKind.Diagnostics => "Project Diagnostics",
            _ => null
        };
    }

    private void UpdateWorkspaceHeader()
    {
        UpdateBackButton();
        _pageTitle.Text = PageTitle(_activePage);
        var isTargetPage = _activePage?.Kind == PageKind.BuildTarget;
        _pageTitle.TextWrapping = isTargetPage ? TextWrapping.Wrap : TextWrapping.NoWrap;
        _pageTitle.TextTrimming = isTargetPage ? TextTrimming.None : TextTrimming.CharacterEllipsis;
        var action = _workspace.Content switch
        {
            LadderView => _showPrivateTags,
            ProjectView project => project.HeaderAction,
            TagsView tags => tags.HeaderAction,
            RoutinesView routines => routines.HeaderAction,
            TypesView types => types.HeaderAction,
            BuildTargetsView targets => targets.HeaderAction,
            _ => null
        };
        _workspaceHeaderAction.Child = action;
        _workspaceHeaderAction.IsVisible = action is not null;
        _showLadder.IsVisible = _activePage?.Kind == PageKind.PrivateTags;
        _ladderZoom.IsVisible = _workspace.Content is LadderView;
        _headerRule.IsVisible = _ladderZoom.IsVisible || _showLadder.IsVisible;
        ArrangeWorkspaceHeader();
        if (_workspace.Content is LadderView ladder) ladder.UpdateZoom();
        UpdateWorkspaceHeaderDivider();
        _workspaceHeader.IsVisible = _pageTitle.Text is not null;
    }

    private void ArrangeWorkspaceHeader()
    {
        // Keep Back in the same corner even when a wide sidebar forces the title down.
        var width = _workspaceHeader.Bounds.Width;
        var stacked = width > 0 && width < (_ladderZoom.IsVisible ? 660 : _showLadder.IsVisible ? 500 : 400);
        var splitActions = _ladderZoom.IsVisible && width is > 0 and < 420;
        Grid.SetColumnSpan(_headerNavigation, stacked ? 3 : 1);
        Grid.SetRow(_workspaceHeaderAction, splitActions ? 1 : 0);
        Grid.SetColumn(_workspaceHeaderAction, stacked && !splitActions ? 0 : 2);
        Grid.SetColumnSpan(_workspaceHeaderAction, stacked && !splitActions ? 3 : 1);
        Grid.SetRow(_pageTitle, stacked ? 1 : 0);
        Grid.SetColumn(_pageTitle, stacked ? 0 : 1);
        Grid.SetColumnSpan(_pageTitle, splitActions ? 2 : stacked ? 3 : 1);
        _pageTitle.Margin = stacked ? new Thickness(0, 4, 0, 0) : default;
    }

    private void UpdateWorkspaceHeaderDivider()
    {
        var divider = _workspace.Content is LadderView { ShowsInstructionRibbon: true } ? 0 : 1;
        _workspaceHeader.BorderThickness = new Thickness(0, 0, 0, divider);
        _workspaceHeader.Padding = new Thickness(FrameInset, FrameInset, FrameInset, FrameInset - divider);
    }

    internal void OpenOperandCrossReference(Guid routineId, OperandBinding binding)
    {
        OpenPage(new(PageKind.CrossReference));
        if (_workspace.Content is OperandCrossReferenceView references)
            references.SelectOperand(routineId, binding);
    }

    internal bool CanEditOperandTag(Guid routineId, OperandBinding binding) =>
        !OnlineEditingLocked && FindOperandTag(routineId, binding) is not null;

    internal Task EditOperandTagAsync(Guid routineId, OperandBinding binding) =>
        !OnlineEditingLocked && FindOperandTag(routineId, binding) is { } found
            ? TagsView.EditTagAsync(this, found.Tags, found.Tag)
            : Task.CompletedTask;

    private (List<Tag> Tags, Tag Tag)? FindOperandTag(Guid routineId, OperandBinding binding)
    {
        if (binding.Literal is not null) return null;
        var privateTags = Project.Routines.Find(routine => routine.Id == routineId)?.PrivateTags;
        if (privateTags?.Find(tag => tag.Id == binding.TagId) is { } privateTag) return (privateTags, privateTag);
        return Project.GlobalTags.Find(tag => tag.Id == binding.TagId) is { } globalTag ? (Project.GlobalTags, globalTag) : null;
    }

    internal void ShowOperandInList(Guid routineId, OperandBinding binding)
    {
        if (binding.Literal is not null || Project.Routines.Find(routine => routine.Id == routineId) is not { } routine)
            return;

        Page? page = binding.TagId == Catalog.SystemTag.Id ? new(PageKind.SystemTags) :
            routine.PrivateTags.Any(tag => tag.Id == binding.TagId) ? new(PageKind.PrivateTags, routineId) :
            Project.GlobalTags.Any(tag => tag.Id == binding.TagId) ? new(PageKind.GlobalTags) : null;
        if (page is not { } destination)
        {
            Status("The operand's tag is unavailable in the tag browser.");
            return;
        }

        var reference = !IsControllerConnected
            ? TagReferences.ResolveValueTarget(Project, routine, binding)?.Reference ?? binding
            : binding;
        OpenPage(destination);
        if (_workspace.Content is TagsView tags && tags.ShowReference(reference) &&
            reference.Steps.OfType<IndexStep>().Any(step => step.IndexTagId.HasValue))
            Status("Selected the array for this variable-index reference.");
    }

    internal void ShowDiagnostic(Diagnostic diagnostic)
    {
        if (diagnostic.TargetId is Guid targetId) OpenBuildTarget(targetId);
        else if (diagnostic is { Routine: { } routine, Rung: { } rung })
            ShowLadderLocation(routine.Id, rung.Id, diagnostic.Instruction?.Id);
    }

    internal void ShowLadderLocation(Guid routineId, Guid rungId, Guid? instructionId)
    {
        var page = new Page(PageKind.Ladder, routineId);
        OpenPage(page);
        if (_activePage == page && _workspace.Content is LadderView view) view.ShowLocation(rungId, instructionId);
    }

    internal void ShowSimulatorFault()
    {
        if (Simulation?.Fault is not { } fault) return;
        var routine = Project.Routines.Find(item => item.Id == fault.RoutineId);
        var rung = routine?.Rungs.Find(item => item.Id == fault.RungId);
        if (routine is null || rung is null)
        {
            Status(fault.Message);
            return;
        }
        var instruction = ProjectRules.Paths(rung.Body).SelectMany(path => path.Elements).OfType<Instruction>()
            .FirstOrDefault(item => item.Id == fault.InstructionId);
        ShowDiagnostic(new(routine, rung, instruction, fault.Message));
        Status(fault.Message);
    }

    internal void Edit(Action change, string message, bool tree = false)
    {
        if (OnlineEditingLocked)
        {
            Status("Finish any rung draft and disconnect to edit project settings or saved values.");
            return;
        }
        ApplyProjectEdit(change, message, tree);
    }

    private void ApplyProjectEdit(Action change, string message, bool tree = false)
    {
        var before = ProjectFile.Serialize(Project);
        change();
        if (ProjectRules.ShapeError(Project) is { } error)
        {
            Project = ProjectFile.Deserialize(before);
            Refresh(tree);
            Status(error);
            return;
        }
        BuildCenter.SynchronizeActiveTarget(Project);
        if (before == ProjectFile.Serialize(Project)) return;

        _undo.Push(before);
        _redo.Clear();
        Project.Revision = Guid.NewGuid();
        Refresh(tree);
        Status(message);
    }

    internal void SetControllerNetwork(ControllerNetworkSettings settings)
    {
        if (!CanEditIoConfiguration || Project.Network == settings) return;
        _undo.Push(ProjectFile.Serialize(Project));
        _redo.Clear();
        Project.Network = settings;
        BuildCenter.SynchronizeActiveTarget(Project);
        Refresh(false);
        Status("Network settings applied. Save the project to keep them.");
    }

    internal void EditBuildTargets(Action change, string message)
    {
        if (!CanEditIoConfiguration) return;
        Edit(change, message, tree: true);
        RestoreControllerPath();
    }

    internal void RecordBuildSummary(LadderProject project, Guid targetId, TargetBuildSummary summary)
    {
        if (!ReferenceEquals(Project, project) || Project.BuildTargets.FirstOrDefault(target => target.Id == targetId) is not { } target)
            return;
        target.LastBuild = summary;
        UpdateTitle();
    }

    private IEnumerable<(Guid Id, string? Path)> DownloadPaths() =>
        Project.BuildTargets.Select(target => (target.Id, target.DownloadPath));

    private IEnumerable<(Guid Id, ControllerNetworkSettings Settings)> TargetNetworks()
    {
        foreach (var target in Project.BuildTargets)
        {
            var settings = target.Id == Project.ActiveBuildTargetId ? Project.Network : target.Network;
            if (settings is not null) yield return (target.Id, settings);
        }
    }

    private IEnumerable<(Guid Id, DateTimeOffset BuiltAt, string Fingerprint)> BuildSummaryVersions()
    {
        foreach (var target in Project.BuildTargets)
            if (target.LastBuild is { } report) yield return (target.Id, report.BuiltAt, report.InputFingerprint);
    }

    private void Restore(Stack<string> source, Stack<string> destination, string message)
    {
        if (OnlineEditingLocked) return;
        if (!source.TryPop(out var state)) return;
        destination.Push(ProjectFile.Serialize(Project));
        var controllerPath = Project.ControllerPath;
        var target = Project.ActiveBuildTargetId;
        var openedActiveTarget = _activePage is { Kind: PageKind.BuildTarget, TargetId: var opened } && opened == target;
        var latestBuilds = Project.BuildTargets.Where(item => item.LastBuild is not null).ToDictionary(item => item.Id, item => item.LastBuild);
        var downloadPaths = DownloadPaths().ToDictionary(item => item.Id, item => item.Path);
        Project = ProjectFile.Deserialize(state);
        BuildCenter.EnsureTargets(Project);
        foreach (var item in Project.BuildTargets)
        {
            if (latestBuilds.TryGetValue(item.Id, out var report)) item.LastBuild = report;
            if (downloadPaths.TryGetValue(item.Id, out var path)) item.DownloadPath = path;
        }
        if (Project.ActiveBuildTargetId == target) BuildCenter.SetControllerPath(Project, controllerPath);
        // Undo can switch USB and Wi-Fi without changing the selected target.
        RestoreControllerPath();
        Refresh(true);
        if (openedActiveTarget && _activePage is { Kind: PageKind.BuildTarget } && !IsBuildingTarget &&
            Project.ActiveBuildTargetId is Guid restored && restored != target)
            OpenBuildTarget(restored);
        Status(message);
    }

    private void Refresh(bool tree)
    {
        // Editing a draft changes its contents without changing the controller's base revision.
        if (OnlineDraft is not null) _projectDiagnostics = null;
        foreach (var page in _pages.Keys.ToArray())
        {
            if (!PageExists(page))
            {
                _pages.Remove(page);
                _stalePages.Remove(page);
            }
            else _stalePages.Add(page);
        }
        if (tree) RefreshNavigation();
        if (_activePage is { } active)
        {
            if (!PageExists(active))
                OpenPage(active.Kind == PageKind.BuildTarget
                    ? new(PageKind.BuildCenter) : new(PageKind.Ladder, Project.Routines[0].Id));
            else if (active.Kind == PageKind.BuildTarget) _buildTargetView?.Refresh();
            else if (_stalePages.Remove(active) && _pages.GetValueOrDefault(active) is IProjectView view) view.Refresh();
        }
        UpdateWorkspaceHeader();
        UpdateStatus();
        UpdateControllerPanel();
        FocusWorkspace();
    }

    private void UpdateStatus()
    {
        UpdateTitle();
        _undoItem.IsEnabled = !OnlineEditingLocked && _undo.Count > 0;
        _redoItem.IsEnabled = !OnlineEditingLocked && _redo.Count > 0;
        var diagnostics = ProjectDiagnostics;
        var affectedRoutines = diagnostics.Where(diagnostic => diagnostic.Level == DiagnosticLevel.Error)
            .Select(diagnostic => diagnostic.Routine?.Id).OfType<Guid>().ToHashSet();
        foreach (var (routine, indicator) in _routineDiagnosticIndicators)
        {
            indicator.Dot.IsVisible = affectedRoutines.Contains(routine);
            AutomationProperties.SetHelpText(indicator.Item, indicator.Dot.IsVisible ? "Routine has diagnostics." : "");
        }
        var warnings = diagnostics.Count(item => item.Level == DiagnosticLevel.Warning);
        var errors = diagnostics.Count(item => item.Level == DiagnosticLevel.Error);
        _warningCount.Text = $"{warnings:N0}";
        _errorCount.Text = $"{errors:N0}";
        var summary = $"{_warningCount.Text} {(warnings == 1 ? "warning" : "warnings")}, {_errorCount.Text} {(errors == 1 ? "error" : "errors")}";
        AutomationProperties.SetName(_diagnostics, $"Open project diagnostics, {summary}");
        ToolTip.SetTip(_diagnostics, $"{summary}. Open project diagnostics.");
    }

    private void UpdateTitle() => Title = $"Rungbrandt — {(Dirty ? "*" : "")}{Project.Name}";

    internal void Status(string message) => _statusHistory.Report(message);

    private void Reset(LadderProject project, string? path)
    {
        DiscardOnlineEdit();
        DisconnectController();
        LoadProject(project, path, project.Revision);
    }

    private void LoadProject(LadderProject project, string? path, Guid savedRevision)
    {
        ReleaseMomentaryButtons();
        _activePage = null;
        _backHistory.Clear();
        _workspace.Content = null;
        _buildTargetView = null;
        _pages.Clear();
        _stalePages.Clear();
        BuildCenter.EnsureTargets(project);
        BuildCenter.SynchronizeActiveTarget(project);
        if (path is not null)
        {
            foreach (var target in project.BuildTargets.Where(target => target.Board == BuildCenter.ArduinoNano && UsesNativeMonitor(target)))
                if (_nanoBootloaders.Find(project.Id, target.Id, savedRevision) is bool oldBootloader)
                    target.ArduinoOldBootloader = oldBootloader;
        }
        Project = project;
        _path = path;
        _savedRevision = savedRevision;
        _savedTargetNetworks = TargetNetworks().ToArray();
        _savedControllerPath = project.ControllerPath;
        _savedDownloadPaths = DownloadPaths().ToArray();
        _savedBuildVersions = BuildSummaryVersions().ToArray();
        RestoreControllerPath();
        _undo.Clear();
        _redo.Clear();
        Refresh(true);
        OpenPage(new(PageKind.Ladder, project.Routines[0].Id));
        Status(path is null ? "Ready" : $"Opened {Path.GetFileName(path)}");
        if (path is not null) RememberRecentProject(path);
    }

    private async Task NewProjectAsync()
    {
        if (await CanReplaceAsync()) StartBlankProject(LadderProject.Create());
    }

    private void StartBlankProject(LadderProject blank)
    {
        _blankRevision = blank.Revision;
        Reset(blank, null);
        Status("Click the wire to add an instruction. Press F1 for Quick Start or choose Help → Examples.");
    }

    private async Task OpenAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open Ladder Project",
            FileTypeFilter = [new("Ladder Project") { Patterns = ["*.ladder.json"] }, FilePickerFileTypes.All]
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) await OpenProjectAsync(path);
    }

    private async Task OpenProjectAsync(string path)
    {
        // Save first in case the user is reopening the same file. The editor
        // stays interactive during the read, so Discard only covers prior edits.
        if (!await CanReplaceAsync()) return;
        var before = ReplacementState();
        var json = await File.ReadAllTextAsync(path);
        if (before != ReplacementState())
        {
            Status("The project changed while opening the file. Your edits are still open. Try Open again.");
            return;
        }
        Reset(ProjectFile.Deserialize(json), path);
    }

    private void RememberRecentProject(string path)
    {
        _recentProjects.Remember(path);
        RefreshRecentProjectsMenu();
    }

    private void RefreshRecentProjectsMenu()
    {
        var paths = _recentProjects.Paths;
        var names = paths.ToLookup(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
        _recentProjectsMenu.ItemsSource = paths.Count == 0
            ? new[] { new MenuItem { Header = "No recent projects", IsEnabled = false } }
            : paths.Select(path =>
            {
                var name = Path.GetFileName(path);
                var label = names[name].Skip(1).Any() ? $"{name} · {Path.GetDirectoryName(path)}" : name;
                var header = new TextBlock { Text = label, MaxWidth = 480, TextTrimming = TextTrimming.CharacterEllipsis };
                var item = Item(header, () => RunFileAction(() => OpenProjectAsync(path)));
                ToolTip.SetTip(item, path);
                return item;
            }).ToArray();
    }

    private async Task<bool> SaveAsync(bool saveAs, Window? owner = null)
    {
        var path = saveAs ? null : _path;
        if (path is null)
        {
            var invalidCharacters = Path.GetInvalidFileNameChars();
            var fileName = string.Concat(Project.Name.Select(character => invalidCharacters.Contains(character) ? '_' : character));
            var file = await (owner ?? this).StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save Ladder Project", SuggestedFileName = $"{fileName}.ladder.json",
                DefaultExtension = "ladder.json", FileTypeChoices = [new("Ladder Project") { Patterns = ["*.ladder.json"] }]
            });
            path = file?.TryGetLocalPath();
            if (path is null) return false;
        }

        if (_buildTargetView is { } targetView && !await targetView.TrySaveWifiSettingsAsync(owner ?? this)) return false;
        RememberControllerPath();
        var revision = Project.Revision;
        var networks = TargetNetworks().ToArray();
        var controllerPath = Project.ControllerPath;
        var downloadPaths = DownloadPaths().ToArray();
        var builds = BuildSummaryVersions().ToArray();
        var savedProject = Project;
        await ProjectFile.SaveAsync(path, ProjectFile.Serialize(Project));
        if (!ReferenceEquals(Project, savedProject)) return false;
        _path = path;
        _savedRevision = revision;
        _savedTargetNetworks = networks;
        _savedControllerPath = controllerPath;
        _savedDownloadPaths = downloadPaths;
        _savedBuildVersions = builds;
        UpdateStatus();
        RememberRecentProject(path);
        if (Dirty)
        {
            Status($"Saved {Path.GetFileName(path)}. Newer edits are still unsaved.");
            return false;
        }
        Status($"Saved {Path.GetFileName(path)}");
        return true;
    }

    // A revision alone misses port, build and network changes. Unsaved
    // Wi-Fi fields live outside the project until the user saves them.
    private (LadderProject Project, long WifiVersion, string? Unsaved) ReplacementState() =>
        (Project, _wifiDraftVersion, Dirty ? ProjectFile.Serialize(Project) : null);

    private async Task<bool> CanReplaceAsync(Window? owner = null)
    {
        if (!Dirty) return true;
        var dialogOwner = owner ?? this;
        var dialog = new Window
        {
            Title = "Save changes?", Width = 400, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            RequestedThemeVariant = dialogOwner.RequestedThemeVariant
        };
        ShellStyle.Apply(dialog);
        var save = Ui.Button("Save", () => dialog.Close("save"));
        save.IsDefault = true;
        var cancel = Ui.Button("Cancel", () => dialog.Close("cancel"));
        cancel.IsCancel = true;
        dialog.Content = ShellStyle.Confirmation($"Save changes to {Project.Name}?", 290,
            save, Ui.Button("Discard", () => dialog.Close("discard")), cancel);
        var before = ReplacementState();
        var choice = await dialog.ShowDialog<string?>(dialogOwner);
        if (choice != "discard") return choice == "save" && await SaveAsync(false, owner);
        if (before == ReplacementState()) return true;
        Status("The project changed while you were deciding. Your edits are still open.");
        return false;
    }

    internal async void RunFileAction(Func<Task> action)
    {
        if (_fileAction) return;
        _fileAction = true;
        try { await action(); }
        catch (Exception exception) when (IsFileError(exception)) { Status(exception.Message); }
        finally { _fileAction = false; }
    }

    private static bool IsFileError(Exception exception) => exception is IOException or InvalidDataException or
        UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException or NotSupportedException;
}
