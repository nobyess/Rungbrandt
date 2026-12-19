namespace LadderEditor;

internal enum EditorTheme { Auto, Light, Dark }

internal sealed class ThemeSettings(string path)
{
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        "LadderEditor", "theme.txt");

    private readonly string _path = Path.GetFullPath(path);

    public EditorTheme Load()
    {
        try
        {
            if (!File.Exists(_path)) return EditorTheme.Auto;
            return File.ReadAllText(_path).Trim() switch
            {
                nameof(EditorTheme.Light) => EditorTheme.Light,
                nameof(EditorTheme.Dark) => EditorTheme.Dark,
                _ => EditorTheme.Auto
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return EditorTheme.Auto; }
    }

    public void Save(EditorTheme theme)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, theme.ToString());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A read-only profile can still switch themes for this session.
        }
    }
}
