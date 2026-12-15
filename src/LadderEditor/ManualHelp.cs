using System.Net;
using LadderEditor.Core;

namespace LadderEditor;

internal static class ManualHelp
{
    // Windows can drop the fragment when opening a local file. Let the browser
    // follow the link instead, keeping a single copy of the bundled manual.
    internal static FileInfo TopicLink(FileInfo manual, InstructionDefinition instruction)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LadderEditor", "Help");
        Directory.CreateDirectory(directory);
        var link = new FileInfo(Path.Combine(directory, $"instruction-{instruction.Name}.html"));
        File.WriteAllText(link.FullName, TopicHtml(manual, instruction));
        return link;
    }

    internal static string TopicHtml(FileInfo manual, InstructionDefinition instruction)
    {
        var target = new UriBuilder(new Uri(manual.FullName)) { Fragment = instruction.Name };
        var url = WebUtility.HtmlEncode(target.Uri.AbsoluteUri);
        return $"""
            <!doctype html>
            <meta charset="utf-8">
            <title>Rungbrandt Manual</title>
            <meta http-equiv="refresh" content="0;url={url}">
            <a href="{url}">Open {instruction.Name} in the manual</a>
            """;
    }
}
