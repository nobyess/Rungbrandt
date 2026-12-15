using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace LadderEditor;

internal sealed class AboutDialog : Window
{
    private const string Repository = "https://github.com/nobyess/Rungbrandt";

    internal AboutDialog(Window owner, bool firstRun = false)
    {
        Title = firstRun ? "Before you use Rungbrandt" : "About Rungbrandt";
        Icon = owner.Icon;
        RequestedThemeVariant = owner.RequestedThemeVariant;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Width = 450;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShellStyle.Apply(this);

        var warning = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                ShellStyle.WarningLabel("Beta software. Use Rungbrandt at your own risk."),
                Paragraph("Rungbrandt can control physical equipment. Test your program in the simulator first. " +
                          "Do not rely on Rungbrandt for safety functions."),
                Paragraph("Rungbrandt is provided as is, without warranty. To the extent permitted by law, " +
                          "the authors and contributors accept no liability for injury, damage, or loss resulting from its use.")
            }
        };

        var github = Ui.Link("Rungbrandt on GitHub", Repository);
        github.VerticalAlignment = VerticalAlignment.Center;
        ToolTip.SetTip(github, Repository);
        var cancel = Ui.Button(firstRun ? "Exit" : "Close", Close);
        cancel.MinWidth = 68;
        cancel.IsCancel = true;
        var actions = Ui.Row(cancel);
        if (firstRun)
        {
            var accept = Ui.Button("I understand", () => Close(true));
            ShellStyle.PrimaryAction(accept);
            actions.Children.Add(accept);
            Opened += (_, _) => accept.Focus();
        }
        else
        {
            ShellStyle.PrimaryAction(cancel);
            Opened += (_, _) => cancel.Focus();
        }
        var footer = Ui.Grid("*,Auto");
        footer.Place(github, 0);
        footer.Place(actions, 1);
        Content = new StackPanel
        {
            Children =
            {
                ShellStyle.Band(Heading(), new Thickness(16, 14), new Thickness(0, 0, 0, 1)),
                ShellStyle.Section(warning, new Thickness(16, 14), new Thickness(0)),
                ShellStyle.Band(footer, new Thickness(16, 10), new Thickness(0, 1, 0, 0))
            }
        };
    }

    private Grid Heading()
    {
        var grid = Ui.Grid("Auto,*,Auto");
        grid.ColumnSpacing = 12;
        using var stream = typeof(AboutDialog).Assembly.GetManifestResourceStream("LadderEditor.XicContact.ico")!;
        var logo = new Bitmap(stream);
        Closed += (_, _) => logo.Dispose();
        grid.Place(new Image { Source = logo, Width = 44, Height = 44 }, 0);
        var name = Ui.Text("Rungbrandt", bold: true);
        name.FontSize = 20;
        var credit = Ui.Text("Designed by Noby Ess");
        ShellStyle.Muted(credit);
        grid.Place(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { name, credit } }, 1);

        var details = Ui.Grid("Auto,*", "Auto,Auto");
        details.MaxWidth = 190;
        details.VerticalAlignment = VerticalAlignment.Center;
        details.ColumnSpacing = 10;
        details.RowSpacing = 3;
        var version = Ui.Text("Version");
        var build = Ui.Text("Build");
        ShellStyle.Muted(version);
        ShellStyle.Muted(build);
        details.Place(version, 0);
        details.Place(build, 0, 1);
        details.Place(Paragraph(BuildInfo.Version), 1);
        details.Place(Paragraph(BuildInfo.Build), 1, 1);
        grid.Place(details, 2);
        return grid;
    }

    private static TextBlock Paragraph(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap
    };
}
