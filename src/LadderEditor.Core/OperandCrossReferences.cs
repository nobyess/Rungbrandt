namespace LadderEditor.Core;

public enum OperandReferenceMatch { Exact, Member, Overlap }

public sealed record OperandCrossReference(Routine Routine, Rung Rung, int RungNumber, Instruction Instruction,
    OperandDefinition Operand, OperandBinding Binding, OperandAccess Access, bool IsIndex, OperandReferenceMatch Match);

public static class OperandCrossReferences
{
    public static IEnumerable<OperandCrossReference> Find(LadderProject project, OperandBinding reference)
    {
        if (reference.Literal is not null || reference.TagId == Guid.Empty || reference.Steps is null)
            yield break;

        IEnumerable<Routine> routines = project.Routines;
        if (reference.TagId != Catalog.SystemTag.Id && !project.GlobalTags.Any(tag => tag.Id == reference.TagId))
            routines = routines.Where(routine => routine.PrivateTags.Any(tag => tag.Id == reference.TagId));

        foreach (var routine in routines)
        for (var rungIndex = 0; rungIndex < routine.Rungs.Count; rungIndex++)
        {
            var rung = routine.Rungs[rungIndex];
            foreach (var path in ProjectRules.Paths(rung.Body))
            foreach (var instruction in path.Elements.OfType<Instruction>())
            foreach (var operand in Catalog.Instruction(instruction.Definition)?.Operands ?? [])
            {
                if (instruction.Operands.GetValueOrDefault(operand.Name) is not { Literal: null, Steps: { } steps } binding)
                    continue;
                if (binding.TagId == reference.TagId && MatchPaths(reference.Steps, steps) is { } match)
                    yield return new(routine, rung, rungIndex + 1, instruction, operand, binding, operand.Access, false, match);
                if (steps.Any(step => step is IndexStep { Index: null, IndexTagId: var id } && id == reference.TagId))
                    yield return new(routine, rung, rungIndex + 1, instruction, operand, binding, OperandAccess.Read, true,
                        reference.Steps.Count == 0 ? OperandReferenceMatch.Exact : OperandReferenceMatch.Overlap);
            }
        }
    }

    private static OperandReferenceMatch? MatchPaths(IReadOnlyList<ReferenceStep> query, IReadOnlyList<ReferenceStep> binding)
    {
        var dynamicOverlap = false;
        for (var step = 0; step < Math.Min(query.Count, binding.Count); step++)
        {
            if (query[step] == binding[step]) continue;
            if (query[step] is not IndexStep first || binding[step] is not IndexStep second ||
                (first.Index.HasValue && second.Index.HasValue))
                return null;
            dynamicOverlap = true;
        }

        if (dynamicOverlap || query.Count > binding.Count) return OperandReferenceMatch.Overlap;
        return query.Count < binding.Count ? OperandReferenceMatch.Member : OperandReferenceMatch.Exact;
    }
}

public static partial class TagReferences
{
    public static bool TryParseReference(LadderProject project, Routine routine, string text,
        out OperandBinding? binding, out ResolvedReference resolved)
    {
        try
        {
            binding = Parse(project, routine, text, out resolved);
            return true;
        }
        catch (FormatException)
        {
            binding = null;
            resolved = default;
            return false;
        }
    }
}
