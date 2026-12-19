namespace LadderEditor.Core;

public enum DiagnosticLevel { Warning, Error }

public sealed record Diagnostic(Routine? Routine, Rung? Rung, Instruction? Instruction, string Message)
{
    public DiagnosticLevel Level { get; init; } = DiagnosticLevel.Error;
    public Guid? TargetId { get; init; }

    internal string BuildMessage => Routine is { } routine && Rung is { } rung
        ? $"{routine.Name}, rung {routine.Rungs.IndexOf(rung) + 1}. {Message}" : Message;
}

public static class ProjectRules
{
    public static IEnumerable<LadderPath> Paths(LadderPath root)
    {
        yield return root;
        foreach (var branch in root.Elements.OfType<Branch>())
        foreach (var child in branch.Paths)
        foreach (var path in Paths(child))
            yield return path;
    }

    public static IEnumerable<Diagnostic> Diagnostics(LadderProject project) =>
        BuildCenter.TargetDiagnostics(project).Concat(Diagnostics(project, project.Routines));

    public static IEnumerable<Diagnostic> Diagnostics(LadderProject project, Routine routine) => Diagnostics(project, [routine]);

    private static IEnumerable<Diagnostic> Diagnostics(LadderProject project, IEnumerable<Routine> routines)
    {
        Dictionary<Guid, (int Total, int Unlatches)>? tagWriters = null;
        HashSet<Guid>? sharedInstances = null;
        foreach (var routine in routines)
        foreach (var rung in routine.Rungs)
        {
            // A bare parallel path carries the incoming power straight to the join.
            // Only the rung as a whole must contain an instruction.
            var hasInstruction = false;
            foreach (var path in Paths(rung.Body))
            foreach (var instruction in path.Elements.OfType<Instruction>())
            {
                hasInstruction = true;
                var definition = Catalog.Instruction(instruction.Definition);
                if (definition is null)
                {
                    yield return new(routine, rung, instruction, $"Unknown instruction {instruction.Definition}.");
                    continue;
                }
                var operandsValid = true;
                foreach (var operand in definition.Operands)
                {
                    if ((definition.Name == ShiftRegisterOutput.Name || definition.Name == ShiftRegisterInput.Name) &&
                        operand.Name == ShiftRegisterOutput.BitCount)
                    {
                        if (!ShiftRegisterOutput.TryGetBitCount(instruction, out _))
                            yield return new(routine, rung, instruction, $"{definition.Name} Bit Count must be a whole number from 1 to 32.");
                        continue;
                    }
                    if (operand.Optional && !instruction.Operands.ContainsKey(operand.Name)) continue;
                    var message = instruction.Operands.TryGetValue(operand.Name, out var binding)
                        ? TagReferences.Validate(project, routine, binding, operand)
                        : $"{definition.Name} needs a {operand.Name.ToLowerInvariant()}.";
                    if (message is not null)
                    {
                        operandsValid = false;
                        yield return new(routine, rung, instruction, message);
                    }
                }
                if (definition.Name != "HYS" && instruction.Hysteresis is not null)
                    yield return new(routine, rung, instruction, "Only HYS can have hysteresis settings.");
                if (operandsValid && definition.Name is ("CLAMP" or "HYS") &&
                    LiteralRangeError(instruction, project.Arithmetic) is { } rangeError)
                    yield return new(routine, rung, instruction, rangeError);
                if (instruction.Definition == "OSF" &&
                    instruction.Operands.TryGetValue("Storage", out var storage) &&
                    instruction.Operands.TryGetValue("Output", out var output) &&
                    storage.TagId == output.TagId && storage.Steps.SequenceEqual(output.Steps))
                    yield return new(routine, rung, instruction, "OSF requires distinct storage and output bits.");
                if (definition.Name == Sequencer.Name && Sequencer.Settings(instruction).Length is < 1 or > Sequencer.MaximumLength)
                    yield return new(routine, rung, instruction, $"SEQ Length must be between 1 and {Sequencer.MaximumLength}.");
                if (definition.Name == LeadLag.Name)
                {
                    var settings = LeadLag.Settings(instruction);
                    if (!Enum.IsDefined(settings.Rotation))
                        yield return new(routine, rung, instruction, "Select a valid LLC rotation mode.");
                    if (settings.StartDelayMs < 0 || settings.StopDelayMs < 0 || settings.ProofTimeMs < 0)
                        yield return new(routine, rung, instruction, "LLC delays and proof time must be zero or more milliseconds.");
                }
                else if (instruction.LeadLag is not null)
                    yield return new(routine, rung, instruction, "Only an LLC instruction can have lead-lag settings.");
                foreach (var (operand, tagId) in ExclusiveInstances(instruction))
                {
                    sharedInstances ??= IoConfiguration.Instructions(project).SelectMany(ExclusiveInstances)
                        .GroupBy(instance => instance.TagId).Where(group => group.Count() > 1)
                        .Select(group => group.Key).ToHashSet();
                    if (sharedInstances.Contains(tagId))
                        yield return new(routine, rung, instruction,
                            $"Each {definition.Name} instruction requires its own {Catalog.TypeName(project, new(operand.TypeId))} {(operand.WholeArray ? "array" : "tag")}.");
                }
                if (definition.Name is ShiftRegisterOutput.Name or ShiftRegisterInput.Name)
                {
                    tagWriters ??= CountTagWriters(project);
                    var signals = definition.Name == ShiftRegisterOutput.Name
                        ? ShiftRegisterOutput.SignalTags(instruction) : ShiftRegisterInput.OutputTags(instruction);
                    foreach (var tagId in signals.Distinct())
                        if (tagWriters.GetValueOrDefault(tagId).Total > 1)
                        {
                            var tagName = TagReferences.Display(project, routine, new(tagId, []));
                            yield return new(routine, rung, instruction, $"{definition.Name} signal {tagName} needs exclusive control of its tag.");
                        }
                }
                if (definition.Name == ShiftRegisterInput.Name &&
                    instruction.Operands.GetValueOrDefault(ShiftRegisterInput.SerialData) is { } dataSignal &&
                    ShiftRegisterInput.OutputTags(instruction).Contains(dataSignal.TagId))
                    yield return new(routine, rung, instruction, "SRI Serial Data, Clock, and Load need distinct tags.");
                if (MomentaryButton.Target(instruction) is Guid buttonTag)
                {
                    tagWriters ??= CountTagWriters(project);
                    var (total, unlatches) = tagWriters.GetValueOrDefault(buttonTag);
                    if (total - unlatches > 1)
                    {
                        var tagName = TagReferences.Display(project, routine, new(buttonTag, []));
                        yield return new(routine, rung, instruction, $"BTN tag {tagName} can be written by this button and OTU instructions only.");
                    }
                }
            }
            if (!hasInstruction) yield return new(routine, rung, null, "Empty rung.");
        }
    }

    private static string? LiteralRangeError(Instruction instruction, ArithmeticVersion arithmetic)
    {
        // Dynamic bounds use the same check when the instruction is powered.
        var hys = instruction.Definition == "HYS";
        if (instruction.Operands[hys ? "Low" : "Low Limit"].Literal is not { } low ||
            instruction.Operands[hys ? "High" : "High Limit"].Literal is not { } high) return null;
        return NumericInstructions.BoundsError(hys, NumericValue.FromLiteral(low, arithmetic),
            NumericValue.FromLiteral(high, arithmetic));
    }

    private static IEnumerable<(OperandDefinition Operand, Guid TagId)> ExclusiveInstances(Instruction instruction)
    {
        foreach (var operand in Catalog.Instruction(instruction.Definition)?.Operands ?? [])
            if (operand is { Access: OperandAccess.Instance, DirectTag: true } &&
                instruction.Operands.GetValueOrDefault(operand.Name) is { Literal: null, Steps.Count: 0 } binding &&
                binding.TagId != Guid.Empty)
                yield return (operand, binding.TagId);
    }

    private static Dictionary<Guid, (int Total, int Unlatches)> CountTagWriters(LadderProject project)
    {
        var counts = new Dictionary<Guid, (int Total, int Unlatches)>();
        foreach (var routine in project.Routines)
        foreach (var rung in routine.Rungs)
        foreach (var path in Paths(rung.Body))
        foreach (var instruction in path.Elements.OfType<Instruction>())
        foreach (var operand in Catalog.Instruction(instruction.Definition)?.Operands ?? [])
            if (operand.Access != OperandAccess.Read &&
                instruction.Operands.GetValueOrDefault(operand.Name) is { Literal: null, TagId: var tagId } && tagId != Guid.Empty)
            {
                var (total, unlatches) = counts.GetValueOrDefault(tagId);
                counts[tagId] = (total + 1, instruction.Definition == "OTU" ? unlatches + 1 : unlatches);
            }
        return counts;
    }

    public static bool CanDeclare(LadderProject project, TypeUse type) =>
        (type.Length is null or > 0) && (Catalog.Scalar(type.TypeId) is not null ||
            type.TypeId == Catalog.TimerId || type.TypeId == Catalog.CounterId || type.TypeId == Catalog.PidLoopId ||
            type.TypeId == Catalog.SequencerId || type.TypeId == Catalog.LeadLagId || type.TypeId == Catalog.LeadLagUnitId ||
            project.CustomTypes.Any(custom => custom.Id == type.TypeId));

    public static string? TypeError(LadderProject project)
    {
        // Older projects may already use these names for custom types.
        var names = new HashSet<string>(Catalog.Scalars.Select(type => type.Name)
            .Concat(Catalog.BuiltInStructures.Where(type => type.Id != Catalog.CounterId && type.Id != Catalog.PidLoopId &&
                    type.Id != Catalog.SequencerId && type.Id != Catalog.LeadLagId && type.Id != Catalog.LeadLagUnitId)
                .Select(type => type.Name)),
            StringComparer.OrdinalIgnoreCase);
        var finished = new HashSet<Guid>();
        var active = new HashSet<Guid>();
        foreach (var type in project.CustomTypes)
        {
            if (!TagReferences.IsName(type.Name) || !names.Add(type.Name))
                return $"Enter a unique type name for '{type.Name}'.";
            if (type.Members.Any(member => !TagReferences.IsName(member.Name) || !CanDeclare(project, member.Type)) ||
                type.Members.Select(member => member.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != type.Members.Count)
                return $"'{type.Name}' contains invalid or duplicate members.";
            if (HasCycle(type)) return $"'{type.Name}' would contain itself.";
        }

        return null;

        bool HasCycle(DataType type)
        {
            if (finished.Contains(type.Id)) return false;
            if (!active.Add(type.Id)) return true;
            foreach (var member in type.Members)
            {
                var child = project.CustomTypes.FirstOrDefault(candidate => candidate.Id == member.Type.TypeId);
                if (child is not null && HasCycle(child)) return true;
            }
            active.Remove(type.Id);
            finished.Add(type.Id);
            return false;
        }
    }

    public static string? ShapeError(LadderProject project)
    {
        if (string.IsNullOrWhiteSpace(project.Name) || project.Routines.Count == 0 || project.Revision == Guid.Empty)
            return "A project needs a name, revision, and at least one routine.";
        if (!Enum.IsDefined(project.Arithmetic)) return "The project has an unsupported arithmetic version.";
        if (project.CustomTypes.Any(type => type is null || type.Members.Any(member => member is null)) ||
            project.Routines.Any(routine => routine is null || routine.Rungs.Any(rung => rung is null)) ||
            project.IoBindings.Any(binding => binding is null))
            return "The project contains an empty record.";

        var ids = new HashSet<Guid>(Catalog.Scalars.Select(type => type.Id)
            .Concat(Catalog.BuiltInStructures.SelectMany(type => type.Members.Select(member => member.Id).Prepend(type.Id)))
            .Append(Catalog.SystemTag.Id));
        bool Add(Guid id) => id != Guid.Empty && ids.Add(id);

        if (!Add(project.Id) || project.CustomTypes.Any(type => !Add(type.Id) || type.Members.Any(member => !Add(member.Id))))
            return "The project contains duplicate or missing IDs.";
        var typeError = TypeError(project);
        if (typeError is not null) return typeError;

        bool ValidTags(List<Tag> tags) => tags.All(tag => tag is not null && Add(tag.Id) && TagReferences.IsTagName(tag.Name) &&
            CanDeclare(project, tag.Type) && ValidValue(tag.Type, tag.Value))
            && tags.Select(TagReferences.DisplayName).Distinct(StringComparer.OrdinalIgnoreCase).Count() == tags.Count;

        bool ValidValue(TypeUse type, TagValue? value)
        {
            if (value is null) return false;
            if (type.Length is int length)
                return value.Scalar is null && (value.Members is null or { Count: 0 }) &&
                    (value.Elements?.All(entry => entry.Key >= 0 && entry.Key < length && ValidValue(type.Element, entry.Value)) ?? true);

            if (value.Elements is { Count: > 0 }) return false;
            if (Catalog.Scalar(type.TypeId) is { } scalar)
                return (value.Members is null or { Count: 0 }) && Catalog.TryNormalizeValue(scalar, value.Scalar ?? "", out _);

            var members = Catalog.Structure(project, type.TypeId)!.Members;
            return value.Scalar is null && (value.Members?.All(entry => members.FirstOrDefault(member => member.Id == entry.Key) is { } member &&
                ValidValue(member.Type, entry.Value)) ?? true);
        }

        if (!ValidTags(project.GlobalTags)) return "Invalid or duplicate global tags.";
        if (project.Routines.Select(routine => routine.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != project.Routines.Count)
            return "Routine names must be unique.";

        foreach (var routine in project.Routines)
        {
            if (!Add(routine.Id) || !TagReferences.IsName(routine.Name) || !ValidTags(routine.PrivateTags))
                return "Invalid routine or private tags.";
            if (routine.PrivateTags.Any(tag => tag.IoScope.HasValue))
                return "Input and Output namespaces are only available for global tags.";
            foreach (var rung in routine.Rungs)
            {
                if (RungShapeError(rung, Add) is { } error) return error;
            }
        }

        return IoConfiguration.ShapeError(project);
    }

    public static bool HasRungShape(Rung rung)
    {
        var ids = new HashSet<Guid>();
        return RungShapeError(rung, id => id != Guid.Empty && ids.Add(id)) is null;
    }

    private static string? RungShapeError(Rung rung, Func<Guid, bool> add)
    {
        if (!add(rung.Id)) return "The project contains duplicate rung IDs.";
        foreach (var path in Paths(rung.Body))
        {
            if (!add(path.Id) || path.Elements.Any(element => element is null || !add(element.Id) ||
                element is Branch branch && (branch.Paths.Count < 2 || branch.Paths.Any(child => child is null)) ||
                element is Instruction op && op.Operands.Any(operand => operand.Value?.Steps is null)))
                return "The project contains invalid branch paths or duplicate instruction IDs.";
        }
        return null;
    }
}
