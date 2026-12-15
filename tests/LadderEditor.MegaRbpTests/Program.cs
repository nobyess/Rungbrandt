using System.Diagnostics;
using LadderEditor.Core;

namespace LadderEditor.MegaRbpTests;

internal static class Program
{
    private static readonly (ControllerTarget Board, string Fqbn, bool OldBootloader)[] Targets =
    [
        (BuildCenter.ArduinoMega2560, "arduino:avr:mega:cpu=atmega2560", false),
        (BuildCenter.Mega2560Pro, "arduino:avr:mega:cpu=atmega2560", false),
        (BuildCenter.Mega2560ProEmbed, "arduino:avr:mega:cpu=atmega2560", false),
        (BuildCenter.ArduinoUno, "arduino:avr:uno", false),
        (BuildCenter.ArduinoProMini, "arduino:avr:pro:cpu=16MHzatmega328", false),
        (BuildCenter.ArduinoNano, "arduino:avr:nano:cpu=atmega328", false),
        (BuildCenter.ArduinoNano, "arduino:avr:nano:cpu=atmega328old", true)
    ];

    internal static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }

    private static async Task Main(string[] args)
    {
        string? cli = null;
        var host = false;
        int comparisonPolls = 300;
        for (var i = 0; i < args.Length; ++i)
        {
            if (args[i] == "--firmware") host = true;
            else if (args[i] == "--soak") { host = true; comparisonPolls = 9000; }
            else if (args[i] == "--arduino-cli" && ++i < args.Length) cli = args[i];
            else throw new ArgumentException("Usage: [--firmware | --soak] [--arduino-cli PATH]");
        }

        foreach (var board in BuildCenter.Boards)
        {
            bool editor = BoardProfiles.Find(board.Target) is not null;
            Check(NativeLadderCompiler.SupportsRbpSerial(board.Target) == editor &&
                NativeLadderCompiler.SupportsRbpEditorUsb(board.Target) == editor,
                $"Unexpected serial RBP support for {board.Name}.");
        }
        await EditorCases.CheckDownloadPortAsync();
        await EditorCases.CheckLegacyLiteAsync();

        var temp = Directory.CreateTempSubdirectory("mega-rbp-");
        try
        {
            foreach (var (board, fqbn, oldBootloader) in Targets)
            {
                bool lite = IsLite(board);
                string variant = board.ProfileId + (oldBootloader ? "-old" : "");
                var project = Project(board);
                var target = BuildCenter.ActiveTarget(project)!;
                target.ArduinoOldBootloader = oldBootloader;
                if (lite)
                {
                    // A path of 84 bytes exactly meets the widest possible BROWSE reply budget.
                    project.GlobalTags[5].Name = new string('G', 85 - "Global.".Length);
                    Reject(() => NativeLadderCompiler.Compile(project));
                    project.GlobalTags[5].Name = project.GlobalTags[5].Name[..^1];
                }
                var direct = NativeLadderCompiler.Compile(project);
                var fingerprint = BuildCenter.InputFingerprint(project, target);
                Check(BuildCenter.UsesRbpSerial(target), "Hardware must start with USB enabled.");
                var saved = ProjectFile.Deserialize(ProjectFile.Serialize(project));
                var restored = BuildCenter.ActiveTarget(saved)!;
                var rbp = BuildCenter.PrepareNativeBuild(saved, restored);
                Check(restored.ArduinoOldBootloader == oldBootloader && BuildCenter.UsesRbpSerial(restored) && rbp.RbpSerial && rbp.BuildId == direct.BuildId &&
                    BuildCenter.InputFingerprint(saved, restored) == fingerprint &&
                    rbp.Watches.Count == 34 && rbp.Watches.All(w => w.RoutineId == Guid.Empty) &&
                    rbp.RbpPublishedTags.Select(t => t.Path).SequenceEqual(rbp.Watches.Select(w => w.Name)) &&
                    BuildCenter.SupportsRbpProjectUpload(restored) &&
                    rbp.RbpEngineeringWatches.Count == 5 && !restored.StoreRbpProject &&
                    rbp.SketchSource == direct.SketchSource && rbp.ProjectArchiveBytes == 0,
                    $"USB defaults or identity failed on {board.ProfileId}.");
                if (cli != null)
                {
                    var sketch = temp.CreateSubdirectory(variant);
                    File.WriteAllText(Path.Combine(sketch.FullName, sketch.Name + ".ino"), rbp.SketchSource);
                    Run(cli, "compile", "--fqbn", fqbn, "--build-path",
                        Path.Combine(temp.FullName, "build-" + variant), sketch.FullName);
                }
                // The old bootloader fixture has no BTN, unlike the archived control builds below.
                if (host && oldBootloader)
                {
                    restored.StoreRbpProject = true;
                    var stored = BuildCenter.PrepareNativeBuild(saved, restored);
                    await CombinedCases.CheckUsbArchiveAsync(CompileHost(temp, stored.SketchSource, lite: true), saved, stored);
                }
                // Exercise each layout and run the full editor suite once per serial profile.
                if (host && !oldBootloader)
                {
                    var firmware = CompileHost(temp, rbp.SketchSource, lite: lite);
                    SerialCases.CheckWire(firmware, lite);
                    if (board == BuildCenter.ArduinoNano || board == BuildCenter.Mega2560Pro)
                    {
                        if (lite) await SerialCases.CheckReadFallback(firmware);
                        else WatchCases.CheckWire(firmware);
                        await EditorCases.CheckAsync(firmware, project, rbp);
                        var (peer, offset) = await SerialCases.CheckClient(firmware, project, lite);
                        var globals = saved.GlobalTags;
                        globals[4].Name = "RenamedOffset";
                        (globals[4], globals[5]) = (globals[5], globals[4]);
                        var changed = BuildCenter.PrepareNativeBuild(saved, BuildCenter.ActiveTarget(saved)!);
                        await SerialCases.CheckRebind(CompileHost(temp, changed.SketchSource, lite: lite), peer, offset);
                        if (!lite) TrafficComparison.Run(CompileHost(temp, TrafficComparison.Sketch()), comparisonPolls);
                        Console.WriteLine($"PASS {variant} serial framing, sessions, monitoring and tag rebinding");
                    }
                }
                Console.WriteLine($"PASS {variant} RBP USB default and save/reopen");
            }
            foreach (var board in new[] { BuildCenter.ArduinoNano, BuildCenter.ArduinoUno, BuildCenter.ArduinoProMini,
                         BuildCenter.Mega2560Pro, Esp32ProgramImage.Target })
            {
                bool lite = IsLite(board);
                var build = EngineeringCases.Build(Project(board));
                if (host) EngineeringCases.CheckWire(CompileHost(temp, build.SketchSource, lite: lite), build, lite);
                Console.WriteLine($"PASS {board.ProfileId} USB engineering watch map" + (host ? " and read isolation" : ""));
                var project = Project(board);
                var controls = ControlCases.Build(project);
                if (host)
                {
                    var firmware = CompileHost(temp, controls.SketchSource, lite: lite);
                    ControlCases.CheckWire(firmware, controls, lite);
                    if (!lite || board == BuildCenter.ArduinoNano)
                        await EditorCases.CheckControlsAsync(firmware, project, controls);
                }
                if (board != Esp32ProgramImage.Target)
                {
                    Reject(() => NativeLadderCompiler.CompileRbpUsbAndTcp(project));
                    Reject(() => NativeLadderCompiler.CompileRbpSecureTcp(project));
                }
                var archiveProject = ProjectFile.Deserialize(ProjectFile.Serialize(project));
                var archiveTarget = BuildCenter.ActiveTarget(archiveProject)!;
                bool secureArchive = board == Esp32ProgramImage.Target;
                BuildCenter.ConfigureRbp(archiveTarget, wifi: secureArchive, reader: secureArchive);
                archiveTarget.StoreRbpProject = true;
                bool farFlash = !lite && !secureArchive;
                if (farFlash)
                {
                    // Exercise the Mega's far-flash reader, full-width offsets
                    // and multi-byte transaction IDs through a real upload.
                    var bytes = new byte[72_000];
                    new Random(46).NextBytes(bytes);
                    archiveProject.Routines[0].Rungs[0].Comment = Convert.ToBase64String(bytes);
                }
                var archived = BuildCenter.PrepareNativeBuild(archiveProject, archiveTarget);
                Check(archived.ProjectArchiveBytes > (farFlash ? ushort.MaxValue : 192) && archived.BuildId != controls.BuildId &&
                    archived.SketchSource.Contains("#define RBP_PROJECT_ARCHIVE 1"),
                    "The archived engineering build is missing project data.");
                if (host)
                {
                    var stored = CompileHost(temp, archived.SketchSource, secureArchive ? "esp32" : "serial", lite);
                    await CombinedCases.CheckUsbArchiveAsync(stored, archiveProject, archived);
                    if (secureArchive)
                    {
                        CombinedCases.CheckSecureWire(stored, archived);
                        await CombinedCases.CheckEditorsAsync(stored, archiveProject, archived);
                    }
                }
                if (board != Esp32ProgramImage.Target) continue;
                var combined = NativeLadderCompiler.CompileRbpUsbAndTcp(project);
                var network = NativeLadderCompiler.CompileRbpStandardTcp(project);
                Check(combined.RbpSerial && combined.RbpStandardTcp && !combined.RbpTls12Bench &&
                    combined.ProjectArchiveBytes == 0 && combined.ButtonSlots.Count == 1 &&
                    combined.RbpEngineeringWatches.Count == controls.RbpEngineeringWatches.Count &&
                    combined.RbpCatalogId == controls.RbpCatalogId && combined.RbpCatalogId == network.RbpCatalogId &&
                    combined.BuildId != controls.BuildId && combined.BuildId != network.BuildId,
                    "Combined firmware lost its distinct identity or USB slots.");
                if (host)
                {
                    var firmware = CompileHost(temp, combined.SketchSource, "esp32");
                    CombinedCases.CheckWire(firmware, project, combined);
                    await EditorCases.CheckControlsAsync(firmware, project, combined);
                    await CombinedCases.CheckEditorsAsync(firmware, project, combined);
                    foreach (bool allowPublicReader in new[] { false, true })
                    {
                        var secure = NativeLadderCompiler.CompileRbpSecureTcp(project, allowPublicReader);
                        var paired = CompileHost(temp, secure.SketchSource, "esp32");
                        CombinedCases.CheckSecureWire(paired, secure);
                        await CombinedCases.CheckEditorsAsync(paired, project, secure);
                    }
                }
            }
            if (host)
            {
                var traffic = TrafficProject(Esp32ProgramImage.Target);
                var bench = NativeLadderCompiler.CompileEsp32Bench(traffic);
                var tcp = NativeLadderCompiler.CompileRbpStandardTcp(traffic);
                Check(bench.MappedPins == 0 && bench.Watches.Count == 8 && bench.RbpEngineeringWatches.Count == 0 &&
                    tcp.RbpEngineeringWatches.Count == 0, "Expected only public Traffic Light values on the network.");
                Run(CompileHost(temp, bench.SketchSource, "esp32"));
                Run(CompileHost(temp, tcp.SketchSource, "esp32"));
            }
        }
        finally { temp.Delete(recursive: true); }
    }

    private static LadderProject TrafficProject(ControllerTarget board)
    {
        var project = ProjectFile.Deserialize(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "traffic.json")));
        var target = BuildCenter.AddTarget(project, "Bench", BuildSystem.NativeCode, board);
        BuildCenter.Activate(project, target.Id);
        return project;
    }

    private static LadderProject Project(ControllerTarget board)
    {
        var project = TrafficProject(board);
        project.GlobalTags.AddRange([
            new() { Name = "Offset", Type = new(Catalog.Dint), Value = new() { Scalar = "-2147483648" } },
            new() { Name = "Gain", Type = new(Catalog.Real), Value = new() { Scalar = "-1.25" } },
            new() { Name = "Readings", Type = new(Catalog.Dint, 24) }
        ]);
        var hidden = new Tag { Name = "Hidden", Type = new(Catalog.Bool) };
        project.Routines[0].PrivateTags.Add(hidden);
        var rung = new Rung();
        rung.Body.Elements.Add(new Instruction { Definition = "XIC", Operands = { ["Tag"] = new(project.GlobalTags[0].Id, []) } });
        rung.Body.Elements.Add(new Instruction { Definition = "OTE", Operands = { ["Tag"] = new(hidden.Id, []) } });
        project.Routines[0].Rungs.Add(rung);
        return project;
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Unsupported RBP selection passed compilation.");
    }

    internal static bool IsLite(ControllerTarget? board) =>
        board == BuildCenter.ArduinoNano || board == BuildCenter.ArduinoUno || board == BuildCenter.ArduinoProMini;

    private static string CompileHost(DirectoryInfo temp, string source, string driver = "serial", bool lite = false)
    {
        var executable = Path.Combine(temp.FullName, OperatingSystem.IsWindows() ? driver + ".exe" : driver);
        File.WriteAllText(Path.Combine(temp.FullName, "sketch.inc"), source);
        Run(Environment.GetEnvironmentVariable("CXX") ?? "g++", "-std=c++11", "-Wall", "-Wextra", "-Werror",
            lite ? "-DE2END=1023" : "-DE2END=4095",
            "-I", temp.FullName, "-I", AppContext.BaseDirectory, Path.Combine(AppContext.BaseDirectory, driver + ".cpp"),
            "-o", executable);
        return executable;
    }

    private static void Run(string executable, params string[] args)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException($"Could not launch {executable}.");
        process.WaitForExit();
        Check(process.ExitCode == 0, $"{executable} exited with {process.ExitCode}.");
    }
}
