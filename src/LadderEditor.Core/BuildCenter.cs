using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace LadderEditor.Core;

public enum BuildSystem { NativeCode, VmLimited, VmAdvanced }

public sealed class ProjectBuildTarget
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Name { get; set; }
    public string Description { get; set; } = "";
    public BuildSystem System { get; set; }
    public ControllerTarget? Board { get; set; }
    public List<IoBinding> IoBindings { get; init; } = [];
    public ControllerNetworkSettings? Network { get; set; }
    public string? ControllerPath { get; set; }
    public string? DownloadPath { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ArduinoOldBootloader { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool StoreRbpProject { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RbpSecureTcp { get; set; }
    // Zero keeps the unauthenticated reader off in a Secure TCP build.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int RbpReaderPort { get; set; }
    public TargetBuildSummary? LastBuild { get; set; }
}

public sealed record BuildSystemDefinition(BuildSystem System, string Name);
public sealed record BuildBoardDefinition(ControllerTarget? Target, string Name);

public sealed record TargetBuildSummary(BuildSystem System, string InputFingerprint, DateTimeOffset BuiltAt,
    int PayloadBytes, int CodeBytes, int Rungs, int Instructions, int? Operations, int? ScalarSlots,
    int? OperandReferences, IReadOnlyList<string> Warnings)
{
    public int? MaximumOperations { get; init; }
    public int? MaximumScalarSlots { get; init; }
    public int? MaximumOperandReferences { get; init; }
    public int? MaximumPayloadBytes { get; init; }
    public int? ProgramImageBytes { get; init; }
    public int? MappedPins { get; init; }
    public int? StaticRamBytes { get; init; }
    public int? MaximumStaticRamBytes { get; init; }
    public string? ArduinoFqbn { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int ProjectArchiveBytes { get; init; }
}

public sealed record BuildResult(byte[] Payload, int CodeBytes, int Rungs, int Instructions, int? Operations,
    int? ScalarSlots, int? OperandReferences, IReadOnlyList<string> Warnings)
{
    public int PayloadBytes => Payload.Length;
    public int? MaximumOperations { get; init; }
    public int? MaximumScalarSlots { get; init; }
    public int? MaximumOperandReferences { get; init; }
    public int? MaximumPayloadBytes { get; init; }
    public int? ProgramImageBytes { get; init; }
    public int? MappedPins { get; init; }

    public TargetBuildSummary Summarize(BuildSystem system, string inputFingerprint, DateTimeOffset builtAt) =>
        new(system, inputFingerprint, builtAt, PayloadBytes, CodeBytes, Rungs, Instructions, Operations,
            ScalarSlots, OperandReferences, Warnings.ToArray())
        {
            MaximumOperations = MaximumOperations, MaximumScalarSlots = MaximumScalarSlots,
            MaximumOperandReferences = MaximumOperandReferences, MaximumPayloadBytes = MaximumPayloadBytes,
            ProgramImageBytes = ProgramImageBytes, MappedPins = MappedPins
        };
}

public static class BuildCenter
{
    public static ControllerTarget ArduinoUno { get; } = new("arduino-uno", 1);
    public static ControllerTarget ArduinoNano { get; } = new("arduino-nano", 1);
    public static ControllerTarget ArduinoMega2560 { get; } = new("arduino-mega-2560", 1);
    public static ControllerTarget Mega2560Pro { get; } = new("keyestudio-ks0502", 1);
    public static ControllerTarget Mega2560ProEmbed { get; } = new("robotdyn-mega-2560-pro-embed", 1);
    public static ControllerTarget ArduinoProMini { get; } = new("arduino-pro-mini-328-16mhz", 1);
    public static ControllerTarget Esp32Doit { get; } = new("esp32-doit-devkit-v1", 1);
    public static ControllerTarget Esp32D1Mini { get; } = new("esp32-d1-mini", 1);
    public static ControllerTarget Esp32D1R32 { get; } = new("esp32-d1-r32", 1);
    public static ControllerTarget Esp32LolinLite { get; } = new("esp32-lolin32-lite", 1);
    public static ControllerTarget Esp32C3DevKitM { get; } = new("esp32-c3-devkitm-1", 1);
    public static ControllerTarget Esp32C3SuperMini { get; } = new("esp32-c3-supermini", 1);
    public static ControllerTarget XiaoEsp32C3 { get; } = new("seeed-xiao-esp32c3", 1);
    public static ControllerTarget Esp32S3DevKitC { get; } = new("esp32-s3-devkitc-1-n16r8", 1);
    public static ControllerTarget Esp32S3SuperMini { get; } = new("esp32-s3-supermini-fh4r2", 1);
    public static ControllerTarget XiaoEsp32S3 { get; } = new("seeed-xiao-esp32s3", 1);
    public static ControllerTarget Esp32S3Zero { get; } = new("waveshare-esp32-s3-zero", 1);
    public static ControllerTarget MiniPc { get; } = new("mini-pc", 1);

    public static IReadOnlyList<BuildSystemDefinition> Systems { get; } = Array.AsReadOnly(new BuildSystemDefinition[]
    {
        new(BuildSystem.NativeCode, SystemName(BuildSystem.NativeCode)),
        new(BuildSystem.VmAdvanced, SystemName(BuildSystem.VmAdvanced))
    });

    public static string SystemName(BuildSystem system) => system switch
    {
        BuildSystem.NativeCode => "Native Code",
        BuildSystem.VmLimited => "VM Limited (legacy)",
        BuildSystem.VmAdvanced => "Virtual Machine",
        _ => system.ToString()
    };

    public static IReadOnlyList<BuildBoardDefinition> Boards { get; } = Array.AsReadOnly<BuildBoardDefinition>(
    [
        new(null, "Simulator"),
        .. BoardProfiles.All.Select(profile => new BuildBoardDefinition(profile.Target, profile.Name)),
        new(MiniPc, "Mini PC")
    ]);

    public static bool IsCompatible(BuildSystem system, ControllerTarget? board)
    {
        if (board is null) return system == BuildSystem.VmAdvanced;
        return system == BuildSystem.NativeCode &&
            (board == MiniPc || BoardProfiles.Find(board) is not null);
    }

    public static string? BuildRestriction(BuildSystem system, ControllerTarget? board)
    {
        var boardName = BoardName(board);
        var systemName = SystemName(system);
        if (board is not null && system is BuildSystem.VmLimited or BuildSystem.VmAdvanced)
            return "Virtual Machine is available only on the simulator. Hardware targets use Native Code.";
        if (!IsCompatible(system, board)) return $"{systemName} is unavailable for {boardName}.";
        return system == BuildSystem.VmAdvanced || NativeLadderCompiler.SupportsTarget(board)
            ? null : $"{systemName} for {boardName} is planned.";
    }

    public static bool SupportsNativeWifi(ProjectBuildTarget? target) =>
        target is { System: BuildSystem.NativeCode } && NativeLadderCompiler.SupportsWifi(target.Board);

    public const int DefaultReaderPort = 49443;
    public const int DefaultSecurePort = 49444;

    public static void ConfigureRbp(ProjectBuildTarget target, bool wifi, bool reader)
    {
        if (!UsesRbpSerial(target) || wifi && !SupportsNativeWifi(target) || reader && !wifi)
            throw new InvalidOperationException("Choose a supported USB board or enable secure Wi-Fi on an ESP32.");
        target.RbpSecureTcp = wifi;
        if (!reader) target.RbpReaderPort = 0;
        else if (target.RbpReaderPort == 0 || target.RbpReaderPort == target.Network?.TcpPort)
            target.RbpReaderPort = target.Network?.TcpPort == DefaultReaderPort ? DefaultSecurePort : DefaultReaderPort;
        if (!SupportsRbpProjectUpload(target)) target.StoreRbpProject = false;
    }

    // USB is intrinsic to every supported hardware profile. The only
    // network settings are the paired listener and its optional reader.
    public static bool UsesRbpSerial(ProjectBuildTarget? target) =>
        target is { System: BuildSystem.NativeCode } && NativeLadderCompiler.SupportsRbpSerial(target.Board);

    public static bool UsesRbpSecureTcp(ProjectBuildTarget? target) =>
        target is { RbpSecureTcp: true, RbpReaderPort: >= 0 and <= ushort.MaxValue } && SupportsNativeWifi(target);

    public static bool UsesRbpStandardTcp(ProjectBuildTarget? target) =>
        UsesRbpSecureTcp(target) && target!.RbpReaderPort > 0;

    public static bool SupportsRbpProjectUpload(ProjectBuildTarget? target) =>
        UsesRbpSerial(target) && NativeLadderCompiler.SupportsRbpProjectArchive(target?.Board);

    public static bool UsesNativeProject(ProjectBuildTarget? target) =>
        target is { StoreRbpProject: true } && SupportsRbpProjectUpload(target);

    public static ProjectBuildTarget? ActiveTarget(LadderProject project) =>
        project.BuildTargets.FirstOrDefault(target => target.Id == project.ActiveBuildTargetId);

    public static void EnsureTargets(LadderProject project)
    {
        if (project.SavedBuildTargets is not null) return;
        var target = CreateProjectionTarget(project, []);
        project.SavedBuildTargets = [target];
        project.ActiveBuildTargetId = target.Id;
    }

    public static ProjectBuildTarget AddTarget(LadderProject project, string name, BuildSystem system, ControllerTarget? board)
    {
        EnsureTargets(project);
        name = ValidateTargetName(project, name);
        if (!IsCompatible(system, board)) throw new InvalidOperationException(BuildRestriction(system, board));
        var target = new ProjectBuildTarget { Name = name, System = system, Board = board, ControllerPath = DefaultPath(board) };
        project.SavedBuildTargets!.Add(target);
        return target;
    }

    public static void RenameTarget(LadderProject project, Guid targetId, string name) =>
        FindTarget(project, targetId).Name = ValidateTargetName(project, name, targetId);

    public static void ChangeSystem(LadderProject project, Guid targetId, BuildSystem system)
    {
        var target = FindTarget(project, targetId);
        if (!IsCompatible(system, target.Board)) throw new InvalidOperationException(BuildRestriction(system, target.Board));
        if (target.System == system) return;
        target.System = system;
        if (UsesRbpSerial(target)) ConfigureRbp(target, wifi: false, reader: false);
        target.LastBuild = null;
    }

    public static void Activate(LadderProject project, Guid targetId)
    {
        var target = FindTarget(project, targetId);
        SynchronizeActiveTarget(project);
        RestoreProjection(project, target);
    }

    public static void RemoveTarget(LadderProject project, Guid targetId)
    {
        var target = FindTarget(project, targetId);
        var selected = project.ActiveBuildTargetId == targetId;
        project.SavedBuildTargets!.Remove(target);
        if (selected) RestoreProjection(project, project.BuildTargets.FirstOrDefault());
    }

    public static void SynchronizeActiveTarget(LadderProject project)
    {
        if (ActiveTarget(project) is { } target) CaptureProjection(project, target);
        foreach (var stored in project.BuildTargets)
            if (stored.Id != project.ActiveBuildTargetId)
                stored.IoBindings.RemoveAll(binding => !HasLogicalTag(project, binding));
    }

    public static void SetControllerPath(LadderProject project, string? path)
    {
        project.ControllerPath = path;
        if (ActiveTarget(project) is { } target) target.ControllerPath = path;
    }

    public static void PreserveEditorTargets(LadderProject current, LadderProject uploaded, BuildSystem? system = null)
    {
        if (current.Id != uploaded.Id && system is null) return;
        var targets = new List<ProjectBuildTarget>();
        if (current.Id == uploaded.Id)
        {
            EnsureTargets(current);
            SynchronizeActiveTarget(current);
            targets = CopyTargets(current);
        }
        var active = targets.FirstOrDefault(target => target.Id == current.ActiveBuildTargetId && MatchesBoard(target))
            ?? targets.FirstOrDefault(MatchesBoard);
        if (active is null)
        {
            active = CreateProjectionTarget(uploaded, targets);
            active.System = system ?? active.System;
            targets.Add(active);
        }
        uploaded.SavedBuildTargets = targets;
        uploaded.ActiveBuildTargetId = active.Id;
        SynchronizeActiveTarget(uploaded);

        bool MatchesBoard(ProjectBuildTarget target) => target.Board == uploaded.Target &&
            target.System == (system ?? DefaultSystem(uploaded.Target));
    }

    private static List<ProjectBuildTarget> CopyTargets(LadderProject project) =>
        project.BuildTargets.Select(target => new ProjectBuildTarget
        {
            Id = target.Id, Name = target.Name, Description = target.Description, System = target.System, Board = target.Board,
            IoBindings = [.. (target.Id == project.ActiveBuildTargetId ? project.IoBindings : target.IoBindings)],
            Network = target.Id == project.ActiveBuildTargetId ? project.Network : target.Network,
            ControllerPath = target.Id == project.ActiveBuildTargetId ? project.ControllerPath : target.ControllerPath,
            DownloadPath = target.DownloadPath,
            ArduinoOldBootloader = target.ArduinoOldBootloader, StoreRbpProject = target.StoreRbpProject,
            LastBuild = target.LastBuild,
            RbpSecureTcp = target.RbpSecureTcp, RbpReaderPort = target.RbpReaderPort
        }).ToList();

    // Multiple targets can use the same board. Only the exact archived target
    // may inherit local settings or refer to an existing editor pairing.
    internal static ProjectBuildTarget RestoreRbpTarget(LadderProject uploaded, Guid id, LadderProject? current)
    {
        var targets = current is not null && current.Id == uploaded.Id ? CopyTargets(current) : [];
        var target = targets.Find(t => t.Id == id);
        if (target is null || target.Board != uploaded.Target || target.System != BuildSystem.NativeCode)
        {
            if (target is not null) targets.Remove(target);
            target = CreateProjectionTarget(uploaded, targets, id);
            targets.Add(target);
        }
        uploaded.SavedBuildTargets = targets;
        uploaded.ActiveBuildTargetId = target.Id;
        uploaded.ControllerPath = target.ControllerPath;
        target.LastBuild = null;
        return target;
    }

    public static IReadOnlyList<string> HardwareWarnings(LadderProject project) => IoConfiguration.HardwareWarnings(project);

    public static IReadOnlyList<string> HardwareWarnings(LadderProject project, ProjectBuildTarget target) =>
        target.Board is null ? [] : HardwareWarnings(ProjectForTarget(project, target));

    internal static IEnumerable<Diagnostic> TargetDiagnostics(LadderProject project)
    {
        foreach (var target in project.BuildTargets)
        foreach (var warning in HardwareWarnings(project, target))
            yield return new(null, null, null, warning) { Level = DiagnosticLevel.Warning, TargetId = target.Id };
    }

    public static string InputFingerprint(LadderProject project, ProjectBuildTarget target)
    {
        var input = ProjectForTarget(project, target);
        var fingerprint = target.System == BuildSystem.NativeCode && !UsesNativeProject(target)
            ? ProjectFile.NativeBuildInputFingerprint(input) : ProjectFile.BuildInputFingerprint(input);
        if (UsesRbpSerial(target))
        {
            var identity = (UsesRbpSecureTcp(target)
                ? target.RbpReaderPort > 0 ? NativeLadderCompiler.SecureAndStandard : NativeLadderCompiler.SecureTcp
                : NativeLadderCompiler.SerialProfile(target.Board)!).FirmwareIdentity;
            if (UsesNativeProject(target))
                identity += RbpProjectArchive.Settings(target, input.Network, UsesRbpSecureTcp(target), target.RbpReaderPort > 0).Identity;
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"LadderEditor.NativeArduino/{identity}{fingerprint}")));
        }
        return fingerprint;
    }

    public static BuildResult Build(LadderProject project, ProjectBuildTarget target, int? maximumSimulatorPayloadBytes = null) =>
        Build(ProjectForTarget(project, target), target.System, maximumSimulatorPayloadBytes);

    public static NativeLadderBuild PrepareNativeBuild(LadderProject project, ProjectBuildTarget target)
    {
        if (target.System != BuildSystem.NativeCode || BuildRestriction(target.System, target.Board) is { })
            throw new InvalidDataException("Select a supported Native Code target.");
        if (target.RbpSecureTcp || target.RbpReaderPort != 0)
        {
            if (!UsesRbpSecureTcp(target))
                throw new InvalidDataException("Secure TCP requires an ESP32 Wi-Fi target and a valid reader port.");
            return NativeLadderCompiler.CompileRbpSecureTcp(ProjectForTarget(project, target), target.RbpReaderPort > 0,
                storeProject: UsesNativeProject(target));
        }
        return NativeLadderCompiler.Compile(ProjectForTarget(project, target), storeProject: UsesNativeProject(target));
    }

    private static LadderProject ProjectForTarget(LadderProject project, ProjectBuildTarget target) =>
        project.ActiveBuildTargetId == target.Id ? project : new LadderProject
        {
            FormatVersion = project.FormatVersion, Id = project.Id, Revision = project.Revision, Name = project.Name,
            Description = project.Description, Arithmetic = project.Arithmetic,
            CustomTypes = project.CustomTypes, GlobalTags = project.GlobalTags, Routines = project.Routines,
            Target = target.Board, IoBindings = [.. target.IoBindings.Where(binding => HasLogicalTag(project, binding))],
            ActiveBuildTargetId = target.Id, SavedBuildTargets = [target], Network = target.Network
        };

    public static BuildResult Build(LadderProject project, BuildSystem system, int? maximumSimulatorPayloadBytes = null)
    {
        if (BuildRestriction(system, project.Target) is { } restriction) throw new InvalidDataException(restriction);
        if (system == BuildSystem.NativeCode)
            throw new InvalidDataException("Native Code builds use the Arduino toolchain in Build Center.");
        return PrepareSimulatorDownload(project, maximumSimulatorPayloadBytes);
    }

    public static BuildResult PrepareEsp32Download(LadderProject project, int maximumBytes, int bytecodeVersion, bool includeProject)
    {
        var compiled = Esp32ProgramImage.CompileWithMetrics(project, maximumBytes, bytecodeVersion);
        var payload = includeProject
            ? Esp32ProjectArchive.Pack(compiled.Image, ProjectFile.PrepareFullDownload(project), maximumBytes)
            : compiled.Image;
        var rungs = project.Routines.Sum(routine => routine.Rungs.Count);
        return new(payload, compiled.CodeBytes, rungs, compiled.Instructions, compiled.Operations,
            compiled.ScalarSlots, compiled.OperandReferences, HardwareWarnings(project))
        {
            MaximumOperations = Esp32ProgramImage.MaximumCode, MaximumScalarSlots = Esp32ProgramImage.MaximumSlots,
            MaximumOperandReferences = Esp32ProgramImage.MaximumReferences,
            MaximumPayloadBytes = includeProject ? maximumBytes : Math.Min(maximumBytes, Esp32ProgramImage.MaximumSize),
            ProgramImageBytes = compiled.Image.Length, MappedPins = compiled.MappedPins
        };
    }

    public static BuildResult PrepareSimulatorDownload(LadderProject project, int? maximumPayloadBytes = null)
    {
        var program = SimulatorProgram.Compile(project);
        var payload = ProjectFile.PrepareFullDownload(project);
        if (maximumPayloadBytes is int maximum && payload.Length > maximum)
            throw new InvalidDataException("The project exceeds the controller protocol frame size.");
        var operations = program.Code.Length - sizeof(int) * program.Instructions.Length;
        var rungs = project.Routines.Sum(routine => routine.Rungs.Count);
        return new(payload, program.Code.Length, rungs, program.Instructions.Length, operations, null, null, [])
        {
            MaximumPayloadBytes = maximumPayloadBytes
        };
    }

    internal static string? TargetsError(LadderProject project)
    {
        var ids = new HashSet<Guid>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in project.BuildTargets)
            if (target is null || target.Id == Guid.Empty || !ids.Add(target.Id) || string.IsNullOrWhiteSpace(target.Name) ||
                !names.Add(target.Name) || !Enum.IsDefined(target.System) || target.IoBindings.Any(binding => binding is null) ||
                (target.RbpSecureTcp || target.RbpReaderPort != 0) && !UsesRbpSecureTcp(target) ||
                target.Board is { } board && (string.IsNullOrWhiteSpace(board.ProfileId) || board.Revision <= 0))
                return "The project contains an invalid or duplicate build target.";
        return project.ActiveBuildTargetId is Guid active && !ids.Contains(active)
            ? "The project's active build target is missing." : null;
    }

    private static ProjectBuildTarget CreateProjectionTarget(LadderProject project, IReadOnlyList<ProjectBuildTarget> targets,
        Guid? id = null)
    {
        var baseName = BoardName(project.Target);
        var name = baseName;
        for (var suffix = 2; targets.Any(existing => existing.Name.Equals(name, StringComparison.OrdinalIgnoreCase)); suffix++)
            name = $"{baseName} ({suffix})";
        var target = new ProjectBuildTarget
        {
            Id = id ?? Guid.NewGuid(), Name = name, Board = project.Target, System = DefaultSystem(project.Target)
        };
        CaptureProjection(project, target);
        return target;
    }

    private static void CaptureProjection(LadderProject project, ProjectBuildTarget target)
    {
        if (target.Board != project.Target && !IsCompatible(target.System, project.Target))
            target.System = DefaultSystem(project.Target);
        var changedBoard = target.Board != project.Target;
        target.Board = project.Target;
        if (changedBoard || !UsesRbpSecureTcp(target))
        {
            target.RbpSecureTcp = false;
            target.RbpReaderPort = 0;
        }
        if (!SupportsRbpProjectUpload(target)) target.StoreRbpProject = false;
        target.Network = project.Network;
        target.ControllerPath = project.ControllerPath;
        target.IoBindings.Clear();
        target.IoBindings.AddRange(project.IoBindings);
    }

    private static void RestoreProjection(LadderProject project, ProjectBuildTarget? target)
    {
        project.ActiveBuildTargetId = target?.Id;
        project.Target = target?.Board;
        project.Network = target?.Network;
        project.ControllerPath = target?.ControllerPath;
        project.IoBindings.Clear();
        if (target is not null) project.IoBindings.AddRange(target.IoBindings.Where(binding => HasLogicalTag(project, binding)));
    }

    private static bool HasLogicalTag(LadderProject project, IoBinding binding) => project.GlobalTags.Any(tag =>
        tag.Id == binding.GlobalTagId && !tag.Type.IsArray && Catalog.Scalar(tag.Type.TypeId) is not null &&
        (binding.Function is null ? !binding.Pin.HasValue : IoConfiguration.MatchesTag(binding, tag)));

    private static ProjectBuildTarget FindTarget(LadderProject project, Guid id) =>
        project.BuildTargets.FirstOrDefault(target => target.Id == id) ?? throw new ArgumentException("Choose a saved build target.", nameof(id));

    private static string ValidateTargetName(LadderProject project, string name, Guid? exceptTargetId = null)
    {
        name = name.Trim();
        if (name.Length == 0 || project.BuildTargets.Any(target => target.Id != exceptTargetId &&
            target.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Enter a unique build target name.");
        return name;
    }

    private static string BoardName(ControllerTarget? board) => Boards.FirstOrDefault(option => option.Target == board)?.Name
        ?? board?.ProfileId ?? "Simulator";

    public static BuildSystem DefaultSystem(ControllerTarget? board) => board is null ? BuildSystem.VmAdvanced : BuildSystem.NativeCode;

    private static string? DefaultPath(ControllerTarget? board) => board is null ? "localhost" : null;
}
