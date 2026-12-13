using System.Text;

namespace LadderEditor.Core;

public static partial class NativeLadderCompiler
{
    private sealed partial class Builder
    {
        private readonly List<(NativeWatchTag Watch, DynamicLocation Location)> _dynamicWatches = [];
        private IEnumerable<NativeWatchTag> DynamicWatches => _dynamicWatches.Select(entry => entry.Watch);

        private void PrepareDynamicWatches()
        {
            foreach (var routine in project.Routines)
            foreach (var instruction in routine.Rungs.SelectMany(rung => ProjectRules.Paths(rung.Body))
                .SelectMany(path => path.Elements).OfType<Instruction>())
            {
                var definition = Catalog.Instruction(instruction.Definition)!;
                var instance = definition.Operands.FirstOrDefault(operand => operand.Access == OperandAccess.Instance);
                foreach (var (name, binding) in instruction.Operands)
                {
                    if (!HasDynamicIndex(binding)) continue;
                    if (name != instance?.Name) AddWatch(routine, binding);
                    else if (definition.TimerOperand is not null)
                    {
                        AddWatch(routine, binding.WithMember(Catalog.TimerPresetId));
                        AddWatch(routine, binding.WithMember(Catalog.TimerAccumulatedId));
                    }
                    else if (definition.CounterOperand is not null)
                    {
                        AddWatch(routine, binding.WithMember(Catalog.CounterPresetId));
                        AddWatch(routine, binding.WithMember(Catalog.CounterAccumulatedId));
                    }
                }
            }
        }

        private void AddWatch(Routine routine, OperandBinding binding)
        {
            // The editor already reads integer bit watches from their parent slot.
            if (binding.Steps.LastOrDefault() is BitStep)
                binding = binding with { Steps = [.. binding.Steps.SkipLast(1)] };
            var location = GetDynamicLocation(binding.TagId, binding.Steps);
            var scope = location.Targets[0].Watch.RoutineId != Guid.Empty ? location.Targets[0].Watch.RoutineId : location.Index.Watch.RoutineId;
            if (_dynamicWatches.Any(entry => entry.Watch.RoutineId == scope && entry.Watch.Binding.TagId == binding.TagId &&
                entry.Watch.Binding.Steps.SequenceEqual(binding.Steps))) return;

            var id = _slots.Count + _bitWatches.Count + _dynamicWatches.Count;
            if (id >= ushort.MaxValue) throw new InvalidDataException("The sketch exceeds the native watch ID limit.");
            var name = TagReferences.Display(project, routine, binding);
            _dynamicWatches.Add((new((ushort)id, scope, binding, name, location.Type), location));
        }

        private void WriteDynamicWatchCases(StringBuilder code)
        {
            foreach (var (watch, location) in _dynamicWatches)
            {
                var value = location.ValueAt("index");
                var (kind, raw) = MonitorScalar(location.Type, value);
                Emit(code, 2, $"case {watch.Id}: {{");
                Emit(code, 3, $"const int32_t index = {location.Index.Variable};");
                Emit(code, 3, $"if (index < 0 || index >= {location.Count}) return false;");
                Emit(code, 3, $"kind = {kind};");
                Emit(code, 3, $"raw = {raw};");
                Emit(code, 3, "return true;");
                Emit(code, 2, "}");
            }
        }
    }
}
