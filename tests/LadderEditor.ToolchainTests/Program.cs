namespace LadderEditor.ToolchainTests;

internal static class Program
{
    internal const string Fqbn = ArduinoCliToolchain.StandardFqbn;

    private static async Task<int> Main(string[] args)
    {
        if (Path.GetFileName(Environment.ProcessPath) == FakeCli.Name) return FakeCli.Run(args);
        if (args.Any(arg => arg is not ("--rbp" or "--nano" or "--avr" or "--esp32" or "--c3" or "--s3") &&
            !Core.BoardProfiles.All.Any(p => arg == $"--board={p.Id}" && ArduinoTargets.Fqbn(p.Target) is not null)))
        {
            Console.Error.WriteLine("Usage: dotnet run --project tests/LadderEditor.ToolchainTests [-- --rbp --nano --avr --esp32 --c3 --s3 --board=<profile-id>]");
            return 2;
        }
        var root = Directory.CreateTempSubdirectory("Rungbrandt tool tests ");
        try
        {
            if (args.Length > 0)
            {
                await BuildCases.CompileSamples(root, args);
                return 0;
            }

            BuildCases.CheckCatalog();
            var broken = FakeCli.Install(root, "Broken");
            var missing = FakeCli.Install(root, "Missing core");
            var valid = FakeCli.Install(root, "IDE install", useConfig: true);
            var other = FakeCli.Install(root, "Standalone");
            var settings = new ToolchainSettings(valid.Executable, valid.ConfigFile);
            var automatic = new ToolchainSettings();
            CheckSettings(root, settings);
            await CheckIdeDiscovery(root, other);
            await SessionCases.Run(root, settings);
            var provider = new ArduinoCliProvider([broken, missing, valid, other, valid], buildRoot: root.FullName);
            var session = new ToolchainSession(provider, automatic);
            var discovery = await session.DiscoverAsync();
            Check(discovery.Errors.Count > 0 && discovery.Installations.All(i => i.Executable != broken.Executable),
                "Malformed CLI output is reported without aborting discovery");
            var ide = discovery.Installations.Single(i => i.Executable == valid.Executable);
            Check(discovery.ForSetup(null) == ide && discovery.ForSetup(session.GetStatus(Fqbn)) == ide,
                "Setup prefers an installation with platforms when the first CLI has none");
            Check(ide.Version == "1.5.1" && ide.ConfigFile == valid.ConfigFile &&
                ide.Cores.Single() is { Id: "arduino:avr", Version: "1.8.8" } &&
                ide.Boards.Any(b => b.Fqbn == "arduino:avr:uno"),
                "Discovery lists multiple CLIs, cores and boards independently of editor support");
            Check(discovery.Installations.Single(i => i.Executable == other.Executable).Boards.Single().Fqbn == "arduino:avr:nano",
                "Only the installed core release contributes boards");
            Check(discovery.Installations.First().Executable == missing.Executable && session.GetStatus(Fqbn)?.Installation == ide,
                "Automatic status selects the first installation reporting the requested board");
            var check = await provider.CheckAsync(Fqbn, automatic);
            Check(check.Ready && check.Installation?.Executable == valid.Executable &&
                check.Board is { Version: "1.8.8", Mcu: "atmega328p", MaximumRamBytes: 2048, MaximumFlashBytes: 30720 },
                "Automatic selection skips broken installs and missing cores and preserves the target options");
            Check(!session.MatchesCheckedTools(Fqbn, check),
                "A matching catalog alone cannot authorize firmware reuse");
            Check(check.Board is { Maintainer: "Arduino", Architecture: "avr" } &&
                check.Board.Options.Single().Contains("atmega328old"), "Catalog includes available options and package metadata");
            var manual = await provider.CheckAsync(Fqbn, new(other.Executable));
            Check(manual.Ready && manual.Installation?.Executable == other.Executable &&
                !string.IsNullOrEmpty(check.Identity) && check.Identity != manual.Identity,
                "An explicit CLI takes priority and changes build identity");
            var same = await provider.CheckAsync(Fqbn, settings);
            Check(same.Ready && same.Identity == check.Identity, "Selection source alone does not change build identity");
            Check(!(await provider.CheckAsync("arduino:avr:nano:cpu=atmega328old", settings)).Ready &&
                !(await provider.CheckAsync("arduino:avr:uno", settings)).Ready,
                "A CLI returning the wrong CPU option or board cannot satisfy the target");
            await BuildCases.CheckFakeBuild(provider, same, settings);
            var withoutCore = await provider.CheckAsync(Fqbn, new(missing.Executable));
            Check(!withoutCore.Ready && !string.IsNullOrWhiteSpace(withoutCore.Error),
                "A missing core in an explicit CLI cannot silently switch installations");
            var absent = new ToolchainSettings(Path.Combine(root.FullName, "removed", FakeCli.Name));
            Check(!(await provider.CheckAsync(Fqbn, absent)).Ready &&
                (await provider.DiscoverAsync(absent)).Installations.Count == 0,
                "A missing explicit CLI is reported without falling back");
            Check(!(await provider.CheckAsync(Fqbn, settings with { ConfigFile = absent.Executable })).Ready,
                "A missing explicit configuration is reported");
            Check(!(await new ArduinoCliProvider([]).CheckAsync(Fqbn, automatic)).Ready,
                "Automatic selection handles no installed tools");
            await CheckCancellation(root);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"FAIL {error}");
            return 1;
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task CheckIdeDiscovery(DirectoryInfo root, ToolchainCandidate standalone)
    {
        var ide = root.CreateSubdirectory("Relocated IDE");
        var bundled = FakeCli.Install(ide, Path.Combine("resources", "app", "lib", "backend", "resources"), useConfig: true);
        File.WriteAllText(Path.Combine(ide.FullName, OperatingSystem.IsWindows() ? "Arduino IDE.exe" : "arduino-ide"), "");
        var bin = Path.GetDirectoryName(standalone.Executable)!;
        var path = string.Join(Path.PathSeparator, bin, ide.FullName, bin, ".");
        var candidates = ArduinoCliProvider.FindCandidates([], bundled.ConfigFile!, path, [bin]);
        var session = new ToolchainSession(new ArduinoCliProvider(candidates), new());
        var inventory = await session.DiscoverAsync();
        Check(inventory.Installations.Count == 2 &&
            inventory.Installations[0] is { Source: "Arduino IDE 2" } first &&
            first.Executable == bundled.Executable && first.ConfigFile == bundled.ConfigFile &&
            inventory.Installations[1] is { Source: "PATH", ConfigFile: null } &&
            session.GetStatus(Fqbn)?.Installation == first,
            "A relocated IDE uses its own configuration before a standalone PATH CLI, with duplicate locations removed");

        var standard = await session.CheckForBuildAsync(Fqbn);
        var old = await session.CheckForBuildAsync(ArduinoCliToolchain.OldBootloaderFqbn);
        Check(inventory.ForSetup(new(old.Installation, old.Board?.Version, old.Error)) == inventory.Installations[1],
            "Setup shows the full inventory of the CLI selected for the target's exact options");
        Check(standard.Ready && standard.Installation?.Executable == bundled.Executable &&
            old.Ready && old.Installation?.Executable == standalone.Executable &&
            session.GetStatus(ArduinoCliToolchain.OldBootloaderFqbn)?.Installation == old.Installation,
            "Build prefers the IDE but falls back to PATH when only the standalone CLI can confirm a board option");

        var defaultLocation = ArduinoCliProvider.FindCandidates([ide.FullName], bundled.ConfigFile!, bin, []).First();
        Check(defaultLocation.Executable == bundled.Executable && defaultLocation.ConfigFile == bundled.ConfigFile,
            "An IDE in a conventional location takes priority without appearing on PATH");
    }

    private static void CheckSettings(DirectoryInfo root, ToolchainSettings settings)
    {
        var path = Path.Combine(root.FullName, "settings", "tools.json");
        var store = new ToolchainSettingsStore(path);
        Check(store.Load() == new ToolchainSettings() && !File.Exists(path), "Settings default to automatic without writing");
        store.Save(settings);
        Check(new ToolchainSettingsStore(path).Load() == settings, "CLI and configuration paths round-trip");
        foreach (var invalid in new[] { new ToolchainSettings("relative"), new ToolchainSettings(null, settings.ConfigFile) })
        {
            try { store.Save(invalid); }
            catch (ArgumentException) { continue; }
            throw new InvalidOperationException("Invalid tool settings were accepted.");
        }
        Check(store.Load() == settings, "Invalid preferences leave saved settings intact");
        store.Save(new());
        Check(store.Load() == new ToolchainSettings(), "Automatic selection can be restored");
        File.WriteAllText(path, "not JSON");
        Check(store.Load() == new ToolchainSettings(), "Corrupt local settings do not prevent startup");
    }

    private static async Task CheckCancellation(DirectoryInfo root)
    {
        var slow = FakeCli.Install(root, "Slow");
        var provider = new ArduinoCliProvider([slow]);
        using var cancel = new CancellationTokenSource();
        var probe = provider.CheckAsync(Fqbn, new(), cancel.Token);
        var marker = Path.Combine(root.FullName, "Slow", "started");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!File.Exists(marker) && !probe.IsCompleted) await Task.Delay(20, deadline.Token);
        Check(File.Exists(marker), "Slow probe reached the CLI");
        cancel.Cancel();
        try { await probe.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) when (probe.IsCanceled)
        {
            Console.WriteLine("PASS Cancellation propagates from a running CLI");
            return;
        }
        throw new InvalidOperationException("Cancellation was swallowed.");
    }

    internal static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
        Console.WriteLine($"PASS {message}");
    }
}
