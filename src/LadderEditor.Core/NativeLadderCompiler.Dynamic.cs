using System.Text;

namespace LadderEditor.Core;

public static partial class NativeLadderCompiler
{
    private sealed partial class Builder
    {
        private sealed record DynamicProjection(Guid TagId, ReferenceStep[] Path, Slot[] Targets, int Id)
        {
            public string Table => $"plcArrayTargets{Id}";
            public ScalarType Type => Targets[0].Watch.Type;
            public string CppType => NativeCppType(Type);
        }

        private sealed record DynamicLocation(Slot Index, DynamicProjection Projection)
        {
            public IReadOnlyList<Slot> Targets => Projection.Targets;
            public int Count => Projection.Targets.Length;
            public ScalarType Type => Projection.Type;
            public string ValueAt(string index) => $"*static_cast<{Projection.CppType}*>(pgm_read_ptr(&{Projection.Table}[{index}]))";
        }

        private readonly List<DynamicProjection> _dynamicProjections = [];
        private readonly Dictionary<int, int[]> _dynamicAccumulatorMaps = [];
        private int _dynamicAccessCount;
        private bool _hasDynamicOneShot;

        private static bool HasDynamicIndex(OperandBinding binding) =>
            binding.Steps.Any(step => step is IndexStep { IndexTagId: not null });

        private DynamicLocation GetDynamicLocation(Guid tagId, IReadOnlyList<ReferenceStep> steps)
        {
            var indexStep = -1;
            var indexTag = Guid.Empty;
            for (var i = 0; i < steps.Count; i++)
            {
                if (steps[i] is not IndexStep { IndexTagId: Guid id }) continue;
                if (indexStep >= 0)
                    throw new InvalidDataException("Arduino Native Code supports one variable array index per operand.");
                indexStep = i;
                indexTag = id;
            }

            if (indexStep < 0)
                throw new InvalidDataException("The operand does not contain a variable array index.");
            var index = FindSlot(indexTag, []);
            if (index.Watch.Type.Id != Catalog.Dint && index.Watch.Type.Id != Catalog.Udint)
                throw new InvalidDataException("Arduino Native Code requires a DINT or UDINT variable array index.");

            var path = steps.ToArray();
            // Use the same projection for any index tag selecting this array and element path.
            path[indexStep] = new IndexStep(null);
            var projection = _dynamicProjections.FirstOrDefault(item => item.TagId == tagId && item.Path.SequenceEqual(path));
            if (projection is null)
            {
                // AddTag flattens each array in ascending index order.
                var targets = _tagSlots.GetValueOrDefault(tagId)?.Where(slot => Matches(slot.Watch.Binding.Steps)).ToArray() ?? [];
                if (targets.Length == 0)
                    throw new InvalidDataException("The array operand does not select native BOOL, DINT, UDINT, or REAL storage.");
                projection = new(tagId, path, targets, _dynamicProjections.Count);
                _dynamicProjections.Add(projection);
            }
            return new(index, projection);

            bool Matches(IReadOnlyList<ReferenceStep> candidate)
            {
                if (candidate.Count != path.Length) return false;
                for (var i = 0; i < path.Length; i++)
                    if (i == indexStep ? candidate[i] is not IndexStep { Index: not null } : candidate[i] != path[i])
                        return false;
                return true;
            }
        }

        private string EmitDynamicIndex(DynamicLocation location, StringBuilder output, int depth)
        {
            var index = $"plcArrayIndex{_dynamicAccessCount++}";
            // Negative DINTs also fall outside the array after the unsigned cast.
            Emit(output, depth, $"const uint32_t {index} = static_cast<uint32_t>({location.Index.Variable});");
            Emit(output, depth, $"if ({index} >= UINT32_C({location.Count})) {{ plcFaulted = true; return; }}");
            return index;
        }

        private string BindDynamicScalar(DynamicLocation location, StringBuilder output, int depth)
        {
            var index = EmitDynamicIndex(location, output, depth);
            var value = $"plcArrayValue{_dynamicAccessCount - 1}";
            Emit(output, depth, $"auto& {value} = {location.ValueAt(index)};");
            Emit(output, depth, $"(void){value};");
            return value;
        }

        private string BindDintLocation(OperandBinding binding, int depth)
        {
            if (HasDynamicIndex(binding))
            {
                var location = GetDynamicLocation(binding.TagId, binding.Steps);
                if (location.Type.Id == Catalog.Dint) return BindDynamicScalar(location, _scan, depth);
            }
            else
            {
                var slot = FindSlot(binding.TagId, binding.Steps);
                if (slot.Watch.Type.Id == Catalog.Dint) return slot.Variable;
            }
            throw new InvalidDataException("Arduino Native Code numeric instructions require DINT tag operands.");
        }

        private void WriteDynamicReferences(StringBuilder code)
        {
            foreach (var projection in _dynamicProjections)
                code.AppendLine($"static {projection.CppType}* const {projection.Table}[] PROGMEM = " +
                    $"{{ {string.Join(", ", projection.Targets.Select(slot => $"&{slot.Variable}"))} }};");
            foreach (var (id, flags) in _dynamicAccumulatorMaps)
                code.AppendLine($"static const uint16_t plcArrayAccumulators{id}[] PROGMEM = {{ {string.Join(", ", flags)} }};");
        }

        private string DynamicAccumulatorFlag(DynamicLocation location, string index, int depth)
        {
            var flags = location.Targets.Select(slot => RegisterAccumulator(slot.Watch.Id)).ToArray();
            var flag = $"plcArrayAccumulator{_dynamicAccessCount - 1}";
            if (flags.Where((value, position) => value != flags[0] + position).Any())
            {
                var id = location.Projection.Id;
                _dynamicAccumulatorMaps.TryAdd(id, flags);
                Emit(_scan, depth, $"const uint16_t {flag} = pgm_read_word(&plcArrayAccumulators{id}[{index}]);");
            }
            else
                Emit(_scan, depth, $"const uint16_t {flag} = {flags[0]} + {index};");
            return $"(plcWrittenAccumulators[{flag} / 8] & (1u << ({flag} % 8))) != 0";
        }
    }
}
