namespace LadderEditor;

internal interface IToolchainProvider
{
    Task<ToolchainDiscovery> DiscoverAsync(ToolchainSettings settings, CancellationToken cancellationToken = default);
    Task<ToolchainCheck> CheckAsync(string fqbn, ToolchainSettings settings, CancellationToken cancellationToken = default);
    Task<ToolchainBoardDetails> GetBoardDetailsAsync(ToolchainInstallation installation, string fqbn,
        CancellationToken cancellationToken = default);

    Task<NativeBuildArtifact> BuildAsync(ToolchainCheck tools, string sketchSource, string fqbn,
        CancellationToken cancellationToken = default, IProgress<string>? progress = null, Func<Task>? checkpoint = null,
        int projectArchiveBytes = 0);

    Task UploadAsync(NativeBuildArtifact artifact, string port, CancellationToken cancellationToken = default,
        IProgress<string>? progress = null, Func<Task>? checkpoint = null);
}

// Machine-local choices never travel with a project or change its controller identity.
internal sealed class ToolchainManager(string settingsPath, IToolchainProvider? provider = null)
{
    private readonly ToolchainSettingsStore _store = new(settingsPath);
    private ToolchainSession? _current;

    internal IToolchainProvider Provider { get; } = provider ?? new ArduinoCliProvider();
    internal ToolchainSession Current => _current ??= new(Provider, _store.Load());

    // A canceled dialog must not replace the active installation's results. On Apply,
    // keep the checks already performed for the new selection.
    internal ToolchainSession Preview(ToolchainSettings settings) =>
        settings == Current.Settings ? Current : new(Provider, settings);

    internal void Save(ToolchainSession selection)
    {
        _store.Save(selection.Settings);
        _current = selection;
    }
}

// An installed package is enough to describe a target. Only an exact check can
// validate its board options or authorize reusing a compiled image.
internal sealed record ToolchainStatus(ToolchainInstallation? Installation, string? PackageVersion, string? Error)
{
    internal bool Ready => Installation is not null && PackageVersion is not null && Error is null;
}

// Owned by the editor window and shared across projects.
internal sealed class ToolchainSession(IToolchainProvider provider, ToolchainSettings settings)
{
    internal ToolchainSettings Settings { get; } = settings;
    private Task<ToolchainDiscovery>? _catalog;
    private readonly Dictionary<string, ToolchainCheck> _targets = [];
    private readonly Dictionary<(string Installation, string Fqbn), ToolchainBoardDetails> _details = [];
    private int _revision;

    internal bool NeedsDiscovery => _catalog is null || _catalog.IsCanceled || _catalog.IsFaulted;

    internal void Reset()
    {
        // Ignore any probes started before Recheck, even if they finish later.
        _revision++;
        _catalog = null;
        _targets.Clear();
        _details.Clear();
    }

    internal Task<ToolchainDiscovery> DiscoverAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        // The first caller owns the probe. Closing a dialog that joined startup
        // discovery only cancels that dialog's wait.
        if (_catalog is { IsCanceled: false, IsFaulted: false } existing)
            return existing.WaitAsync(token);
        // Let a new request replace a canceled probe even while its process exits.
        return _catalog = ReadCatalogAsync(token).WaitAsync(token);
    }

    private async Task<ToolchainDiscovery> ReadCatalogAsync(CancellationToken token)
    {
        try { return await provider.DiscoverAsync(Settings, token); }
        catch (Exception error)
        {
            token.ThrowIfCancellationRequested();
            // A broken installation must not interrupt editor startup.
            return new([], [error.Message]);
        }
    }

    internal ToolchainStatus? GetStatus(string fqbn)
    {
        if (_targets.TryGetValue(fqbn, out var check))
            return new(check.Installation, check.Board?.Version, check.Error);

        if (_catalog is not { IsCompletedSuccessfully: true } completed) return null;
        var inventory = completed.Result;
        var boardId = ArduinoCliToolchain.BaseId(fqbn);
        foreach (var cli in inventory.Installations)
        {
            if (!cli.Boards.Any(board => board.Fqbn == boardId)) continue;
            var core = cli.Cores.FirstOrDefault(item => boardId.StartsWith(item.Id + ":", StringComparison.Ordinal));
            if (core is not null) return new(cli, core.Version, null);
        }
        return new(inventory.Installations.FirstOrDefault(), null,
            inventory.Error ?? $"No installed package reported {boardId}.");
    }

    internal bool MatchesCheckedTools(string fqbn, ToolchainCheck tools) =>
        _targets.TryGetValue(fqbn, out var check) && check.Ready && check.Identity == tools.Identity;

    internal Task<ToolchainCheck> GetTargetAsync(string fqbn, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        return _targets.TryGetValue(fqbn, out var result)
            ? Task.FromResult(result) : CheckForBuildAsync(fqbn, token);
    }

    // Always query the actual installation before building or reusing a firmware image.
    internal async Task<ToolchainCheck> CheckForBuildAsync(string fqbn, CancellationToken token = default)
    {
        var revision = _revision;
        var result = await provider.CheckAsync(fqbn, Settings, token);
        token.ThrowIfCancellationRequested();
        if (_revision != revision) return result;
        // The first build may find a package installed since the startup inventory.
        var changed = _targets.TryGetValue(fqbn, out var previous)
            ? previous.Identity != result.Identity
            : result.Ready && GetStatus(fqbn) is { } detected &&
              (detected.PackageVersion != result.Board!.Version || detected.Installation?.Identity != result.Installation!.Identity);
        if (changed) Reset();
        _targets[fqbn] = result;
        if (result.Ready) _details[(result.Installation!.Identity, fqbn)] = result.Board!;
        return result;
    }

    internal async Task<ToolchainBoardDetails> GetBoardDetailsAsync(ToolchainInstallation installation,
        string fqbn, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var key = (installation.Identity, fqbn);
        if (_details.TryGetValue(key, out var cached)) return cached;
        var revision = _revision;
        var result = await provider.GetBoardDetailsAsync(installation, fqbn, token);
        token.ThrowIfCancellationRequested();
        if (_revision == revision) _details[key] = result;
        return result;
    }
}
