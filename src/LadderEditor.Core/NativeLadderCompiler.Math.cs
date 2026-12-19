using System.Globalization;
using System.Numerics;
using System.Text;

namespace LadderEditor.Core;

public static partial class NativeLadderCompiler
{
    private sealed partial class Builder
    {
        private bool _usesScaleDint;
        private bool _usesFloatingMath;
        private bool _usesFloatingDintStore;

        private void EmitMath(Instruction instruction, InstructionDefinition definition, int depth)
        {
            // All addresses and values, including a variable destination index, are read on power.
            Emit(_scan, depth, "if (power) {");
            var operands = definition.Operands.Select(operand =>
                ReadMathOperand(instruction.Operands[operand.Name], depth + 1)).ToArray();
            var inputs = operands[..^1];
            var destination = operands[^1].Variable!;
            var real = operands[^1].IsReal;
            var operation = definition.Name;
            if ((operation == "MOD" && inputs[1].Variable is null && inputs[1].Literal.IsZero) ||
                (operation == "SCP" && inputs[1].Variable is null && inputs[2].Variable is null &&
                 inputs[1].Literal.CompareTo(inputs[2].Literal) == 0))
            {
                Emit(_scan, depth + 1, NumericFault);
            }
            else if (inputs.All(value => value.Variable is null))
            {
                EmitConstantMath(operation, inputs, destination, real, depth + 1);
            }
            else if (operation is "MIN" or "MAX" or "CLAMP")
            {
                EmitSelection(operation, inputs, destination, real, depth + 1);
            }
            else if (operation == "ABS" && !inputs[0].IsReal)
            {
                // Widen before negating so INT32_MIN can still be stored into a REAL.
                var source = inputs[0].Variable;
                if (!real) Emit(_scan, depth + 1, $"if ({source} == INT32_MIN) {{ {NumericFault} }}");
                Emit(_scan, depth + 1, $"{destination} = {source} < 0 ? -static_cast<int64_t>({source}) : {source};");
            }
            else if (operation == "MOD" && inputs.All(value => !value.IsReal && value.Literal.Real is null))
            {
                EmitExactModulo(inputs[0], inputs[1], destination, real, depth + 1);
            }
            else if (operation == "SCP")
            {
                EmitScale(inputs, destination, real, depth + 1);
            }
            else
            {
                EmitFloatingMath(operation, inputs, destination, real, depth + 1);
            }
            Emit(_scan, depth, "}");
        }

        private NumericOperand ReadMathOperand(OperandBinding binding, int depth)
        {
            if (binding.Literal is { } literal) return new(null, NumericValue.FromLiteral(literal, project.Arithmetic));
            if (HasDynamicIndex(binding))
            {
                var location = GetDynamicLocation(binding.TagId, binding.Steps);
                return new(BindDynamicScalar(location, _scan, depth), default, location.Type.Id == Catalog.Real);
            }
            var slot = FindSlot(binding.TagId, binding.Steps);
            return new(slot.Variable, default, slot.Watch.Type.Id == Catalog.Real);
        }

        private void EmitHysteresis(Instruction instruction, int depth)
        {
            var output = BindBoolean(instruction.Operands["Output"], _scan, depth);
            var reverse = instruction.Hysteresis?.Reverse == true;
            Emit(_scan, depth, "if (!power) {");
            Emit(_scan, depth + 1, output.Write("false"));
            Emit(_scan, depth, "} else {");
            var input = ReadMathOperand(instruction.Operands["Input"], depth + 1);
            var high = ReadMathOperand(instruction.Operands["High"], depth + 1);
            var low = ReadMathOperand(instruction.Operands["Low"], depth + 1);
            Emit(_scan, depth + 1, $"if ({NumericComparison("LEQ", high, low)}) {{ {NumericFault} }}");
            // Inside the band leave the output alone, including changes from a live write.
            Emit(_scan, depth + 1, $"if ({NumericComparison("GEQ", input, high)}) {{");
            Emit(_scan, depth + 2, output.Write(reverse ? "false" : "true"));
            Emit(_scan, depth + 1, $"}} else if ({NumericComparison("LEQ", input, low)}) {{");
            Emit(_scan, depth + 2, output.Write(reverse ? "true" : "false"));
            Emit(_scan, depth + 1, "}");
            Emit(_scan, depth, "}");
        }

        private void EmitSelection(string operation, NumericOperand[] inputs, string destination, bool real, int depth)
        {
            var first = inputs[0];
            var second = inputs[1];
            if (operation == "CLAMP")
            {
                var high = inputs[2];
                Emit(_scan, depth, $"if ({NumericComparison("GRT", second, high)}) {{ {NumericFault} }}");
                Emit(_scan, depth, $"if ({NumericComparison("LES", first, second)}) {{");
                Store(second);
                Emit(_scan, depth, $"}} else if ({NumericComparison("GRT", first, high)}) {{");
                Store(high);
            }
            else
            {
                var chooseSecond = operation == "MIN" ? "GRT" : "LES";
                Emit(_scan, depth, $"if ({NumericComparison(chooseSecond, first, second)}) {{");
                Store(second);
            }
            Emit(_scan, depth, "} else {");
            Store(first);
            Emit(_scan, depth, "}");

            // Convert only the selected value. A conditional expression in C++ would
            // promote a DINT to float if the other operand happened to be a REAL.
            void Store(NumericOperand value)
            {
                if (value.Variable is null)
                    EmitConstantStore(value.Literal, destination, real, depth + 1);
                else if (value.IsReal && !real)
                    EmitFloatingDintStore(destination, value.Variable, depth + 1);
                else
                    Emit(_scan, depth + 1, $"{destination} = {value.Variable};");
            }
        }

        private void EmitConstantMath(string operation, NumericOperand[] inputs, string destination, bool real, int depth)
        {
            var type = Catalog.Scalar(real ? Catalog.Real : Catalog.Dint)!;
            var result = operation switch
            {
                "ABS" => NumericInstructions.Calculate(ScanOp.Absolute, inputs[0].Literal, default, type),
                "MOD" => NumericInstructions.Calculate(ScanOp.Modulo, inputs[0].Literal, inputs[1].Literal, type),
                "MIN" => NumericInstructions.Calculate(ScanOp.Minimum, inputs[0].Literal, inputs[1].Literal, type),
                "MAX" => NumericInstructions.Calculate(ScanOp.Maximum, inputs[0].Literal, inputs[1].Literal, type),
                "CLAMP" => NumericInstructions.Clamp(inputs[0].Literal, inputs[1].Literal, inputs[2].Literal),
                _ => NumericInstructions.Scale(inputs[0].Literal, inputs[1].Literal, inputs[2].Literal,
                    inputs[3].Literal, inputs[4].Literal)
            };
            EmitConstantStore(result, destination, real, depth);
        }

        private void EmitConstantStore(NumericValue result, string destination, bool real, int depth)
        {
            var type = Catalog.Scalar(real ? Catalog.Real : Catalog.Dint)!;
            var formatted = result.FormatFor(type, project.Arithmetic);
            if (real && float.TryParse(formatted, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) && float.IsFinite(f))
                Emit(_scan, depth, $"{destination} = {RealLiteral(f)};");
            else if (!real && int.TryParse(formatted, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i))
                Emit(_scan, depth, $"{destination} = {IntegerLiteral(i)};");
            else Emit(_scan, depth, NumericFault);
        }

        private void EmitExactModulo(NumericOperand left, NumericOperand right, string destination, bool real, int depth)
        {
            if (right.Variable is { } divisor)
                Emit(_scan, depth, $"if ({divisor} == 0) {{ {NumericFault} }}");

            // A single decimal literal can be put on a common denominator with any DINT.
            // The scaled DINT fits int64_t, which also makes INT32_MIN % -1 well defined.
            var literal = (left.Variable is null ? left.Literal : right.Literal).AsFraction();
            var magnitude = BigInteger.Abs(literal.Numerator);
            if (literal.Numerator < int.MinValue || literal.Numerator > int.MaxValue)
            {
                if (left.Variable is not null)
                {
                    var result = magnitude == (BigInteger)int.MaxValue + 1
                        ? $"({left.Variable} == INT32_MIN ? 0 : {left.Variable})" : left.Variable;
                    Emit(_scan, depth, $"{destination} = {result};");
                }
                else
                {
                    var sign = literal.Numerator.Sign < 0 ? "-" : "";
                    Emit(_scan, depth, $"const uint32_t divisorMagnitude = {right.Variable} < 0 ? -static_cast<int64_t>({right.Variable}) : {right.Variable};");
                    Emit(_scan, depth, $"{destination} = {sign}static_cast<int32_t>(UINT64_C({magnitude.ToString(CultureInfo.InvariantCulture)}) % divisorMagnitude);");
                }
                return;
            }

            var numerator = IntegerLiteral((int)literal.Numerator);
            var denominator = IntegerLiteral((int)literal.Denominator);
            var first = left.Variable is null ? numerator : $"static_cast<int64_t>({left.Variable}) * {denominator}";
            var second = right.Variable is null ? numerator : $"static_cast<int64_t>({right.Variable}) * {denominator}";
            var remainder = $"({first}) % ({second})";
            if (literal.Denominator.IsOne)
                Emit(_scan, depth, $"{destination} = {remainder};");
            else if (real)
                Emit(_scan, depth, $"{destination} = static_cast<double>({remainder}) / {denominator};");
            else
            {
                _usesRoundedDivision = true;
                Emit(_scan, depth, $"if (!plcStoreRoundedDint({destination}, {remainder}, {denominator})) {{ {NumericFault} }}");
            }
        }

        private void EmitScale(NumericOperand[] inputs, string destination, bool real, int depth)
        {
            if (TryEmitFixedScale(inputs, destination, real, depth)) return;
            if (!real && inputs.All(IsDint))
            {
                _usesScaleDint = true;
                RequireRatioStore();
                var arguments = string.Join(", ", inputs.Select(value => value.Variable ?? IntegerLiteral((int)value.Literal.AsReal)));
                Emit(_scan, depth, $"if (!plcScaleDint({destination}, {arguments})) {{ {NumericFault} }}");
            }
            else EmitFloatingMath("SCP", inputs, destination, real, depth);

            static bool IsDint(NumericOperand value)
            {
                if (value.Variable is not null) return !value.IsReal;
                var number = value.Literal.AsReal;
                return number >= int.MinValue && number <= int.MaxValue && number == Math.Truncate(number);
            }
        }

        private bool TryEmitFixedScale(NumericOperand[] inputs, string destination, bool real, int depth)
        {
            // Reduce constant limits (including decimal literals) to (input * a + b) / d
            // at build time. This keeps ties exact even on AVR, where double is 32 bits.
            if (inputs[0].IsReal || inputs.Skip(1).Any(value => value.Variable is not null || value.Literal.Real.HasValue))
                return false;
            NumericFraction At(int x) => NumericInstructions.Scale(new(x), inputs[1].Literal, inputs[2].Literal,
                inputs[3].Literal, inputs[4].Literal).AsFraction();
            var offset = At(0);
            var slope = NumericFraction.Calculate(ScanOp.Subtract, At(1), offset);
            var factor = BigInteger.GreatestCommonDivisor(offset.Denominator, slope.Denominator);
            var d = offset.Denominator / factor * slope.Denominator;
            var a = slope.Numerator * (offset.Denominator / factor);
            var b = offset.Numerator * (slope.Denominator / factor);
            if (d > long.MaxValue || BigInteger.Abs(a) * (1L << 31) + BigInteger.Abs(b) > long.MaxValue)
                return false;

            static string Wide(BigInteger value) =>
                $"{(value.Sign < 0 ? "-" : "")}INT64_C({BigInteger.Abs(value).ToString(CultureInfo.InvariantCulture)})";
            var numerator = $"({inputs[0].Variable} * {Wide(a)} + {Wide(b)})";
            if (real)
                Emit(_scan, depth, $"{destination} = static_cast<double>({numerator}) / {Wide(d)};");
            else
            {
                RequireRatioStore();
                var store = project.Arithmetic == ArithmeticVersion.NearestEven
                    ? $"plcStoreRoundedDint({destination}, {numerator}, {Wide(d)})"
                    : $"plcStoreDint({destination}, {numerator} / {Wide(d)})";
                Emit(_scan, depth, $"if (!{store}) {{ {NumericFault} }}");
            }
            return true;
        }

        private void EmitFloatingMath(string operation, NumericOperand[] inputs, string destination, bool real, int depth)
        {
            _usesFloatingMath = true;
            var values = inputs.Select(DoubleExpression).ToArray();
            if (operation == "MOD" && inputs[1].Variable is not null)
                Emit(_scan, depth, $"if ({values[1]} == 0.0) {{ {NumericFault} }}");
            if (operation == "SCP")
            {
                Emit(_scan, depth, $"const double sample = {values[0]}, low = {values[1]}, high = {values[2]};");
                Emit(_scan, depth, $"const double scaledLow = {values[3]}, scaledHigh = {values[4]};");
                Emit(_scan, depth, $"if (high == low) {{ {NumericFault} }}");
            }
            var expression = operation switch
            {
                "ABS" => $"fabs({values[0]})",
                "MOD" => $"fmod({values[0]}, {values[1]})",
                _ => "sample == low || scaledLow == scaledHigh ? scaledLow : sample == high ? scaledHigh : " +
                     "scaledLow + (sample - low) / (high - low) * (scaledHigh - scaledLow)"
            };
            Emit(_scan, depth, $"const double result = {expression};");
            if (real)
            {
                Emit(_scan, depth, $"if (!(result >= -FLT_MAX && result <= FLT_MAX)) {{ {NumericFault} }}");
                Emit(_scan, depth, $"{destination} = static_cast<float>(result);");
            }
            else EmitFloatingDintStore(destination, "result", depth);
        }

        private void EmitFloatingDintStore(string destination, string value, int depth)
        {
            _usesFloatingDintStore = _usesDintStore = true;
            Emit(_scan, depth, $"if (!plcStoreFloatingDint({destination}, {value})) {{ {NumericFault} }}");
        }

        private string DoubleExpression(NumericOperand operand)
        {
            if (operand.Variable is not null) return $"static_cast<double>({operand.Variable})";
            var value = operand.Literal.AsReal;
            if (IsAvr && (!float.IsFinite((float)value) || value != 0 && (float)value == 0))
                throw new InvalidDataException($"The {BoardName} requires floating operands within the REAL range.");
            var text = value.ToString("R", CultureInfo.InvariantCulture);
            return text.Contains('.') || text.Contains('E') ? text : $"{text}.0";
        }

        private void RequireRatioStore()
        {
            if (project.Arithmetic == ArithmeticVersion.NearestEven) _usesRoundedDivision = true;
            else _usesDintStore = true;
        }

        private void WriteMathHelpers(StringBuilder code)
        {
            if (_usesScaleDint)
            {
                var store = project.Arithmetic == ArithmeticVersion.NearestEven
                    ? "plcStoreRoundedDint(destination, numerator, span)" : "plcStoreDint(destination, numerator / span)";
                code.AppendLine().AppendLine($$"""
                    static bool plcScaleDint(int32_t& destination, int32_t input, int32_t low, int32_t high,
                                             int32_t scaledLow, int32_t scaledHigh) {
                        const int64_t span = static_cast<int64_t>(high) - low;
                        if (span == 0) return false;
                        // Each weighted endpoint fits int64_t. If their sum overflows, the
                        // result cannot fit a DINT, even at the largest possible input span.
                        const int64_t a = (static_cast<int64_t>(high) - input) * scaledLow;
                        const int64_t b = (static_cast<int64_t>(input) - low) * scaledHigh;
                        if ((b > 0 && a > INT64_MAX - b) || (b < 0 && a < INT64_MIN - b)) return false;
                        const int64_t numerator = a + b;
                        if (numerator == INT64_MIN && span == -1) return false;
                        return {{store}};
                    }
                    """);
            }
            if (_usesFloatingDintStore)
            {
                code.AppendLine().AppendLine("""
                    static bool plcStoreFloatingDint(int32_t& destination, double value) {
                        if (!(value >= -4294967296.0 && value <= 4294967296.0)) return false;
                        int64_t whole = static_cast<int64_t>(value);
                    """);
                if (project.Arithmetic == ArithmeticVersion.NearestEven)
                    code.AppendLine("""
                            const double fraction = value - whole;
                            if (fraction > 0.5 || (fraction == 0.5 && whole % 2 != 0)) ++whole;
                            if (fraction < -0.5 || (fraction == -0.5 && whole % 2 != 0)) --whole;
                        """);
                code.AppendLine("""
                        return plcStoreDint(destination, whole);
                    }
                    """);
            }
        }
    }
}
