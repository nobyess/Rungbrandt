using System.Security.Cryptography;
using System.Text.RegularExpressions;
using LadderEditor.Core;

internal static class ArchiveTests
{
    internal static NativeLadderBuild Run(LadderProject supplied)
    {
        var project = ProjectFile.Deserialize(ProjectFile.Serialize(supplied));
        var target = BuildCenter.ActiveTarget(project)!;
        target.DownloadPath = "COM77";
        BuildCenter.SetControllerPath(project, "local-only");
        project.Description = "Round trip the editable project.";
        project.Network = new ControllerNetworkSettings
        {
            WifiSsid = "Never archive me", ProtectedWifiPassword = "never-publish", TcpPort = 50444
        };
        target.RbpReaderPort = 50443;
        var dual = RoundTrip(project, target);
        var bytes = Extract(dual);
        var fingerprint = BuildCenter.InputFingerprint(project, target);
        project.Network = project.Network with { TcpPort = 50443 };
        Check(BuildCenter.InputFingerprint(project, target) != fingerprint, "A port conflict must invalidate the cache.");
        Reject(() => BuildCenter.PrepareNativeBuild(project, target));
        project.Network = project.Network with { TcpPort = 50445 };
        Check(BuildCenter.PrepareNativeBuild(project, target).BuildId != dual.BuildId, "Stored primary port was ignored.");
        project.Network = project.Network with { TcpPort = 50444 };
        target.RbpReaderPort++;
        Reject(() => BuildCenter.PrepareNativeBuild(project, target));
        target.RbpReaderPort++;
        Check(BuildCenter.PrepareNativeBuild(project, target).BuildId != dual.BuildId, "Stored reader port was ignored.");
        target.RbpReaderPort = 50443;

        // An unrelated local target of the same model must not acquire the
        // restored pairing or provide its own network settings to that pairing.
        var other = BuildCenter.AddTarget(project, "Another DevKitC", BuildSystem.NativeCode, target.Board);
        BuildCenter.Activate(project, other.Id);
        project.Network = new ControllerNetworkSettings { WifiSsid = "Other", TcpPort = 50001 };
        BuildCenter.ConfigureRbp(other, wifi: true, reader: false);
        Check(BuildCenter.PrepareNativeBuild(project, target).BuildId == dual.BuildId &&
            BuildCenter.InputFingerprint(project, target) == fingerprint, "Inactive archived target changed identity.");
        var before = ProjectFile.Serialize(project);
        var merged = RbpProjectArchive.Unpack(bytes, dual.BuildId, project);
        Check(merged.ActiveBuildTargetId == target.Id && merged.BuildTargets.Count == project.BuildTargets.Count &&
            merged.Network?.ProtectedWifiPassword == "never-publish" &&
            merged.BuildTargets.Single(t => t.Id == other.Id).Network?.WifiSsid == "Other" &&
            ProjectFile.Serialize(project) == before, "Local settings were mixed or recovery modified the original.");

        Reject(() => RbpProjectArchive.Unpack(bytes, new string('0', 64)));
        Reject(() => RbpProjectArchive.Unpack(bytes[..^1], dual.BuildId));
        Reject(() => RbpProjectArchive.Unpack(new byte[RbpProjectArchive.MaximumCompressedBytes + 1], dual.BuildId));
        bytes[32] ^= 1;
        Reject(() => RbpProjectArchive.Unpack(bytes, dual.BuildId));
        bytes[32] ^= 1;
        // Even a new valid checksum cannot redirect the project to a different
        // target. The reconstructed build still has to match the live device.
        bytes[4] ^= 1;
        SHA256.HashData(bytes.AsSpan(..^32), bytes.AsSpan(^32..));
        Reject(() => RbpProjectArchive.Unpack(bytes, dual.BuildId));
        bytes[4] ^= 1;
        bytes[20] = 0;
        SHA256.HashData(bytes.AsSpan(..^32), bytes.AsSpan(^32..));
        Reject(() => RbpProjectArchive.Unpack(bytes, dual.BuildId));

        BuildCenter.Activate(project, target.Id);
        target.RbpReaderPort = 0;
        RoundTrip(project, target);
        BuildCenter.ConfigureRbp(target, wifi: false, reader: false);
        RoundTrip(project, target);
        CheckEsp32Profiles(project);
        foreach (var board in new[] { BuildCenter.ArduinoMega2560, BuildCenter.Mega2560Pro,
                     BuildCenter.Mega2560ProEmbed, BuildCenter.ArduinoNano, BuildCenter.ArduinoUno, BuildCenter.ArduinoProMini })
        {
            target = BuildCenter.AddTarget(project, board.ProfileId, BuildSystem.NativeCode, board);
            BuildCenter.Activate(project, target.Id);
            RoundTrip(project, target);
        }
        var mega = project.BuildTargets.First(t => t.Board == BuildCenter.ArduinoMega2560);
        var data = new byte[18_000];
        new Random(47).NextBytes(data);
        project.Description = Convert.ToBase64String(data);
        var split = BuildCenter.PrepareNativeBuild(project, mega);
        Check(split.ProjectArchiveBytes is > 16384 and < 32768 &&
            split.SketchSource.Contains("pgm_get_far_address(plcMonitorProject1)"),
            "An archived Mega must reserve near flash for its tag directory and lookup tables.");
        Console.WriteLine("PASS RBP project archive opt-in, monitor recovery, local settings, integrity and build verification");
        return dual;
    }

    // Use the same ladder and catalog across the whole family. Changing the
    // board must still invalidate a cached build, even on the same processor.
    private static void CheckEsp32Profiles(LadderProject project)
    {
        var builds = new HashSet<string>();
        var fingerprints = new HashSet<string>();
        foreach (var board in BoardProfiles.All.Where(p => p.Esp32 is not null))
        {
            var target = BuildCenter.AddTarget(project, board.Id, BuildSystem.NativeCode, board.Target);
            BuildCenter.Activate(project, target.Id);
            project.Network = new() { TcpPort = BuildCenter.DefaultSecurePort };
            var native = BuildCenter.PrepareNativeBuild(project, target);
            Check(native.RbpSerial && !native.RbpStandardTcp && !native.RbpSecureTcp,
                $"A new target must default to RBP over USB on {board.Id}.");
            if (board.Target != Esp32ProgramImage.Target)
                Reject(() => NativeLadderCompiler.CompileEsp32Bench(project));

            var reader = NativeLadderCompiler.CompileRbpStandardTcp(project);
            Check(reader.RbpStandardTcp && !reader.RbpSecureTcp && !reader.RbpSerial &&
                reader.RbpEngineeringWatches.Count == 0 && builds.Add(reader.BuildId),
                $"Standard TCP exposed controls or reused another build on {board.Id}.");
            BuildCenter.ConfigureRbp(target, wifi: true, reader: false);
            Verify(secure: true, standard: false);
            BuildCenter.ConfigureRbp(target, wifi: true, reader: true);
            Verify(secure: true, standard: true);
            BuildCenter.ConfigureRbp(target, wifi: false, reader: false);
            Verify(secure: false, standard: false);

            void Verify(bool secure, bool standard)
            {
                var build = RoundTrip(project, target);
                Check(build.RbpSerial && build.RbpSecureTcp == secure && build.RbpStandardTcp == standard &&
                    build.RbpCatalogId == reader.RbpCatalogId && build.RbpEngineeringWatches.Count > 0 &&
                    build.SketchSource.Contains("#define RBP_USB_NVS 1") && builds.Add(build.BuildId) &&
                    fingerprints.Add(BuildCenter.InputFingerprint(project, target)),
                    $"RBP editor selection, catalog or build identity failed on {board.Id}.");
            }
        }
        Console.WriteLine($"PASS {builds.Count} ESP32 monitor configurations with separate board and build identities");
    }

    private static NativeLadderBuild RoundTrip(LadderProject project, ProjectBuildTarget target)
    {
        target.StoreRbpProject = false;
        var saved = ProjectFile.Deserialize(ProjectFile.Serialize(project));
        var previous = BuildCenter.ActiveTarget(saved)!;
        var plain = BuildCenter.PrepareNativeBuild(saved, previous);
        var plainFingerprint = BuildCenter.InputFingerprint(saved, previous);
        Check(BuildCenter.SupportsRbpProjectUpload(previous) && !BuildCenter.UsesNativeProject(previous) &&
            plain.ProjectArchiveBytes == 0 && !plain.SketchSource.Contains("#define RBP_PROJECT_ARCHIVE 1"),
            "Project upload must be opt-in.");

        target.StoreRbpProject = true;
        var stored = BuildCenter.PrepareNativeBuild(project, target);
        var fingerprint = BuildCenter.InputFingerprint(project, target);
        Check(BuildCenter.UsesNativeProject(target) && stored.BuildId != plain.BuildId && plainFingerprint != fingerprint &&
            stored.SketchSource.Contains("#define RBP_PROJECT_ARCHIVE 1") && stored.ProgramSignature == plain.ProgramSignature &&
            stored.RbpCatalogId == plain.RbpCatalogId, "Opt-in must affect only the firmware and the archived project.");
        var bytes = Extract(stored);
        var (recovered, verified) = RbpProjectArchive.UnpackAndVerify(bytes, stored.BuildId, LadderProject.Create());
        var active = BuildCenter.ActiveTarget(recovered)!;
        Check(recovered.BuildTargets.Count == 1 && active.Id == target.Id && active.Board == target.Board &&
            active.RbpSecureTcp == target.RbpSecureTcp && active.RbpReaderPort == target.RbpReaderPort &&
            recovered.Description == project.Description && verified.SketchSource == stored.SketchSource &&
            BuildCenter.InputFingerprint(recovered, active) == fingerprint,
            "Archive recovery failed to reproduce the stored controller and build.");
        Check(active.DownloadPath is null && recovered.ControllerPath is null &&
            (BuildCenter.UsesRbpSecureTcp(active)
                ? recovered.Network == new ControllerNetworkSettings { TcpPort = project.Network!.TcpPort }
                : recovered.Network is null), "The archive retained local settings or lost the TCP port.");
        recovered.Revision = Guid.NewGuid();
        var again = ProjectFile.Deserialize(ProjectFile.Serialize(recovered));
        Check(BuildCenter.PrepareNativeBuild(again, BuildCenter.ActiveTarget(again)!).BuildId == stored.BuildId,
            "Saving a recovered project changed the build ID.");
        return stored;
    }

    private static byte[] Extract(NativeLadderBuild build)
    {
        const string prefix = "static const uint8_t plcMonitorProject[] PROGMEM = {";
        int start = build.SketchSource.IndexOf(prefix, StringComparison.Ordinal);
        int end = build.SketchSource.IndexOf("};", start, StringComparison.Ordinal);
        var bytes = Regex.Matches(build.SketchSource[start..end], "0x([0-9a-f]{2})")
            .Select(match => Convert.ToByte(match.Groups[1].Value, 16)).ToArray();
        Check(bytes.Length == build.ProjectArchiveBytes, "The firmware size and archive length disagree.");
        return bytes;
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("An invalid RBP archive or build was accepted.");
    }
}
