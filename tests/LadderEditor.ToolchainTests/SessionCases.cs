using static LadderEditor.ToolchainTests.Program;

namespace LadderEditor.ToolchainTests;

internal static class SessionCases
{
    public static async Task Run(DirectoryInfo root, ToolchainSettings manual)
    {
        await StartupDiscovery();
        await RefreshDuringDiscovery();
        await BuildDuringDiscovery();

        const string oldNano = ArduinoCliToolchain.OldBootloaderFqbn;
        const string uno = "arduino:avr:uno";
        var path = Path.Combine(root.FullName, "session.json");
        var provider = new CountingProvider();
        var manager = new ToolchainManager(path, provider);
        var session = manager.Current;
        var nano = await session.GetTargetAsync(Fqbn);
        var old = await session.GetTargetAsync(oldNano);
        await session.GetTargetAsync(ArduinoCliToolchain.Esp32DevKitCFqbn);
        var again = await manager.Preview(new()).GetTargetAsync(Fqbn);
        Check(provider.Checks == 3 && provider.Catalogs == 0 && old.Board?.Fqbn == oldNano && again.Identity == nano.Identity,
            "Switching back reuses the exact board and bootloader check");

        async Task InspectUno()
        {
            var cli = (await session.DiscoverAsync()).Installations.Single();
            await session.GetBoardDetailsAsync(cli, uno);
        }
        await InspectUno();
        await InspectUno();
        Check(provider.Catalogs == 1 && provider.Inspections == 1, "Reopening the catalog reuses inventory and board properties");
        var cli = (await session.DiscoverAsync()).Installations.Single();
        await session.GetBoardDetailsAsync(cli, Fqbn);
        Check(provider.Inspections == 1, "Catalog entries reuse properties from an exact target check");
        session.Reset();
        await InspectUno();
        await session.GetTargetAsync(Fqbn);
        await session.GetTargetAsync(oldNano);
        Check(provider.Catalogs == 2 && provider.Inspections == 2 && provider.Checks == 5,
            "Recheck refreshes the catalog, properties and all target checks");

        await session.CheckForBuildAsync(Fqbn);
        await InspectUno();
        Check(provider.Checks == 6 && provider.Catalogs == 2, "Build always verifies tools and retains an unchanged catalog");
        provider.Version = "1.8.9";
        var fresh = await session.CheckForBuildAsync(Fqbn);
        var updated = await session.GetTargetAsync(Fqbn);
        var updatedOld = await session.GetTargetAsync(oldNano);
        await InspectUno();
        Check(fresh.Identity != nano.Identity && updated.Identity == fresh.Identity && updatedOld.Identity != old.Identity &&
            provider.Checks == 8 && provider.Catalogs == 3 && provider.Inspections == 3,
            "A changed build toolchain refreshes the target and invalidates related cached information");

        var draft = manager.Preview(manual);
        var selected = await draft.GetTargetAsync(Fqbn);
        Check(selected.Installation?.Executable == manual.Executable &&
            (await manager.Current.GetTargetAsync(Fqbn)).Identity == updated.Identity && !File.Exists(path),
            "Previewing another installation leaves the current tools and saved settings untouched");
        manager.Save(draft);
        var checks = provider.Checks;
        Check((await manager.Current.GetTargetAsync(Fqbn)).Identity == selected.Identity && provider.Checks == checks,
            "Apply reuses the verified draft");
        var restarted = new ToolchainManager(path, provider).Current;
        await restarted.GetTargetAsync(Fqbn);
        Check(restarted.Settings == manual && provider.Checks == checks + 1, "Only settings survive a restart");

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Pause = gate.Task;
        var pending = restarted.GetTargetAsync(oldNano);
        restarted.Reset();
        provider.Pause = null;
        provider.Version = "1.8.10";
        var replacement = await restarted.GetTargetAsync(oldNano).WaitAsync(TimeSpan.FromSeconds(5));
        gate.SetResult();
        try { await pending; }
        catch (OperationCanceledException) { }
        Check(replacement.Board?.Version == provider.Version &&
            (await restarted.GetTargetAsync(oldNano)).Identity == replacement.Identity,
            "A late result from before Recheck cannot replace the new result");

        await restarted.GetBoardDetailsAsync(cli, uno);
        var inspections = provider.Inspections;
        await restarted.GetBoardDetailsAsync(cli with { ConfigFile = manual.ConfigFile }, uno);
        Check(provider.Inspections == inspections + 1, "Board properties stay separate across CLI configurations");

        using var cancel = new CancellationTokenSource();
        gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Pause = gate.Task;
        var interrupted = restarted.GetTargetAsync(Fqbn, cancel.Token);
        cancel.Cancel();
        gate.SetResult();
        try { await interrupted; }
        catch (OperationCanceledException) { }
        checks = provider.Checks;
        await restarted.GetTargetAsync(Fqbn);
        Check(interrupted.IsCanceled && provider.Checks == checks + 1, "Canceled checks are retried on the next visit");
    }

    private static async Task StartupDiscovery()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new CountingProvider { CatalogPause = gate.Task };
        var session = new ToolchainSession(provider, new());
        Check(session.GetStatus(Fqbn) is null && provider.Catalogs == 0 && provider.Checks == 0,
            "Reading an unknown target does not start discovery");

        var startup = session.DiscoverAsync();
        var dialog = session.DiscoverAsync();
        using var cancel = new CancellationTokenSource();
        var abandoned = session.DiscoverAsync(cancel.Token);
        cancel.Cancel();
        try { await abandoned.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) { }
        Check(abandoned.IsCanceled && !startup.IsCompleted && session.GetStatus(Fqbn) is null,
            "Closing a waiting dialog leaves startup discovery running");
        gate.SetResult();
        await Task.WhenAll(startup, dialog);
        await session.DiscoverAsync();

        var nano = session.GetStatus(Fqbn);
        var oldNano = session.GetStatus(ArduinoCliToolchain.OldBootloaderFqbn);
        var esp = session.GetStatus(ArduinoCliToolchain.Esp32DevKitCFqbn);
        Check(nano is { Ready: true, Installation.Source: "Test" } && nano.PackageVersion == provider.Version &&
            oldNano is { Ready: true } && oldNano.PackageVersion == provider.Version && esp is { Ready: false } &&
            provider.Catalogs == 1 && provider.Checks == 0 && provider.Inspections == 0,
            "One shared inventory supplies both Nano variants and a missing ESP32 status without probing boards");

        provider.Error = "Package removed";
        var failed = await session.CheckForBuildAsync(Fqbn);
        Check(!failed.Ready && session.GetStatus(Fqbn) is { Ready: false, Error: "Package removed" },
            "A failed build check supersedes the startup inventory");
        Check(!session.MatchesCheckedTools(Fqbn, failed), "Failed checks cannot authorize firmware reuse");
        provider.Error = null;
        provider.Version = "1.8.9";
        var repaired = await session.CheckForBuildAsync(Fqbn);
        Check(session.GetStatus(Fqbn) is { Ready: true, PackageVersion: "1.8.9" } && provider.Checks == 2,
            "Build retries a missing package and updates the displayed status after repair");
        Check(session.MatchesCheckedTools(Fqbn, repaired) &&
            !session.MatchesCheckedTools(ArduinoCliToolchain.OldBootloaderFqbn, repaired),
            "An exact tool check authorizes firmware reuse only for its board options");
        provider.Version = "1.8.10";
        var updated = await session.CheckForBuildAsync(Fqbn);
        Check(!session.MatchesCheckedTools(Fqbn, repaired) && session.MatchesCheckedTools(Fqbn, updated),
            "A new package version invalidates the previous firmware identity");

        var noTools = new ToolchainSession(new ArduinoCliProvider([]), new());
        await noTools.DiscoverAsync();
        Check(noTools.GetStatus(Fqbn) is { Ready: false, Installation: null, Error.Length: > 0 },
            "An empty inventory reports missing tools");

        session.Reset();
        provider.CatalogError = "Discovery unavailable";
        await session.DiscoverAsync();
        Check(session.GetStatus(Fqbn) is { Ready: false, Error: "Discovery unavailable" },
            "An unexpected discovery failure is available for diagnostics without blocking startup");
        provider.CatalogError = null;
        await session.CheckForBuildAsync(Fqbn);
        Check(session.NeedsDiscovery && session.GetStatus(Fqbn)?.Ready == true,
            "A first build that finds newly installed tools supersedes a failed inventory");
        await session.DiscoverAsync();
        Check(session.GetStatus(ArduinoCliToolchain.OldBootloaderFqbn)?.PackageVersion == provider.Version,
            "Refreshing after a repair restores the package status for the other bootloader");
    }

    private static async Task RefreshDuringDiscovery()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new CountingProvider { CatalogPause = gate.Task };
        var session = new ToolchainSession(provider, new());
        var stale = session.DiscoverAsync();
        session.Reset();
        provider.CatalogPause = null;
        provider.Version = "1.8.9";
        await session.DiscoverAsync().WaitAsync(TimeSpan.FromSeconds(5));
        gate.SetResult();
        try { await stale; }
        catch (OperationCanceledException) { }
        Check(session.GetStatus(Fqbn)?.PackageVersion == provider.Version && provider.Catalogs == 2,
            "Recheck starts a fresh inventory and ignores a late startup result");

        session.Reset();
        gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.CatalogPause = gate.Task;
        using var cancel = new CancellationTokenSource();
        var canceled = session.DiscoverAsync(cancel.Token);
        cancel.Cancel();
        provider.CatalogPause = null;
        provider.Version = "1.8.10";
        var retry = session.DiscoverAsync();
        gate.SetResult();
        try { await canceled; }
        catch (OperationCanceledException) { }
        Check(canceled.IsCanceled, "Canceled discovery cannot publish a result");
        await retry;
        Check(provider.Catalogs == 4 && session.GetStatus(Fqbn)?.PackageVersion == provider.Version,
            "Interrupted discovery can be retried while the previous process exits");
    }

    private static async Task BuildDuringDiscovery()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new CountingProvider { CatalogPause = gate.Task };
        var session = new ToolchainSession(provider, new());
        var startup = session.DiscoverAsync();
        provider.Version = "1.8.9";
        await session.CheckForBuildAsync(Fqbn).WaitAsync(TimeSpan.FromSeconds(5));
        gate.SetResult();
        await startup;
        Check(session.GetStatus(Fqbn)?.PackageVersion == provider.Version && provider.Checks == 1,
            "Build can run during discovery and its exact status wins over a late inventory");
    }

    private sealed class CountingProvider : IToolchainProvider
    {
        public int Checks, Catalogs, Inspections;
        public string Version = "1.8.8";
        public string? Error;
        public Task? CatalogPause;
        public string? CatalogError;
        public Task? Pause;

        private ToolchainInstallation Cli(ToolchainSettings settings) =>
            new(settings.Executable ?? "automatic", settings.ConfigFile, "Test", "1.5.1",
                [new("arduino:avr", Version)], [new("Uno", "arduino:avr:uno"), new("Nano", "arduino:avr:nano")]);

        public async Task<ToolchainDiscovery> DiscoverAsync(ToolchainSettings settings, CancellationToken token)
        {
            Catalogs++;
            if (CatalogError is { } error) throw new IOException(error);
            var cli = Cli(settings);
            if (CatalogPause is { } pause) await pause;
            return new([cli], []);
        }

        public async Task<ToolchainCheck> CheckAsync(string fqbn, ToolchainSettings settings, CancellationToken token)
        {
            Checks++;
            if (Error is { } error) return new(Cli(settings), error);
            var result = new ToolchainCheck(Cli(settings), null, new(fqbn, fqbn, Version, "test-platform"));
            if (Pause is { } pause) await pause;
            return result;
        }

        public Task<ToolchainBoardDetails> GetBoardDetailsAsync(ToolchainInstallation cli, string fqbn, CancellationToken token)
        {
            Inspections++;
            return Task.FromResult(new ToolchainBoardDetails(fqbn, fqbn, Version, "test-platform"));
        }

        public Task<NativeBuildArtifact> BuildAsync(ToolchainCheck tools, string source, string fqbn,
            CancellationToken token, IProgress<string>? progress, Func<Task>? checkpoint, int projectArchiveBytes) => throw new NotSupportedException();

        public Task UploadAsync(NativeBuildArtifact artifact, string port, CancellationToken token,
            IProgress<string>? progress, Func<Task>? checkpoint) => throw new NotSupportedException();
    }
}
