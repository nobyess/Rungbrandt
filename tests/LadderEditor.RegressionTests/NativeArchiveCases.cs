using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class NativeArchiveCases
{
    internal static void LiteFlash()
    {
        var project = LadderProject.Create();
        var target = BuildCenter.AddTarget(project, "Nano", BuildSystem.NativeCode, BuildCenter.ArduinoNano);
        BuildCenter.Activate(project, target.Id);
        var routine = project.Routines[0];
        Fixtures.AddTag(project, "Lamp", Catalog.Bool);
        routine.Rungs[0].Body.Elements.Add(Fixtures.WithOperands(project, routine, "OTE", "Lamp"));
        var bytes = new byte[33_000];
        new Random(48).NextBytes(bytes);
        target.StoreRbpProject = true;
        routine.Rungs[0].Comment = Convert.ToBase64String(bytes, 0, 17_000);
        var build = BuildCenter.PrepareNativeBuild(project, target);
        Check(build.ProjectArchiveBytes > 16 * 1024 && !build.SketchSource.Contains("pgm_read_byte_far(") &&
            build.SketchSource.Contains("pgm_read_byte(plcMonitorProject + offset)"),
            "The 328P must use near flash even when the archive exceeds the Mega's chunk size.");
        routine.Rungs[0].Comment = Convert.ToBase64String(bytes);
        Reject(() => BuildCenter.PrepareNativeBuild(project, target), "Store Project In Download");
        Check(target.StoreRbpProject, "An oversized archive must not silently disable storage.");
        target.StoreRbpProject = false;
        Check(BuildCenter.PrepareNativeBuild(project, target).ProjectArchiveBytes == 0,
            "Clearing project storage must allow the same ladder to build without the oversized archive.");
    }

    internal static void MegaFlash()
    {
        var project = LadderProject.Create();
        var target = BuildCenter.AddTarget(project, "Mega", BuildSystem.NativeCode, BuildCenter.Mega2560Pro);
        BuildCenter.Activate(project, target.Id);
        target.StoreRbpProject = true;
        var routine = project.Routines[0];
        Fixtures.AddTag(project, "Lamp", Catalog.Bool);
        routine.Rungs[0].Body.Elements.Add(Fixtures.WithOperands(project, routine, "OTE", "Lamp"));
        var bytes = new byte[80000];
        new Random(44).NextBytes(bytes);
        routine.Rungs[0].Comment = Convert.ToBase64String(bytes);
        var build = BuildCenter.PrepareNativeBuild(project, target);
        Check(build.ProjectArchiveBytes > ushort.MaxValue && build.SketchSource.Contains("pgm_read_byte_far(") &&
            build.SketchSource.Contains("pgm_get_far_address(plcMonitorProject4)"),
            "Mega project data must survive crossing the 64 KiB near-pointer boundary.");
        var oversized = new byte[260_000];
        new Random(45).NextBytes(oversized);
        routine.Rungs[0].Comment = Convert.ToBase64String(oversized);
        Reject(() => BuildCenter.PrepareNativeBuild(project, target), "program flash");
    }

    internal static void RoundTrip()
    {
        foreach (var board in BoardProfiles.All.Where(p => NativeLadderCompiler.SupportsTarget(p.Target)).Select(p => p.Target))
        {
            var project = LadderProject.Create();
            var target = BuildCenter.AddTarget(project, "Native target", BuildSystem.NativeCode, board);
            BuildCenter.Activate(project, target.Id);
            BuildCenter.SetControllerPath(project, "COM3");
            project.Network = new() { WifiSsid = "Local network" };
            project.Description = "Project description";
            var routine = project.Routines[0];
            routine.Rungs[0].Comment = "A useful rung comment.";
            Fixtures.AddTag(project, "Output", Catalog.Bool);
            routine.Rungs[0].Body.Elements.Add(Fixtures.WithOperands(project, routine, "OTE", "Output"));
            Fixtures.AddTag(project, "Batch", Catalog.SequencerId);
            var sequence = Fixtures.WithOperands(project, routine, Sequencer.Name, "Batch");
            sequence.Sequencer = new(7, true);
            routine.Rungs.Add(new() { Body = new() { Elements = [sequence] } });
            Check(BuildCenter.UsesRbpSerial(target) && !BuildCenter.UsesRbpSecureTcp(target), "New boards must default to RBP USB.");
            target.ArduinoOldBootloader = board == BuildCenter.ArduinoNano;
            var plain = BuildCenter.PrepareNativeBuild(project, target);
            var plainFingerprint = BuildCenter.InputFingerprint(project, target);
            Check(plain.ProjectArchiveBytes == 0 && !plain.SketchSource.Contains("plcMonitorProject[]", StringComparison.Ordinal),
                "Native builds should omit the archive and its storage by default.");
            sequence.Sequencer = new(7, false);
            Check(BuildCenter.InputFingerprint(project, target) != plainFingerprint,
                "A SEQ loop setting change must invalidate the native build.");
            sequence.Sequencer = new(7, true);

            target.DownloadPath = "COM7";
            var other = project.BuildTargets.Single(item => item.Id != target.Id);
            BuildCenter.Activate(project, other.Id);
            Check(other.DownloadPath is null, "An older or new target should have no download port until it is entered.");
            BuildCenter.Activate(project, target.Id);
            Check(project.ControllerPath == "COM3" && target.DownloadPath == "COM7" &&
                BuildCenter.InputFingerprint(project, target) == plainFingerprint,
                "Changing the download port must preserve the monitor endpoint, target projection, and build fingerprint.");

            target.StoreRbpProject = true;
            var stored = BuildCenter.PrepareNativeBuild(project, target);
            Check(BuildCenter.SupportsRbpProjectUpload(target) && BuildCenter.UsesNativeProject(target) &&
                stored.BuildId != plain.BuildId && stored.ProgramSignature == plain.ProgramSignature &&
                BuildCenter.InputFingerprint(project, target) != plainFingerprint,
                "Enabling archive storage should invalidate the build without changing its ladder signature.");
            var saved = ProjectFile.Deserialize(ProjectFile.Serialize(project));
            Check(BuildCenter.ActiveTarget(saved) is { DownloadPath: "COM7" } savedTarget &&
                BuildCenter.UsesNativeProject(savedTarget) && saved.ControllerPath == "COM3",
                "Archive storage and the independent native download port should round-trip with the project.");
            target.StoreRbpProject = false;
            Check(BuildCenter.PrepareNativeBuild(project, target).SketchSource == plain.SketchSource &&
                BuildCenter.InputFingerprint(project, target) == plainFingerprint,
                "Clearing project storage must reproduce the original firmware without the archive reader.");

            const string declaration = "static const uint8_t plcMonitorProject[] PROGMEM = {";
            var start = stored.SketchSource.IndexOf(declaration, StringComparison.Ordinal);
            Check(start >= 0, "Archive bytes must be stored in program flash.");
            var end = stored.SketchSource.IndexOf("};", start, StringComparison.Ordinal);
            var archive = Regex.Matches(stored.SketchSource[start..end], "0x([0-9a-f]{2})")
                .Select(match => Convert.ToByte(match.Groups[1].Value, 16)).ToArray();
            Check(archive.Length == stored.ProjectArchiveBytes, "The reported archive size must match the embedded bytes.");

            var (recovered, rebuilt) = RbpProjectArchive.UnpackAndVerify(archive, stored.BuildId);
            Check(recovered.Routines[0].Rungs[1].Body.Elements is [Instruction { Sequencer: { Length: 7, Loop: true } }],
                "The archive must retain the SEQ length and loop settings.");
            Check(recovered.Target == board && recovered.Description == project.Description &&
                recovered.Routines[0].Rungs[0].Comment == project.Routines[0].Rungs[0].Comment,
                "The archive should preserve the target and editable project.");
            Check(recovered.BuildTargets.Count == 1 && recovered.ControllerPath is null && recovered.Network is null &&
                BuildCenter.ActiveTarget(recovered) is { System: BuildSystem.NativeCode, DownloadPath: null } restored &&
                restored.Id == target.Id && restored.Board == board && restored.StoreRbpProject &&
                restored.ArduinoOldBootloader == target.ArduinoOldBootloader &&
                BuildCenter.UsesRbpSerial(restored) && !BuildCenter.UsesRbpSecureTcp(restored),
                "Recovery without a local project should restore the archived target and omit local paths and network settings.");
            Check(rebuilt.BuildId == stored.BuildId, "The recovered target must reproduce the flashed build ID.");

            if (board == BuildCenter.ArduinoNano)
            {
                // Recovery must follow the flashed selection even when the local Nano setting has changed.
                var local = BuildCenter.ActiveTarget(saved)!;
                var oldFingerprint = BuildCenter.InputFingerprint(saved, local);
                local.ArduinoOldBootloader = false;
                Check(BuildCenter.InputFingerprint(saved, local) != oldFingerprint &&
                    BuildCenter.PrepareNativeBuild(saved, local).BuildId != stored.BuildId,
                    "A change to the stored Nano bootloader must invalidate the archive and its build ID.");
            }
            var merged = RbpProjectArchive.Unpack(archive, stored.BuildId, saved);
            Check(BuildCenter.ActiveTarget(merged) is { DownloadPath: "COM7" } mergedTarget &&
                merged.ControllerPath == "COM3" && mergedTarget.ArduinoOldBootloader == target.ArduinoOldBootloader,
                "A same-project upload must restore the bootloader and preserve the local monitor and download ports.");
            Reject(() => RbpProjectArchive.Unpack(archive[..4], stored.BuildId), "invalid RBP project archive");
            Reject(() => RbpProjectArchive.Unpack(archive, plain.BuildId), "does not match");
            archive[^1] ^= 0x80;
            Reject(() => RbpProjectArchive.Unpack(archive, stored.BuildId), "checksum");
            // The RPA1 payload flags must match the USB profile even if its
            // digest is recomputed. Inspect the wire format independently.
            Check(archive[29] == (target.ArduinoOldBootloader ? 2 : 0), "Unexpected RPA1 USB bootloader flag.");
            archive[29] ^= 2;
            SHA256.HashData(archive.AsSpan(..^32), archive.AsSpan(^32..));
            Reject(() => RbpProjectArchive.Unpack(archive, stored.BuildId),
                board == BuildCenter.ArduinoNano ? "does not match" : "incompatible with the board");
            foreach (byte flags in new byte[] { 1, 3, 0x80 })
            {
                archive[29] = flags;
                SHA256.HashData(archive.AsSpan(..^32), archive.AsSpan(^32..));
                Reject(() => RbpProjectArchive.Unpack(archive, stored.BuildId), "invalid RBP project payload");
            }
            // A well-formed port must not re-enable the retired unpaired profile.
            archive[20] = 2;
            BinaryPrimitives.WriteUInt16BigEndian(archive.AsSpan(21), BuildCenter.DefaultReaderPort);
            archive[29] = 1;
            SHA256.HashData(archive.AsSpan(..^32), archive.AsSpan(^32..));
            Reject(() => RbpProjectArchive.Unpack(archive, stored.BuildId), "invalid stored RBP target");
        }
    }
}
