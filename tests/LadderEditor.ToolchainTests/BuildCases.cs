using LadderEditor.Core;
using static LadderEditor.ToolchainTests.Program;

namespace LadderEditor.ToolchainTests;

internal static class BuildCases
{
    internal static void CheckCatalog()
    {
        var targets = BuildCenter.Boards.Select(item => item.Target).OfType<ControllerTarget>().ToArray();
        Check(targets.Distinct().Count() == targets.Length && targets.All(target =>
            NativeLadderCompiler.SupportsTarget(target) == (ArduinoTargets.Fqbn(target) is not null)),
            "Each hardware profile appears once and buildable profiles have Arduino settings");
        Check(new[] { BuildCenter.ArduinoMega2560, BuildCenter.Mega2560Pro, BuildCenter.Mega2560ProEmbed }.All(board =>
                ArduinoTargets.Fqbn(board, oldBootloader: true) == "arduino:avr:mega:cpu=atmega2560") &&
            ArduinoTargets.Fqbn(BuildCenter.ArduinoProMini) == "arduino:avr:pro:cpu=16MHzatmega328" &&
            ArduinoTargets.Fqbn(BuildCenter.ArduinoUno) == "arduino:avr:uno" &&
            !ArduinoTargets.IsSupported("arduino:avr:mega:cpu=atmega1280"),
            "AVR layouts select the exact processor, independently of the Nano bootloader setting");
        var designs = BoardProfiles.All.Where(p => p.Target == ArduinoTargets.Family(p.Target) &&
            ArduinoTargets.Fqbn(p.Target) is not null).ToArray();
        Check(designs.Count(p => p.Avr is not null) == 5 && designs.Count(p => p.IsClassicEsp32) == 5 &&
            ArduinoTargets.Family(BuildCenter.Mega2560ProEmbed) == BuildCenter.Mega2560Pro &&
            BoardProfiles.Find(BuildCenter.Mega2560ProEmbed)?.Target == BuildCenter.Mega2560ProEmbed,
            "The picker groups compact Mega models without changing saved target IDs");

        var searches = designs.ToDictionary(p => p.Target,
            p => new BoardSearch(p.Name, ArduinoTargets.Fqbn(p.Target), p.Target));
        foreach (var (query, expected) in new[]
        {
            ("KS0502", BuildCenter.Mega2560Pro), ("robotdyn", BuildCenter.Mega2560Pro), ("Mega Pro", BuildCenter.Mega2560Pro),
            ("Keyestudio KS-0002", BuildCenter.ArduinoMega2560), ("ELEGOO uno R3", BuildCenter.ArduinoUno),
            ("az-delivery nano", BuildCenter.ArduinoNano), ("sparkfun 5v", BuildCenter.ArduinoProMini),
            ("NodeMCU 32S", Esp32ProgramImage.Target), ("HiLetgo 38-pin", Esp32ProgramImage.Target),
            ("doit devkit", BuildCenter.Esp32Doit), ("MH ET Live", BuildCenter.Esp32D1Mini),
            ("ESPduino32", BuildCenter.Esp32D1R32), ("wemos lolin32", BuildCenter.Esp32LolinLite),
            ("MakerGO C3", BuildCenter.Esp32C3SuperMini), ("NoLogo Super Mini", BuildCenter.Esp32C3SuperMini),
            ("Espressif DevKitM-1", BuildCenter.Esp32C3DevKitM), ("Seeed XIAO C3", BuildCenter.XiaoEsp32C3),
            ("S3 N16R8", BuildCenter.Esp32S3DevKitC), ("XIAO ESP32-S3", BuildCenter.XiaoEsp32S3),
            ("Waveshare Zero-M", BuildCenter.Esp32S3Zero), ("S3 SuperMini", BuildCenter.Esp32S3SuperMini)
        })
        {
            var found = searches.Where(pair => pair.Value.Matches(BoardSearch.Terms(query), out _)).ToArray();
            Check(found.Length == 1 && found[0].Key == expected, $"Model search selects the right design for {query}");
        }
        Check(searches.Values.All(search => !search.Matches(BoardSearch.Terms("RobotDyn KS0502"), out _)) &&
            searches[BuildCenter.Mega2560Pro].Matches(BoardSearch.Terms("ks0502"), out var model) &&
            model!.Contains("Keyestudio"), "Brand searches show one matching model and never mix different clones");

        foreach (var (family, count) in new[] { ("ESP32-C3", 3), ("ESP32-S3", 4) })
        {
            var found = designs.Where(p => searches[p.Target].Matches(BoardSearch.Terms(family), out _)).ToArray();
            Check(found.Length == count && found.All(p => p.Chip == family), $"{family} finds only its {count} designs");
        }
        foreach (var id in new[] { "esp32:esp32:nodemcu-32s", "esp32:esp32:mhetesp32minikit",
            "esp32:esp32:esp32doit-espduino", "esp32:esp32:nologo_esp32c3_super_mini" })
            Check(ArduinoTargets.MappedIds.Contains(id) && !ArduinoTargets.IsSupported(id) &&
                searches.Values.Count(search => search.Matches(BoardSearch.Terms(id), out _)) == 1,
                $"Alternate board ID {id} maps to one design and cannot override its upload settings");
        Check(designs.Where(p => p.Esp32 is not null).All(p =>
            ArduinoTargets.Fqbn(p.Target) is { } fqbn && ArduinoTargets.IsSupported(fqbn) &&
            ArduinoCliToolchain.UsesEsp32Core(fqbn)) && !ArduinoTargets.IsSupported("esp32:esp32:esp32c3") &&
            !ArduinoTargets.IsSupported("esp32:esp32:esp32s3"),
            "All supported ESP32 designs package the ESP32 binaries and unverified boards stay blocked");
        var settings = new Dictionary<string, string>
        {
            ["build.mcu"] = "esp32s3", ["build.flash_size"] = "4MB", ["build.cdc_on_boot"] = "1",
            ["build.usb_mode"] = "1", ["build.psram_type"] = "qspi"
        };
        Check(Accepts(BuildCenter.Esp32S3SuperMini) && Accepts(BuildCenter.Esp32S3Zero) && !Accepts(BuildCenter.Esp32S3DevKitC),
            "The two 4 MB S3 profiles accept the same USB and memory settings, distinct from the N16R8");
        settings["build.cdc_on_boot"] = "0";
        Check(!Accepts(BuildCenter.Esp32S3Zero), "The Zero rejects UART mode even when the CLI menu option is default");
        settings["build.mcu"] = "esp32c3";
        Check(Accepts(BuildCenter.Esp32C3DevKitM) && !Accepts(BuildCenter.Esp32C3SuperMini) && !Accepts(BuildCenter.XiaoEsp32C3),
            "Only the C3 DevKitM uses UART mode among the C3 designs");

        bool Accepts(ControllerTarget target)
        {
            try { ArduinoCliToolchain.CheckEsp32Settings(ArduinoTargets.Fqbn(target)!, settings); }
            catch (InvalidOperationException) { return false; }
            return true;
        }
    }

    // Opt-in smoke test. Only the fake CLI test below exercises upload.
    public static async Task CompileSamples(DirectoryInfo root, string[] options)
    {
        var provider = new ArduinoCliProvider(buildRoot: root.FullName);
        var settings = new ToolchainSettingsStore(ToolchainSettingsStore.DefaultPath).Load();
        bool rbp = options.Contains("--rbp");
        foreach (var profile in BoardProfiles.All.Where(p =>
            options.All(option => option == "--rbp") ||
            options.Contains("--avr") && p.Avr is not null ||
            options.Contains("--nano") && p.Target == BuildCenter.ArduinoNano ||
            options.Contains("--esp32") && p.IsClassicEsp32 ||
            options.Contains("--c3") && p.Esp32 == Esp32Family.C3 ||
            options.Contains("--s3") && p.Esp32 == Esp32Family.S3 ||
            options.Contains($"--board={p.Id}")))
        {
            var fqbn = ArduinoTargets.Fqbn(profile.Target)!;
            var tools = await provider.CheckAsync(fqbn, settings);
            if (!tools.Ready) throw new InvalidOperationException(tools.Error);
            Console.WriteLine($"Compiling {fqbn} with Arduino CLI {tools.Installation!.Version}, core {tools.Board!.Version}");
            var artifact = await provider.BuildAsync(tools, SampleSketch(profile.Target, rbp), fqbn);
            Check(artifact.IsAvailable && artifact.FlashBytes > 0 && artifact.StaticRamBytes > 0 &&
                artifact.Files.Count == (profile.Avr is null ? 4 : 1) &&
                (profile.Avr is not { } avr || artifact.MaximumFlashBytes == avr.FlashBytes && artifact.MaximumStaticRamBytes == avr.SramBytes),
                $"{profile.Name} compiled with {artifact.FlashBytes} bytes flash and {artifact.StaticRamBytes} bytes static RAM");
        }
    }

    private sealed class BuildLog : List<string>, IProgress<string>
    {
        public void Report(string line) => Add(line);
    }

    public static async Task CheckFakeBuild(ArduinoCliProvider provider, ToolchainCheck tools, ToolchainSettings settings)
    {
        var artifact = await provider.BuildAsync(tools, SampleSketch(BuildCenter.ArduinoNano), Fqbn);
        Check(artifact.IsAvailable && artifact is { FlashBytes: 2700, StaticRamBytes: 105 },
            "Fake build produces an image and reports measured memory use");
        var progress = new BuildLog();
        artifact.ReportMemory(progress, 900);
        Check(progress.Contains($"Program and runtime (including recovery): {1800:N0} bytes.") &&
            progress.Contains($"Editable project: {900:N0} bytes.") && progress.Contains($"Flash available: {28020:N0} bytes."),
            "The memory breakdown counts the archive once and reports free flash");
        foreach (var storage in new[] { 900, 0 })
        {
            try
            {
                await provider.BuildAsync(tools, "// exceeds board limit", Fqbn, projectArchiveBytes: storage);
                throw new InvalidOperationException("An oversized sketch produced a downloadable artifact.");
            }
            catch (InvalidDataException error)
            {
                Check(error.Message.Contains("138 bytes") && error.Message.Contains("Store Project In Download") == (storage > 0),
                    "A failed Arduino size check reports the excess and only suggests disabling storage when enabled");
            }
        }
        var log = Path.Combine(Path.GetDirectoryName(settings.Executable!)!, "uploads");
        await provider.UploadAsync(artifact, "fake-port");
        Check(File.ReadAllLines(log).Length == 1, "The selected fake CLI receives the verified upload");
        var upgrade = Path.Combine(Path.GetDirectoryName(settings.Executable!)!, "upgraded");
        File.WriteAllText(upgrade, "");
        var updated = await provider.CheckAsync(Fqbn, settings);
        Check(updated.Ready && updated.Identity != tools.Identity, "Changing board packages invalidates the build cache");
        await RejectStaleUpload();
        File.Delete(upgrade);
        File.WriteAllText(settings.ConfigFile!, "directories: {}");
        var changed = await provider.CheckAsync(Fqbn, settings);
        Check(changed.Ready && changed.Identity != tools.Identity, "Changing configuration invalidates the build cache");
        await RejectStaleUpload();

        async Task RejectStaleUpload()
        {
            try { await provider.UploadAsync(artifact, "fake-port"); }
            catch (InvalidDataException)
            {
                Check(File.ReadAllLines(log).Length == 1, "A stale artifact is rejected before calling the uploader");
                return;
            }
            throw new InvalidOperationException("An artifact built with different tools was accepted.");
        }
    }

    private static string SampleSketch(ControllerTarget board, bool rbp = false)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Nano Supply Fan.ladder.json");
        var project = ProjectFile.Deserialize(File.ReadAllText(path));
        var target = BuildCenter.ActiveTarget(project)!;
        if (board != target.Board)
        {
            var bindings = target.IoBindings;
            target = BuildCenter.AddTarget(project, "Sample", BuildSystem.NativeCode, board);
            BuildCenter.Activate(project, target.Id);
            var profile = BoardProfiles.Find(target.Board)!;
            foreach (var binding in bindings)
            {
                var number = (profile.Chip, binding.Pin) switch
                {
                    ("ESP32", 2) => 32, ("ESP32", 3) => 33, ("ESP32", 13) => 18,
                    ("ESP32-C3", 2) => 3, ("ESP32-C3", 3) => 4, ("ESP32-C3", 13) => 5,
                    ("ESP32-S3", 2) => 4, ("ESP32-S3", 3) => 5, ("ESP32-S3", 13) => 6,
                    ("ATmega2560", 2) => 69, ("ATmega2560", 3) => 22, ("ATmega2560", 13) => 53,
                    _ => binding.Pin!.Value
                };
                var pin = profile.Pins.Single(p => p.Number == number);
                var tag = project.GlobalTags.Single(t => t.Id == binding.GlobalTagId);
                IoConfiguration.Assign(project, pin, binding.Function!.Value, tag, binding.Settings ?? new());
            }
        }
        // Compile the largest supported RBP combination using the same board
        // settings, mapped I/O and Arduino provider as a normal editor build.
        if (rbp)
        {
            var wifi = BuildCenter.SupportsNativeWifi(target);
            BuildCenter.ConfigureRbp(target, wifi, reader: wifi);
            if (wifi)
                project.Network = new() { TcpPort = BuildCenter.DefaultSecurePort };
            target.StoreRbpProject = BuildCenter.SupportsRbpProjectUpload(target);
        }
        var build = BuildCenter.PrepareNativeBuild(project, target);
        if (!rbp)
            Check(build.RbpSerial && !build.RbpSecureTcp && !build.RbpStandardTcp && build.ProjectArchiveBytes == 0,
                $"{board.ProfileId} defaults to USB editor access without network or project storage");
        else
            Check(build.RbpSerial && build.RbpSecureTcp == BuildCenter.SupportsNativeWifi(target) &&
                build.RbpStandardTcp == build.RbpSecureTcp && (build.ProjectArchiveBytes > 0) == target.StoreRbpProject,
                $"{board.ProfileId} generated the selected RBP editor firmware");
        return build.SketchSource;
    }
}
