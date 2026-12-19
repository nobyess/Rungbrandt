using System.Globalization;
using System.Text.RegularExpressions;

namespace LadderEditor.Core;

public readonly record struct ResolvedReference(TypeUse Type, bool ReadOnly);
public sealed record TagChoice(string Reference, string Scope, TypeUse Type, string? BrowseSuffix);
public sealed record LiveValueRead(Guid RoutineId, IReadOnlyList<OperandBinding> References);
public sealed record LiveValueWrite(Guid Revision, Guid RoutineId, OperandBinding Reference, string? Value, bool Toggle = false);

public static partial class TagReferences
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    internal const string UnmappedControlTagError = "Choose a Private or Global BOOL without an I/O binding.";
    private const string SwitchTagError = "Choose an unmapped Private or Global BOOL or an integer bit such as Controls.0.";

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z_0-9]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();

    [GeneratedRegex(@"\G(?:\.([A-Za-z_][A-Za-z_0-9]*|[0-9]+)|\[([^\[\]]+)\])", RegexOptions.CultureInvariant)]
    private static partial Regex Segment();

    public static bool IsName(string name) => Identifier().IsMatch(name);

    public static bool IsTagName(string name) => IsName(name) &&
        !Names.Equals(name, "System") && !Names.Equals(name, "Global") && !Names.Equals(name, "Private");

    public static string DisplayName(Tag tag) => tag.IoScope is { } scope ? $"{scope}.{tag.Name}" : tag.Name;

    public static string? ValueWriteError(OperandBinding binding) =>
        binding.TagId == Catalog.SystemTag.Id ? "System values are read-only." :
        Sequencer.IsStatus(binding) ? "SEQ status values are read-only." :
        LeadLag.IsStatus(binding) ? "LLC status values are read-only." :
        binding.Steps.OfType<IndexStep>().Any(step => step.IndexTagId.HasValue) ?
            "Live writes require a fixed array index." : null;

    public static string? ValueWriteError(LadderProject project, OperandBinding binding) =>
        ValueWriteError(binding) ?? (ShiftRegisterOutput.OwnsSignalTag(project, binding.TagId) ||
            ShiftRegisterInput.OwnsOutputTag(project, binding.TagId) ?
            ShiftRegisterOutput.SignalWriteError : MomentaryButton.OwnsTag(project, binding.TagId) ?
                MomentaryButton.TagWriteError : null);

    // Collect the BOOLs whose startup state belongs to an instruction. One pass covers
    // every routine and branch, so the tag browser can check each row by tag ID.
    public static IReadOnlySet<Guid> InstructionOwnedTags(LadderProject project)
    {
        var ids = new HashSet<Guid>();
        foreach (var instruction in IoConfiguration.Instructions(project))
        {
            // BTN starts released. A maintained SW or a regular coil (OTE) still
            // allows a saved initial value even though it can write the same kind of tag.
            if (MomentaryButton.Target(instruction) is Guid button) ids.Add(button);
            // Only the signals driven by the shift register belong here. Its DINT
            // data word and the SRI serial input keep their usual value rules.
            else if (instruction.Definition == ShiftRegisterOutput.Name) ids.UnionWith(ShiftRegisterOutput.SignalTags(instruction));
            else if (instruction.Definition == ShiftRegisterInput.Name) ids.UnionWith(ShiftRegisterInput.OutputTags(instruction));
        }
        return ids;
    }

    private static IEnumerable<Tag> Tags(LadderProject project, Routine routine) =>
        routine.PrivateTags.Concat(project.GlobalTags).Append(Catalog.SystemTag);

    private static Tag? Find(LadderProject project, Routine routine, Guid id) =>
        Tags(project, routine).FirstOrDefault(tag => tag.Id == id);

    private static string? ScopeName(string value) =>
        Names.Equals(value, "Global") ? "Global" : Names.Equals(value, "Private") ? "Private" :
        Names.Equals(value, "Input") ? "Input" : Names.Equals(value, "Output") ? "Output" : null;

    private static IEnumerable<Tag> ScopedTags(LadderProject project, Routine routine, string scope) => scope switch
    {
        "Global" => project.GlobalTags.Where(tag => tag.IoScope is null),
        "Private" => routine.PrivateTags,
        "Input" => project.GlobalTags.Where(tag => tag.IoScope == IoDirection.Input),
        "Output" => project.GlobalTags.Where(tag => tag.IoScope == IoDirection.Output),
        _ => []
    };

    private static Tag Find(LadderProject project, Routine routine, string name)
    {
        var tags = name.Split('.', 2);
        if (tags.Length == 2)
        {
            return ScopedTags(project, routine, ScopeName(tags[0]) ?? "").FirstOrDefault(tag => Names.Equals(tag.Name, tags[1])) ??
                throw new FormatException($"Unknown tag '{name}'.");
        }

        var matches = Tags(project, routine).Where(tag => tag.IoScope is null && Names.Equals(tag.Name, name)).ToList();
        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new FormatException($"Unknown tag '{name}'."),
            _ => throw new FormatException($"Choose Global.{name} or Private.{name}.")
        };
    }

    public static bool TryBind(LadderProject project, Routine routine, string text, OperandDefinition operand,
        out OperandBinding? binding, out string error)
    {
        binding = null;
        try
        {
            if (TryNormalizeLiteral(operand, project.Arithmetic, text, out var literal))
            {
                if (ValidateNumericLiteral(operand, project.Arithmetic, literal) is { } literalError)
                    throw new FormatException(literalError);
                binding = new(Guid.Empty, [], literal);
                error = "";
                return true;
            }
            if (operand.LiteralOnly) throw new FormatException($"{operand.Name} requires a whole number.");
            if ((operand.IntegerOnly || operand.DintLiteral) && text.AsSpan().TrimStart() is [var first, ..] &&
                (char.IsAsciiDigit(first) || first is '+' or '-' or '.'))
                throw new FormatException(IntegerLiteralError(operand));
            var result = Parse(project, routine, text, out var resolved);
            CheckOperand(project, resolved, operand, result.Steps);
            CheckRoot(project, Find(project, routine, result.TagId)!, operand);
            binding = result;
            error = "";
            return true;
        }
        catch (FormatException exception)
        {
            error = exception.Message;
            return false;
        }
    }

    private static OperandBinding Parse(LadderProject project, Routine routine, string text, out ResolvedReference resolved)
    {
        text = text.Trim();
        var offset = RootEnd(text, 0);
        var rootStart = 0;
        if (offset < text.Length && text[offset] == '.' && ScopeName(text[..offset]) is { } scope)
        {
            var next = RootEnd(text, offset + 1);
            // Older projects could use Input or Output as the name of a structure. An explicit
            // I/O tag takes precedence, while the old structure can also use Global/Private.
            var legacyRoot = scope is "Input" or "Output" &&
                Tags(project, routine).Any(tag => tag.IoScope is null && Names.Equals(tag.Name, scope));
            if (!legacyRoot || ScopedTags(project, routine, scope).Any(tag => Names.Equals(tag.Name, text[(offset + 1)..next])))
            {
                rootStart = offset + 1;
                offset = next;
            }
        }
        if (!IsName(text[rootStart..offset])) throw new FormatException("Enter a tag name.");

        var root = Find(project, routine, text[..offset]);
        var steps = new List<ReferenceStep>();
        resolved = RootType(root);

        while (offset < text.Length)
        {
            var segment = Segment().Match(text, offset);
            if (!segment.Success)
                throw new FormatException($"Invalid reference near '{text[offset..]}'.");

            ReferenceStep step;
            if (segment.Groups[2].Success)
            {
                var index = segment.Groups[2].Value.Trim();
                step = int.TryParse(index, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                    ? new IndexStep(value)
                    : new IndexStep(null, Find(project, routine, index).Id);
            }
            else
            {
                var name = segment.Groups[1].Value;
                step = int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var bit)
                    ? new BitStep(bit)
                    : new MemberStep(Catalog.Structure(project, resolved.Type.TypeId)?.Members
                        .FirstOrDefault(member => Names.Equals(member.Name, name))?.Id ??
                        throw new FormatException($"Unknown member '{name}'."));
            }

            resolved = Advance(project, routine, resolved, step);
            steps.Add(step);
            offset += segment.Length;
        }

        return new(root.Id, steps);
    }

    private static int RootEnd(string text, int offset)
    {
        while (offset < text.Length && text[offset] is not ('.' or '[')) offset++;
        return offset;
    }

    private static ResolvedReference RootType(Tag tag) =>
        new(tag.Type, tag.Id == Catalog.SystemTag.Id || tag.IoScope == IoDirection.Input);

    private static ResolvedReference Advance(LadderProject project, Routine routine, ResolvedReference current, ReferenceStep step)
    {
        switch (step)
        {
            case IndexStep index:
                if (current.Type.Length is not int length) throw new FormatException("This value is not an array.");
                if (index.Index is int literal && (index.IndexTagId.HasValue || literal < 0 || literal >= length))
                    throw new FormatException($"Array index must be between 0 and {length - 1}.");
                if (!index.Index.HasValue && (index.IndexTagId is not Guid id ||
                    Find(project, routine, id) is not { } tag || tag.Type.IsArray || !Catalog.IsInteger(Catalog.Scalar(tag.Type.TypeId))))
                    throw new FormatException("Index must refer to a scalar integer tag.");
                return current with { Type = current.Type.Element };
            case MemberStep member:
                if (current.Type.IsArray) throw new FormatException("Select an array element first.");
                var field = Catalog.Structure(project, current.Type.TypeId)?.Members.SingleOrDefault(m => m.Id == member.MemberId) ??
                    throw new FormatException("The structure member no longer exists.");
                return new(field.Type, current.ReadOnly || field.ReadOnly);
            case BitStep bit:
                var scalar = Catalog.Scalar(current.Type.TypeId);
                if (current.Type.IsArray || !Catalog.IsInteger(scalar))
                    throw new FormatException("Bit access requires a scalar integer.");
                var bits = scalar!.Bits;
                if (bit.Bit < 0 || bit.Bit >= bits)
                    throw new FormatException($"Bit number must be between 0 and {bits - 1}.");
                return current with { Type = new(Catalog.Bool) };
            default:
                throw new FormatException("Unknown reference step.");
        }
    }

    private static void CheckOperand(LadderProject project, ResolvedReference reference, OperandDefinition operand,
        IReadOnlyList<ReferenceStep> steps)
    {
        if (operand.LiteralOnly) throw new FormatException($"{operand.Name} requires a whole number.");
        if (operand.DirectTag && steps.Count != 0 && !(operand.AllowDirectBit && steps is [BitStep]))
        {
            if (operand.AllowDirectBit) throw new FormatException(SwitchTagError);
            throw new FormatException(operand.Access == OperandAccess.Instance
                ? $"{operand.Name} requires a whole {OperandTypeName(project, operand)} tag."
                : $"{operand.Name} requires a whole scalar tag.");
        }
        if (!MatchesType(reference.Type, operand))
            throw new FormatException(operand.AllowDirectBit ? SwitchTagError :
                operand.IntegerOnly ? $"{operand.Name} requires an integer scalar." :
                operand.Numeric ? $"{operand.Name} requires a numeric scalar." :
                $"{operand.Name} requires {OperandTypeName(project, operand)}.");
        if (reference.ReadOnly && operand.Access != OperandAccess.Read)
            throw new FormatException($"{operand.Name} requires a writable tag.");
    }

    private static void CheckRoot(LadderProject project, Tag root, OperandDefinition operand)
    {
        if (operand.UnmappedTag && !IsUnmappedInternalTag(project, root))
            throw new FormatException(operand.AllowDirectBit ? SwitchTagError : UnmappedControlTagError);
    }

    private static bool IsUnmappedInternalTag(LadderProject project, Tag tag) =>
        tag.IoScope is null && !project.IoBindings.Any(binding => binding.GlobalTagId == tag.Id);

    public static string OperandTypeName(LadderProject project, OperandDefinition operand)
    {
        if (operand.IntegerOnly) return "Integer";
        if (operand.Numeric) return "Numeric";
        var name = Catalog.TypeName(project, new(operand.TypeId));
        if (operand.WholeArray) return $"{name} array (1–{operand.MaxArrayLength})";
        return operand.AlternateTypeId is { } alternate ? $"{name} or {Catalog.TypeName(project, new(alternate))}" : name;
    }

    private static bool MatchesType(TypeUse type, OperandDefinition operand) =>
        (operand.WholeArray ? type.Length is > 0 && type.Length <= operand.MaxArrayLength : !type.IsArray) &&
        MatchesElementType(type.TypeId, operand);

    private static bool MatchesElementType(Guid typeId, OperandDefinition operand)
    {
        if (operand.IntegerOnly) return Catalog.IsInteger(Catalog.Scalar(typeId));
        if (operand.Numeric) return Catalog.IsNumeric(Catalog.Scalar(typeId));
        return typeId == operand.TypeId || typeId == operand.AlternateTypeId;
    }

    private static bool TryNormalizeLiteral(OperandDefinition operand, ArithmeticVersion arithmetic, string text, out string normalized)
    {
        normalized = "";
        if (!operand.AllowsLiteral) return false;
        if (!operand.LiteralOnly && !operand.IntegerOnly && !operand.DintLiteral)
            return NumericValue.TryLiteral(text, out normalized, arithmetic);
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer)) return false;
        normalized = integer.ToString(CultureInfo.InvariantCulture);
        return true;
    }

    private static string IntegerLiteralError(OperandDefinition operand) => operand.DintLiteral
        ? $"{operand.Name} requires a DINT tag or a whole number from -2147483648 to 2147483647."
        : operand.AllowsLiteral
        ? $"{operand.Name} requires an integer scalar tag or a DINT literal."
        : $"{operand.Name} requires a writable integer scalar tag.";

    private static string? ValidateNumericLiteral(OperandDefinition operand, ArithmeticVersion arithmetic, string literal) =>
        operand.Numeric && !operand.IntegerOnly ? NumericValue.ValidateLiteral(literal, arithmetic) : null;

    public static string? Validate(LadderProject project, Routine routine, OperandBinding binding, OperandDefinition operand)
    {
        try
        {
            if (binding.Literal is { } literal)
            {
                if (binding.TagId != Guid.Empty || binding.Steps.Count != 0 || !TryNormalizeLiteral(operand, project.Arithmetic, literal, out _))
                    return operand.IntegerOnly || operand.DintLiteral ? IntegerLiteralError(operand) : $"{operand.Name} requires a compatible tag or numeric value.";
                return ValidateNumericLiteral(operand, project.Arithmetic, literal);
            }
            if (operand.LiteralOnly) throw new FormatException($"{operand.Name} requires a whole number.");
            var root = Find(project, routine, binding.TagId) ?? throw new FormatException("The tag no longer exists in this scope.");
            var reference = RootType(root);
            foreach (var step in binding.Steps)
                reference = Advance(project, routine, reference, step);
            CheckOperand(project, reference, operand, binding.Steps);
            CheckRoot(project, root, operand);
            return null;
        }
        catch (FormatException exception)
        {
            return exception.Message;
        }
    }

    public static (Tag Root, OperandBinding Reference, ScalarType? BitStorage)? ResolveValueTarget(LadderProject project, Routine routine,
        OperandBinding binding, OperandDefinition operand) => ResolveValueTarget(project, routine, binding, operand, null, out _);

    public static (Tag Root, OperandBinding Reference, ScalarType? BitStorage, ResolvedReference Resolved)? ResolveValueTarget(
        LadderProject project, Routine routine, OperandBinding binding) => ResolveValueTarget(project, routine, binding, null, out _);

    public static string? ReadScalarValue(LadderProject project, Routine routine, OperandBinding binding) =>
        ReadScalarValue(project, routine, binding, null);

    internal static string? ReadScalarValue(LadderProject project, Routine routine, OperandBinding binding, Tag? system)
    {
        if (binding?.Steps is null || ResolveValueTarget(project, routine, binding, system, out _) is not { } target ||
            target.Resolved.Type.IsArray || Catalog.Scalar(target.Resolved.Type.TypeId) is not { } type) return null;
        if (type.Kind == ValueKind.Boolean)
            return BooleanOperandValue.Read(target.Root, target.Reference, target.BitStorage)?.Value is bool value
                ? value ? "true" : "false" : null;
        return Catalog.ScalarValue(type, target.Root.Value.AtPath(target.Reference.Steps));
    }

    internal static (Tag Root, OperandBinding Reference, ScalarType? BitStorage)? ResolveValueTarget(LadderProject project, Routine routine,
        OperandBinding binding, OperandDefinition operand, Tag? systemTag, out string? error)
    {
        var target = ResolveValueTarget(project, routine, binding, systemTag, out error);
        if (target is not { } value) return null;
        try
        {
            CheckOperand(project, value.Resolved, operand, binding.Steps);
            CheckRoot(project, value.Root, operand);
            return (value.Root, value.Reference, value.BitStorage);
        }
        catch (FormatException exception)
        {
            error = exception.Message;
            return null;
        }
    }

    internal static (Tag Root, OperandBinding Reference, ScalarType? BitStorage, ResolvedReference Resolved)? ResolveValueTarget(
        LadderProject project, Routine routine, OperandBinding binding, Tag? systemTag, out string? error)
    {
        error = null;
        var root = binding.TagId == Catalog.SystemTag.Id ? systemTag : Find(project, routine, binding.TagId);
        if (root is null)
        {
            error = "The tag no longer exists in this scope.";
            return null;
        }
        var reference = RootType(root);
        var steps = new List<ReferenceStep>(binding.Steps.Count);
        ScalarType? bitStorage = null;
        try
        {
            foreach (var step in binding.Steps)
            {
                var concrete = step;
                if (step is IndexStep { Index: null, IndexTagId: Guid indexTagId })
                {
                    Advance(project, routine, reference, step);
                    var indexTag = Find(project, routine, indexTagId)!;
                    var value = Catalog.ScalarValue(Catalog.Scalar(indexTag.Type.TypeId)!, indexTag.Value);
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) ||
                        reference.Type.Length is int length && (index < 0 || index >= length))
                        throw new FormatException($"{indexTag.Name} is {value}. The array index must be between 0 and {reference.Type.Length - 1}.");
                    concrete = new IndexStep(index);
                }
                if (concrete is BitStep) bitStorage = Catalog.Scalar(reference.Type.TypeId);
                reference = Advance(project, routine, reference, concrete);
                steps.Add(concrete);
            }
            return (root, new(root.Id, steps), bitStorage, reference);
        }
        catch (FormatException exception)
        {
            error = exception.Message;
            return null;
        }
    }

    private static string DisplayRoot(LadderProject project, Routine routine, Tag tag)
    {
        if (tag.Id == Catalog.SystemTag.Id || tag.IoScope.HasValue) return DisplayName(tag);
        var privateTag = routine.PrivateTags.Contains(tag);
        var otherScope = privateTag ? project.GlobalTags : routine.PrivateTags;
        var scope = ScopeName(tag.Name);
        var isIoScope = scope is "Input" or "Output" && ScopedTags(project, routine, scope).Any();
        return isIoScope || otherScope.Any(other => other.IoScope is null && Names.Equals(other.Name, tag.Name))
            ? $"{(privateTag ? "Private" : "Global")}.{tag.Name}" : tag.Name;
    }

    public static string? Description(LadderProject project, Routine routine, OperandBinding binding)
    {
        if (binding.Literal is not null || Find(project, routine, binding.TagId) is not { } root) return null;
        var description = root.Description;
        var reference = RootType(root);
        try
        {
            foreach (var step in binding.Steps)
            {
                if (step is MemberStep member && Catalog.Structure(project, reference.Type.TypeId)?.Members
                    .Find(field => field.Id == member.MemberId)?.Description is { } memberDescription &&
                    !string.IsNullOrWhiteSpace(memberDescription))
                    description = memberDescription;
                reference = Advance(project, routine, reference, step);
            }
        }
        catch (FormatException)
        {
            return null;
        }
        return string.IsNullOrWhiteSpace(description) ? null : description.Trim();
    }

    public static string Display(LadderProject project, Routine routine, OperandBinding binding)
    {
        if (binding.Literal is { } literal) return literal;
        if (Find(project, routine, binding.TagId) is not { } root) return "<missing tag>";
        var text = DisplayRoot(project, routine, root);
        var reference = RootType(root);

        foreach (var step in binding.Steps)
        {
            text += step switch
            {
                MemberStep member => "." + (Catalog.Structure(project, reference.Type.TypeId)?.Members
                    .FirstOrDefault(field => field.Id == member.MemberId)?.Name ?? "<missing member>"),
                IndexStep index when index.Index is int i => $"[{i}]",
                IndexStep index when index.IndexTagId is Guid id && Find(project, routine, id) is { } tag =>
                    $"[{DisplayRoot(project, routine, tag)}]",
                IndexStep => "[<missing index>]",
                BitStep bit => $".{bit.Bit}",
                _ => "<?>"
            };

            try { reference = Advance(project, routine, reference, step); }
            catch (FormatException) { break; }
        }

        return text;
    }

    public static IReadOnlyList<TypeUse> TagCreationTypes(LadderProject project, OperandDefinition operand)
    {
        if (operand.LiteralOnly) return [];
        if (operand.WholeArray)
            return Enumerable.Range(1, operand.MaxArrayLength).Select(length => new TypeUse(operand.TypeId, length)).ToArray();
        IEnumerable<TypeUse> types = operand.Numeric ? Catalog.Scalars.Select(type => new TypeUse(type.Id)) :
            operand.AlternateTypeId is { } alternate ? [new(operand.TypeId), new(alternate)] : [new(operand.TypeId)];
        return types.Where(type => MatchesType(type, operand) && ProjectRules.CanDeclare(project, type)).ToArray();
    }

    public static IReadOnlyList<TagChoice> PickerChoices(LadderProject project, Routine routine, string text, OperandDefinition? operand = null)
    {
        if (operand?.LiteralOnly == true) return [];
        text = text.Trim();
        var open = text.LastIndexOf('[');
        var close = text.LastIndexOf(']');
        var dot = text.LastIndexOf('.');
        var scope = dot >= 0 ? ScopeName(text[..dot]) : null;
        if (scope is "Input" or "Output" && !ScopedTags(project, routine, scope).Any() &&
            Tags(project, routine).Any(tag => tag.IoScope is null && Names.Equals(tag.Name, scope)))
            scope = null;
        var atRoot = open < 0 && (dot < 0 || scope is not null);
        if (operand?.DirectTag == true && !atRoot && (!operand.AllowDirectBit || open >= 0)) return [];

        try
        {
            if (open > close)
            {
                var parent = Parse(project, routine, text[..open], out var reference);
                if (reference.Type.Length is not int length) return [];
                var item = reference with { Type = reference.Type.Element };
                var indices = Tags(project, routine).Where(tag => !tag.Type.IsArray && Catalog.IsInteger(Catalog.Scalar(tag.Type.TypeId)))
                    .Select(tag => DisplayRoot(project, routine, tag))
                    .Concat(Enumerable.Range(0, Math.Min(length, 12)).Select(i => i.ToString(CultureInfo.InvariantCulture)));
                var partialIndex = text[(open + 1)..].Trim();
                if (int.TryParse(partialIndex, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) && index >= 0 && index < length)
                    indices = indices.Append(partialIndex);
                return indices.Distinct(Names).Where(name => name.StartsWith(partialIndex, StringComparison.OrdinalIgnoreCase))
                    .Select(name => Choice($"{text[..(open + 1)]}{name}]", parent.TagId, item)).OfType<TagChoice>().ToList();
            }
            if (atRoot)
            {
                var tags = scope is not null ? ScopedTags(project, routine, scope) : Tags(project, routine);
                var query = dot >= 0 ? text[(dot + 1)..] : text;
                return tags.Where(tag => (scope is null ? DisplayName(tag) : tag.Name).Contains(query, StringComparison.OrdinalIgnoreCase))
                    .Select(tag => Choice(scope is null ? DisplayRoot(project, routine, tag) : $"{scope}.{tag.Name}",
                        tag.Id, RootType(tag)))
                    .OfType<TagChoice>().OrderBy(choice => choice.Reference, Names).ToList();
            }
            if (dot > close)
            {
                var parent = Parse(project, routine, text[..dot], out var reference);
                if (reference.Type.IsArray) return [];
                var scalar = Catalog.Scalar(reference.Type.TypeId);
                if (operand?.DirectTag == true && (parent.Steps.Count != 0 || !Catalog.IsInteger(scalar))) return [];
                var prefix = text[..(dot + 1)];
                var query = text[(dot + 1)..];
                if (Catalog.IsInteger(scalar))
                    return Enumerable.Range(0, scalar!.Bits).Select(bit => bit.ToString(CultureInfo.InvariantCulture))
                        .Where(bit => bit.StartsWith(query, StringComparison.Ordinal))
                        .Select(bit => Choice(prefix + bit, parent.TagId, new(new(Catalog.Bool), reference.ReadOnly)))
                        .OfType<TagChoice>().ToList();

                return (Catalog.Structure(project, reference.Type.TypeId)?.Members ?? [])
                    .Where(member => member.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
                    .Select(member => Choice(prefix + member.Name, parent.TagId, new(member.Type, reference.ReadOnly || member.ReadOnly)))
                    .OfType<TagChoice>().ToList();
            }
            var binding = Parse(project, routine, text, out var resolved);
            return Choice(text, binding.TagId, resolved) is { } complete ? [complete] : [];
        }
        catch (FormatException) { return []; }

        TagChoice? Choice(string path, Guid tagId, ResolvedReference reference)
        {
            if (operand is not null && !CanReach(project, reference, operand)) return null;
            if (operand?.UnmappedTag == true && Find(project, routine, tagId) is { } root && !IsUnmappedInternalTag(project, root))
                return null;
            var suffix = operand is not null
                ? MatchesType(reference.Type, operand) ? null : reference.Type.IsArray ? "[" : "."
                : reference.Type.IsArray ? "[" : Catalog.IsInteger(Catalog.Scalar(reference.Type.TypeId)) ||
                    Catalog.Structure(project, reference.Type.TypeId)?.Members.Count > 0 ? "." : null;
            var scopeName = tagId == Catalog.SystemTag.Id ? "System" :
                routine.PrivateTags.Any(tag => tag.Id == tagId) ? "Private" :
                project.GlobalTags.Find(tag => tag.Id == tagId)?.IoScope?.ToString() ?? "Global";
            return new(path, scopeName, reference.Type, suffix);
        }
    }

    private static bool CanReach(LadderProject project, ResolvedReference reference, OperandDefinition operand)
    {
        if (reference.ReadOnly && operand.Access != OperandAccess.Read) return false;
        if (operand.DirectTag) return MatchesType(reference.Type, operand) ||
            operand.AllowDirectBit && !reference.Type.IsArray && Catalog.IsInteger(Catalog.Scalar(reference.Type.TypeId));
        var id = reference.Type.TypeId;
        return MatchesElementType(id, operand) ||
            !operand.Numeric && operand.TypeId == Catalog.Bool && Catalog.IsInteger(Catalog.Scalar(id)) ||
            (Catalog.Structure(project, id)?.Members.Any(member =>
                CanReach(project, new(member.Type, reference.ReadOnly || member.ReadOnly), operand)) ?? false);
    }
}
