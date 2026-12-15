namespace LadderEditor;

internal sealed class FirstRunNotice(string path)
{
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        "LadderEditor", "first-run-notice.txt");

    private const string Acknowledgment = "acknowledged";
    private readonly string _path = Path.GetFullPath(path);

    public bool IsAcknowledged
    {
        get
        {
            try { return File.Exists(_path) && File.ReadAllText(_path) == Acknowledgment; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    public bool TryAcknowledge()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, Acknowledgment);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}
