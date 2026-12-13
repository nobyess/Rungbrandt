using System.Text;

namespace LadderEditor.Core;

public static partial class NativeLadderCompiler
{
    private sealed partial class Builder
    {
        private int _pidCount;

        private void EmitPid(Instruction instruction, int depth)
        {
            var state = $"plcPidState{_pidCount++}";
            Emit(_oneShotInit, 1, $"{state} = {{}};");

            Emit(_scan, depth, $"if ({state}.triggered(power)) {{");
            var pv = BindRealLocation(instruction.Operands[PidLoop.PV], depth + 1);
            var sp = BindRealLocation(instruction.Operands[PidLoop.SP], depth + 1);
            var cv = BindRealLocation(instruction.Operands[PidLoop.CV], depth + 1);
            var loop = instruction.Operands[PidLoop.Loop];
            var (members, _) = BindInstanceMembers(loop, [.. PidLoop.MemberIds], depth + 1);
            Emit(_scan, depth + 1, $"if (!{state}.update(plcLastScan, {pv}, {sp}, {cv}, {string.Join(", ", members)})) {{ plcFaulted = true; return; }}");
            Emit(_scan, depth, "}");
        }

        private string BindRealLocation(OperandBinding binding, int depth)
        {
            if (HasDynamicIndex(binding))
            {
                var location = GetDynamicLocation(binding.TagId, binding.Steps);
                if (location.Type.Id == Catalog.Real) return BindDynamicScalar(location, _scan, depth);
            }
            else
            {
                var slot = FindSlot(binding.TagId, binding.Steps);
                if (slot.Watch.Type.Id == Catalog.Real) return slot.Variable;
            }
            throw new InvalidDataException("PID requires a REAL tag for each PV, SP, and CV operand.");
        }

        private void WritePidHelpers(StringBuilder code)
        {
            if (_pidCount == 0) return;
            code.AppendLine().AppendLine(PidHelper);
            for (var i = 0; i < _pidCount; i++)
                code.AppendLine($"static PlcPidState plcPidState{i} = {{}};");
        }
    }

    private static readonly string RealStorageHelpers = $$"""
        static inline uint32_t plcMonitorRealBits(float value) {
            static_assert(sizeof(float) == sizeof(uint32_t), "REAL requires a 32-bit float");
            uint32_t bits;
            memcpy(&bits, &value, sizeof(bits));
            return bits;
        }

        static inline uint8_t plcMonitorWriteReal(float& value, uint16_t operation, uint32_t raw) {
            if (operation != {{NativeMonitorAdapter.SetValue}}) return {{NativeMonitorAdapter.WriteInvalid}};
            float candidate;
            memcpy(&candidate, &raw, sizeof(candidate));
            if (!isfinite(candidate)) return {{NativeMonitorAdapter.WriteInvalid}};
            value = candidate;
            return {{NativeMonitorAdapter.WriteAccepted}};
        }
        """;

    private const string PidHelper = """
        struct PlcPidState {
            uint32_t lastSample;
            float lastPv;
            float integral;
            bool lastPower;
            bool sampled;
            bool wasAuto;

            bool triggered(bool power) {
                const bool rising = power && !lastPower;
                lastPower = power;
                return rising;
            }

            static float clamp(float value, float low, float high) {
                return value < low ? low : (value > high ? high : value);
            }

            bool update(uint32_t now, float pv, float sp, float& cv, float kp, float ki, float kd,
                        float low, float high, bool reverseActing, bool automatic, float manualOutput,
                        float& error, float& integralValue) {
                if (!isfinite(pv) || !isfinite(sp) || !isfinite(kp) || !isfinite(ki) ||
                    !isfinite(kd) || !isfinite(low) || !isfinite(high) || !isfinite(manualOutput) || low > high)
                    return false;

                const float dt = sampled ? static_cast<float>(now - lastSample) / 1000.0f : 0.0f;
                const float rawError = sp - pv;
                const float direction = reverseActing ? 1.0f : -1.0f;
                const float signedError = direction * rawError;
                const float proportional = kp * signedError;
                const float derivative = kd != 0.0f && dt > 0.0f ? kd * (direction * (lastPv - pv)) / dt : 0.0f;
                if (!isfinite(rawError) || !isfinite(proportional) || !isfinite(derivative)) return false;

                float nextIntegral = integral;
                float output;
                if (!automatic || (sampled && !wasAuto)) {
                    const float command = automatic ? cv : manualOutput;
                    if (!isfinite(command)) return false;
                    output = clamp(command, low, high);
                    nextIntegral = output - proportional - derivative;
                } else {
                    const float base = proportional + nextIntegral + derivative;
                    float increment = ki == 0.0f || dt <= 0.0f ? 0.0f : ki * signedError * dt;
                    if (!isfinite(base) || !isfinite(increment)) return false;
                    if (increment > 0.0f && base + increment > high)
                        increment = fminf(increment, fmaxf(0.0f, high - base));
                    else if (increment < 0.0f && base + increment < low)
                        increment = fmaxf(increment, fminf(0.0f, low - base));
                    nextIntegral += increment;
                    const float request = proportional + nextIntegral + derivative;
                    if (!isfinite(request)) return false;
                    output = clamp(request, low, high);
                }

                if (!isfinite(nextIntegral) || !isfinite(output)) return false;
                lastSample = now;
                lastPv = pv;
                integral = nextIntegral;
                sampled = true;
                wasAuto = automatic;
                cv = output;
                error = rawError;
                integralValue = nextIntegral;
                return true;
            }
        };
        """;
}
