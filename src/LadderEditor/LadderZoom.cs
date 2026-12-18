using System.Text.Json;

namespace LadderEditor;

internal static class LadderZoom
{
    public const int MinimumPercent = 50;
    public const int MaximumPercent = 200;
    public const int MinimumFitPercent = 75;

    // Null means Fit to Width. Keep the full ratio for layout so rounding up for
    // display never pushes the right rail past the viewport.
    public static double Scale(int? choice, double viewportWidth, double minimumWidth)
    {
        if (choice is int percent) return Math.Clamp(percent, MinimumPercent, MaximumPercent) / 100d;
        if (viewportWidth <= 0 || minimumWidth <= 0 || !double.IsFinite(viewportWidth) || !double.IsFinite(minimumWidth))
            return 1;
        return Math.Clamp(viewportWidth / minimumWidth, MinimumFitPercent / 100d, 1);
    }

    public static int Percent(double scale) => (int)Math.Round(scale * 100, MidpointRounding.AwayFromZero);

    public static int Step(double currentScale, int direction) =>
        Math.Clamp(Percent(currentScale) + 10 * Math.Sign(direction), MinimumPercent, MaximumPercent);
}

internal sealed class LadderZoomSettings(string path)
{
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        "LadderEditor", "ladder-zoom.json");

    private readonly string _path = Path.GetFullPath(path);

    public int? Load()
    {
        try
        {
            if (!File.Exists(_path)) return null;
            var choice = JsonSerializer.Deserialize<int?>(File.ReadAllText(_path));
            return choice is >= LadderZoom.MinimumPercent and <= LadderZoom.MaximumPercent ? choice : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public void Save(int? choice)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(choice));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The current session can still zoom when the user profile is read-only.
        }
    }
}
