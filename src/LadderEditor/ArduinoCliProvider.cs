using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LadderEditor;

internal sealed record ToolchainCandidate(string Executable, string? ConfigFile, string Source);
internal sealed record ToolchainCore(string Id, string Version);
internal sealed record ToolchainBoard(string Name, string Fqbn);
internal sealed record ToolchainBoardDetails(string Name, string Fqbn, string Version, string PlatformPath)
{
    public string? Maintainer { get; init; }
    public string? Architecture { get; init; }
    public string? Mcu { get; init; }
    public string? CpuFrequency { get; init; }
    public int? MaximumFlashBytes { get; init; }
    public int? MaximumRamBytes { get; init; }
    public IReadOnlyList<string> Options { get; init; } = [];
}

internal sealed record ToolchainInstallation(string Executable, string? ConfigFile, string Source, string Version,
    IReadOnlyList<ToolchainCore> Cores, IReadOnlyList<ToolchainBoard> Boards)
{
    internal string Stamp { get; init; } = "";
    internal string Identity => string.Join('\0', Executable, Version, ConfigFile, Stamp);
}

internal sealed record ToolchainDiscovery(IReadOnlyList<ToolchainInstallation> Installations, IReadOnlyList<string> Errors)
{
    public string? Error => Installations.Count == 0 ? Errors.FirstOrDefault() : null;

    // An exact board check can identify a different CLI than the first one
    // found. Use its full inventory for setup, even though the check is sparse.
    internal ToolchainInstallation? ForSetup(ToolchainStatus? target) =>
        Installations.FirstOrDefault(cli => cli.Identity == target?.Installation?.Identity)
        ?? Installations.FirstOrDefault(cli => cli.Cores.Count != 0)
        ?? Installations.FirstOrDefault();
}

internal sealed record ToolchainCheck(ToolchainInstallation? Installation, string? Error, ToolchainBoardDetails? Board = null)
{
    public bool Ready => Installation is not null && Board is not null && Error is null;

    // Used only for the local artifact cache. Never include machine paths in the controller's build ID.
    public string Identity => Installation is { } cli && Board is { } board
        ? string.Join('\0', cli.Identity, board.Fqbn, board.Version, board.PlatformPath)
        : "";
}

internal sealed partial class ArduinoCliProvider(IEnumerable<ToolchainCandidate>? candidates = null, string? buildRoot = null)
    : IToolchainProvider
{
    internal const string NoCli = "Arduino CLI was not found. Install Arduino IDE 2, then open Edit → Arduino Setup… and choose Recheck.";

    public async Task<ToolchainDiscovery> DiscoverAsync(ToolchainSettings settings, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (settings.ValidationError() is { } invalid) return new([], [invalid]);
        var found = new List<ToolchainInstallation>();
        var errors = new List<string>();
        foreach (var candidate in await CandidatesAsync(settings, cancellationToken).ConfigureAwait(false))
        {
            try
            {
                var cli = await IdentifyAsync(candidate, cancellationToken).ConfigureAwait(false);
                using var inventory = await ProbeAsync(cli, ["core", "list"], cancellationToken).ConfigureAwait(false);
                if (!inventory.RootElement.TryGetProperty("platforms", out var platforms) || platforms.ValueKind != JsonValueKind.Array)
                    throw new InvalidOperationException("Arduino CLI did not report installed platforms. Check the selected CLI version.");
                var cores = new List<ToolchainCore>();
                var boards = new List<ToolchainBoard>();
                var incomplete = false;
                foreach (var platform in platforms.EnumerateArray())
                {
                    if (Text(platform, "installed_version") is not { } version) continue;
                    cores.Add(new(Required(platform, "id"), version));
                    // CLI 1.x already includes boards under each installed release. "board listall"
                    // can repeat the entire platform once per board, including hundreds of siblings.
                    var before = boards.Count;
                    if (platform.TryGetProperty("releases", out var releases) && releases.TryGetProperty(version, out var release))
                        boards.AddRange(ReadBoards(release));
                    incomplete |= boards.Count == before;
                }
                if (incomplete)
                {
                    using var all = await ProbeAsync(cli, ["board", "listall"], cancellationToken).ConfigureAwait(false);
                    boards = ReadBoards(all.RootElement).ToList();
                }
                found.Add(cli with
                {
                    Cores = cores.OrderBy(core => core.Id).ToArray(),
                    Boards = boards.DistinctBy(board => board.Fqbn).OrderBy(board => board.Name).ToArray()
                });
            }
            catch (Exception error) when (ProbeFailure(error))
            {
                errors.Add(settings.Executable is null ? $"{candidate.Source} · {error.Message}" : error.Message);
            }
        }
        if (found.Count == 0 && errors.Count == 0) errors.Add(NoCli);
        return new(found, errors);
    }

    // A build needs one exact board. Fall back to the next installation if the IDE
    // cannot resolve the board and options, without loading a whole catalog.
    public async Task<ToolchainCheck> CheckAsync(string fqbn, ToolchainSettings settings, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (settings.ValidationError() is { } invalid) return new(null, invalid);
        ToolchainCheck? failure = null;
        foreach (var candidate in await CandidatesAsync(settings, cancellationToken).ConfigureAwait(false))
        {
            ToolchainInstallation? cli = null;
            try
            {
                cli = await IdentifyAsync(candidate, cancellationToken).ConfigureAwait(false);
                var board = await GetBoardDetailsAsync(cli, fqbn, cancellationToken).ConfigureAwait(false);
                return new(cli, null, board);
            }
            catch (Exception error) when (ProbeFailure(error))
            {
                if (failure is null || (failure.Installation is null && cli is not null))
                    failure = new(cli, error.Message);
            }
        }
        return failure ?? new(null, NoCli);
    }

    public async Task<ToolchainBoardDetails> GetBoardDetailsAsync(ToolchainInstallation installation, string fqbn,
        CancellationToken cancellationToken = default)
    {
        using var result = await ProbeAsync(installation,
            ["board", "details", "--fqbn", fqbn, "--show-properties=expanded"], cancellationToken).ConfigureAwait(false);
        var board = result.RootElement;
        var parts = fqbn.Split(':', 4);
        var reported = Required(board, "fqbn").Split(':', 4);
        if (parts.Length < 3 || !parts.Take(3).SequenceEqual(reported.Take(3)))
            throw new InvalidOperationException($"Arduino CLI returned a different board than {fqbn}.");

        // Arduino CLI returns the base FQBN even when specific menu options were requested.
        var choices = new List<string>();
        var selections = new HashSet<string>(StringComparer.Ordinal);
        foreach (var option in Items(board, "config_options"))
        {
            var key = Required(option, "option");
            var values = new List<string>();
            foreach (var value in Items(option, "values"))
            {
                var id = Required(value, "value");
                var active = value.TryGetProperty("selected", out var selected) && selected.ValueKind == JsonValueKind.True;
                if (active) selections.Add($"{key}={id}");
                values.Add((Text(value, "value_label") ?? id) + (active ? " (selected)" : ""));
            }
            if (values.Count > 0)
                choices.Add($"{Text(option, "option_label") ?? key} — {string.Join(", ", values)}");
        }
        if (parts.Length == 4 && parts[3].Split(',').Any(choice => !selections.Contains(choice)))
            throw new InvalidOperationException($"Arduino CLI could not confirm the selected board options for {fqbn}.");

        var properties = new Dictionary<string, string>();
        foreach (var item in Items(board, "build_properties"))
        {
            if (item.GetString() is not { } property) continue;
            var split = property.IndexOf('=');
            if (split > 0) properties[property[..split]] = property[(split + 1)..];
        }
        if (!properties.TryGetValue("runtime.platform.path", out var path) || !Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("Arduino CLI did not report the installed board package directory.");
        ArduinoCliToolchain.CheckEsp32Settings(fqbn, properties);

        return new(Required(board, "name"), fqbn, Required(board, "version"), path)
        {
            Maintainer = board.TryGetProperty("package", out var package) && package.ValueKind == JsonValueKind.Object
                ? Text(package, "maintainer") : null,
            Architecture = parts[1],
            Mcu = properties.GetValueOrDefault("build.mcu"),
            CpuFrequency = properties.GetValueOrDefault("build.f_cpu")?.TrimEnd('L', 'U', 'l', 'u'),
            MaximumFlashBytes = Bytes("upload.maximum_size"),
            MaximumRamBytes = Bytes("upload.maximum_data_size"),
            Options = choices
        };

        int? Bytes(string key) => int.TryParse(properties.GetValueOrDefault(key), out var bytes) && bytes > 0 ? bytes : null;
    }

    private Task<ToolchainCandidate[]> CandidatesAsync(ToolchainSettings settings, CancellationToken token) =>
        Task.Run(() =>
        {
            if (settings.Executable is { } manual)
                return new[] { new ToolchainCandidate(manual, settings.ConfigFile, "Manual") };
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            return (candidates ?? Automatic()).DistinctBy(cli => cli.Executable + "\0" + cli.ConfigFile, comparer).Take(12).ToArray();
        }, token);

    private static IEnumerable<ToolchainCandidate> Automatic()
    {
        var windows = OperatingSystem.IsWindows();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var config = Path.Combine(home, ".arduinoIDE", "arduino-cli.yaml");
        string[] ideRoots = windows
            ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Arduino IDE"),
               Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Arduino IDE"),
               Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Arduino IDE")]
            : ["/opt/arduino-ide", "/usr/lib/arduino-ide", Path.Combine(home, ".local", "share", "arduino-ide")];
        string[] localBins = windows ? [] :
            [Path.Combine(home, ".local", "bin"), Path.Combine(home, "bin"), "/usr/local/bin", "/usr/bin"];
        return FindCandidates(ideRoots, config, Environment.GetEnvironmentVariable("PATH") ?? "", localBins);
    }

    internal static IEnumerable<ToolchainCandidate> FindCandidates(IEnumerable<string> ideRoots, string config,
        string path, IEnumerable<string> localBins)
    {
        var windows = OperatingSystem.IsWindows();
        var name = windows ? "arduino-cli.exe" : "arduino-cli";
        var launcher = windows ? "Arduino IDE.exe" : "arduino-ide";
        var directories = path.Split(Path.PathSeparator, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(entry => Environment.ExpandEnvironmentVariables(entry.Trim('"')))
            .Where(Path.IsPathFullyQualified).ToArray();
        var ideOnPath = directories.Where(directory => File.Exists(Path.Combine(directory, launcher)));
        var ideConfig = Path.IsPathFullyQualified(config) && File.Exists(config) ? config : null;

        // Prefer the same CLI and board package directory the user sees in Boards Manager.
        // Standalone tools retain their own configuration, even when the IDE is installed.
        foreach (var root in ideRoots.Where(Path.IsPathFullyQualified).Concat(ideOnPath))
        {
            var cli = Path.Combine(root, "resources", "app", "lib", "backend", "resources", name);
            if (File.Exists(cli)) yield return new(cli, ideConfig, "Arduino IDE 2");
        }
        foreach (var directory in directories)
        {
            var cli = Path.Combine(directory, name);
            if (File.Exists(cli)) yield return new(cli, null, "PATH");
        }
        foreach (var directory in localBins.Where(Path.IsPathFullyQualified))
        {
            var cli = Path.Combine(directory, name);
            if (File.Exists(cli)) yield return new(cli, null, "Local installation");
        }
    }

    private static async Task<ToolchainInstallation> IdentifyAsync(ToolchainCandidate candidate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var file = new FileInfo(candidate.Executable);
        if (!file.Exists) throw new InvalidOperationException(
            "Arduino CLI was not found. Check the executable path in Edit → Arduino Setup… → Advanced Configuration.");
        var stamp = await InstallationStampAsync(file, candidate.ConfigFile, token).ConfigureAwait(false);
        var cli = new ToolchainInstallation(candidate.Executable, candidate.ConfigFile, candidate.Source, "", [], []) { Stamp = stamp };
        using var response = await ProbeAsync(cli, ["version"], token).ConfigureAwait(false);
        if (Text(response.RootElement, "Application") is { } app && app != "arduino-cli")
            throw new InvalidOperationException("The selected program did not identify itself as Arduino CLI.");
        return cli with { Version = Required(response.RootElement, "VersionString") };
    }

    // Fingerprint implicit configuration without changing the CLI's lookup behavior or saving
    // environment values in preferences. A CLI in PATH can use a different file than IDE 2.
    private static async Task<string> InstallationStampAsync(FileInfo executable, string? config, CancellationToken token)
    {
        if (config is null && Environment.GetEnvironmentVariable("ARDUINO_CONFIG_FILE") is { Length: > 0 } fromEnvironment)
            config = Path.GetFullPath(fromEnvironment);
        if (config is null)
        {
            var data = Environment.GetEnvironmentVariable("ARDUINO_DIRECTORIES_DATA");
            if (string.IsNullOrEmpty(data))
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                data = OperatingSystem.IsWindows()
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                        Environment.SpecialFolderOption.DoNotVerify), "Arduino15")
                    : OperatingSystem.IsMacOS() ? Path.Combine(home, "Library", "Arduino15") : Path.Combine(home, ".arduino15");
            }
            var implicitFile = Path.Combine(data, "arduino-cli.yaml");
            if (File.Exists(implicitFile)) config = Path.GetFullPath(implicitFile);
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"{executable.Length}/{executable.LastWriteTimeUtc.Ticks}\0"));
        foreach (var key in new[] { "ARDUINO_DIRECTORIES_DATA", "ARDUINO_DIRECTORIES_USER", "ARDUINO_DIRECTORIES_BUILTIN_LIBRARIES",
                    "ARDUINO_BUILD_CACHE_PATH", "ARDUINO_BUILD_CACHE_EXTRA_PATHS", "ARDUINO_FORCE_TOOLS_ARCH" })
            hash.AppendData(Encoding.UTF8.GetBytes($"{key}={Environment.GetEnvironmentVariable(key)}\0"));
        if (config is not null)
        {
            if (!File.Exists(config)) throw new InvalidOperationException(
                $"Arduino CLI configuration was not found at {config}. Check the path in Edit → Arduino Setup… → Advanced Configuration.");
            hash.AppendData(Encoding.UTF8.GetBytes(config));
            await using var stream = File.OpenRead(config);
            hash.AppendData(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static IEnumerable<ToolchainBoard> ReadBoards(JsonElement root)
    {
        foreach (var item in Items(root, "boards"))
            if (Text(item, "fqbn") is { } fqbn && Text(item, "name") is { } name)
                yield return new(name, fqbn);
    }

    private static IEnumerable<JsonElement> Items(JsonElement parent, string key) =>
        parent.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];

    private static string? Text(JsonElement parent, string key) =>
        parent.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { Length: > 0 } text ? text : null;

    private static string Required(JsonElement parent, string key) => Text(parent, key) ??
        throw new InvalidOperationException($"Arduino CLI did not report {key}. Check the selected CLI and board package.");

    private static bool ProbeFailure(Exception error) => error is InvalidOperationException or IOException or
        UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private static ProcessStartInfo Command(ToolchainInstallation cli, IReadOnlyList<string> arguments)
    {
        var start = new ProcessStartInfo(cli.Executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        var args = start.ArgumentList;
        if (cli.ConfigFile is { } config)
        {
            args.Add("--config-file");
            args.Add(config);
        }
        foreach (var argument in arguments) args.Add(argument);
        return start;
    }

    private static async Task<JsonDocument> ProbeAsync(ToolchainInstallation cli, string[] arguments, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = Command(cli, [.. arguments, "--json", "--no-color"]) };
        try { process.Start(); }
        catch (Win32Exception error) { throw new InvalidOperationException($"Could not start Arduino CLI. {error.Message}", error); }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var registration = deadline.Token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
        });
        var limit = arguments.Contains("listall") ? 64 * 1024 * 1024 : 4 * 1024 * 1024;
        var output = ReadProbeOutputAsync(process.StandardOutput, limit, deadline.Token);
        var errors = ReadProbeOutputAsync(process.StandardError, 64 * 1024, deadline.Token);
        try
        {
            await Task.WhenAll(output, errors, process.WaitForExitAsync(deadline.Token)).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            var data = await output.ConfigureAwait(false);
            var result = data.AsSpan().TrimStart().StartsWith("{") ? JsonDocument.Parse(data) : null;
            var reason = result is null ? null : Text(result.RootElement, "error");
            if (process.ExitCode == 0 && result is not null && reason is null) return result;
            result?.Dispose();
            reason ??= (await errors.ConfigureAwait(false)).Trim();
            if (reason.Length == 0) reason = process.ExitCode == 0 ? "Arduino CLI returned an invalid response."
                : $"Arduino CLI exited with code {process.ExitCode}.";
            throw new InvalidOperationException(reason);
        }
        catch (JsonException error) { throw new InvalidOperationException("Arduino CLI returned invalid JSON.", error); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("Arduino CLI did not respond within 15 seconds.");
        }
    }

    private static async Task<string> ReadProbeOutputAsync(StreamReader reader, int limit, CancellationToken token)
    {
        var result = new StringBuilder();
        var buffer = new char[8192];
        while (true)
        {
            var count = await reader.ReadAsync(buffer, token).ConfigureAwait(false);
            if (count == 0) return result.ToString();
            if (result.Length + count > limit) throw new InvalidOperationException("Arduino CLI returned too much output.");
            result.Append(buffer, 0, count);
        }
    }
}
