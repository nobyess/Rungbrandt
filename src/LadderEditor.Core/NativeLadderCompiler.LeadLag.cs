using System.Text;

namespace LadderEditor.Core;

public static partial class NativeLadderCompiler
{
    private sealed partial class Builder
    {
        private readonly StringBuilder _leadLagClear = new();
        private bool HasLeadLag => _leadLagClear.Length > 0;

        private void WriteLeadLagHelpers(StringBuilder code)
        {
            if (!HasLeadLag) return;
            code.AppendLine().AppendLine(LeadLagHelper);
            code.AppendLine("static void plcClearLeadLag() {").Append(_leadLagClear).AppendLine("}");
        }

        private void EmitLeadLag(Instruction instruction, Routine routine, int depth)
        {
            var settings = LeadLag.Settings(instruction);
            var controller = instruction.Operands[LeadLag.Controller];
            var units = instruction.Operands[LeadLag.Units];
            var count = project.GlobalTags.Concat(routine.PrivateTags).Single(t => t.Id == units.TagId).Type.Length!.Value;
            var (members, _) = BindInstanceMembers(controller,
                [Catalog.LlRotateId, Catalog.LlResetId, Catalog.LlRunningId, Catalog.LlAvailableId,
                    Catalog.LlLeadIndexId, Catalog.LlInsufficientId, Catalog.LlSatisfiedId], depth);
            Guid[] fields = [Catalog.LlReadyId, Catalog.LlFeedbackId, Catalog.LlCommandId,
                Catalog.LlLeadId, Catalog.LlFailedId, Catalog.LlRuntimeId];

            // Clear transient outputs on boot, Stop and Fault. Runtime and failure latches survive Stop.
            Emit(_leadLagClear, 1, $"{members[2]} = {members[3]} = 0;");
            Emit(_leadLagClear, 1, $"{members[4]} = -1;");
            Emit(_leadLagClear, 1, $"{members[5]} = {members[6]} = false;");

            Emit(_scan, depth, "{");
            // Keep the existing scalar slots for online monitoring. Put only their addresses in flash.
            Emit(_scan, depth + 1, "static const PlcLeadLagUnit units[] PROGMEM = {");
            for (var i = 0; i < count; i++)
            {
                var (unit, _) = BindInstanceMembers(new(units.TagId, [new IndexStep(i)]), fields, depth);
                Emit(_leadLagClear, 1, $"{unit[2]} = {unit[3]} = false;");
                Emit(_scan, depth + 2, $"{{ &{string.Join(", &", unit)} }},");
            }
            Emit(_scan, depth + 1, "};");
            Emit(_scan, depth + 1, $"static PlcLeadLagTiming timing[{count}] = {{}};");
            var cyclic = settings.Rotation == LeadLagRotation.Cyclic;
            if (cyclic) Emit(_scan, depth + 1, $"static uint8_t startOrder[{count}] = {{}};");
            Emit(_scan, depth + 1, "static PlcLeadLagState group = {};");
            Emit(_scan, depth + 1, "int32_t demand = 0;");
            Emit(_scan, depth + 1, "if (power) {");
            var source = instruction.Operands.GetValueOrDefault(LeadLag.Demand) ?? controller.WithMember(Catalog.LlDemandId);
            var value = ReadDint(source, depth + 2);
            Emit(_scan, depth + 2, $"demand = {value};");
            Emit(_scan, depth + 1, "}");
            Emit(_scan, depth + 1, $"group.scan(units, timing, {(cyclic ? "startOrder" : "nullptr")}, {count}, power, elapsed, demand, {(int)settings.Rotation}, " +
                $"{IntegerLiteral(settings.StartDelayMs)}, {IntegerLiteral(settings.StopDelayMs)}, " +
                $"{IntegerLiteral(settings.ProofTimeMs)}, {string.Join(", ", members)});");
            Emit(_scan, depth, "}");
        }
    }

    private static readonly string LeadLagHelper = $$"""
        struct PlcLeadLagUnit {
            bool *readySlot, *feedbackSlot, *commandSlot, *leadSlot, *failedSlot;
            int32_t *runtimeSlot;

            bool ready() const { return *static_cast<bool*>(pgm_read_ptr(&readySlot)); }
            bool feedback() const { return *static_cast<bool*>(pgm_read_ptr(&feedbackSlot)); }
            bool& command() const { return *static_cast<bool*>(pgm_read_ptr(&commandSlot)); }
            bool& lead() const { return *static_cast<bool*>(pgm_read_ptr(&leadSlot)); }
            bool& failed() const { return *static_cast<bool*>(pgm_read_ptr(&failedSlot)); }
            int32_t& runtime() const { return *static_cast<int32_t*>(pgm_read_ptr(&runtimeSlot)); }
            bool eligible() const { return ready() && !failed(); }
        };

        struct PlcLeadLagTiming {
            int32_t unprovenMs;
            uint16_t fractionMs;
            bool hadFeedback;

            void accrue(int32_t& runtime, uint32_t elapsed) {
                // Split before adding so the remainder survives even a full millis() interval.
                const uint16_t ms = fractionMs + elapsed % 1000;
                fractionMs = ms % 1000;
                const int32_t seconds = elapsed / 1000 + ms / 1000;
                runtime = runtime > INT32_MAX - seconds ? INT32_MAX : runtime + seconds;
            }
        };

        struct PlcLeadLagState {
            enum { Fixed = {{(int)LeadLagRotation.Fixed}}, Cyclic = {{(int)LeadLagRotation.Cyclic}},
                   Runtime = {{(int)LeadLagRotation.Runtime}}, Manual = {{(int)LeadLagRotation.Manual}} };
            int32_t sinceStart, sinceStop;
            uint8_t cursor, nextStart;
            bool previousRotate, previousReset;

            // Visit in start priority order. Reverse selection is used for non-FIFO stops.
            static int8_t choose(const PlcLeadLagUnit* units, uint8_t count, uint8_t mode,
                                 uint8_t from, bool commanded, int8_t exclude = -1, bool reverse = false) {
                int8_t best = -1;
                for (uint8_t n = 0; n < count; ++n) {
                    const uint8_t i = mode == Fixed || mode == Runtime ? n : (from + n) % count;
                    if (i == exclude || units[i].command() != commanded || !units[i].eligible()) continue;
                    if (mode != Runtime || best < 0 ||
                        (reverse ? units[i].runtime() >= units[best].runtime() : units[i].runtime() < units[best].runtime()))
                        best = i;
                    if (mode != Runtime && !reverse) break;
                }
                return best;
            }

            void scan(const PlcLeadLagUnit* units, PlcLeadLagTiming* timing, uint8_t* startOrder, uint8_t count,
                      bool power, uint32_t elapsed, int32_t demand, uint8_t mode,
                      int32_t startDelay, int32_t stopDelay, int32_t proofTime, bool rotate, bool reset,
                      int32_t& running, int32_t& available, int32_t& leadIndex, bool& insufficient, bool& satisfied) {
                if (demand < 0) demand = 0;
                const bool first = plcSystemFirstScan;
                const bool clear = reset && !previousReset && !first;
                const bool advance = rotate && !previousRotate && !first && (mode == Cyclic || mode == Manual);
                previousReset = reset;
                previousRotate = rotate;
                sinceStart = first ? INT32_MAX : plcElapsed(INT32_MAX, sinceStart, elapsed);
                sinceStop = first ? INT32_MAX : plcElapsed(INT32_MAX, sinceStop, elapsed);
                running = available = 0;
                uint8_t commanded = 0;
                uint8_t previousCount = 0;
                const bool cyclic = mode == Cyclic;
                for (uint8_t i = 0; i < count; ++i) {
                    const auto& unit = units[i];
                    auto& timer = timing[i];
                    if (first) unit.command() = false;
                    if (unit.command()) ++previousCount;
                    if (clear) unit.failed() = false;
                    if (unit.runtime() < 0) unit.runtime() = 0;
                    if (unit.feedback()) {
                        ++running;
                        timer.accrue(unit.runtime(), elapsed);
                    }
                    if (!power || !unit.eligible() || !unit.command() || unit.feedback() ||
                        timer.hadFeedback || clear || proofTime == 0) timer.unprovenMs = 0;
                    else {
                        timer.unprovenMs = plcElapsed(proofTime, timer.unprovenMs, elapsed);
                        if (timer.unprovenMs >= proofTime) unit.failed() = true;
                    }
                    timer.hadFeedback = unit.feedback();
                    if (unit.eligible()) ++available;
                    if (!power || !unit.eligible()) unit.command() = false;
                    if (unit.command()) ++commanded;
                }

                // Remove failed or unavailable units without changing the survivors' order.
                if (cyclic && commanded < previousCount) {
                    uint8_t kept = 0;
                    for (uint8_t i = 0; i < previousCount; ++i) {
                        const uint8_t index = startOrder[i];
                        if (units[index].command()) startOrder[kept++] = index;
                    }
                }

                int8_t lead = cursor;
                if (!units[cursor].command()) {
                    if (cyclic) lead = commanded ? startOrder[0] : choose(units, count, Cyclic, nextStart, false);
                    else lead = choose(units, count, mode, cursor, commanded != 0);
                }
                if (advance && lead >= 0 && (demand > 0 || !previousCount)) {
                    const int8_t next = choose(units, count, Cyclic, lead + 1, commanded > 1, lead);
                    if (next >= 0) {
                        if (commanded == 1) {
                            units[lead].command() = false;
                            --commanded;
                        }
                        if (cyclic && !commanded) nextStart = next;
                        lead = next;
                    }
                }
                while (commanded > demand && sinceStop >= stopDelay) {
                    int8_t stop = lead;
                    if (cyclic) stop = startOrder[0];
                    else if (commanded > 1)
                        stop = choose(units, count, mode, lead, true, mode == Runtime ? -1 : lead, true);
                    if (stop < 0) break;
                    units[stop].command() = false;
                    --commanded;
                    if (cyclic) {
                        for (uint8_t i = 0; i < commanded; ++i) startOrder[i] = startOrder[i + 1];
                        lead = commanded ? startOrder[0] : choose(units, count, Cyclic, nextStart, false);
                    } else if (stop == lead && commanded) {
                        lead = choose(units, count, mode, lead, true);
                    }
                    sinceStop = 0;
                }
                while (commanded < demand && lead >= 0 && sinceStart >= startDelay) {
                    const uint8_t from = cyclic ? nextStart : lead;
                    const int8_t next = commanded == 0 ? lead : choose(units, count, mode, from, false);
                    if (next < 0) break;
                    units[next].command() = true;
                    if (cyclic) {
                        startOrder[commanded] = next;
                        nextStart = (next + 1) % count;
                    }
                    ++commanded;
                    sinceStart = 0;
                }
                if (!commanded && !demand) {
                    sinceStart = sinceStop = INT32_MAX;
                    if (previousCount && (mode == Fixed || mode == Runtime))
                        lead = choose(units, count, mode, cursor, false);
                }
                if (lead >= 0) cursor = lead;
                leadIndex = lead;
                insufficient = demand > available;
                satisfied = !insufficient && running == demand && commanded == demand;
                for (uint8_t i = 0; i < count; ++i) {
                    units[i].lead() = i == lead;
                    if (!units[i].command()) timing[i].unprovenMs = 0;
                    else if (!units[i].feedback()) satisfied = false;
                }
            }
        };
        """;
}
