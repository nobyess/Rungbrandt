using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class ThemeCases
{
    internal static void Preferences()
    {
        var temp = Directory.CreateTempSubdirectory("rungbrandt-theme-");
        try
        {
            var path = Path.Combine(temp.FullName, "profile", "theme.txt");
            var settings = new ThemeSettings(path);
            Check(settings.Load() == EditorTheme.Auto && !File.Exists(path), "A new profile follows the system theme.");
            foreach (var choice in new[] { EditorTheme.Dark, EditorTheme.Light, EditorTheme.Auto })
            {
                settings.Save(choice);
                Check(new ThemeSettings(path).Load() == choice, $"Remember {choice} after restart.");
            }
            File.WriteAllText(path, "unknown");
            Check(settings.Load() == EditorTheme.Auto, "An unrecognized preference should follow the system theme.");
            var blocked = new ThemeSettings(Path.Combine(path, "blocked.txt"));
            blocked.Save(EditorTheme.Dark);
            Check(blocked.Load() == EditorTheme.Auto, "An inaccessible profile must not prevent startup.");
        }
        finally { temp.Delete(recursive: true); }
    }
}
