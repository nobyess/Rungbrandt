using System.Text.RegularExpressions;
using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class NativeArchiveCases
{
    internal static void MegaFlash()
    {
        var project = LadderProject.Create();
        var target = BuildCenter.AddTarget(project, "Mega", BuildSystem.NativeCode, BuildCenter.Mega2560Pro);
        BuildCenter.Activate(project, target.Id);
        target.StoreNativeProject = true;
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
        var uno = BuildCenter.AddTarget(project, "Uno", BuildSystem.NativeCode, BuildCenter.ArduinoUno);
        uno.StoreNativeProject = true;
        Reject(() => BuildCenter.PrepareNativeBuild(project, uno), "program flash");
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
            target.DisableNativeWifi = NativeLadderCompiler.SupportsWifi(board);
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

            target.StoreNativeProject = true;
            var stored = BuildCenter.PrepareNativeBuild(project, target);
            Check(stored.BuildId != plain.BuildId && stored.ProgramSignature == plain.ProgramSignature &&
                BuildCenter.InputFingerprint(project, target) != plainFingerprint,
                "Enabling archive storage should invalidate the build without changing its ladder signature.");
            var saved = ProjectFile.Deserialize(ProjectFile.Serialize(project));
            Check(BuildCenter.ActiveTarget(saved) is { DownloadPath: "COM7" } savedTarget &&
                BuildCenter.UsesNativeProject(savedTarget) && saved.ControllerPath == "COM3",
                "Archive storage and the independent native download port should round-trip with the project.");

            const string declaration = "static const uint8_t plcMonitorProject[] PROGMEM = {";
            var start = stored.SketchSource.IndexOf(declaration, StringComparison.Ordinal);
            Check(start >= 0, "Archive bytes must be stored in program flash.");
            var end = stored.SketchSource.IndexOf("};", start, StringComparison.Ordinal);
            var archive = Regex.Matches(stored.SketchSource[start..end], "0x([0-9a-f]{2})")
                .Select(match => Convert.ToByte(match.Groups[1].Value, 16)).ToArray();
            Check(archive.Length == stored.ProjectArchiveBytes, "The reported archive size must match the embedded bytes.");

            var recovered = NativeProjectArchive.Unpack(archive);
            Check(recovered.Project.Routines[0].Rungs[1].Body.Elements is [Instruction { Sequencer: { Length: 7, Loop: true } }],
                "The archive must retain the SEQ length and loop settings.");
            Check(recovered.Project.Target == board && !recovered.WifiEnabled &&
                recovered.ArduinoOldBootloader == target.ArduinoOldBootloader &&
                recovered.Project.Description == project.Description &&
                recovered.Project.Routines[0].Rungs[0].Comment == project.Routines[0].Rungs[0].Comment,
                "The archive should preserve the target settings and editable project.");
            Check(recovered.Project.BuildTargets.Count == 0 && recovered.Project.ControllerPath is null &&
                recovered.Project.Network is null, "The archive must omit paths, network settings, and editor target details.");

            var sameProjectUpload = ProjectFile.Deserialize(ProjectFile.Serialize(recovered.Project));
            BuildCenter.PreserveEditorTargets(saved, sameProjectUpload, BuildSystem.NativeCode);
            Check(BuildCenter.ActiveTarget(sameProjectUpload) is { DownloadPath: "COM7" },
                "Uploading a same-project archive should preserve the editor's independent native download port.");

            BuildCenter.PreserveEditorTargets(LadderProject.Create(), recovered.Project, BuildSystem.NativeCode);
            var recoveredTarget = BuildCenter.ActiveTarget(recovered.Project)!;
            Check(recoveredTarget is { System: BuildSystem.NativeCode, DownloadPath: null } && recoveredTarget.Board == board,
                "Opening an archive without its original editor project should create the correct native target.");
            recoveredTarget.StoreNativeProject = true;
            recoveredTarget.DisableNativeWifi = !recovered.WifiEnabled;
            recoveredTarget.ArduinoOldBootloader = recovered.ArduinoOldBootloader;
            Check(BuildCenter.PrepareNativeBuild(recovered.Project, recoveredTarget).BuildId == stored.BuildId,
                "The recovered target must reproduce the flashed build ID.");

            Reject(() => NativeProjectArchive.Unpack(archive[..4]), "invalid native project archive");
            archive[4] |= 0x80;
            Reject(() => NativeProjectArchive.Unpack(archive), "unsupported options");
        }
    }
}
