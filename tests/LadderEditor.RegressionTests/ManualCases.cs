using System.Text.Json;
using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class ManualCases
{
    internal static void CatalogCoverage()
    {
        using var stream = typeof(ManualCases).Assembly.GetManifestResourceStream("manual.html")!;
        using var reader = new StreamReader(stream);
        var html = reader.ReadToEnd();
        const string marker = """<script type="application/json" id="instructions">""";
        var start = html.IndexOf(marker, StringComparison.Ordinal);
        Check(start >= 0, "Missing instruction data in the offline manual.");
        start += marker.Length;
        using var data = JsonDocument.Parse(html[start..html.IndexOf("</script>", start, StringComparison.Ordinal)]);
        var pages = data.RootElement.EnumerateArray().ToDictionary(page => page.GetProperty("op").GetString()!);
        var manual = new FileInfo(Path.Combine(AppContext.BaseDirectory, "Rungbrandt #1 & tools", "Help", "manual.html"));
        foreach (var instruction in Catalog.Instructions)
        {
            Check(pages.TryGetValue(instruction.Name, out var page), $"Add a manual page for {instruction.Name}.");
            var topicHtml = ManualHelp.TopicHtml(manual, instruction);
            var url = System.Net.WebUtility.HtmlEncode(new Uri(manual.FullName).AbsoluteUri + "#" + instruction.Name);
            Check(topicHtml.Contains($"content=\"0;url={url}\"") && topicHtml.Contains($"href=\"{url}\""),
                $"F1 should open the local manual at {instruction.Name}.");
            // Faceplate settings can follow the operands in the table. The diagram uses the same order.
            var fields = page.GetProperty("operands").EnumerateArray().Select(row => row[0].GetString());
            Check(fields.Take(instruction.Operands.Length).SequenceEqual(instruction.Operands.Select(o => o.Name)) &&
                  page.GetProperty("args").GetArrayLength() == instruction.Operands.Length,
                $"Update the operand table and example for {instruction.Name}.");
            foreach (var link in page.GetProperty("related").EnumerateArray())
                Check(pages.ContainsKey(link.GetString()!), $"Broken manual link from {instruction.Name} to {link}.");
        }
        Check(pages.Count == Catalog.Instructions.Count, "The manual contains an instruction outside the catalog.");
    }
}
