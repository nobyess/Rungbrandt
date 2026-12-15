using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace LadderEditor;

// The guide can stay beside the editor while the user follows the steps.
internal sealed class QuickStartWindow : Window
{
    internal QuickStartWindow(MainWindow host, Action<BuiltInExamples.Example> openExample)
    {
        Title = "Quick Start";
        RequestedThemeVariant = host.RequestedThemeVariant;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        var screen = host.Screens.ScreenFromWindow(host);
        Width = 550;
        Height = Math.Min(700, screen is null ? 700 : screen.WorkingArea.Height / screen.Scaling - 72);
        MinWidth = 365;
        MinHeight = 320;
        ShellStyle.Apply(this);

        var tabs = new TabControl
        {
            ItemsSource = new[]
            {
                Topic("Simulator",
                    Text("Run a project locally without a board or Arduino tools."),
                    ExampleList(openExample), RunSteps()),
                Topic("First rung",
                    Text("Make a switch control a lamp. Both use Boolean tags that hold an on or off value."),
                    Steps("Build the rung offline",
                        ("Start in Main", "Choose File → New Project for a blank ladder. Click the wire on the empty rung."),
                        ("Add a switch", "Choose Logic → SW. Double-click Select operand, type Enable and choose Create Global."),
                        ("Add a coil", "Click the wire to the right of SW and choose Logic → OTE. Create a global tag named Lamp the same way."),
                        ("Save your work", "Under Project, give the project a name and choose Apply. Press Ctrl+S to save it.")),
                    RunSteps(),
                    Text("Click the Enable switch in Main. The Lamp coil should turn on and off with it. Disconnect before editing the rung.")),
                Topic("Hardware",
                    Text("Hardware is optional. You can test the ladder in the simulator first."),
                    HardwareSetup(),
                    Steps("Build for a board",
                        ("Arduino Setup", "Rungbrandt detects Arduino IDE 2 and installed platforms at startup. After installing a platform, choose Edit → Arduino Setup → Recheck or build directly."),
                        ("Add a target", "While offline, open Build and Connect → + Target. Search for your board, choose Add and open the new target. The build environment is selected automatically."),
                        ("Check the mapping", "In I/O Mapping, choose Configure to assign the project's Input and Output tags to compatible pins."),
                        ("Build", "Choose Build to compile without a USB connection. Build & Download also transfers firmware to the selected board on Windows.")))
            }
        };
        var close = Ui.Button("Close", Close);
        close.HorizontalAlignment = HorizontalAlignment.Right;
        var footer = Ui.Grid("*,Auto");
        var hint = Text("Select a ladder instruction and press F1 for its manual page.");
        ShellStyle.Muted(hint);
        footer.Place(hint, 0);
        footer.Place(close, 1);
        var layout = Ui.Grid("*", "*,Auto");
        layout.Place(tabs, 0);
        layout.Place(ShellStyle.Section(footer, new Thickness(12, 8), new Thickness(0, 1, 0, 0)), 0, 1);
        Content = layout;
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };
    }

    private static TabItem Topic(string title, params Control[] content)
    {
        var body = new StackPanel { Spacing = 10, Margin = new Thickness(10) };
        body.Children.AddRange(content);
        return new TabItem
        {
            Header = title, FontSize = 14, Padding = new Thickness(11, 7),
            Content = new ScrollViewer { Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }
        };
    }

    private Control ExampleList(Action<BuiltInExamples.Example> openExample)
    {
        var rows = new StackPanel();
        foreach (var example in BuiltInExamples.All)
        {
            var open = Ui.Button("Open", () =>
            {
                Close();
                openExample(example);
            });
            AutomationProperties.SetName(open, $"Open {example.Name}");
            var description = Text(example.Instructions);
            ShellStyle.Muted(description);
            var label = new StackPanel { Spacing = 2, Children = { Ui.Text(example.Name, bold: true), description } };
            rows.Children.Add(SettingsLayout.Row(SettingsLayout.Columns(label, open, "*,Auto", 250), rows.Children.Count > 0));
        }
        return SettingsLayout.Card("Help → Examples", SettingsLayout.Group(rows));
    }

    private static Control RunSteps() => Steps("Run in the simulator",
        ("1. Select Simulator", "Open Build and Connect → Simulator. Keep the localhost address."),
        ("2. Load the project", "Choose Build & Download, then Download. Confirm to replace the simulator’s program and tag values."),
        ("3. Watch the ladder", "After a successful download, choose OK to run the project. Open Main under Routines to watch live values. Choose Stop to pause."));

    private static Control Steps(string title, params (string Label, string Detail)[] steps)
    {
        var rows = steps.Select((step, index) =>
        {
            var label = Text(step.Label);
            label.FontWeight = FontWeight.SemiBold;
            var detail = Text(step.Detail);
            ShellStyle.Muted(detail);
            return SettingsLayout.Row(new StackPanel { Spacing = 2, Children = { label, detail } }, divider: index > 0);
        }).ToArray();
        return SettingsLayout.Card(title, SettingsLayout.Group(rows));
    }

    internal static Control HardwareSetup()
    {
        var links = new WrapPanel { ItemSpacing = 14, LineSpacing = 4 };
        links.Children.Add(ArduinoIdeLink("Arduino IDE 2"));
        links.Children.Add(Link("Arduino CLI", "https://docs.arduino.cc/arduino-cli/installation/"));
        links.Children.Add(Link("ESP32 setup", "https://docs.espressif.com/projects/arduino-esp32/en/latest/installing.html"));
        return SettingsLayout.Card("Set up Arduino", new StackPanel
        {
            Spacing = 6,
            Children =
            {
                Text("Install Arduino IDE 2 or the standalone Arduino CLI. In the IDE’s Boards Manager, install Arduino AVR Boards for the classic Nano, Uno R3, Mega 2560 and Pro Mini, or esp32 by Espressif Systems for supported ESP32 boards."),
                Text("In Build and Connect → + Target, search by brand or model and compare the header layout in the preview. Compatible models share a single entry."),
                links
            }
        });
    }

    internal static HyperlinkButton ArduinoIdeLink(string label) => Link(label, "https://www.arduino.cc/en/software/");

    private static HyperlinkButton Link(string label, string url)
    {
        var link = new HyperlinkButton { Content = label, NavigateUri = new Uri(url), Padding = new Thickness(0), MinHeight = 0 };
        ShellStyle.LinkColor(link);
        return link;
    }

    private static TextBlock Text(string value) => new()
    {
        Text = value, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
    };
}
