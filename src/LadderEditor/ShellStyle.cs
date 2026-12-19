using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;
using Path = Avalonia.Controls.Shapes.Path;

namespace LadderEditor;

internal enum ShellIcon
{
    Project, Folder, Routine, Tag, Controller, Io, Simulator, Types, CrossReference,
    Connect, Disconnect, Run, Stop, Download, Upload, Edit, Back, ChevronRight, ChevronDown, Module,
    Warning, Error, Delete, MoveUp, MoveDown, History, Close, Theme, Copy, Refresh, Explorer, Plus, Minus
}

internal static partial class ShellStyle
{
    public const string NavigationClass = "shell-navigation";
    public const string InlineActionClass = "shell-inline-action";
    private const string SidebarShortcutClass = "sidebar-shortcut";
    private const string SidebarShortcutActiveClass = "sidebar-shortcut-active";
    public const string RibbonCategoryClass = "ribbon-category";
    public const string RibbonToolClass = "ribbon-tool";
    public const string RibbonSearchClass = "ribbon-search";
    public const string PinMapButtonClass = "pin-map-button";
    public const string ContextMenuItemClass = "shell-context-menu-item";
    private const string CommandClass = "shell-command";
    private const string PrimaryClass = "shell-primary";
    private const string DeleteClass = "shell-delete";
    private const string EditBarClass = "shell-edit-bar";
    private const string DisclosureClass = "shell-disclosure";
    internal const double CardHeadingContentHeight = 28;
    internal const double CardHeadingVerticalPadding = 6;
    private const string BandFill = "ShellBandFill";
    private const string Outline = "ShellOutline";
    private const string ControlFill = "ShellControlFill";
    private const string HoverFill = "ShellHoverFill";
    private const string PressedFill = "ShellPressedFill";
    private const string WorkspaceFill = "ShellWorkspaceFill";
    private const string SidebarFill = "ShellSidebarFill";
    private const string PrimaryFill = "ShellPrimaryFill";
    private const string PrimaryHoverFill = "ShellPrimaryHoverFill";
    private const string RibbonFill = "ShellRibbonFill";
    private const string RibbonLinkText = "ShellRibbonLinkText";
    private const string SectionFill = "ShellSectionFill";
    private const string EditBarFill = "ShellEditBarFill";
    private const string EditBarEdge = "ShellEditBarEdge";
    private const string TableHeaderFill = "ShellTableHeaderFill";
    private const string TableHeaderText = "ShellTableHeaderText";
    private const string TreeGuideStroke = "ShellTreeGuideStroke";
    private const string InputTagText = "ShellInputTagText";
    private const string OutputTagText = "ShellOutputTagText";
    private const string ControllerHeaderClass = "controller-header";
    private const string ControllerRunningClass = "controller-running";
    private const string ControllerStoppedClass = "controller-stopped";
    private const string ControllerFaultedClass = "controller-faulted";
    private const string ControllerInactiveClass = "controller-inactive";
    private const string ControllerRunningText = "ShellControllerRunningText";
    private const string ControllerStoppedText = "ShellControllerStoppedText";
    private const string ControllerFaultedText = "ShellControllerFaultedText";
    private const string ControllerInactiveText = "ShellControllerInactiveText";
    private const string ControllerRunningFill = "ShellControllerRunningFill";
    private const string ControllerStoppedFill = "ShellControllerStoppedFill";
    private const string ControllerFaultedFill = "ShellControllerFaultedFill";
    internal const string DiagnosticFill = ControllerFaultedFill;
    internal const string RungSelectionFill = PrimaryFill;
    private static readonly SolidColorBrush StoppedHeaderText = new(Color.Parse("#21252B"));

    public static void Install(Application app) => Install(app.Resources, app.Styles);

    public static void Apply(Window window)
    {
        if (Application.Current?.Resources.TryGetResource(WorkspaceFill, ThemeVariant.Dark, out _) != true)
            Install(window.Resources, window.Styles);
        window.Bind(Window.BackgroundProperty, Resource(WorkspaceFill));
    }

    private static void Install(IResourceDictionary resourceHost, Styles styles)
    {
        var resources = new ResourceDictionary();
        resources.ThemeDictionaries[ThemeVariant.Dark] = Palette("#1B1D22", "#3A3E47", "#2C3037", "#333740", "#40454F", "#23262B", "#24272E",
            sidebar: "#292B30", primary: "#205D89", primaryHover: "#2B709E", ribbonLinkText: "#84C9FA",
            editBar: "#203E59", editEdge: "#63B5EF",
            section: "#25272B", tableHeader: "#303238", tableHeaderText: "#DCE1EA", treeGuide: "#647487",
            inputTagText: "#68DED6", outputTagText: "#FFD075",
            running: "#83D6AA", stopped: "#E9BD6A", faulted: "#F49B9B", inactive: "#A1ABBA",
            runningFill: "#20563C", stoppedFill: "#CFD3DA", faultedFill: "#602C35");
        resources.ThemeDictionaries[ThemeVariant.Light] = Palette("#F1F2F5", "#CBD0D8", "#FFFFFF", "#E5E8EE", "#D7DCE5", "#FAFBFD", "#F9FBFD",
            sidebar: "#E8ECF1", primary: "#246294", primaryHover: "#184B77", ribbonLinkText: "#2370A2",
            editBar: "#DCECFB", editEdge: "#3784BD",
            section: "#ECEEF2", tableHeader: "#E2E6ED", tableHeaderText: "#394454", treeGuide: "#8996A8",
            inputTagText: "#005346", outputTagText: "#693E00",
            running: "#186645", stopped: "#8B5206", faulted: "#A92B42", inactive: "#536275",
            runningFill: "#D6EEDC", stoppedFill: "#D7DAE0", faultedFill: "#F6DADD");
        resourceHost.MergedDictionaries.Add(resources);

        Add(selector => selector.OfType<Window>(), new Setter(Window.BackgroundProperty, Resource(WorkspaceFill)));
        Add(selector => selector.OfType<Button>(),
            new Setter(TemplatedControl.BackgroundProperty, Resource(ControlFill)),
            new Setter(TemplatedControl.BorderBrushProperty, Resource(Outline)),
            new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(1)),
            new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(4)));
        Add(selector => selector.OfType<Button>().Class(CommandClass),
            new Setter(TemplatedControl.PaddingProperty, new Thickness(9, 4)),
            new Setter(Layoutable.MinHeightProperty, 28d));
        Add(selector => selector.OfType<Button>().Class(DeleteClass),
            new Setter(TemplatedControl.ForegroundProperty, Resource(ControllerFaultedText)));
        Add(selector => selector.OfType<Border>().Class(EditBarClass).Descendant().OfType<Button>().Class(":disabled"),
            new Setter(TemplatedControl.ForegroundProperty, Resource(ControllerInactiveText)),
            new Setter(Visual.OpacityProperty, 0.65d));
        Add(selector => ButtonPresenter(selector.OfType<Border>().Class(EditBarClass).Descendant().OfType<Button>().Class(":disabled")),
            new Setter(ContentPresenter.BackgroundProperty, Resource(ControlFill)),
            new Setter(ContentPresenter.BorderBrushProperty, Resource(Outline)),
            new Setter(ContentPresenter.ForegroundProperty, Resource(ControllerInactiveText)));
        Add(selector => ButtonPresenter(selector.OfType<Button>().Class(":pointerover")),
            new Setter(ContentPresenter.BackgroundProperty, Resource(HoverFill)),
            new Setter(ContentPresenter.BorderBrushProperty, Resource(Outline)));
        Add(selector => ButtonPresenter(selector.OfType<Button>().Class(":pressed")),
            new Setter(ContentPresenter.BackgroundProperty, Resource(PressedFill)),
            new Setter(ContentPresenter.BorderBrushProperty, Resource(Outline)));
        Add(selector => ButtonPresenter(selector.OfType<Button>().Class(PinMapButtonClass).Class(":disabled")),
            new Setter(ContentPresenter.BackgroundProperty, Brushes.Transparent));
        Add(selector => selector.OfType<Button>().Class(PrimaryClass),
            new Setter(TemplatedControl.ForegroundProperty, Brushes.White),
            new Setter(TemplatedControl.BackgroundProperty, Resource(PrimaryFill)),
            new Setter(TemplatedControl.BorderBrushProperty, Resource(PrimaryFill)));
        Add(selector => ButtonPresenter(selector.OfType<Button>().Class(PrimaryClass).Class(":pointerover")),
            new Setter(ContentPresenter.ForegroundProperty, Brushes.White),
            new Setter(ContentPresenter.BackgroundProperty, Resource(PrimaryHoverFill)),
            new Setter(ContentPresenter.BorderBrushProperty, Resource(PrimaryHoverFill)));
        Add(selector => ButtonPresenter(selector.OfType<Button>().Class(PrimaryClass).Class(":pressed")),
            new Setter(ContentPresenter.ForegroundProperty, Brushes.White),
            new Setter(ContentPresenter.BackgroundProperty, Resource(PrimaryFill)),
            new Setter(ContentPresenter.BorderBrushProperty, Resource(PrimaryFill)));
        Add(selector => selector.OfType<Button>().Class(InlineActionClass),
            new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent),
            new Setter(TemplatedControl.BorderBrushProperty, Brushes.Transparent),
            new Setter(TemplatedControl.PaddingProperty, new Thickness(2, 2, 6, 2)),
            new Setter(TemplatedControl.FontWeightProperty, FontWeight.SemiBold),
            new Setter(Layoutable.MinHeightProperty, 25d));
        Add(selector => ButtonPresenter(selector.OfType<Button>().Class(InlineActionClass).Class(":pointerover")),
            new Setter(ContentPresenter.BorderBrushProperty, Brushes.Transparent));
        Add(selector => selector.OfType<Expander>().Class(DisclosureClass),
            new Setter(Layoutable.MinHeightProperty, 29d),
            new Setter(Layoutable.MinWidthProperty, 0d),
            new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent),
            new Setter(TemplatedControl.PaddingProperty, new Thickness(4, 4, 4, 8)));
        Add(selector => DisclosureHeader(selector),
            new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent),
            new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)),
            new Setter(TemplatedControl.FontWeightProperty, FontWeight.SemiBold),
            new Setter(TemplatedControl.PaddingProperty, new Thickness(0)));
        Add(selector => DisclosureHeader(selector).Class(":pointerover").Template().OfType<Border>().Name("ToggleButtonBackground"),
            new Setter(Border.BackgroundProperty, Resource(HoverFill)));
        Add(selector => selector.OfType<Expander>().Class(DisclosureClass).Template().OfType<Border>().Name("ExpanderContent"),
            new Setter(Border.BorderThicknessProperty, new Thickness(0)));
        Add(selector => selector.OfType<TextBox>(), FieldSetters());
        Add(selector => selector.OfType<ComboBox>(), FieldSetters());
        StyleMenuRows(selector => selector.OfType<MenuItem>().Class(ContextMenuItemClass));
        StyleMenuRows(MainMenuRow);
        // Fluent shares the chevron column across the popup. Leaf shortcuts can use that space.
        Add(selector => MainMenuRow(selector).Class(":empty").Template().OfType<TextBlock>().Name("PART_InputGestureText"),
            new Setter(Grid.ColumnSpanProperty, 2));
        Add(selector => MainMenuRow(selector).Template().OfType<Path>().Name("PART_ChevronPath"),
            new Setter(Layoutable.HorizontalAlignmentProperty, HorizontalAlignment.Right));
        Add(selector => MainMenuRow(selector).PropertyEquals(MenuItem.InputGestureProperty, null)
                .Template().OfType<TextBlock>().Name("PART_InputGestureText"),
            new Setter(Visual.IsVisibleProperty, false));
        Add(selector => selector.OfType<ToggleButton>().Class(RibbonCategoryClass),
            new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent),
            new Setter(TemplatedControl.BorderBrushProperty, Brushes.Transparent),
            new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0, 0, 0, 2)),
            new Setter(TemplatedControl.PaddingProperty, new Thickness(9, 3)),
            new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(4, 4, 0, 0)),
            new Setter(Layoutable.MinHeightProperty, 28d));
        Add(selector => ButtonPresenter(selector.OfType<ToggleButton>().Class(RibbonCategoryClass).Class(":pointerover")),
            new Setter(ContentPresenter.BackgroundProperty, Resource(HoverFill)),
            new Setter(ContentPresenter.BorderBrushProperty, Brushes.Transparent));
        Add(selector => ButtonPresenter(selector.OfType<ToggleButton>().Class(RibbonCategoryClass).Class(":checked")),
            new Setter(ContentPresenter.BackgroundProperty, Resource(RibbonFill)),
            new Setter(ContentPresenter.BorderBrushProperty, Resource("SystemControlHighlightAccentBrush")));

        Add(selector => selector.OfType<Button>().Class(RibbonToolClass),
            new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent),
            new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)),
            new Setter(TemplatedControl.PaddingProperty, new Thickness(3, 2)),
            new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(4)),
            new Setter(Layoutable.WidthProperty, 66d),
            new Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch),
            new Setter(ContentControl.VerticalContentAlignmentProperty, VerticalAlignment.Top));
        Add(selector => ButtonPresenter(selector.OfType<Button>().Class(RibbonToolClass).Class(":pointerover")),
            new Setter(ContentPresenter.BackgroundProperty, Resource(HoverFill)));
        Add(selector => ButtonPresenter(selector.OfType<Button>().Class(RibbonToolClass).Class(":pressed")),
            new Setter(ContentPresenter.BackgroundProperty, Resource(PressedFill)));
        Add(selector => ButtonPresenter(selector.OfType<Button>().Class(RibbonToolClass).Class(":disabled")),
            new Setter(ContentPresenter.BackgroundProperty, Brushes.Transparent),
            new Setter(Visual.OpacityProperty, 0.55));
        Add(selector => selector.OfType<Button>().Class(RibbonSearchClass),
            new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent),
            new Setter(TemplatedControl.BorderBrushProperty, Brushes.Transparent),
            new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)),
            new Setter(TemplatedControl.ForegroundProperty, Resource(RibbonLinkText)),
            new Setter(TemplatedControl.PaddingProperty, new Thickness(7, 3)),
            new Setter(Layoutable.MarginProperty, new Thickness(4, 0, 0, 0)));
        foreach (var (state, foreground) in new[]
        {
            (":pointerover", RibbonLinkText),
            (":pressed", RibbonLinkText),
            (":disabled", ControllerInactiveText)
        })
        {
            Add(selector => ButtonPresenter(selector.OfType<Button>().Class(RibbonSearchClass).Class(state)),
                new Setter(ContentPresenter.BackgroundProperty, Brushes.Transparent),
                new Setter(ContentPresenter.BorderBrushProperty, Brushes.Transparent),
                new Setter(ContentPresenter.ForegroundProperty, Resource(foreground)));
        }

        Add(selector => selector.OfType<ListBox>().Class(NavigationClass).Descendant().OfType<ListBoxItem>(),
            new Setter(TemplatedControl.PaddingProperty, new Thickness(7, 3)),
            new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(4)),
            new Setter(Layoutable.MinHeightProperty, 25d));
        Add(selector => selector.OfType<Button>().Class(SidebarShortcutClass),
            new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent),
            new Setter(TemplatedControl.BorderBrushProperty, Brushes.Transparent));
        Add(selector => ButtonPresenter(selector.OfType<Button>().Class(SidebarShortcutClass).Class(":pointerover")),
            new Setter(ContentPresenter.BorderBrushProperty, Resource("SystemControlHighlightAccentBrush")));
        Add(selector => ButtonPresenter(selector.OfType<Button>().Class(SidebarShortcutClass).Class(":focus-visible")),
            new Setter(ContentPresenter.BorderBrushProperty, Resource("SystemControlHighlightAccentBrush")));
        Add(selector => selector.OfType<Button>().Class(SidebarShortcutClass).Class(SidebarShortcutActiveClass),
            new Setter(TemplatedControl.BackgroundProperty, Resource(PrimaryFill)),
            new Setter(TemplatedControl.BorderBrushProperty, Resource("SystemControlHighlightAccentBrush")),
            new Setter(TemplatedControl.ForegroundProperty, Brushes.White));
        Add(selector => ButtonPresenter(selector.OfType<Button>().Class(SidebarShortcutClass).Class(SidebarShortcutActiveClass).Class(":pointerover")),
            new Setter(ContentPresenter.BackgroundProperty, Resource(PrimaryHoverFill)),
            new Setter(ContentPresenter.BorderBrushProperty, Resource("SystemControlHighlightAccentBrush")));
        Add(selector => ButtonPresenter(selector.OfType<Button>().Class(SidebarShortcutClass).Class(SidebarShortcutActiveClass).Class(":pressed")),
            new Setter(ContentPresenter.BackgroundProperty, Resource(PrimaryFill)),
            new Setter(ContentPresenter.BorderBrushProperty, Resource("SystemControlHighlightAccentBrush")));
        Add(selector => selector.OfType<Button>().Class(ControllerHeaderClass),
            new Setter(TemplatedControl.BackgroundProperty, Resource(BandFill)),
            new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0, 0, 0, 1)),
            new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(0)),
            new Setter(TemplatedControl.PaddingProperty, new Thickness(12, 6, 7, 6)),
            new Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        Add(selector => selector.OfType<Button>().Class(ControllerHeaderClass).Class(ControllerRunningClass),
            new Setter(TemplatedControl.BackgroundProperty, Resource(ControllerRunningFill)));
        Add(selector => selector.OfType<Button>().Class(ControllerHeaderClass).Class(ControllerStoppedClass),
            new Setter(TemplatedControl.BackgroundProperty, Resource(ControllerStoppedFill)),
            new Setter(TemplatedControl.ForegroundProperty, StoppedHeaderText));
        Add(selector => selector.OfType<Button>().Class(ControllerHeaderClass).Class(ControllerFaultedClass),
            new Setter(TemplatedControl.BackgroundProperty, Resource(ControllerFaultedFill)));
        Add(selector => ButtonPresenter(selector.OfType<Button>().Class(ControllerHeaderClass).Class(":pointerover")),
            ControllerHeaderInteraction());
        Add(selector => ButtonPresenter(selector.OfType<Button>().Class(ControllerHeaderClass).Class(":pressed")),
            ControllerHeaderInteraction());
        foreach (var (modeClass, textColor) in new[]
        {
            (ControllerRunningClass, ControllerRunningText), (ControllerStoppedClass, ControllerStoppedText),
            (ControllerFaultedClass, ControllerFaultedText), (ControllerInactiveClass, ControllerInactiveText)
        })
        {
            Add(selector => selector.OfType<TextBlock>().Class(modeClass),
                new Setter(TextBlock.ForegroundProperty, Resource(textColor)));
            Add(selector => selector.OfType<TextBox>().Class(modeClass),
                new Setter(TemplatedControl.ForegroundProperty, Resource(textColor)));
        }

        // Only style dropdown rows, leaving the menu bar buttons alone.
        static Selector MainMenuRow(Selector? selector) => selector.OfType<Menu>().Descendant()
            .OfType<MenuItem>().Descendant().OfType<MenuItem>();

        void StyleMenuRows(Func<Selector?, Selector> row)
        {
            // Align both edges with the Fluent separator's 12-DIP inset.
            Add(row, new Setter(TemplatedControl.PaddingProperty, new Thickness(12, 4)));
            Add(selector => row(selector).Template().OfType<TextBlock>().Name("PART_InputGestureText"),
                new Setter(Layoutable.MarginProperty, new Thickness(12, 0, 0, 0)),
                new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
        }

        void Add(Func<Selector?, Selector> select, params Setter[] setters)
        {
            var style = new Style(select);
            foreach (var setter in setters) style.Setters.Add(setter);
            styles.Add(style);
        }
    }

    private static Setter[] FieldSetters() =>
    [
        new(Layoutable.MinHeightProperty, 28d),
        new(TemplatedControl.BackgroundProperty, Resource(BandFill)),
        new(TemplatedControl.BorderBrushProperty, Resource(Outline)),
        new(TemplatedControl.CornerRadiusProperty, new CornerRadius(4))
    ];

    public static TextBox PortField(string? placeholder = null, bool readOnly = false) => new()
    {
        PlaceholderText = placeholder, IsReadOnly = readOnly,
        FontFamily = new FontFamily("Consolas, monospace"),
        MinHeight = 29, VerticalContentAlignment = VerticalAlignment.Center,
        // Center the visible capitals and digits within the monospace line.
        Padding = new Thickness(4, 2, 4, 0)
    };

    private static Setter[] ControllerHeaderInteraction() =>
    [
        new(ContentPresenter.BackgroundProperty, new Binding(nameof(TemplatedControl.Background))
            { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) }),
        new(ContentPresenter.ForegroundProperty, new Binding(nameof(TemplatedControl.Foreground))
            { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) }),
        new(ContentPresenter.BorderBrushProperty, Resource("SystemControlHighlightAccentBrush"))
    ];

    public static Border Band(Control child, Thickness padding, Thickness edge) => Band(child, padding, edge, BandFill);

    public static Border Sidebar(Control child) => Band(child, new Thickness(0), new Thickness(0, 0, 1, 0), SidebarFill);

    public static Button SidebarControllerHeader(Control child, Action action)
    {
        var button = Ui.Button("", action);
        button.Content = child;
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.VerticalAlignment = VerticalAlignment.Stretch;
        button.Cursor = new Cursor(StandardCursorType.Hand);
        button.Classes.Add(ControllerHeaderClass);
        return button;
    }

    public static Control DownChevron(TextBlock label)
    {
        var chevron = Icon(ShellIcon.ChevronDown, 10);
        chevron.Height = 6;
        chevron.Bind(Path.StrokeProperty, new Binding(nameof(TextBlock.Foreground)) { Source = label });
        return chevron;
    }

    public static Border SidebarControllerActions(Button header, Button changeMode, Button disconnect)
    {
        var row = Ui.Grid("*,Auto");
        row.ColumnSpacing = 6;
        changeMode.HorizontalAlignment = HorizontalAlignment.Stretch;
        changeMode.HorizontalContentAlignment = HorizontalAlignment.Center;
        disconnect.MinWidth = 108;
        disconnect.HorizontalContentAlignment = HorizontalAlignment.Center;
        row.Place(changeMode, 0);
        row.Place(disconnect, 1);
        var panel = new Border
        {
            Child = row, IsVisible = false, Padding = new Thickness(7), BorderThickness = new Thickness(0, 0, 0, 1)
        };
        panel.Bind(Border.BackgroundProperty, new Binding(nameof(Button.Background)) { Source = header });
        panel.Bind(Border.BorderBrushProperty, Resource(Outline));
        return panel;
    }

    public static Border Card(Control child, Thickness padding)
    {
        var card = Band(child, padding, new Thickness(1), BandFill);
        card.CornerRadius = new CornerRadius(4);
        return card;
    }

    public static Border RibbonBand(Control child, Thickness padding, Thickness edge) => Band(child, padding, edge, RibbonFill);

    internal static void PinMapOutline(Avalonia.Controls.Shapes.Polygon outline)
    {
        outline.Bind(Avalonia.Controls.Shapes.Shape.FillProperty, Resource(RibbonFill));
        outline.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty, Resource(Outline));
    }

    internal static void PinMapContact(Avalonia.Controls.Shapes.Ellipse contact) =>
        contact.Bind(Avalonia.Controls.Shapes.Shape.FillProperty, Resource(ControllerInactiveText));

    public static Border Section(Control child, Thickness padding, Thickness edge) => Band(child, padding, edge, SectionFill);

    public static Border EditBar(Control content, Button? delete = null, bool top = false)
    {
        var bar = new Border
        {
            Child = delete is null ? content : EditActions(content, delete),
            Padding = new Thickness(10, 7),
            BorderThickness = top ? new Thickness(0, 0, 0, 2) : new Thickness(0, 2, 0, 0)
        };
        bar.Classes.Add(EditBarClass);
        bar.Bind(Border.BackgroundProperty, Resource(EditBarFill));
        bar.Bind(Border.BorderBrushProperty, Resource(EditBarEdge));
        return bar;
    }

    public static Grid EditActions(Control content, Button delete)
    {
        var row = Ui.Grid("*,Auto", "Auto,Auto");
        row.ColumnSpacing = 10;
        content.VerticalAlignment = VerticalAlignment.Center;
        delete.HorizontalAlignment = HorizontalAlignment.Right;
        delete.VerticalAlignment = VerticalAlignment.Center;
        row.Place(content, 0);
        row.Place(delete, 1);
        // A single command fits next to Delete even at the smallest supported pane width.
        // Give editors their own line when a splitter leaves too little room for a field.
        if (content is not Button) row.SizeChanged += (_, args) =>
        {
            const double minimumEditorWidth = 160;
            var stack = args.NewSize.Width < minimumEditorWidth + row.ColumnSpacing + delete.DesiredSize.Width;
            Grid.SetColumnSpan(content, stack ? 2 : 1);
            Grid.SetRow(delete, stack ? 1 : 0);
            row.RowSpacing = stack ? 6 : 0;
        };
        return row;
    }

    public static Button DeleteButton(string label, string tip, Action action)
    {
        var button = Ui.Button(label, action, tip);
        Command(button, label, ShellIcon.Delete);
        button.Classes.Add(DeleteClass);
        ToolTip.SetShowOnDisabled(button, true);
        return button;
    }

    public static Button IconButton(ShellIcon icon, string label, Action action, double size = 14)
    {
        var button = Ui.Button("", action, label);
        ToolTip.SetShowOnDisabled(button, true);
        button.Width = 32;
        button.Height = 29;
        button.Padding = new Thickness(0);
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        var symbol = Icon(icon, size);
        symbol.Bind(Path.StrokeProperty, new Binding(nameof(Button.Foreground)) { Source = button });
        button.Content = symbol;
        AutomationProperties.SetName(button, label);
        return button;
    }

    public static void LinkColor(TemplatedControl control) => control.Bind(TemplatedControl.ForegroundProperty, Resource(RibbonLinkText));

    public static Border Confirmation(string message, double maximumMessageHeight, params Button[] buttons)
    {
        var actions = Ui.Row(buttons);
        actions.HorizontalAlignment = HorizontalAlignment.Center;
        var prompt = new TextBlock
        {
            Text = message, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center
        };
        var content = new StackPanel
        {
            Spacing = 12,
            Children = { new ScrollViewer { Content = prompt, MaxHeight = maximumMessageHeight }, actions }
        };
        return Section(content, new Thickness(18), new Thickness(0));
    }

    public static Border TableHeader(Grid columns)
    {
        foreach (var label in columns.Children.OfType<TextBlock>())
        {
            label.FontSize = 12;
            label.FontWeight = FontWeight.SemiBold;
            label.Bind(TextBlock.ForegroundProperty, Resource(TableHeaderText));
        }

        var header = Band(columns, new Thickness(10, 5), new Thickness(0, 0, 0, 1), TableHeaderFill);
        header.MinHeight = 28;
        return header;
    }

    private static Border Band(Control child, Thickness padding, Thickness edge, string fill)
    {
        var border = new Border { Child = child, Padding = padding, BorderThickness = edge };
        border.Bind(Border.BackgroundProperty, Resource(fill));
        border.Bind(Border.BorderBrushProperty, Resource(Outline));
        return border;
    }

    public static Border Workspace(Control child)
    {
        var border = new Border { Child = child };
        border.Bind(Border.BackgroundProperty, Resource(WorkspaceFill));
        return border;
    }

    public static void BuildPageColumn(Control content)
    {
        content.MaxWidth = 960;
        content.Margin = new Thickness(11, 10);
    }

    public static void Command(Button button, string label, ShellIcon icon)
    {
        if (!button.Classes.Contains(CommandClass)) button.Classes.Add(CommandClass);
        if (button.Content is Grid { Tag: ValueTuple<string, ShellIcon> current } && current == (label, icon)) return;
        var header = IconLabel(Ui.Text(label), icon, 14);
        header.Tag = (label, icon);
        button.Content = header;
        AutomationProperties.SetName(button, label);
    }

    public static Control SidebarLabel(TextBlock text, ShellIcon icon) => IconLabel(text, icon, 15);

    private static Border Dot() => new()
    {
        Width = 8, Height = 8, CornerRadius = new CornerRadius(4),
        VerticalAlignment = VerticalAlignment.Center
    };

    public static Border StatusDot(TextBlock status)
    {
        var dot = Dot();
        dot.Bind(Border.BackgroundProperty, new Binding(nameof(TextBlock.Foreground)) { Source = status });
        return dot;
    }

    public static Border RoutineDiagnosticDot()
    {
        var dot = Dot();
        dot.IsVisible = false;
        dot.Bind(Border.BackgroundProperty, Resource(ControllerFaultedText));
        ToolTip.SetTip(dot, "Routine has diagnostics.");
        return dot;
    }

    public static Border VerticalRule()
    {
        var line = new Border { Width = 1, Height = 20, VerticalAlignment = VerticalAlignment.Center };
        line.Bind(Border.BackgroundProperty, Resource(Outline));
        return line;
    }

    public static ListBoxItem SidebarDivider()
    {
        var line = new Border { Height = 1 };
        line.Bind(Border.BackgroundProperty, Resource(Outline));
        return new ListBoxItem
        {
            Content = line, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(7, 4), MinHeight = 0,
            IsEnabled = false, Focusable = false, IsHitTestVisible = false
        };
    }

    public static Button SidebarShortcut(ShellIcon icon, string name, string tooltip, Action open)
    {
        var button = IconButton(icon, name, open, 15);
        ToolTip.SetTip(button, tooltip);
        button.Classes.Add(SidebarShortcutClass);
        button.Width = 22;
        button.Height = 19;
        return button;
    }

    public static void ShowSidebarShortcut(Button button, bool active) =>
        button.Classes.Set(SidebarShortcutActiveClass, active);

    public static Button TreeDisclosure(bool expanded, Action toggle)
    {
        var label = expanded ? "Collapse values" : "Expand values";
        var button = Ui.Button("", toggle, label);
        button.Width = button.Height = 18;
        button.Padding = new Thickness(0);
        button.HorizontalAlignment = HorizontalAlignment.Center;
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        button.Focusable = false;
        var symbol = Icon(expanded ? ShellIcon.ChevronDown : ShellIcon.ChevronRight, 8);
        symbol.Width = expanded ? 8 : 4;
        symbol.Height = expanded ? 4 : 8;
        symbol.Bind(Path.StrokeProperty, new Binding(nameof(Button.Foreground)) { Source = button });
        button.Content = symbol;
        AutomationProperties.SetName(button, label);
        return button;
    }

    public static void Disclosure(Expander expander)
    {
        expander.Classes.Add(DisclosureClass);
        expander.Resources["ExpanderChevronMargin"] = new Thickness(8, 0, 0, 0);
        expander.Resources["ExpanderChevronBackground"] = Brushes.Transparent;
        expander.Resources["ExpanderChevronBackgroundPointerOver"] = Brushes.Transparent;
        expander.Resources["ExpanderChevronBackgroundPressed"] = Brushes.Transparent;
        expander.Resources["ExpanderChevronBackgroundDisabled"] = Brushes.Transparent;
    }

    public static void PrimaryAction(Button button, bool primary = true)
    {
        button.Classes.Set(CommandClass, true);
        button.Classes.Set(PrimaryClass, primary);
    }

    public static void Muted(TextBlock text) => text.Bind(TextBlock.ForegroundProperty, Resource(ControllerInactiveText));

    public static Control WarningLabel(string message)
    {
        var text = Ui.Text(message, bold: true);
        text.TextWrapping = TextWrapping.Wrap;
        text.Bind(TextBlock.ForegroundProperty, Resource(ControllerStoppedText));
        return IconLabel(text, ShellIcon.Warning, 16);
    }

    public static void ColorTreeGuide(TemplatedControl guide) => guide.Bind(TemplatedControl.ForegroundProperty, Resource(TreeGuideStroke));

    public static IDisposable ColorIoTagName(TextBlock label, bool input) =>
        label.Bind(TextBlock.ForegroundProperty, Resource(input ? InputTagText : OutputTagText));

    public static void ShowStatus(Control label, bool running, bool stopped, bool faulted)
    {
        label.Classes.Set(ControllerRunningClass, running);
        label.Classes.Set(ControllerStoppedClass, stopped);
        label.Classes.Set(ControllerFaultedClass, faulted);
        label.Classes.Set(ControllerInactiveClass, !(running || stopped || faulted));
    }

    private static Grid IconLabel(TextBlock text, ShellIcon icon, double size)
    {
        var header = Ui.Grid("Auto,*");
        var symbol = Icon(icon, size);
        symbol.Margin = new Thickness(0, 0, 7, 0);
        symbol.Bind(Path.StrokeProperty, new Binding(nameof(TextBlock.Foreground)) { Source = text });
        header.Place(symbol, 0);
        header.Place(text, 1);
        return header;
    }

    internal static Path PreviewIcon(ShellIcon icon)
    {
        var glyph = Icon(icon, 56);
        glyph.Bind(Path.StrokeProperty, Resource(ControllerInactiveText));
        return glyph;
    }

    private static Path Icon(ShellIcon icon, double size) => new()
    {
        Width = size,
        Height = size,
        Data = Icons[icon],
        Stretch = Stretch.Uniform,
        StrokeThickness = 1.25,
        StrokeLineCap = PenLineCap.Round,
        StrokeJoin = PenLineJoin.Round,
        VerticalAlignment = VerticalAlignment.Center,
        // Center the controller's 3:2 glyph in the square icon slot.
        RenderTransform = icon == ShellIcon.Controller ? new TranslateTransform(0, size / 6) : null,
        IsHitTestVisible = false
    };

    private static Selector ButtonPresenter(Selector selector) => selector.Template()
        .OfType<ContentPresenter>().Name("PART_ContentPresenter");

    private static Selector DisclosureHeader(Selector? selector) => selector.OfType<Expander>().Class(DisclosureClass)
        .Template().OfType<ToggleButton>().Name("ExpanderHeader");

    private static DynamicResourceExtension Resource(string key) => new(key);

    private static ResourceDictionary Palette(string band, string outline, string control, string hover, string pressed,
        string workspace, string ribbon, string sidebar, string primary, string primaryHover, string ribbonLinkText,
        string editBar, string editEdge, string section, string tableHeader, string tableHeaderText, string treeGuide,
        string inputTagText, string outputTagText, string running, string stopped, string faulted, string inactive,
        string runningFill, string stoppedFill, string faultedFill) => new()
    {
        [BandFill] = new SolidColorBrush(Color.Parse(band)),
        [Outline] = new SolidColorBrush(Color.Parse(outline)),
        [ControlFill] = new SolidColorBrush(Color.Parse(control)),
        [HoverFill] = new SolidColorBrush(Color.Parse(hover)),
        [PressedFill] = new SolidColorBrush(Color.Parse(pressed)),
        [WorkspaceFill] = new SolidColorBrush(Color.Parse(workspace)),
        [SidebarFill] = new SolidColorBrush(Color.Parse(sidebar)),
        [PrimaryFill] = new SolidColorBrush(Color.Parse(primary)),
        [PrimaryHoverFill] = new SolidColorBrush(Color.Parse(primaryHover)),
        [RibbonFill] = new SolidColorBrush(Color.Parse(ribbon)),
        [RibbonLinkText] = new SolidColorBrush(Color.Parse(ribbonLinkText)),
        [SectionFill] = new SolidColorBrush(Color.Parse(section)),
        [EditBarFill] = new SolidColorBrush(Color.Parse(editBar)),
        [EditBarEdge] = new SolidColorBrush(Color.Parse(editEdge)),
        [TableHeaderFill] = new SolidColorBrush(Color.Parse(tableHeader)),
        [TableHeaderText] = new SolidColorBrush(Color.Parse(tableHeaderText)),
        [TreeGuideStroke] = new SolidColorBrush(Color.Parse(treeGuide)),
        [InputTagText] = new SolidColorBrush(Color.Parse(inputTagText)),
        [OutputTagText] = new SolidColorBrush(Color.Parse(outputTagText)),
        [ControllerRunningText] = new SolidColorBrush(Color.Parse(running)),
        [ControllerStoppedText] = new SolidColorBrush(Color.Parse(stopped)),
        [ControllerFaultedText] = new SolidColorBrush(Color.Parse(faulted)),
        [ControllerInactiveText] = new SolidColorBrush(Color.Parse(inactive)),
        [ControllerRunningFill] = new SolidColorBrush(Color.Parse(runningFill)),
        [ControllerStoppedFill] = new SolidColorBrush(Color.Parse(stoppedFill)),
        [ControllerFaultedFill] = new SolidColorBrush(Color.Parse(faultedFill))
    };

    private static readonly Dictionary<ShellIcon, Geometry> Icons = new Dictionary<ShellIcon, string>
    {
        [ShellIcon.Project] = "M3.5 1.5 H9.5 L12.5 4.5 V14.5 H3.5 Z M9.5 1.5 V4.5 H12.5 M6 8 H10 M6 11 H10",
        [ShellIcon.Folder] = "M2 4 H7 L9 6 H14 V13 H2 Z",
        [ShellIcon.Routine] = "M3 2 V14 M13 2 V14 M3 5 H13 M3 11 H13",
        [ShellIcon.Tag] = "M2 3 H8 L14 9 L8 15 L2 9 Z M5 6 H5.2",
        [ShellIcon.CrossReference] = "M2 3 H6 M4 3 V13 M4 8 H7 M4 13 H7 M9 3 H14 M9 8 H14 M9 13 H14",
        [ShellIcon.Controller] = "M2 4 H14 V12 H2 Z M5 7 H5.2 M8 7 H8.2 M11 7 H11.2 M5 9 H11",
        [ShellIcon.Io] = "M4 4 H12 V12 H4 Z M6 6 H10 V10 H6 Z M2 6 H4 M2 10 H4 M12 6 H14 M12 10 H14 M6 2 V4 M10 2 V4 M6 12 V14 M10 12 V14",
        [ShellIcon.Simulator] = "M2 3 H14 V11 H2 Z M8 11 V14 M5 14 H11",
        [ShellIcon.Types] = "M2 2 H7 V7 H2 Z M9 2 H14 V7 H9 Z M2 9 H7 V14 H2 Z M9 9 H14 V14 H9 Z",
        [ShellIcon.Module] = "M8 1.5 L14 5 V11 L8 14.5 L2 11 V5 Z M2 5 L8 8.5 L14 5 M8 8.5 V14.5",
        [ShellIcon.Connect] = "M9 4 L10 3 Q12 1 14 3 Q16 5 14 7 L11 10 Q9 12 7 10 M7 12 L6 13 Q4 15 2 13 Q0 11 2 9 L5 6 Q7 4 9 6 M6 10 L10 6",
        [ShellIcon.Disconnect] = "M3 4 L12 13 M9 4 L10 3 Q12 1 14 3 Q16 5 14 7 L12 9 M7 12 L6 13 Q4 15 2 13 Q0 11 2 9 L4 7",
        [ShellIcon.Run] = "M5 2 L13 8 L5 14 Z",
        [ShellIcon.Stop] = "M3 3 H13 V13 H3 Z",
        [ShellIcon.Download] = "M8 2 V10 M4 6 L8 10 L12 6 M2 11 V14 H14 V11",
        [ShellIcon.Upload] = "M8 10 V2 M4 6 L8 2 L12 6 M2 11 V14 H14 V11",
        [ShellIcon.Edit] = "M2 14 L3 10 L11.5 1.5 L14.5 4.5 L6 13 Z M10 3 L13 6",
        [ShellIcon.Delete] = "M2 4 H14 M6 4 V2 H10 V4 M3.5 4 L4.25 14 H11.75 L12.5 4 M6.5 6.5 V11.5 M9.5 6.5 V11.5",
        [ShellIcon.MoveUp] = "M8 14 V2 M3 7 L8 2 L13 7",
        [ShellIcon.MoveDown] = "M8 2 V14 M3 9 L8 14 L13 9",
        [ShellIcon.History] = "M1.75 2.5 V6 H5.25 M1.9 6 A6.25 6.25 0 1 1 2.3 10.6 M8 4.5 V8 L10.5 9.5",
        [ShellIcon.Close] = "M3 3 L13 13 M13 3 L3 13",
        [ShellIcon.Plus] = "M2 8 H14 M8 2 V14",
        // Give the horizontal stroke the same square bounds as the plus sign.
        [ShellIcon.Minus] = "M8 2 M2 8 H14 M8 14",
        [ShellIcon.Theme] = "M8 1 A7 7 0 1 1 8 15 A7 7 0 1 1 8 1 Z M8 1 V15 M10 3 V13 M12 4 V12",
        [ShellIcon.Copy] = "M5 5 H14 V15 H5 Z M2 11 V1 H10",
        [ShellIcon.Explorer] = "M1 6.5 A5.5 5.5 0 1 1 12 6.5 A5.5 5.5 0 1 1 1 6.5 M10.5 10.5 L15 15 M3 7 H5 L6 4 L7.5 9 L8.5 6 H10",
        [ShellIcon.Refresh] = "M14 3 V7 H10 M14 7 A6 6 0 1 0 13.5 11",
        [ShellIcon.Back] = "M14 8 H2 M7 3 L2 8 L7 13",
        [ShellIcon.ChevronRight] = "M5 2 L11 8 L5 14",
        [ShellIcon.ChevronDown] = "M2 5 L8 11 L14 5",
        [ShellIcon.Warning] = "M8 1.5 L14.5 13.5 H1.5 Z M8 5.5 V9 M8 11 V11.25",
        [ShellIcon.Error] = "M14.5 8 A6.5 6.5 0 1 1 1.5 8 A6.5 6.5 0 1 1 14.5 8 Z M6 6 L10 10 M10 6 L6 10"
    }.ToDictionary(entry => entry.Key, entry => Geometry.Parse(entry.Value));
}
