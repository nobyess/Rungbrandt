using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Security.Cryptography;

namespace LadderEditor.Core;

public static class ProjectFile
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        RespectNullableAnnotations = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
        MaxDepth = 4096
    };

    private static readonly JsonSerializerOptions ControllerOptions = new(Options)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { OmitEditorSettings } }
    };
    private static readonly JsonSerializerOptions BuildInputOptions = new(ControllerOptions)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { OmitEditorSettings, OmitBuildRevision } }
    };
    private static readonly JsonSerializerOptions NativeBuildInputOptions = new(BuildInputOptions)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { OmitEditorSettings, OmitBuildRevision, OmitProjectDescription } }
    };

    public static string Serialize(LadderProject project) => JsonSerializer.Serialize(project, Options);

    private static void OmitEditorSettings(JsonTypeInfo type)
    {
        if (type.Type != typeof(LadderProject)) return;

        var naming = Options.PropertyNamingPolicy!;
        var network = naming.ConvertName(nameof(LadderProject.Network));
        var path = naming.ConvertName(nameof(LadderProject.ControllerPath));
        var activeBuildTarget = naming.ConvertName(nameof(LadderProject.ActiveBuildTargetId));
        foreach (var property in type.Properties)
            if (property.Name == network || property.Name == path || property.Name == activeBuildTarget || property.Name == "buildTargets")
                property.ShouldSerialize = static (_, _) => false;
    }

    private static void OmitBuildRevision(JsonTypeInfo type)
    {
        if (type.Type != typeof(LadderProject)) return;
        var revision = Options.PropertyNamingPolicy!.ConvertName(nameof(LadderProject.Revision));
        foreach (var property in type.Properties)
            if (property.Name == revision) property.ShouldSerialize = static (_, _) => false;
    }

    private static void OmitProjectDescription(JsonTypeInfo type)
    {
        if (type.Type != typeof(LadderProject)) return;
        var description = Options.PropertyNamingPolicy!.ConvertName(nameof(LadderProject.Description));
        foreach (var property in type.Properties)
            if (property.Name == description) property.ShouldSerialize = static (_, _) => false;
    }

    public static string BuildInputFingerprint(LadderProject project) =>
        BuildInputFingerprint(project, BuildInputOptions);

    internal static string NativeBuildInputFingerprint(LadderProject project) =>
        BuildInputFingerprint(project, NativeBuildInputOptions);

    private static string BuildInputFingerprint(LadderProject project, JsonSerializerOptions options) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(project, options)));

    internal static LadderProject CopyForController(LadderProject project) =>
        Deserialize(JsonSerializer.Serialize(project, ControllerOptions));

    public static string ProgramSignature(LadderProject project)
    {
        var program = new
        {
            project.Id,
            Arithmetic = project.Arithmetic == ArithmeticVersion.Legacy ? (ArithmeticVersion?)null : project.Arithmetic,
            project.CustomTypes,
            GlobalTags = project.GlobalTags.Select(TagDefinition),
            Routines = project.Routines.Select(routine => new
            {
                routine.Id,
                routine.Name,
                PrivateTags = routine.PrivateTags.Select(TagDefinition),
                Rungs = routine.Rungs.Select(rung => new { rung.Id, rung.Body })
            }),
            project.IoBindings,
            project.Target
        };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(program, Options)));

        static object TagDefinition(Tag tag) => new { tag.Id, tag.Name, tag.Type, tag.IoScope };
    }

    public static string SerializeOnlineChange(OnlineProjectChange change) => JsonSerializer.Serialize(change, Options);

    public static OnlineProjectChange DeserializeOnlineChange(string json) =>
        JsonSerializer.Deserialize<OnlineProjectChange>(json, Options) ?? throw new InvalidDataException("The online change is empty.");

    public static byte[] PrepareFullDownload(LadderProject project)
    {
        Validate(project);
        // A full download applies all saved values, including type defaults for sparse entries.
        // Value preservation can be added here when a controller connection is available.
        return JsonSerializer.SerializeToUtf8Bytes(project, ControllerOptions);
    }

    public static LadderProject Deserialize(string json)
    {
        var project = JsonSerializer.Deserialize<LadderProject>(json, Options) ?? throw new InvalidDataException("The project is empty.");
        if (project.FormatVersion == 1) ReadLegacyValues(project, json);
        Validate(project);
        if (BuildCenter.TargetsError(project) is { } targetError) throw new InvalidDataException(targetError);
        BuildCenter.SynchronizeActiveTarget(project);
        return project;
    }

    private static void Validate(LadderProject project)
    {
        if (project.FormatVersion != LadderProject.CurrentFormat)
            throw new InvalidDataException($"Unsupported project format {project.FormatVersion}.");
        var error = ProjectRules.ShapeError(project);
        if (error is not null) throw new InvalidDataException(error);
    }

    private static void ReadLegacyValues(LadderProject project, string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = Options.MaxDepth });
        var root = document.RootElement;
        ReadTags(project.GlobalTags, root, "globalTags");
        if (root.TryGetProperty("routines", out var routines))
        {
            foreach (var (routine, source) in project.Routines.Zip(routines.EnumerateArray()))
                if (routine is not null) ReadTags(routine.PrivateTags, source, "privateTags");
        }
        project.FormatVersion = LadderProject.CurrentFormat;

        static void ReadTags(List<Tag> tags, JsonElement scope, string name)
        {
            if (!scope.TryGetProperty(name, out var list)) return;
            foreach (var (tag, source) in tags.Zip(list.EnumerateArray()))
            {
                if (tag is null || !source.TryGetProperty("initial", out var value)) continue;
                tag.Value = value.Deserialize<TagValue>(Options) ?? throw new InvalidDataException($"Invalid saved value for '{tag.Name}'.");
            }
        }
    }

    public static async Task SaveAsync(string path, string json)
    {
        path = Path.GetFullPath(path);
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temporary, json);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
