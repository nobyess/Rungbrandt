using System.Globalization;
using System.Numerics;
using System.Text;

namespace LadderEditor.Core;

public static partial class NativeLadderCompiler
{
    private sealed partial class Builder
    {
        private bool _usesScaleDint;
        private bool _usesScaleWord;
        private bool _usesFloatingMath;
        private bool _usesFloatingDintStore;

        private void EmitMath(Instruction instruction, InstructionDefinition definition, int depth)
        {
            // All addresses and values, including a variable destination index, are read on power.
            Emit(_scan, depth, "if (power) {");
            var operands = definition.Operands.Select(operand =>
                ReadMathOperand(instruction.Operands[operand.Name], depth + 1)).ToArray();
            var inputs = operands[..^1];
            var target = operands[^1];
            var destination = target.Variable!;
            var real = target.IsReal;
            var operation = definition.Name;
            if ((operation == "MOD" && inputs[1].Variable is null && inputs[1].Literal.IsZero) ||
                (operation == "SCP" && inputs[1].Variable is null && inputs[2].Variable is null &&
                 inputs[1].Literal.CompareTo(inputs[2].Literal) == 0))
            {
                Emit(_scan, depth + 1, NumericFault);
            }
            else if (inputs.All(value => value.Variable is null))
            {
                EmitConstantMath(operation, inputs, target, depth + 1);
            }
            else if (operation is "MIN" or "MAX" or "CLAMP")
            {
                EmitSelection(operation, inputs, target, depth + 1);
            }
            else if (operation == "ABS" && !inputs[0].IsReal)
            {
                var source = inputs[0].Variable!;
                if (inputs[0].IsUnsigned)
                    StoreNumeric(inputs[0], target, depth + 1);
                else
                    StoreIntegerExpression($"({source} < 0 ? -static_cast<int64_t>({source}) : {source})", destination, real, depth + 1);
            }
            else if (operation == "MOD" && inputs.All(value => !value.IsReal && value.Literal.Real is null))
            {
                EmitExactModulo(inputs[0], inputs[1], destination, real, depth + 1);
            }
            else if (operation == "SCP")
            {
                EmitScale(inputs, target, depth + 1);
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
                return new(BindDynamicScalar(location, _scan, depth), default, location.Type);
            }
            var slot = FindSlot(binding.TagId, binding.Steps);
            return new(slot.Variable, default, slot.Watch.Type);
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

        private void EmitSelection(string operation, NumericOperand[] inputs, NumericOperand destination, int depth)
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
            void Store(NumericOperand value) => StoreNumeric(value, destination, depth + 1);
        }

        private void StoreNumeric(NumericOperand source, NumericOperand target, int depth)
        {
            if (source.Variable is null)
                EmitConstantStore(source.Literal, target, depth);
            else if (source.IsReal && !target.IsReal)
                EmitFloatingDintStore(target.Variable!, source.Variable, depth);
            else if (!target.IsReal && source.IsUnsigned != target.IsUnsigned)
                StoreIntegerExpression(source.Variable, target.Variable!, false, depth);
            else
                Emit(_scan, depth, $"{target.Variable} = {source.Variable};");
        }

        private void StoreIntegerExpression(string expression, string destination, bool real, int depth)
        {
            if (real) Emit(_scan, depth, $"{destination} = {expression};");
            else
            {
                _usesDintStore = true;
                Emit(_scan, depth, $"if (!plcStoreDint({destination}, {expression})) {{ {NumericFault} }}");
            }
        }

        private void EmitConstantMath(string operation, NumericOperand[] inputs, NumericOperand destination, int depth)
        {
            var type = destination.Type!;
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
            EmitConstantStore(result, destination, depth);
        }

        private void EmitConstantStore(NumericValue result, NumericOperand target, int depth)
        {
            var formatted = result.FormatFor(target.Type!, project.Arithmetic);
            if (formatted is null || !LiveScalar.TryParse(target.Type!, formatted, out var value))
            {
                Emit(_scan, depth, NumericFault);
                return;
            }
            var literal = target.IsReal ? RealLiteral(value.Single) :
                target.IsUnsigned ? UnsignedLiteral((uint)value.Unsigned) : IntegerLiteral(value.Signed);
            Emit(_scan, depth, $"{target.Variable} = {literal};");
        }

        private void EmitExactModulo(NumericOperand left, NumericOperand right, string destination, bool real, int depth)
        {
            if (right.Variable is { } divisor)
                Emit(_scan, depth, $"if ({divisor} == 0) {{ {NumericFault} }}");

            // A reduced decimal times any 32-bit word fits int64_t. Wider integer
            // literals can be reduced as unsigned magnitudes without losing the sign.
            var literal = (left.Variable is null ? left.Literal : right.Literal).AsFraction();
            var magnitude = BigInteger.Abs(literal.Numerator);
            if (magnitude > uint.MaxValue)
            {
                if (left.Variable is not null)
                    StoreIntegerExpression(left.Variable, destination, real, depth);
                else
                {
                    var sign = literal.Numerator.Sign < 0 ? "-" : "";
                    Emit(_scan, depth, $"const int64_t divisor = {right.Variable};");
                    Emit(_scan, depth, "const uint32_t divisorMagnitude = divisor < 0 ? -divisor : divisor;");
                    StoreIntegerExpression($"{sign}static_cast<int64_t>(UINT64_C({magnitude.ToString(CultureInfo.InvariantCulture)}) % divisorMagnitude)", destination, real, depth);
                }
                return;
            }

            var numerator = WideLiteral(literal.Numerator);
            var denominator = IntegerLiteral((int)literal.Denominator);
            var first = left.Variable is null ? numerator : $"static_cast<int64_t>({left.Variable}) * {denominator}";
            var second = right.Variable is null ? numerator : $"static_cast<int64_t>({right.Variable}) * {denominator}";
            var remainder = $"({first}) % ({second})";
            if (literal.Denominator.IsOne)
                StoreIntegerExpression(remainder, destination, real, depth);
            else if (real)
                Emit(_scan, depth, $"{destination} = static_cast<double>({remainder}) / {denominator};");
            else
            {
                _usesRoundedDivision = true;
                Emit(_scan, depth, $"if (!plcStoreRoundedDint({destination}, {remainder}, {denominator})) {{ {NumericFault} }}");
            }
        }

        private void EmitScale(NumericOperand[] inputs, NumericOperand target, int depth)
        {
            var destination = target.Variable!;
            var real = target.IsReal;
            if (TryEmitFixedScale(inputs, destination, real, depth)) return;
            if (!real && (target.IsUnsigned || inputs.Any(IsUnsignedWord)) && inputs.All(IsWord))
            {
                _usesScaleWord = _usesDintStore = true;
                var arguments = string.Join(", ", inputs.Select(value => value.Variable ?? WideLiteral((long)value.Literal.AsReal)));
                Emit(_scan, depth, $"if (!plcScaleWord({destination}, {arguments})) {{ {NumericFault} }}");
            }
            else if (!real && inputs.All(IsDint))
            {
                _usesScaleDint = true;
                RequireRatioStore();
                var arguments = string.Join(", ", inputs.Select(value => value.Variable ?? IntegerLiteral((int)value.Literal.AsReal)));
                Emit(_scan, depth, $"if (!plcScaleDint({destination}, {arguments})) {{ {NumericFault} }}");
            }
            else EmitFloatingMath("SCP", inputs, destination, real, depth);

            static bool IsUnsignedWord(NumericOperand value) => value.IsUnsigned ||
                value.Variable is null && value.Literal.AsReal > int.MaxValue;

            static bool IsDint(NumericOperand value) => IsWord(value) && !IsUnsignedWord(value);

            static bool IsWord(NumericOperand value)
            {
                if (value.Variable is not null) return !value.IsReal;
                var number = value.Literal.AsReal;
                return number >= int.MinValue && number <= uint.MaxValue && number == Math.Truncate(number);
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
            var bound = inputs[0].IsUnsigned ? uint.MaxValue : 1L << 31;
            if (d > long.MaxValue || BigInteger.Abs(a) * bound + BigInteger.Abs(b) > long.MaxValue)
                return false;

            var numerator = $"({inputs[0].Variable} * {WideLiteral(a)} + {WideLiteral(b)})";
            if (real)
                Emit(_scan, depth, $"{destination} = static_cast<double>({numerator}) / {WideLiteral(d)};");
            else
            {
                RequireRatioStore();
                var store = project.Arithmetic == ArithmeticVersion.NearestEven
                    ? $"plcStoreRoundedDint({destination}, {numerator}, {WideLiteral(d)})"
                    : $"plcStoreDint({destination}, {numerator} / {WideLiteral(d)})";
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
            if (_usesScaleWord)
            {
                code.AppendLine().AppendLine($$"""
                    // A signed-to-unsigned span can have 33 significant bits. Divide
                    // the product one bit at a time to avoid a 66-bit intermediate.
                    {{WordFunction("bool plcScaleWord(Word& destination, int64_t input, int64_t low, int64_t high, int64_t scaledLow, int64_t scaledHigh)")}} {
                        if (high == low) return false;
                        const int64_t span = high > low ? high - low : low - high;
                        const int64_t offset = input > low ? input - low : low - input;
                        const int64_t range = scaledHigh > scaledLow ? scaledHigh - scaledLow : scaledLow - scaledHigh;
                        const bool negative = ((input < low) != (high < low)) != (scaledHigh < scaledLow);
                        const int64_t units = offset / span;
                        const int64_t fraction = offset % span;
                        int64_t whole = 0, remainder = 0;
                        for (int64_t bit = INT64_C(1) << 32; bit; bit >>= 1) {
                            whole *= 2;
                            remainder *= 2;
                            if (range & bit) {
                                whole += units;
                                remainder += fraction;
                            }
                            while (remainder >= span) { remainder -= span; ++whole; }
                            if (whole > INT64_C(6442450943)) return false; // UINT32_MAX - INT32_MIN
                        }
                        int64_t result = scaledLow + (negative ? -whole : whole);
                    """);
                if (project.Arithmetic == ArithmeticVersion.NearestEven)
                    code.AppendLine("""
                            if (remainder * 2 > span || (remainder * 2 == span && result % 2 != 0))
                                result += negative ? -1 : 1;
                        """);
                else
                    code.AppendLine("""
                            if (remainder && result != 0 && (result > 0) == negative) result += negative ? -1 : 1;
                        """);
                code.AppendLine("""
                        return plcStoreDint(destination, result);
                    }
                    """);
            }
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
                code.AppendLine().AppendLine($$"""
                    {{WordFunction("bool plcStoreFloatingDint(Word& destination, double value)")}} {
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
