using System.Text.Json;

namespace LadderEditor;

internal sealed class RibbonFavorites
{
    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LadderEditor", "ribbon-favorites.json");

    private readonly string _path;
    public IReadOnlySet<string> Commands { get; private set; }
    public event Action? Changed;

    public RibbonFavorites(string path)
    {
        _path = Path.GetFullPath(path);
        Commands = Load();
    }

    private IReadOnlySet<string> Load()
    {
        try
        {
            if (File.Exists(_path) && JsonSerializer.Deserialize<string[]>(File.ReadAllText(_path)) is { } commands)
                return commands.Where(command => !string.IsNullOrWhiteSpace(command)).ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return InstructionRibbon.DefaultFavorites.ToHashSet(StringComparer.Ordinal);
    }

    public string? SetFavorite(string command, bool favorite)
    {
        if (Commands.Contains(command) == favorite) return null;
        var updated = Commands.ToHashSet(StringComparer.Ordinal);
        if (favorite) updated.Add(command);
        else updated.Remove(command);

        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            using (var output = File.Create(temporary))
            {
                JsonSerializer.Serialize(output, updated.Order(StringComparer.Ordinal));
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return $"Could not save ribbon favorites. {error.Message}";
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        Commands = updated;
        Changed?.Invoke();
        return null;
    }
}
