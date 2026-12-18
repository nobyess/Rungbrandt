using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class LadderZoomCases
{
    internal static void ScaleAndStep()
    {
        Check(LadderZoom.Scale(null, 1200, 800) == 1 && LadderZoom.Scale(null, 1200, 1200) == 1,
            "Short routines should fit without magnification.");
        var fit = LadderZoom.Scale(null, 1200, 1400);
        Check(fit == 1200d / 1400 && LadderZoom.Percent(fit) == 86, "Round only the displayed percentage.");
        Check(LadderZoom.Scale(null, 1200, 1600) == .75 && LadderZoom.Scale(null, 1200, 2000) * 2000 == 1500,
            "Extra long rungs should scroll at the 75% minimum.");
        Check(LadderZoom.Scale(null, 0, 1200) == 1 && LadderZoom.Scale(null, 1200, 0) == 1,
            "Use normal size until the viewport and routine are measured.");
        Check(LadderZoom.Scale(50, 1200, 2000) == .5 && LadderZoom.Scale(125, 0, 0) == 1.25 &&
              LadderZoom.Scale(35, 1200, 800) == .5 && LadderZoom.Scale(240, 1200, 800) == 2,
            "Manual zoom must stay within 50–200% regardless of the routine width.");
        Check(LadderZoom.Step(fit, -1) == 76 && LadderZoom.Step(fit, 1) == 96 &&
              LadderZoom.Step(.75, -1) == 65 && LadderZoom.Step(.55, -1) == 50 && LadderZoom.Step(1.95, 1) == 200,
            "Zoom steps should start from the displayed percentage and stop at the manual limits.");
    }

    internal static void Preferences()
    {
        var temp = Directory.CreateTempSubdirectory("ladder-zoom-");
        try
        {
            var path = Path.Combine(temp.FullName, "profile", "ladder-zoom.json");
            var settings = new LadderZoomSettings(path);
            Check(settings.Load() is null && !File.Exists(path), "The first launch should default to Fit to Width.");
            settings.Save(76);
            Check(new LadderZoomSettings(path).Load() == 76, "Preserve a manual zoom between presets.");
            settings.Save(null);
            Check(new LadderZoomSettings(path).Load() is null, "Remember Fit instead of a calculated percentage.");
            foreach (var invalid in new[] { "49", "201", "corrupt" })
            {
                File.WriteAllText(path, invalid);
                Check(settings.Load() is null, "Invalid preferences should fall back to Fit.");
            }
            var blocked = new LadderZoomSettings(Path.Combine(path, "blocked.json"));
            blocked.Save(125);
            Check(blocked.Load() is null, "A profile that cannot be written should leave zoom usable.");
        }
        finally { temp.Delete(recursive: true); }
    }
}
