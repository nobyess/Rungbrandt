using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using LadderEditor;

namespace Rbp.Explorer;

public sealed class ExplorerApp : Application
{
    [STAThread]
    public static void Main(string[] args) =>
        AppBuilder.Configure<ExplorerApp>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);

    public override void Initialize()
    {
        Styles.Add(new FluentTheme { DensityStyle = DensityStyle.Compact });
        ShellStyle.Install(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new ExplorerWindow();
        base.OnFrameworkInitializationCompleted();
    }
}
