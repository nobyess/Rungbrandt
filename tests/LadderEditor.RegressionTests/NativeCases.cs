using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class NativeCases
{
    internal static void CompileNano()
    {
        var project = LadderProject.Create();
        project.Arithmetic = ArithmeticVersion.Legacy;
        var target = BuildCenter.AddTarget(project, "Nano", BuildSystem.NativeCode, BuildCenter.ArduinoNano);
        BuildCenter.Activate(project, target.Id);
        var input = Fixtures.AddTag(project, "Request", Catalog.Bool, io: IoDirection.Input);
        var output = Fixtures.AddTag(project, "Fan", Catalog.Bool, io: IoDirection.Output);
        Fixtures.Assign(project, input, 2, IoPinFunction.DigitalInput);
        Fixtures.Assign(project, output, 13, IoPinFunction.DigitalOutput);
        BuildCenter.SynchronizeActiveTarget(project);

        var routine = project.Routines.Single();
        var timer = new Tag { Name = "Proof", Type = new(Catalog.TimerId) };
        timer.Value.AtPath([new MemberStep(Catalog.TimerPresetId)], create: true)!.Scalar = "500";
        routine.PrivateTags.Add(timer);
        routine.Rungs[0].Body.Elements.AddRange([
            Fixtures.WithOperands(project, routine, "XIC", "Input.Request"),
            new Branch
            {
                Paths =
                [
                    new LadderPath { Elements = [Fixtures.WithOperands(project, routine, "OTE", "Output.Fan")] },
                    new LadderPath { Elements = [Fixtures.WithOperands(project, routine, "TON", "Proof")] }
                ]
            }
        ]);

        Check(BuildCenter.BuildRestriction(target.System, target.Board) is null, "The Nano Native Code target should be available.");
        var build = BuildCenter.PrepareNativeBuild(project, target);
        var identity = $"LadderEditor.NativeArduino/rbp-serial-lite-v3/3/3/{ProjectFile.BuildInputFingerprint(project)}";
        Check(build.RbpSerial && build.BuildId == Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity))),
            "The default build must preserve the Nano RBP Lite USB firmware identity.");
        Check(build.Rungs == 1 && build.Instructions == 3 && build.MappedPins == 2, "Expected metrics for the generated project.");
        Check(build.Watches.Select(w => w.Name).SequenceEqual(["Input.Request", "Output.Fan"]) &&
            build.RbpEngineeringWatches.Count == 9 &&
            build.RbpEngineeringWatches.Any(watch => watch.RoutineId == routine.Id && watch.Name == "Main.Proof.ACC"),
            "The private timer must only appear in the engineering map.");
        Check(build.Watches.Concat(build.RbpEngineeringWatches).Select(w => w.Id).Distinct().Count() == 11,
            "Public and engineering slots must be unique.");
        var system = build.RbpEngineeringWatches.Where(watch => watch.Binding.TagId == Catalog.SystemTag.Id).OrderBy(watch => watch.Id).ToArray();
        Check(system.Select(watch => watch.Name).SequenceEqual(
                ["System.FirstScan", "System.Timers.OneSecond", "System.Timers.OneMinute", "System.ScanTime"]) &&
            system.All(watch => watch.Id >= 7 && watch.RoutineId == Guid.Empty && TagReferences.ValueWriteError(watch.Binding) is not null),
            "Native builds must append all read-only System watches after existing slots even when unused in ladder.");
        Check(build.ButtonSlots.Count == 0 && !build.SketchSource.Contains("#define RBP_BUTTON_LEASE 1") &&
            !build.SketchSource.Contains("static uint8_t plcSetButtonLease") &&
            !build.SketchSource.Contains("plcTransferShiftWord"),
            "Builds without BTN or SRO should omit their drivers and state.");

        var fingerprint = BuildCenter.InputFingerprint(project, target);
        project.Description = "Demonstrates the Nano timer.";
        target.ArduinoOldBootloader = true;
        var saved = ProjectFile.Deserialize(ProjectFile.Serialize(project));
        Check(BuildCenter.ActiveTarget(saved)?.ArduinoOldBootloader == true, "The flash bootloader option should round trip.");
        var copy = BuildCenter.PrepareNativeBuild(saved, BuildCenter.ActiveTarget(saved)!);
        Check(copy.BuildId == build.BuildId && copy.SketchSource == build.SketchSource &&
            BuildCenter.InputFingerprint(project, target) == fingerprint,
            "A description edit and bootloader choice should preserve the native build fingerprint, monitor identity, and generated sketch.");
        timer.Value.AtPath([new MemberStep(Catalog.TimerPresetId)])!.Scalar = "1000";
        var changed = BuildCenter.PrepareNativeBuild(project, target);
        Check(changed.BuildId != build.BuildId && changed.ProgramSignature == build.ProgramSignature,
            "A new initial value must change the next build without invalidating the running program's watch bindings.");
        Check(build.SketchSource.Contains("= INT32_C(500); // Main.Proof.PRE") &&
            changed.SketchSource.Contains("= INT32_C(1000); // Main.Proof.PRE") &&
            changed.Rungs == build.Rungs && changed.Instructions == build.Instructions,
            "A private timer preset should initialize at boot without an archive or extra ladder instructions.");

        Fixtures.AddTag(project, "Counter", Catalog.Dint);
        Fixtures.AddTag(project, "Result", Catalog.Dint);
        Fixtures.AddTag(project, "Push", Catalog.Bool);
        var button = Fixtures.WithOperands(project, routine, "BTN", "Push");
        var numeric = new Rung();
        numeric.Body.Elements.Add(Fixtures.WithOperands(project, routine, "MOV", "12.75", "Counter"));
        routine.Rungs.Add(numeric);
        foreach (var name in new[] { "ADD", "SUB", "MUL", "DIV" })
        {
            var operand = name == "MUL" ? "0.5" : "2";
            routine.Rungs.Add(new() { Body = new() { Elements = [Fixtures.WithOperands(project, routine, name, "Counter", operand, "Result")] } });
        }
        foreach (var name in new[] { "EQU", "NEQ", "GRT", "LES", "GEQ", "LEQ" })
            routine.Rungs.Add(new() { Body = new() { Elements = [Fixtures.WithOperands(project, routine, name, "Result", "2.5")] } });
        routine.Rungs.Add(new() { Body = new() { Elements = [button] } });

        var signals = new[] { "SerialData", "Clock", "Latch", "Enable" };
        for (var i = 0; i < signals.Length; i++)
            Fixtures.Assign(project, Fixtures.AddTag(project, signals[i], Catalog.Bool, io: IoDirection.Output),
                i + 4, IoPinFunction.DigitalOutput);
        var shift = Fixtures.WithOperands(project, routine, "SRO", "Counter", "8", "Output.SerialData", "Output.Clock", "Output.Latch", "Output.Enable");
        routine.Rungs.Add(new() { Body = new() { Elements = [shift] } });
        BuildCenter.SynchronizeActiveTarget(project);

        var full = BuildCenter.PrepareNativeBuild(project, target);
        Check(full.Instructions == 16 && full.MappedPins == 6 &&
            full.ButtonSlots[button.Id] == full.Watches.Single(watch => watch.Name == "Global.Push").Id,
            "The complete native instruction set should build with the correct BTN slot and SRO pin count.");
        Check(full.SketchSource.Contains("#define RBP_BUTTON_LEASE 1") &&
            full.SketchSource.Contains("static uint8_t plcSetButtonLease") && full.SketchSource.Contains("plcTransferShiftWord"),
            "A build with BTN and SRO should include both drivers.");
        project.IoBindings.RemoveAll(binding => binding.Pin == 5);
        BuildCenter.SynchronizeActiveTarget(project);
        Reject(() => BuildCenter.PrepareNativeBuild(project, target), "SRO Clock");
    }

    internal static void CompileEsp32()
    {
        var project = NumericCases.CreateProject();
        var native = BuildCenter.AddTarget(project, "ESP32 native", BuildSystem.NativeCode, Esp32ProgramImage.Target);
        var vm = BuildCenter.AddTarget(project, "ESP32 VM", BuildSystem.NativeCode, Esp32ProgramImage.Target);
        vm.System = BuildSystem.VmLimited; // Retain a saved VM target to exercise legacy image compatibility.
        var nano = BuildCenter.AddTarget(project, "Nano", BuildSystem.NativeCode, BuildCenter.ArduinoNano);
        var input = Fixtures.AddTag(project, "Request", Catalog.Bool, io: IoDirection.Input);
        var output = Fixtures.AddTag(project, "Lamp", Catalog.Bool, io: IoDirection.Output);
        var routine = project.Routines.Single();
        var timer = new Tag { Name = "Delay", Type = new(Catalog.TimerId) };
        timer.Value.AtPath([new MemberStep(Catalog.TimerPresetId)], create: true)!.Scalar = "300";
        routine.PrivateTags.Add(timer);
        routine.Rungs.Add(new() { Body = new() { Elements = [Fixtures.WithOperands(project, routine, "XIC", "Input.Request"),
            Fixtures.WithOperands(project, routine, "TON", "Delay")] } });
        routine.Rungs.Add(new() { Body = new() { Elements = [Fixtures.WithOperands(project, routine, "XIC", "Delay.DN"),
            Fixtures.WithOperands(project, routine, "OTE", "Output.Lamp")] } });

        BuildCenter.Activate(project, native.Id);
        var nativeInput = BoardProfiles.Find(Esp32ProgramImage.Target)!.Pins.Single(pin => pin.Number == 32);
        IoConfiguration.Assign(project, nativeInput, IoPinFunction.DigitalInput, input,
            IoConfiguration.Defaults(nativeInput, IoPinFunction.DigitalInput) with { Pull = IoPull.Down });
        Fixtures.Assign(project, output, 18, IoPinFunction.DigitalOutput);
        BuildCenter.Activate(project, vm.Id);
        Fixtures.Assign(project, input, 36, IoPinFunction.DigitalInput);
        Fixtures.Assign(project, output, 23, IoPinFunction.DigitalOutput);
        BuildCenter.Activate(project, nano.Id);
        Fixtures.Assign(project, input, 2, IoPinFunction.DigitalInput);
        Fixtures.Assign(project, output, 13, IoPinFunction.DigitalOutput);
        BuildCenter.SynchronizeActiveTarget(project);

        Check(BuildCenter.BuildRestriction(native.System, native.Board) is null && BuildCenter.BuildRestriction(vm.System, vm.Board) is not null,
            "ESP32-DevKitC-32 should offer Native Code while retaining saved VM targets.");
        Check(BuildCenter.BuildRestriction(BuildSystem.NativeCode, new("esp32-c3-devkitm-1", 1)) is null &&
            BuildCenter.BuildRestriction(BuildSystem.NativeCode, new("esp32-c3-devkitm-1", 2)) is not null &&
            !NativeLadderCompiler.SupportsWifi(new("esp32-c6", 1)),
            "Saved DevKitM-1 targets support Native Code. Unknown ESP32 boards and revisions stay blocked.");

        var before = ProjectFile.Serialize(project);
        var nativeBuild = BuildCenter.PrepareNativeBuild(project, native);
        var legacyProject = ProjectFile.Deserialize(before);
        BuildCenter.Activate(legacyProject, vm.Id);
        var vmBuild = BuildCenter.PrepareEsp32Download(legacyProject, Esp32ProgramImage.MaximumSize,
            Esp32ProgramImage.CurrentBytecodeVersion, includeProject: true);
        var nanoBuild = BuildCenter.PrepareNativeBuild(project, nano);
        Check(ProjectFile.Serialize(project) == before && project.ActiveBuildTargetId == nano.Id,
            "Building the inactive ESP32 targets must not modify the active Nano projection.");
        Check(nativeBuild.BuildId != nanoBuild.BuildId && nativeBuild.ProgramSignature != nanoBuild.ProgramSignature,
            "The native targets must identify the board-specific builds independently.");
        Check(nativeBuild.Watches.Count == nanoBuild.Watches.Count &&
            nativeBuild.RbpEngineeringWatches.Count == nanoBuild.RbpEngineeringWatches.Count &&
            nativeBuild.Watches.Concat(nativeBuild.RbpEngineeringWatches)
                .Zip(nanoBuild.Watches.Concat(nanoBuild.RbpEngineeringWatches)).All(pair =>
            pair.First.Id == pair.Second.Id && pair.First.RoutineId == pair.Second.RoutineId && pair.First.Name == pair.Second.Name &&
            pair.First.Type.Id == pair.Second.Type.Id && pair.First.Binding.TagId == pair.Second.Binding.TagId &&
            pair.First.Binding.Steps.SequenceEqual(pair.Second.Binding.Steps)) &&
            nativeBuild.RbpEngineeringWatches.Any(watch => watch.Name == "Main.Delay.ACC" && watch.Type.Id == Catalog.Dint),
            "Both native profiles must expose the same typed ladder watches, including private timer members.");
        Check(nativeBuild.SketchSource.Contains("pinMode(32, INPUT_PULLDOWN);") &&
            nativeBuild.SketchSource.Contains("pinMode(18, OUTPUT);") &&
            nanoBuild.SketchSource.Contains("pinMode(13, OUTPUT);"),
            "Each generated native program must use its target's pin mapping and capabilities.");
        Check(nativeBuild.SketchSource.Contains("plcStoreRoundedDint") && nanoBuild.SketchSource.Contains("plcStoreRoundedDint"),
            "Both native profiles must include nearest-even arithmetic in the generated scan.");
        Check(vmBuild.Payload.AsSpan(0, 4).SequenceEqual("PLCP"u8) && vmBuild.MappedPins == 2 && vmBuild.MaximumScalarSlots.HasValue,
            "Legacy ESP32 firmware tools must still generate and measure the existing image format.");

        var reopened = ProjectFile.Deserialize(before);
        var savedNative = reopened.BuildTargets.Single(target => target.Id == native.Id);
        var savedVm = reopened.BuildTargets.Single(target => target.Id == vm.Id);
        Check(reopened.Arithmetic == ArithmeticVersion.NearestEven && savedNative.System == BuildSystem.NativeCode &&
            savedVm.System == BuildSystem.VmLimited && savedNative.IoBindings.Single(binding => binding.GlobalTagId == input.Id).Pin == 32 &&
            savedVm.IoBindings.Single(binding => binding.GlobalTagId == input.Id).Pin == 36,
            "Saved projects must preserve the distinct ESP32 build targets, pin mappings, and shared arithmetic policy.");
        Check(BuildCenter.PrepareNativeBuild(reopened, savedNative).BuildId == nativeBuild.BuildId,
            "Reopening a saved ESP32 target must preserve its native build identity.");

        CheckNativeWifi(reopened, savedNative, savedVm, nativeBuild);

        var vmImageLength = BinaryPrimitives.ReadInt32LittleEndian(vmBuild.Payload.AsSpan(4));
        var vmDocument = Esp32ProjectArchive.UnpackProject(vmBuild.Payload[(8 + vmImageLength)..]);
        BuildCenter.Activate(reopened, native.Id);
        BuildCenter.ConfigureRbp(savedNative, wifi: true, reader: true);
        var uploaded = ProjectFile.Deserialize(vmDocument);
        BuildCenter.PreserveEditorTargets(reopened, uploaded, BuildSystem.VmLimited);
        var uploadedNative = uploaded.BuildTargets.Single(target => target.Id == native.Id);
        Check(uploaded.ActiveBuildTargetId == vm.Id && BuildCenter.UsesRbpSecureTcp(uploadedNative) &&
            BuildCenter.UsesRbpStandardTcp(uploadedNative) &&
            uploadedNative.IoBindings.Single(binding => binding.GlobalTagId == input.Id).Pin == 32,
            "Uploading the VM image must preserve the native target's pin mappings and Wi-Fi setting.");
        BuildCenter.RemoveTarget(reopened, vm.Id);
        uploaded = ProjectFile.Deserialize(vmDocument);
        BuildCenter.PreserveEditorTargets(reopened, uploaded, BuildSystem.VmLimited);
        Check(BuildCenter.ActiveTarget(uploaded) is { System: BuildSystem.VmLimited } uploadedVm && uploadedVm.Id != native.Id &&
            uploadedVm.Board == Esp32ProgramImage.Target && uploadedVm.IoBindings.Single(binding => binding.GlobalTagId == input.Id).Pin == 36,
            "Uploading the VM image must create a VM target when that ESP32 board only has a native target.");

        project.GlobalTags.Add(new() { Name = "Samples", Type = new(Catalog.Dint, 600) });
        Check(BuildCenter.PrepareNativeBuild(project, native).Watches.Count == nativeBuild.Watches.Count + 600,
            "ESP32 Native Code must allocate larger tag arrays without applying the Nano 2 KiB limit.");
        Reject(() => BuildCenter.PrepareNativeBuild(project, nano), "Arduino Nano's 2 KiB SRAM");
    }

    private static void CheckNativeWifi(LadderProject project, ProjectBuildTarget target, ProjectBuildTarget vm, NativeLadderBuild usbBuild)
    {
        var nano = BuildCenter.ActiveTarget(project)!;
        Check(BuildCenter.SupportsNativeWifi(target) && !BuildCenter.UsesRbpSecureTcp(target) &&
            !BuildCenter.SupportsNativeWifi(vm) && !BuildCenter.SupportsNativeWifi(nano) && !BuildCenter.UsesRbpSecureTcp(null),
            "Only the ESP32 Native Code profile should support Wi-Fi and it must remain off by default.");
        Check(usbBuild.RbpSerial && !usbBuild.RbpStandardTcp && !usbBuild.RbpSecureTcp &&
            !usbBuild.SketchSource.Contains("#include <WiFi.h>") && !usbBuild.SketchSource.Contains("plcNetworkSetup") &&
            !usbBuild.SketchSource.Contains("PLC_PROVISION") && usbBuild.SketchSource.Contains("plcMonitorPoll"),
            "USB-only firmware should exclude Wi-Fi and retain the RBP editor.");

        var usbFingerprint = BuildCenter.InputFingerprint(project, target);
        var vmFingerprint = BuildCenter.InputFingerprint(project, vm);
        var nanoFingerprint = BuildCenter.InputFingerprint(project, nano);
        BuildCenter.Activate(project, target.Id);
        BuildCenter.ConfigureRbp(target, wifi: true, reader: false);
        var wifiFingerprint = BuildCenter.InputFingerprint(project, target);
        var wifiBuild = BuildCenter.PrepareNativeBuild(project, target);
        Check(BuildCenter.UsesRbpSecureTcp(target) && wifiBuild.RbpSerial && wifiBuild.RbpSecureTcp && !wifiBuild.RbpStandardTcp &&
            wifiBuild.SketchSource.Contains("#include <WiFi.h>") && wifiBuild.SketchSource.Contains("plcNetworkSetup") &&
            usbFingerprint != wifiFingerprint && usbBuild.BuildId != wifiBuild.BuildId &&
            usbBuild.ProgramSignature == wifiBuild.ProgramSignature,
            "Enabling Wi-Fi must add the secure editor, preserve USB and change only the build identity.");
        Check(BuildCenter.InputFingerprint(project, vm) == vmFingerprint && BuildCenter.InputFingerprint(project, nano) == nanoFingerprint,
            "Changing a Native Code transport setting must leave other targets' cached builds valid.");

        var reopened = ProjectFile.Deserialize(ProjectFile.Serialize(project));
        var savedTarget = reopened.BuildTargets.Single(saved => saved.Id == target.Id);
        Check(BuildCenter.UsesRbpSecureTcp(savedTarget) && !BuildCenter.UsesRbpStandardTcp(savedTarget) &&
            reopened.BuildTargets.Where(saved => saved.Id != target.Id).All(saved => !BuildCenter.UsesRbpSecureTcp(saved)) &&
            BuildCenter.InputFingerprint(reopened, savedTarget) == wifiFingerprint &&
            BuildCenter.PrepareNativeBuild(reopened, savedTarget).BuildId == wifiBuild.BuildId,
            "Secure Wi-Fi and its generated build identity must round-trip independently per target.");

        BuildCenter.ConfigureRbp(target, wifi: false, reader: false);
        Check(BuildCenter.InputFingerprint(project, target) == usbFingerprint &&
            BuildCenter.PrepareNativeBuild(project, target).BuildId == usbBuild.BuildId,
            "Disabling Wi-Fi must restore the original USB fingerprint and identity.");
        BuildCenter.Activate(project, nano.Id);
    }
}
