using System.Text;
using System.Text.Json.Nodes;
using LadderEditor.Core;
using static LadderEditor.RegressionTests.Program;

namespace LadderEditor.RegressionTests;

internal static class ProjectCases
{
    internal static void SwitchTargets()
    {
        var (project, input, output, _) = Fixtures.Digital();
        BuildCenter.EnsureTargets(project);
        var original = BuildCenter.ActiveTarget(project)!;
        var secondBoard = BoardProfiles.All.Single(board => board.Id == "esp32-c3-devkitm-1").Target;
        var second = BuildCenter.AddTarget(project, "Alternate board", BuildSystem.NativeCode, secondBoard);
        BuildCenter.SetControllerPath(project, "192.0.2.10");
        Check(original.ControllerPath == project.ControllerPath, "Typing an address should update the active target immediately.");

        BuildCenter.Activate(project, second.Id);
        Check(project.Target == secondBoard && project.IoBindings.Count == 0, "The new target should start with a fresh pin map.");
        Fixtures.Assign(project, input, 0, IoPinFunction.DigitalInput);
        Fixtures.Assign(project, output, 1, IoPinFunction.DigitalOutput);
        BuildCenter.SetControllerPath(project, "192.0.2.20");
        BuildCenter.Activate(project, original.Id);
        Check(Fixtures.Pin(project, input) == 36 && Fixtures.Pin(project, output) == 18 && project.ControllerPath == "192.0.2.10",
            "Switching back should restore the first target's maps and address.");

        var loaded = ProjectFile.Deserialize(ProjectFile.Serialize(project));
        BuildCenter.Activate(loaded, second.Id);
        Check(Fixtures.Pin(loaded, input) == 0 && Fixtures.Pin(loaded, output) == 1 && loaded.ControllerPath == "192.0.2.20",
            "The alternate target's maps and address should survive a save and reopen.");
    }

    internal static void BuildSystemAvailability()
    {
        Check(BuildCenter.Systems.Select(system => system.Name).SequenceEqual(["Native Code", "Virtual Machine"]),
            "Public build systems should omit the legacy format.");
        foreach (var board in BuildCenter.Boards)
        {
            var choices = BuildCenter.Systems.Where(system => BuildCenter.IsCompatible(system.System, board.Target))
                .Select(system => system.System);
            var automatic = BuildCenter.DefaultSystem(board.Target);
            Check(automatic == (board.Target is null ? BuildSystem.VmAdvanced : BuildSystem.NativeCode) &&
                choices.SequenceEqual([automatic]), $"{board.Name} should select its compatible build system automatically.");
            Check(!BuildCenter.IsCompatible(BuildSystem.VmLimited, board.Target), "VM Limited is a legacy format.");
        }

        var (project, input, _, _) = Fixtures.Digital();
        project.Network = new() { WifiSsid = "Test Wi-Fi", ProtectedWifiPassword = "test-only" };
        project.ControllerPath = "192.0.2.40";
        BuildCenter.EnsureTargets(project);
        var inferred = BuildCenter.ActiveTarget(project)!;
        Check(inferred.System == BuildSystem.NativeCode, "A hardware project with no saved backend should infer Native Code.");

        RejectTargetMutation(() => BuildCenter.AddTarget(project, "VM hardware", BuildSystem.VmAdvanced, inferred.Board));
        RejectTargetMutation(() => BuildCenter.AddTarget(project, "VM Limited hardware", BuildSystem.VmLimited, inferred.Board));
        RejectTargetMutation(() => BuildCenter.ChangeSystem(project, inferred.Id, BuildSystem.VmAdvanced));
        var simulator = BuildCenter.AddTarget(project, "Simulator", BuildSystem.VmAdvanced, null);
        Check(BuildCenter.BuildRestriction(simulator.System, simulator.Board) is null, "Virtual Machine should build for the simulator.");
        Reject(() => BuildCenter.Build(project, BuildSystem.VmAdvanced), "only on the simulator");

        inferred.System = BuildSystem.VmLimited; // Model a saved project made before the restriction.
        inferred.Description = "Old build settings";
        inferred.LastBuild = new BuildResult([], 0, 0, 0, null, null, null, [])
            .Summarize(BuildSystem.VmLimited, "previous-build", DateTimeOffset.UnixEpoch);
        var reopened = ProjectFile.Deserialize(ProjectFile.Serialize(project));
        var saved = BuildCenter.ActiveTarget(reopened)!;
        Check(saved.Id == inferred.Id && saved.System == BuildSystem.VmLimited && saved.LastBuild?.System == BuildSystem.VmLimited,
            "Opening an old project should preserve its stored build system and build report.");
        Reject(() => BuildCenter.Build(reopened, saved), "only on the simulator");

        BuildCenter.ChangeSystem(reopened, saved.Id, BuildSystem.NativeCode);
        Check(saved.System == BuildSystem.NativeCode && BuildCenter.UsesRbpSerial(saved) && !BuildCenter.UsesRbpSecureTcp(saved) &&
            saved.LastBuild is null && reopened.ActiveBuildTargetId == saved.Id &&
            saved.Board == inferred.Board && saved.Description == inferred.Description && saved.Network == project.Network &&
            saved.ControllerPath == project.ControllerPath && saved.IoBindings.SequenceEqual(inferred.IoBindings) &&
            Fixtures.Pin(reopened, input) == 36 && reopened.BuildTargets.Any(target => target.Id == simulator.Id),
            "An explicit switch should replace the build system and keep the existing target and project settings.");
        Check(BuildCenter.PrepareNativeBuild(reopened, saved).MappedPins == 2, "Preserved mappings should build for supported Native Code.");

        static void RejectTargetMutation(Action action)
        {
            try { action(); }
            catch (InvalidOperationException error) when (error.Message.Contains("only on the simulator", StringComparison.Ordinal)) { return; }
            throw new InvalidOperationException("Expected a simulator-only restriction on the hardware target.");
        }
    }

    internal static void SaveAndUndo()
    {
        var (project, input, _, _) = Fixtures.Digital();
        BuildCenter.EnsureTargets(project);
        var original = BuildCenter.ActiveTarget(project)!;
        var simulator = BuildCenter.AddTarget(project, "Simulator", BuildSystem.VmAdvanced, null);
        BuildCenter.Activate(project, simulator.Id);
        var before = ProjectFile.Serialize(project);
        var priorAddress = simulator.ControllerPath;

        // Leave this deliberately out of sync until the explicit model edit boundary.
        project.ControllerPath = "127.0.0.1:47633";
        project.GlobalTags.Remove(input);
        var unsynchronized = ProjectFile.Serialize(project);
        Check(simulator.ControllerPath == priorAddress && original.IoBindings.Any(binding => binding.GlobalTagId == input.Id),
            "Serializing a project must not change active target metadata or prune inactive mappings.");
        Check(ProjectFile.Serialize(project) == unsynchronized, "Repeated serialization of unchanged state should be stable.");
        var imported = ProjectFile.Deserialize(unsynchronized);
        Check(BuildCenter.ActiveTarget(imported)?.ControllerPath == project.ControllerPath && imported.BuildTargets
            .Single(target => target.Id == original.Id).IoBindings.All(binding => binding.GlobalTagId != input.Id),
            "Import should reconcile the active projection and discard inactive mappings for absent tags.");

        BuildCenter.SynchronizeActiveTarget(project);
        project.Name = "Commissioning Project";
        project.Description = "Commissioning notes\nVerify the output.";
        var after = ProjectFile.Serialize(project);
        Check(simulator.ControllerPath == project.ControllerPath && original.IoBindings.All(binding => binding.GlobalTagId != input.Id),
            "Explicit synchronization should save the new address and prune the removed tag's mapping.");

        var undone = ProjectFile.Deserialize(before);
        BuildCenter.Activate(undone, original.Id);
        Check(Fixtures.Pin(undone, input) == 36 && undone.Name != project.Name && undone.Description is null,
            "Restoring the previous snapshot should restore the removed tag, inactive mapping, and earlier project details.");
        var redone = ProjectFile.Deserialize(after);
        BuildCenter.Activate(redone, original.Id);
        Check(redone.IoBindings.All(binding => binding.GlobalTagId != input.Id) && redone.Name == project.Name && redone.Description == project.Description,
            "Restoring the next snapshot should retain the new project details and keep the mapping removed.");

        var path = Path.Combine(Path.GetTempPath(), $"ladder-save-{Guid.NewGuid():N}.ladder.json");
        try
        {
            ProjectFile.SaveAsync(path, before).GetAwaiter().GetResult();
            ProjectFile.SaveAsync(path, after).GetAwaiter().GetResult();
            Check(File.ReadAllText(path) == after, "Saving a revision should replace the earlier file with the exact serialized snapshot.");
        }
        finally { File.Delete(path); }
    }

    internal static void ImportLegacy()
    {
        var (project, _, _, counter) = Fixtures.Digital();
        counter.Value.Scalar = "25";
        var local = new Tag { Name = "LocalCounter", Type = new(Catalog.Dint), Value = new() { Scalar = "17" } };
        project.Routines.Single().PrivateTags.Add(local);
        var legacy = JsonNode.Parse(ProjectFile.Serialize(project))!.AsObject();
        legacy["formatVersion"] = 1;
        MoveValueToInitial(legacy["globalTags"]!.AsArray().Last()!.AsObject());
        MoveValueToInitial(legacy["routines"]![0]!["privateTags"]![0]!.AsObject());
        Check(!legacy.ContainsKey("buildTargets"), "The legacy fixture must have no explicit target list.");

        var loaded = ProjectFile.Deserialize(legacy.ToJsonString());
        Check(loaded.FormatVersion == LadderProject.CurrentFormat && loaded.GlobalTags.Single(tag => tag.Id == counter.Id).Value.Scalar == "25" &&
            loaded.Routines.Single().PrivateTags.Single().Value.Scalar == "17", "Format 1 initial values should upgrade at both scopes.");
        BuildCenter.EnsureTargets(loaded);
        var migrated = BuildCenter.ActiveTarget(loaded)!;
        Check(migrated.Board == project.Target && migrated.IoBindings.SequenceEqual(project.IoBindings),
            "The old top-level controller fields should seed a target when the catalog was omitted.");

        BuildCenter.RemoveTarget(loaded, migrated.Id);
        var empty = ProjectFile.Deserialize(ProjectFile.Serialize(loaded));
        BuildCenter.EnsureTargets(empty);
        Check(empty.BuildTargets.Count == 0 && empty.ActiveBuildTargetId is null && empty.IoBindings.Count == 0,
            "An explicitly empty target catalog should stay empty through save, import, and initialization.");

        static void MoveValueToInitial(JsonObject tag)
        {
            tag["initial"] = tag["value"]!.DeepClone();
            tag.Remove("value");
        }
    }

    internal static void ImportController()
    {
        var (project, input, _, _) = Fixtures.Digital();
        project.Network = new() { WifiSsid = "Test fixture", ProtectedWifiPassword = "test-only" };
        BuildCenter.EnsureTargets(project);
        var selected = BuildCenter.ActiveTarget(project)!;
        selected.Description = "Managed from the editor";
        var second = BuildCenter.AddTarget(project, "Simulator", BuildSystem.VmAdvanced, null);
        BuildCenter.SetControllerPath(project, "192.0.2.10");

        var controller = ProjectFile.Deserialize(Encoding.UTF8.GetString(ProjectFile.PrepareFullDownload(project)));
        Check(controller.Network is null && controller.ControllerPath is null && controller.BuildTargets.Count == 0,
            "Controller documents should contain no editor catalog, Wi-Fi settings, or address.");
        Fixtures.Assign(controller, input, 39, IoPinFunction.DigitalInput);
        // The desktop restores the connection address and same-project network metadata before merging targets.
        controller.ControllerPath = project.ControllerPath;
        controller.Network = project.Network;
        BuildCenter.PreserveEditorTargets(project, controller);
        var uploaded = ProjectFile.Deserialize(ProjectFile.Serialize(controller));
        Check(uploaded.BuildTargets.Count == 2 && uploaded.BuildTargets.Any(target => target.Id == second.Id),
            "A same-project upload should retain inactive editor targets.");
        Check(BuildCenter.ActiveTarget(uploaded) is { } target && target.Id == selected.Id &&
            target.Description == selected.Description && target.Network == project.Network && target.ControllerPath == project.ControllerPath &&
            Fixtures.Pin(uploaded, input) == 39 && Fixtures.Pin(project, input) == 36,
            "The uploaded active mapping should coexist with retained editor metadata and leave the old project unchanged.");
    }
}
