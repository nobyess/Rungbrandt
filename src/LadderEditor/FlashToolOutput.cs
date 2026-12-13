using System.Text;

namespace LadderEditor;

internal static class FlashToolOutput
{
    public static async Task<string> ReadAsync(StreamReader reader, Action<string>? report, CancellationToken token)
    {
        if (report is null) return await reader.ReadToEndAsync(token).ConfigureAwait(false);

        var output = new StringBuilder();
        while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } line)
        {
            output.AppendLine(line);
            if (!string.IsNullOrWhiteSpace(line)) report(line);
        }
        return output.ToString();
    }
}
