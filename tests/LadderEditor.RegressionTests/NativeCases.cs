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
        var identity = $"LadderEditor.NativeArduino/3/3/{ProjectFile.BuildInputFingerprint(project)}";
        Check(build.BuildId == Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity))),
            "Adding ESP32 Native Code must preserve the existing Nano legacy firmware identity.");
        Check(build.Rungs == 1 && build.Instructions == 3 && build.MappedPins == 2, "Expected metrics for the generated project.");
        Check(build.Watches.Count == 11 && build.Watches.Any(watch => watch.RoutineId == routine.Id && watch.Name == "Main.Proof.ACC"),
            "The watch manifest should expose typed private timer members.");
        Check(build.Watches.Select(watch => watch.Id).Distinct().Count() == build.Watches.Count, "Watch slots must be unique.");
        var system = build.Watches.Where(watch => watch.Binding.TagId == Catalog.SystemTag.Id).OrderBy(watch => watch.Id).ToArray();
        Check(system.Select(watch => watch.Name).SequenceEqual(
                ["System.FirstScan", "System.Timers.OneSecond", "System.Timers.OneMinute", "System.ScanTime"]) &&
            system.All(watch => watch.Id >= 7 && watch.RoutineId == Guid.Empty && TagReferences.ValueWriteError(watch.Binding) is not null),
            "Native builds must append all read-only System watches after existing slots even when unused in ladder.");
        Check(build.ButtonSlots.Count == 0 && !build.SketchSource.Contains("plcSetButtonLease") &&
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
        Check(BuildCenter.PrepareNativeBuild(project, target).BuildId != build.BuildId,
            "Changing a saved timer preset must change the expected build identity.");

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
            full.ButtonSlots[button.Id] == full.Watches.Single(watch => watch.Name == "Push").Id,
            "The complete native instruction set should build with the correct BTN slot and SRO pin count.");
        Check(full.SketchSource.Contains("plcSetButtonLease") && full.SketchSource.Contains("plcTransferShiftWord"),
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
        Check(nativeBuild.Watches.Count == nanoBuild.Watches.Count && nativeBuild.Watches.Zip(nanoBuild.Watches).All(pair =>
            pair.First.Id == pair.Second.Id && pair.First.RoutineId == pair.Second.RoutineId && pair.First.Name == pair.Second.Name &&
            pair.First.Type.Id == pair.Second.Type.Id && pair.First.Binding.TagId == pair.Second.Binding.TagId &&
            pair.First.Binding.Steps.SequenceEqual(pair.Second.Binding.Steps)) &&
            nativeBuild.Watches.Any(watch => watch.Name == "Main.Delay.ACC" && watch.Type.Id == Catalog.Dint),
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
        savedNative.DisableNativeWifi = true;
        var uploaded = ProjectFile.Deserialize(vmDocument);
        BuildCenter.PreserveEditorTargets(reopened, uploaded, BuildSystem.VmLimited);
        var uploadedNative = uploaded.BuildTargets.Single(target => target.Id == native.Id);
        Check(uploaded.ActiveBuildTargetId == vm.Id && uploadedNative.DisableNativeWifi &&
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

    private static void CheckNativeWifi(LadderProject project, ProjectBuildTarget target, ProjectBuildTarget vm, NativeLadderBuild wifiBuild)
    {
        var nano = BuildCenter.ActiveTarget(project)!;
        Check(BuildCenter.SupportsNativeWifi(target) && BuildCenter.UsesNativeWifi(target) &&
            !BuildCenter.SupportsNativeWifi(vm) && !BuildCenter.SupportsNativeWifi(nano) && !BuildCenter.UsesNativeWifi(null),
            "Only the ESP32 Native Code profile should support this optional Wi-Fi adapter, enabled by default.");
        Check(!ProjectFile.Serialize(project).Contains("disableNativeWifi", StringComparison.Ordinal),
            "Default Wi-Fi behavior should be omitted from saved project JSON.");

        var wifiFingerprint = BuildCenter.InputFingerprint(project, target);
        var vmFingerprint = BuildCenter.InputFingerprint(project, vm);
        var nanoFingerprint = BuildCenter.InputFingerprint(project, nano);
        BuildCenter.Activate(project, target.Id);
        Check(ProjectFile.BuildInputFingerprint(project) == wifiFingerprint,
            "The default ESP32 Native Wi-Fi configuration must retain the original build fingerprint.");

        target.DisableNativeWifi = true;
        var usbFingerprint = BuildCenter.InputFingerprint(project, target);
        var usbBuild = BuildCenter.PrepareNativeBuild(project, target);
        Check(BuildCenter.SupportsNativeWifi(target) && !BuildCenter.UsesNativeWifi(target) &&
            usbFingerprint != wifiFingerprint && usbBuild.BuildId != wifiBuild.BuildId &&
            usbBuild.ProgramSignature == wifiBuild.ProgramSignature,
            "Opting out must invalidate the cached build and identify USB-only firmware without changing the ladder signature.");
        Check(wifiBuild.SketchSource.Contains("#include <WiFi.h>") && wifiBuild.SketchSource.Contains("plcNetworkSetup") &&
            !usbBuild.SketchSource.Contains("#include <WiFi.h>") && !usbBuild.SketchSource.Contains("plcNetworkSetup") &&
            !usbBuild.SketchSource.Contains("PLC_PROVISION") && usbBuild.SketchSource.Contains("plcMonitorPoll"),
            "USB-only firmware should exclude the Wi-Fi code and retain the USB monitor.");
        Check(BuildCenter.InputFingerprint(project, vm) == vmFingerprint && BuildCenter.InputFingerprint(project, nano) == nanoFingerprint,
            "Changing a Native Code transport setting must leave other targets' cached builds valid.");

        var reopened = ProjectFile.Deserialize(ProjectFile.Serialize(project));
        var savedTarget = reopened.BuildTargets.Single(saved => saved.Id == target.Id);
        Check(savedTarget.DisableNativeWifi && reopened.BuildTargets.Where(saved => saved.Id != target.Id).All(saved => !saved.DisableNativeWifi) &&
            BuildCenter.InputFingerprint(reopened, savedTarget) == usbFingerprint &&
            BuildCenter.PrepareNativeBuild(reopened, savedTarget).BuildId == usbBuild.BuildId,
            "A saved USB-only setting and generated build identity must round-trip independently per target.");

        target.DisableNativeWifi = false;
        Check(BuildCenter.InputFingerprint(project, target) == wifiFingerprint &&
            BuildCenter.PrepareNativeBuild(project, target).BuildId == wifiBuild.BuildId,
            "Re-enabling the adapter must restore the original build fingerprint and identity.");
        BuildCenter.Activate(project, nano.Id);
    }
}
