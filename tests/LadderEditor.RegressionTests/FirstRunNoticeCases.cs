using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class FirstRunNoticeCases
{
    internal static void Acknowledgment()
    {
        var temp = Directory.CreateTempSubdirectory("ladder-notice-");
        try
        {
            var profile = Path.Combine(temp.FullName, "first");
            var path = Path.Combine(profile, "notice.txt");
            var notice = new FirstRunNotice(path);
            Check(!notice.IsAcknowledged && !Directory.Exists(profile), "Checking the notice must leave the profile untouched.");
            Check(notice.TryAcknowledge() && new FirstRunNotice(path).IsAcknowledged, "Remember acknowledgment across launches.");
            Check(!new FirstRunNotice(Path.Combine(temp.FullName, "second", "notice.txt")).IsAcknowledged,
                "Another profile must see its own notice.");

            File.WriteAllText(path, "incomplete");
            Check(!notice.IsAcknowledged && notice.TryAcknowledge() && notice.IsAcknowledged,
                "An incomplete marker must prompt again and allow acknowledgment.");
            var blocked = new FirstRunNotice(Path.Combine(path, "notice.txt"));
            Check(!blocked.TryAcknowledge() && !blocked.IsAcknowledged, "Report a failed save without losing the notice.");
        }
        finally { temp.Delete(recursive: true); }
    }
}
