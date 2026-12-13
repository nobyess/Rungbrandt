using System.Text.Json;

namespace LadderEditor;

internal sealed record ToolchainSettings(string? Executable = null, string? ConfigFile = null)
{
    public string? ValidationError()
    {
        if (Executable is null && ConfigFile is null) return null;
        if (string.IsNullOrWhiteSpace(Executable) || !Path.IsPathFullyQualified(Executable))
            return "Choose the full path to the Arduino CLI executable.";
        if (ConfigFile is not null && (string.IsNullOrWhiteSpace(ConfigFile) || !Path.IsPathFullyQualified(ConfigFile)))
            return "Choose the full path to an Arduino CLI configuration file or leave it blank.";
        return null;
    }
}

// A tool selection belongs to this user on this computer, never to a shared ladder project.
internal sealed class ToolchainSettingsStore(string path)
{
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        "LadderEditor", "build-tools.json");

    private readonly string _path = Path.GetFullPath(path);

    public ToolchainSettings Load()
    {
        try
        {
            if (File.Exists(_path))
                return JsonSerializer.Deserialize<ToolchainSettings>(File.ReadAllText(_path)) ?? new();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return new();
    }

    public void Save(ToolchainSettings settings)
    {
        if (settings.ValidationError() is { } message) throw new ArgumentException(message, nameof(settings));
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        try
        {
            using (var output = File.Create(temporary))
            {
                JsonSerializer.Serialize(output, settings);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
