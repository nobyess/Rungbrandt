using System.Text.Json;

namespace LadderEditor;

internal sealed class RecentProjects
{
    private const int Limit = 10;
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
    private readonly string _path;

    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LadderEditor", "recent-projects.json");

    public IReadOnlyList<string> Paths { get; private set; }

    public RecentProjects(string path)
    {
        _path = Path.GetFullPath(path);
        Paths = Load();
    }

    public void Remember(string path)
    {
        if (FullPath(path) is not { } fullPath || Paths.FirstOrDefault() == fullPath) return;
        Paths = Paths.Where(existing => !PathComparer.Equals(existing, fullPath)).Prepend(fullPath).Take(Limit).ToArray();
        Save();
    }

    private IReadOnlyList<string> Load()
    {
        try
        {
            if (File.Exists(_path) && JsonSerializer.Deserialize<string?[]>(File.ReadAllText(_path)) is { } paths)
                return paths.Select(FullPath).OfType<string>().Distinct(PathComparer).Take(Limit).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return [];
    }

    private void Save()
    {
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            using (var output = File.Create(temporary))
            {
                JsonSerializer.Serialize(output, Paths);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string? FullPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Path.GetFullPath(path); }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { return null; }
    }
}
