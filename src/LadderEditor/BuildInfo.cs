using System.Reflection;

namespace LadderEditor;

internal static class BuildInfo
{
    // The .NET SDK appends +<commit> to the version when building from a Git checkout.
    private static readonly string[] Parts = (typeof(BuildInfo).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "Development").Split('+', 2);

    internal static string Version => Parts[0];
    internal static string Build => Parts is [_, { Length: >= 7 } commit] ? commit[..7] : "Local";
}
