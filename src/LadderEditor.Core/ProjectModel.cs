using System.Text.Json.Serialization;

namespace LadderEditor.Core;

public sealed class LadderProject
{
    public const int CurrentFormat = 2;
    [JsonRequired]
    public int FormatVersion { get; set; } = CurrentFormat;
    [JsonRequired]
    public Guid Id { get; init; } = Guid.NewGuid();
    [JsonRequired]
    public Guid Revision { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Untitled Project";
    public string? Description { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ArithmeticVersion Arithmetic { get; set; }
    public List<DataType> CustomTypes { get; init; } = [];
    public List<Tag> GlobalTags { get; init; } = [];
    public List<Routine> Routines { get; init; } = [];
    public List<IoBinding> IoBindings { get; init; } = [];
    public ControllerTarget? Target { get; set; }
    public ControllerNetworkSettings? Network { get; set; }
    public string? ControllerPath { get; set; }
    // The board, I/O, and network fields above remain the active target's projection.
    public Guid? ActiveBuildTargetId { get; set; }
    [JsonIgnore]
    public IReadOnlyList<ProjectBuildTarget> BuildTargets => SavedBuildTargets ?? [];
    // An omitted list identifies older files. An empty list records intentional removal.
    [JsonInclude, JsonPropertyName("buildTargets")]
    internal List<ProjectBuildTarget>? SavedBuildTargets { get; set; }

    public static LadderProject Create() => new()
    {
        Arithmetic = ArithmeticVersion.NearestEven,
        Routines = [new Routine { Rungs = [new Rung()] }]
    };
}

public enum ArithmeticVersion { Legacy, NearestEven }
public enum IoDirection { Input, Output }
public enum IoPinFunction { DigitalInput, DigitalOutput, AnalogInput, AnalogOutput }
public enum IoPull { None, Up, Down }

public sealed record ControllerTarget(string ProfileId, int Revision);
public sealed record IoOutputBehavior(bool HoldLast = false, double Value = 0);
public sealed record IoPinSettings
{
    public bool ActiveLow { get; init; }
    public IoPull Pull { get; init; }
    public int OnDebounceMs { get; init; }
    public int OffDebounceMs { get; init; }
    public double SignalMin { get; init; }
    public double SignalMax { get; init; } = 1000;
    public double EngineeringMin { get; init; }
    public double EngineeringMax { get; init; } = 100;
    public int DampingMs { get; init; }
    public double RampPerSecond { get; init; }
    public IoOutputBehavior Stop { get; init; } = new();
    public IoOutputBehavior Fault { get; init; } = new();
}

public sealed record IoBinding(Guid GlobalTagId, IoDirection Direction, string Channel)
{
    public IoPinFunction? Function { get; init; }
    public int? Pin { get; init; }
    public IoPinSettings? Settings { get; init; }
}

public sealed class Routine
{
    [JsonRequired]
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; set; } = "Main";
    public List<Tag> PrivateTags { get; init; } = [];
    public List<Rung> Rungs { get; init; } = [];
}

public sealed class Rung
{
    [JsonRequired]
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Comment { get; set; } = "";
    public LadderPath Body { get; init; } = new();
}

public sealed class LadderPath
{
    [JsonRequired]
    public Guid Id { get; init; } = Guid.NewGuid();
    public List<LadderElement> Elements { get; init; } = [];
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(Instruction), "instruction")]
[JsonDerivedType(typeof(Branch), "branch")]
public abstract class LadderElement
{
    [JsonRequired]
    public Guid Id { get; init; } = Guid.NewGuid();
}

public sealed class Instruction : LadderElement
{
    public required string Definition { get; init; }
    public Dictionary<string, OperandBinding> Operands { get; init; } = new(StringComparer.Ordinal);
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ShiftRegisterOutputSettings? ShiftRegisterOutput { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ShiftRegisterInputSettings? ShiftRegisterInput { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SequencerSettings? Sequencer { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LeadLagSettings? LeadLag { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HysteresisSettings? Hysteresis { get; set; }
}

public sealed record HysteresisSettings(bool Reverse = false);

public sealed class Branch : LadderElement
{
    public List<LadderPath> Paths { get; init; } = [new(), new()];
}

public sealed record TypeUse(Guid TypeId, int? Length = null)
{
    [JsonIgnore]
    public bool IsArray => Length.HasValue;
    [JsonIgnore]
    public TypeUse Element => new(TypeId);
}

public sealed class Tag
{
    [JsonRequired]
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Name { get; set; }
    public required TypeUse Type { get; set; }
    public IoDirection? IoScope { get; set; }
    public string Description { get; set; } = "";
    public TagValue Value { get; set; } = new();
}

// Missing scalar values have their type's default. Sparse member and array entries keep large tags cheap to store.
public sealed class TagValue
{
    public string? Scalar { get; set; }
    public Dictionary<Guid, TagValue>? Members { get; set; }
    public Dictionary<int, TagValue>? Elements { get; set; }

    public TagValue? AtPath(IReadOnlyList<ReferenceStep> path, bool create = false)
    {
        TagValue? current = this;
        foreach (var step in path)
        {
            if (current is null) return null;
            switch (step)
            {
                case MemberStep member:
                    if (create) current.Members ??= [];
                    current = FindChild(current.Members, member.MemberId);
                    break;
                case IndexStep { Index: int index }:
                    if (create) current.Elements ??= [];
                    current = FindChild(current.Elements, index);
                    break;
                default:
                    return null;
            }
        }
        return current;

        TagValue? FindChild<TKey>(Dictionary<TKey, TagValue>? children, TKey key) where TKey : notnull
        {
            if (children is null) return null;
            if (children.TryGetValue(key, out var child)) return child;
            return create ? children[key] = new() : null;
        }
    }
}

public sealed class DataType
{
    [JsonRequired]
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Name { get; set; }
    public List<TypeMember> Members { get; init; } = [];
}

public sealed class TypeMember
{
    [JsonRequired]
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Name { get; set; }
    public required TypeUse Type { get; set; }
    public string Description { get; set; } = "";
    public bool ReadOnly { get; init; }
}

public sealed record OperandBinding(Guid TagId, List<ReferenceStep> Steps,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Literal = null)
{
    public OperandBinding WithMember(Guid memberId) => new(TagId, [.. Steps, new MemberStep(memberId)]);
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(MemberStep), "member")]
[JsonDerivedType(typeof(IndexStep), "index")]
[JsonDerivedType(typeof(BitStep), "bit")]
public abstract record ReferenceStep;
public sealed record MemberStep(Guid MemberId) : ReferenceStep;
public sealed record IndexStep(int? Index, Guid? IndexTagId = null) : ReferenceStep;
public sealed record BitStep(int Bit) : ReferenceStep;
