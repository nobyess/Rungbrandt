using System.Text.Json;
using LadderEditor.Core;

namespace LadderEditor;

internal sealed class NanoBootloaderPreferences(string directory)
{
    private sealed record Preference(Guid SavedRevision, bool OldBootloader);

    public static string DefaultDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LadderEditor", "nano-bootloaders");

    public bool? Find(Guid projectId, Guid targetId, Guid savedRevision)
    {
        try
        {
            var path = FilePath(projectId, targetId);
            if (File.Exists(path) && JsonSerializer.Deserialize<Preference>(File.ReadAllText(path)) is { } saved &&
                saved.SavedRevision == savedRevision)
                return saved.OldBootloader;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) { }
        return null;
    }

    public Task RememberAsync(Guid projectId, Guid targetId, Guid savedRevision, bool oldBootloader)
    {
        Directory.CreateDirectory(directory);
        return ProjectFile.SaveAsync(FilePath(projectId, targetId), JsonSerializer.Serialize(new Preference(savedRevision, oldBootloader)));
    }

    private string FilePath(Guid projectId, Guid targetId) => Path.Combine(directory, $"{projectId:N}-{targetId:N}.json");
}
