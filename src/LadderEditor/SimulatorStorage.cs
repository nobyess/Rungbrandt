using LadderEditor.Core;

namespace LadderEditor;

internal sealed class SimulatorStorage : IDisposable
{
    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LadderEditor", "Simulator", "controller.ladder.json");

    private readonly string _path;
    private readonly FileStream _ownership;
    private string? _lastSaved;

    public SimulatorStorage(string path)
    {
        _path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        _ownership = File.Open(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public LadderProject? Load()
    {
        if (!File.Exists(_path)) return null;
        _lastSaved = File.ReadAllText(_path);
        return ProjectFile.Deserialize(_lastSaved);
    }

    public void Save(string content)
    {
        if (content == _lastSaved) return;
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = File.Create(temporary))
            {
                using (var writer = new StreamWriter(output, leaveOpen: true)) writer.Write(content);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
            _lastSaved = content;
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public void Dispose() => _ownership.Dispose();
}
