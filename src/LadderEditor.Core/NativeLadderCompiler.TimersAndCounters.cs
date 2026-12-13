using System.Text;

namespace LadderEditor.Core;

public static partial class NativeLadderCompiler
{
    private sealed partial class Builder
    {
        private bool _usesRetentiveTimer;
        private bool _usesCounter;

        private void EmitInstanceInstruction(string instruction, Routine routine, OperandDefinition operand, OperandBinding binding, int depth)
        {
            switch (instruction)
            {
                case "CTU":
                case "CTD":
                    EmitCounter(instruction, binding, depth);
                    break;
                case "RES":
                    EmitReset(routine, operand, binding, depth);
                    break;
                default:
                    EmitTimer(instruction, binding, depth);
                    break;
            }
        }

        private void EmitTimer(string instruction, OperandBinding binding, int depth)
        {
            var (variables, accumulatorWritten) = BindInstanceMembers(binding,
                [Catalog.TimerPresetId, Catalog.TimerAccumulatedId, Catalog.TimerEnabledId, Catalog.TimerTimingId, Catalog.TimerDoneId],
                depth, trackTimerWrites: true);
            var args = $"power, elapsed, {string.Join(", ", variables)}, {accumulatorWritten}";
            if (instruction == "RTO")
            {
                _usesRetentiveTimer = true;
                Emit(_scan, depth, $"if (!plcRetentiveTimer({args})) return;");
                return;
            }
            var onDelay = instruction == "TON" ? "true" : "false";
            Emit(_scan, depth, $"if (!plcTimer({onDelay}, {args})) return;");
        }

        private void EmitCounter(string instruction, OperandBinding binding, int depth)
        {
            _usesCounter = true;
            var countUp = instruction == "CTU";
            var edge = countUp ? Catalog.CounterCountUpId : Catalog.CounterCountDownId;
            var (variables, _) = BindInstanceMembers(binding,
                [Catalog.CounterPresetId, Catalog.CounterAccumulatedId, edge, Catalog.CounterDoneId,
                    Catalog.CounterOverflowId, Catalog.CounterUnderflowId], depth);
            Emit(_scan, depth, $"plcCount({(countUp ? "true" : "false")}, power, {string.Join(", ", variables)});");
        }

        private void EmitReset(Routine routine, OperandDefinition operand, OperandBinding binding, int depth)
        {
            // Check the declared operand type without reading a variable array index.
            var timer = TagReferences.Validate(project, routine, binding, operand with { AlternateTypeId = null }) is null;
            Guid[] members = timer
                ? [Catalog.TimerAccumulatedId, Catalog.TimerEnabledId, Catalog.TimerTimingId, Catalog.TimerDoneId]
                : [Catalog.CounterAccumulatedId, Catalog.CounterDoneId, Catalog.CounterOverflowId, Catalog.CounterUnderflowId];

            Emit(_scan, depth, "if (power) {");
            var (variables, _) = BindInstanceMembers(binding, members, depth + 1);
            Emit(_scan, depth + 1, $"{variables[0]} = 0;");
            foreach (var variable in variables.Skip(1)) Emit(_scan, depth + 1, $"{variable} = false;");
            Emit(_scan, depth, "}");
        }

        private (string[] Variables, string? AccumulatorWritten) BindInstanceMembers(OperandBinding binding, Guid[] members,
            int depth, bool trackTimerWrites = false)
        {
            var memberPaths = members.Select(id => binding.WithMember(id).Steps).ToArray();
            var accumulator = trackTimerWrites ? Array.IndexOf(members, Catalog.TimerAccumulatedId) : -1;
            if (HasDynamicIndex(binding))
            {
                var locations = memberPaths.Select(path => GetDynamicLocation(binding.TagId, path)).ToArray();
                var index = EmitDynamicIndex(locations[0], _scan, depth);
                return (locations.Select(location => location.ValueAt(index)).ToArray(),
                    accumulator >= 0 ? DynamicAccumulatorFlag(locations[accumulator], index, depth) : null);
            }

            var slots = memberPaths.Select(path => FindSlot(binding.TagId, path)).ToArray();
            var flag = accumulator >= 0 ? RegisterAccumulator(slots[accumulator].Watch.Id) : (int?)null;
            return (slots.Select(slot => slot.Variable).ToArray(), flag is int indexFlag
                ? $"({AccumulatorFlag(indexFlag)} & {AccumulatorMask(indexFlag)}) != 0" : null);
        }

        private void WriteTimerAndCounterHelpers(StringBuilder code)
        {
            if (_usesRetentiveTimer) code.AppendLine().AppendLine(RetentiveTimerHelper);
            if (_usesCounter) code.AppendLine().AppendLine(CounterHelper);
        }
    }

    private const string RetentiveTimerHelper = """
        static inline bool plcRetentiveTimer(bool power, uint32_t elapsed, const int32_t& pre, int32_t& acc,
                bool& en, bool& tt, bool& dn, bool accumulatorWritten) {
            if (pre < 0 || acc < 0) {
                plcFaulted = true;
                return false;
            }
            if (power) {
                if (acc < pre && en && !accumulatorWritten) acc = plcElapsed(pre, acc, elapsed);
                dn = acc >= pre;
            }
            en = power;
            tt = power && !dn;
            return true;
        }
        """;

    private const string CounterHelper = """
        static inline void plcCount(bool countUp, bool power, const int32_t& pre, int32_t& acc,
                bool& edge, bool& dn, bool& ov, bool& un) {
            if (power && !edge && !plcSystemFirstScan) {
                if (countUp) {
                    if (acc == INT32_MAX) { acc = INT32_MIN; ov = true; }
                    else ++acc;
                } else {
                    if (acc == INT32_MIN) { acc = INT32_MAX; un = true; }
                    else --acc;
                }
            }
            edge = power;
            dn = acc >= pre;
        }
        """;
}
