using System.Globalization;
using System.Numerics;
using System.Text;

namespace LadderEditor.Core;

public static partial class NativeLadderCompiler
{
    private sealed partial class Builder
    {
        private readonly record struct NumericOperand(string? Variable, NumericValue Literal, ScalarType? Type = null)
        {
            public bool IsReal => Type?.Kind == ValueKind.Real;
            public bool IsUnsigned => Type?.Kind == ValueKind.UnsignedInteger;
        }

        private const string NumericFault = "plcFaulted = true; return;";
        private bool _usesDintStore;
        private bool _usesWideDivision;
        private bool _usesRoundedDivision;
        private bool _usesShiftWord;
        private bool _usesDintRealComparison;
        private bool _usesUdintRealComparison;
        private bool _usesWordProduct;

        private void EmitBitOperation(Instruction instruction, InstructionDefinition definition, int depth)
        {
            Emit(_scan, depth, "if (power) {");
            var operation = definition.Name;
            var operands = instruction.Operands;
            var source = ReadWord(operands[definition.Operands[0].Name], depth + 1);
            var second = operation switch
            {
                BitInstructions.And or BitInstructions.Or or BitInstructions.Xor => ReadWord(operands["Source B"], depth + 1),
                BitInstructions.ShiftLeft or BitInstructions.ShiftRight => ReadWordOperand(operands["Count"], depth + 1),
                _ => null
            };
            var destination = ReadMathOperand(operands["Destination"], depth + 1).Variable!;
            if (operation is BitInstructions.ShiftLeft or BitInstructions.ShiftRight)
            {
                _usesShiftWord = true;
                var shiftLeft = operation == BitInstructions.ShiftLeft ? "true" : "false";
                Emit(_scan, depth + 1, $"if (!plcShiftWord({destination}, {source}, {second}, {shiftLeft})) {{ {NumericFault} }}");
            }
            else
            {
                var result = operation switch
                {
                    BitInstructions.PopCount => $"__builtin_popcountl({source})",
                    BitInstructions.And => $"{source} & {second}",
                    BitInstructions.Or => $"{source} | {second}",
                    BitInstructions.Xor => $"{source} ^ {second}",
                    BitInstructions.Not => $"~{source}",
                    _ => throw new InvalidOperationException($"Unsupported bit operation {operation}.")
                };
                Emit(_scan, depth + 1, $"plcWriteWord({destination}, {result});");
            }
            Emit(_scan, depth, "}");
        }

        private string ReadWord(OperandBinding binding, int depth) => $"static_cast<uint32_t>({ReadWordOperand(binding, depth)})";

        private string ReadWordOperand(OperandBinding binding, int depth) => binding.Literal is null
            ? ReadMathOperand(binding, depth).Variable!
            : ReadDint(binding, depth);

        private string ReadDint(OperandBinding binding, int depth) => binding.Literal is { } literal
            ? IntegerLiteral(int.Parse(literal, NumberStyles.Integer, CultureInfo.InvariantCulture))
            : BindDintLocation(binding, depth);

        private void EmitNumeric(Instruction instruction, InstructionDefinition definition, int depth)
        {
            if (definition.Name == "HYS")
            {
                EmitHysteresis(instruction, depth);
                return;
            }
            if (definition.Name is "ABS" or "MOD" or "SCP" or "MIN" or "MAX" or "CLAMP")
            {
                EmitMath(instruction, definition, depth);
                return;
            }

            // Numeric operands are resolved only on an energized rung, including
            // operands of comparisons whose numeric result can be folded at build time.
            var usesDynamicIndex = instruction.Operands.Values.Any(HasDynamicIndex);
            if (usesDynamicIndex) Emit(_scan, depth, "if (power) {");
            EmitNumericOperation(instruction, definition, usesDynamicIndex ? depth + 1 : depth);
            if (usesDynamicIndex) Emit(_scan, depth, "}");
        }

        private void EmitNumericOperation(Instruction instruction, InstructionDefinition definition, int depth)
        {
            var operands = definition.Operands;
            var operation = definition.Name;
            var left = ReadMathOperand(instruction.Operands[operands[0].Name], depth);
            var right = operation == "MOV" ? default : ReadMathOperand(instruction.Operands[operands[1].Name], depth);
            if (operation == "LIM")
            {
                var high = ReadMathOperand(instruction.Operands[operands[2].Name], depth);
                var ordered = NumericComparison("LEQ", left, high);
                var aboveLow = NumericComparison("GEQ", right, left);
                var belowHigh = NumericComparison("LEQ", right, high);
                Emit(_scan, depth, $"power = power && (({ordered}) ? ({aboveLow}) && ({belowHigh}) : ({aboveLow}) || ({belowHigh}));");
                return;
            }
            if (operands[^1].Access != OperandAccess.Write)
            {
                Emit(_scan, depth, $"power = power && ({NumericComparison(operation, left, right)});");
                return;
            }

            var target = ReadMathOperand(instruction.Operands[operands[^1].Name], depth);
            var destination = target.Variable!;
            // Keep basic native arithmetic on integer tags. On AVR a floating
            // intermediate could round UINT32_MAX up to 2^32 even when adding zero.
            if (operation != "MOV" && (left.IsReal || right.IsReal || target.IsReal))
                throw new InvalidDataException($"Native {operation} requires DINT or UDINT tag operands.");
            if (left.Variable is null && right.Variable is null)
            {
                EmitConstantArithmetic(operation, left.Literal, right.Literal, target, depth);
                return;
            }
            if (operation == "MOV")
            {
                Emit(_scan, depth, "if (power) {");
                StoreNumeric(left, target, depth + 1);
                Emit(_scan, depth, "}");
                return;
            }
            var constant = left.Variable is null ? left.Literal : right.Literal;
            if (constant.Decimal is { } exact)
            {
                if (operation == "DIV" || !exact.Denominator.IsOne)
                {
                    EmitDecimalArithmetic(operation, left.Variable ?? right.Variable!, left.Variable is null, exact, destination, depth);
                    return;
                }
                constant = new(exact.Numerator);
            }

            // Preserve the existing binary64 conversion path for legacy builds.
            if (constant.Real is double integral && integral >= int.MinValue && integral <= uint.MaxValue && Math.Truncate(integral) == integral)
                constant = new(new BigInteger(integral));

            if (constant.Real is double fraction)
            {
                EmitFractionalArithmetic(operation, left.Variable ?? right.Variable!, left.Variable is null, fraction, destination, depth);
                return;
            }
            if (constant.Integer < int.MinValue || constant.Integer > int.MaxValue)
            {
                EmitWideArithmetic(operation, left.Variable ?? right.Variable!, left.Variable is null, constant.Integer, destination, depth);
                return;
            }

            var literal = IntegerLiteral((int)constant.Integer);
            var first = left.Variable ?? literal;
            var second = right.Variable ?? literal;
            if (operation == "DIV")
            {
                if (right.Variable is null && constant.IsZero)
                {
                    Emit(_scan, depth, $"if (power) {{ {NumericFault} }}");
                    return;
                }
                Emit(_scan, depth, "if (power) {");
                if (target.IsUnsigned || left.IsUnsigned || right.IsUnsigned)
                {
                    _usesDintStore = true;
                    Emit(_scan, depth + 1, $"if (({second}) == 0 || !plcStoreDint({destination}, static_cast<int64_t>({first}) / ({second}))) {{ {NumericFault} }}");
                }
                else
                {
                    Emit(_scan, depth + 1, $"if (({second}) == 0 || (({first}) == INT32_MIN && ({second}) == -1)) {{ {NumericFault} }}");
                    Emit(_scan, depth + 1, $"{destination} = ({first}) / ({second});");
                }
                Emit(_scan, depth, "}");
                return;
            }

            if (operation == "MUL" && left.IsUnsigned && right.IsUnsigned)
            {
                EmitWordProduct(destination, first, second, depth);
                return;
            }

            EmitDintStore(destination, $"static_cast<int64_t>({first}) {ArithmeticOperator(operation)} ({second})", depth);
        }

        private void EmitWordProduct(string destination, string first, string second, int depth)
        {
            _usesWordProduct = _usesDintStore = true;
            Emit(_scan, depth, $"if (power && !plcMultiplyWords({destination}, {first}, {second})) {{ {NumericFault} }}");
        }

        private string NumericComparison(string operation, NumericOperand left, NumericOperand right)
        {
            if (left.Variable is null && right.Variable is null)
                return ConstantComparison(operation, left.Literal.CompareTo(right.Literal)) ? "true" : "false";
            if (left.Variable is { } first && right.Variable is { } second)
            {
                if (first == second) return ConstantComparison(operation, 0) ? "true" : "false";
                if (left.IsReal != right.IsReal)
                {
                    var unsigned = left.IsUnsigned || right.IsUnsigned;
                    if (unsigned) _usesUdintRealComparison = true;
                    else _usesDintRealComparison = true;
                    var compare = unsigned ? "plcCompareUdintReal" : "plcCompareDintReal";
                    return left.IsReal
                        ? $"{compare}({second}, {first}) {ComparisonOperator(ReverseComparison(operation))} 0"
                        : $"{compare}({first}, {second}) {ComparisonOperator(operation)} 0";
                }
                if (left.IsUnsigned != right.IsUnsigned)
                    return $"static_cast<int64_t>({first}) {ComparisonOperator(operation)} static_cast<int64_t>({second})";
                return $"{first} {ComparisonOperator(operation)} {second}";
            }
            if (left.Variable is null) return NumericComparison(ReverseComparison(operation), right, left);
            return left.IsReal ? CompareRealToLiteral(operation, left.Variable, right.Literal) :
                CompareIntegerToLiteral(operation, left.Variable, right.Literal, left.IsUnsigned);
        }

        private static string CompareRealToLiteral(string operation, string variable, NumericValue literal)
        {
            // Compare against the precise threshold even if it falls between two REALs.
            // Decide at compile time whether the nearest float is inside the comparison.
            var rounded = (float)literal.AsReal;
            if (!float.IsFinite(rounded)) return ConstantComparison(operation, -Math.Sign(rounded)) ? "true" : "false";
            var order = new NumericValue(default, rounded).CompareTo(literal);
            if (order == 0) return $"{variable} {ComparisonOperator(operation)} {RealLiteral(rounded)}";
            return operation switch
            {
                "EQU" => "false",
                "NEQ" => "true",
                "GRT" or "GEQ" => $"{variable} {(order < 0 ? ">" : ">=")} {RealLiteral(rounded)}",
                _ => $"{variable} {(order < 0 ? "<=" : "<")} {RealLiteral(rounded)}"
            };
        }

        private static string CompareIntegerToLiteral(string operation, string variable, NumericValue literal, bool unsigned)
        {
            if (new NumericValue(unsigned ? 0 : int.MinValue).CompareTo(literal) > 0)
                return ConstantComparison(operation, 1) ? "true" : "false";
            if (new NumericValue(unsigned ? uint.MaxValue : int.MaxValue).CompareTo(literal) < 0)
                return ConstantComparison(operation, -1) ? "true" : "false";

            var exact = literal.AsFraction();
            var whole = BigInteger.DivRem(exact.Numerator, exact.Denominator, out var remainder);
            var floor = (long)(remainder.Sign < 0 ? whole - 1 : whole);
            var threshold = unsigned ? UnsignedLiteral((uint)floor) : IntegerLiteral(floor);
            if (remainder.IsZero)
            {
                if (unsigned && floor == 0 && operation is "LES" or "GEQ") return operation == "LES" ? "false" : "true";
                if (unsigned && floor == uint.MaxValue && operation is "GRT" or "LEQ") return operation == "GRT" ? "false" : "true";
                return $"{variable} {ComparisonOperator(operation)} {threshold}";
            }
            return operation switch
            {
                "EQU" => "false",
                "NEQ" => "true",
                "GRT" or "GEQ" => $"{variable} > {threshold}",
                _ => $"{variable} <= {threshold}"
            };
        }

        private void EmitConstantArithmetic(string operation, NumericValue left, NumericValue right, NumericOperand destination, int depth)
        {
            if (operation == "DIV" && right.IsZero)
            {
                Emit(_scan, depth, $"if (power) {{ {NumericFault} }}");
                return;
            }
            var opcode = operation switch
            {
                "ADD" => ScanOp.Add,
                "SUB" => ScanOp.Subtract,
                "MUL" => ScanOp.Multiply,
                "DIV" => ScanOp.Divide,
                _ => ScanOp.Move
            };
            var result = opcode == ScanOp.Move ? left : NumericInstructions.Calculate(opcode, left, right, destination.Type!);
            Emit(_scan, depth, "if (power) {");
            EmitConstantStore(result, destination, depth + 1);
            Emit(_scan, depth, "}");
        }

        private void EmitWideArithmetic(string operation, string variable, bool literalOnLeft, BigInteger literal, string destination, int depth)
        {
            var magnitude = BigInteger.Abs(literal);
            if (operation == "DIV")
            {
                if (literalOnLeft)
                {
                    _usesWideDivision = true;
                    var negative = literal.Sign < 0 ? "true" : "false";
                    Emit(_scan, depth, $"if (power && !plcDivideWideDint({destination}, UINT64_C({magnitude.ToString(CultureInfo.InvariantCulture)}), {negative}, {variable})) {{ {NumericFault} }}");
                }
                else
                {
                    if (magnitude > uint.MaxValue)
                        Emit(_scan, depth, $"if (power) {destination} = 0;");
                    else
                        EmitDintStore(destination, $"static_cast<int64_t>({variable}) / ({WideLiteral(literal)})", depth);
                }
                return;
            }

            if (operation == "MUL")
            {
                if (magnitude <= uint.MaxValue)
                    EmitWordProduct(destination, variable, WideLiteral(literal), depth);
                else
                {
                    Emit(_scan, depth, "if (power) {");
                    Emit(_scan, depth + 1, $"if ({variable} != 0) {{ {NumericFault} }}");
                    Emit(_scan, depth + 1, $"{destination} = 0;");
                    Emit(_scan, depth, "}");
                }
                return;
            }
            // Even subtracting the largest UDINT cannot bring a larger literal into range.
            if (magnitude > 2L * uint.MaxValue)
            {
                Emit(_scan, depth, $"if (power) {{ {NumericFault} }}");
                return;
            }

            var wide = WideLiteral(literal);
            var first = literalOnLeft ? wide : variable;
            var second = literalOnLeft ? variable : wide;
            EmitDintStore(destination, $"({first}) {ArithmeticOperator(operation)} ({second})", depth);
        }

        private static string WideLiteral(BigInteger value) =>
            $"{(value.Sign < 0 ? "-" : "")}INT64_C({BigInteger.Abs(value).ToString(CultureInfo.InvariantCulture)})";

        private void EmitFractionalArithmetic(string operation, string variable, bool literalOnLeft, double literal,
            string destination, int depth)
        {
            // Bounds keep the products exact in binary64. They also keep a nonzero division remainder
            // far enough from the next integer that VM rounding cannot change the truncated DINT result.
            const int limit = 1 << 20;
            var scale = 1;
            var scaled = literal;
            while (scale < limit && Math.Abs(scaled) <= limit && scaled != Math.Truncate(scaled))
            {
                scale *= 2;
                scaled *= 2;
            }
            if (Math.Abs(scaled) > limit || scaled != Math.Truncate(scaled))
                throw new InvalidDataException($"{operation} with an integer tag on the {BoardName} requires an integer literal or a small exact binary fraction such as 0.5 or 1.25.");

            var numerator = IntegerLiteral((int)scaled);
            var denominator = IntegerLiteral(scale);
            var scaledVariable = $"(static_cast<int64_t>({variable}) * {denominator})";
            var first = literalOnLeft ? numerator : scaledVariable;
            var second = literalOnLeft ? scaledVariable : numerator;
            var expression = operation switch
            {
                "MUL" => $"(static_cast<int64_t>({variable}) * ({numerator})) / {denominator}",
                "DIV" => $"({first}) / ({second})",
                _ => $"(({first}) {ArithmeticOperator(operation)} ({second})) / {denominator}"
            };
            if (operation == "DIV" && literalOnLeft)
                Emit(_scan, depth, $"if (power && {variable} == 0) {{ {NumericFault} }}");
            EmitDintStore(destination, expression, depth);
        }

        private void EmitDecimalArithmetic(string operation, string variable, bool literalOnLeft, NumericFraction literal,
            string destination, int depth)
        {
            if (operation == "DIV" && !literalOnLeft && literal.Numerator.IsZero)
            {
                Emit(_scan, depth, $"if (power) {{ {NumericFault} }}");
                return;
            }

            // The reduced decimal bounds keep even UINT32_MAX * INT32_MAX + INT32_MAX in int64_t.
            var numerator = IntegerLiteral((int)literal.Numerator);
            var denominator = IntegerLiteral((int)literal.Denominator);
            var wideVariable = $"static_cast<int64_t>({variable})";
            var scaledVariable = $"({wideVariable} * {denominator})";
            var first = literalOnLeft ? numerator : scaledVariable;
            var second = literalOnLeft ? scaledVariable : numerator;
            var (dividend, divisor) = operation switch
            {
                "MUL" => ($"{wideVariable} * ({numerator})", denominator),
                "DIV" => (first, second),
                _ => ($"({first}) {ArithmeticOperator(operation)} ({second})", denominator)
            };
            _usesRoundedDivision = true;
            Emit(_scan, depth, $"if (power && !plcStoreRoundedDint({destination}, {dividend}, {divisor})) {{ {NumericFault} }}");
        }

        private void EmitDintStore(string destination, string expression, int depth)
        {
            _usesDintStore = true;
            Emit(_scan, depth, $"if (power && !plcStoreDint({destination}, {expression})) {{ {NumericFault} }}");
        }

        private void WriteNumericHelpers(StringBuilder code)
        {
            if (_usesDintRealComparison)
                code.AppendLine().AppendLine("""
                    // An AVR double is a float. Compare whole parts before converting
                    // the DINT to avoid losing low bits above 2^24.
                    static int8_t plcCompareDintReal(int32_t integer, float real) {
                        if (real >= 2147483648.0f) return -1;
                        if (real < -2147483648.0f) return 1;
                        const int32_t whole = static_cast<int32_t>(real);
                        if (integer != whole) return integer < whole ? -1 : 1;
                        return (real < whole) - (real > whole);
                    }
                    """);
            if (_usesUdintRealComparison)
                code.AppendLine().AppendLine("""
                    static int8_t plcCompareUdintReal(uint32_t integer, float real) {
                        if (real >= 4294967296.0f) return -1;
                        if (real < 0.0f) return 1;
                        const uint32_t whole = static_cast<uint32_t>(real);
                        if (integer != whole) return integer < whole ? -1 : 1;
                        return real > whole ? -1 : 0;
                    }
                    """);
            if (_usesShiftWord)
                code.AppendLine().AppendLine($$"""
                    {{WordFunction("inline bool plcShiftWord(Word& destination, uint32_t bits, int64_t count, bool shiftLeft)")}} {
                        if (count < 0) return false;
                        if (count >= 32) destination = 0;
                        else plcWriteWord(destination, shiftLeft ? bits << count : bits >> count);
                        return true;
                    }
                    """);
            if (_usesDintStore || _usesRoundedDivision || _usesWideDivision)
                code.AppendLine().AppendLine("""
                    static inline bool plcStoreDint(int32_t& destination, int64_t value) {
                        if (value < INT32_MIN || value > INT32_MAX) return false;
                        destination = static_cast<int32_t>(value);
                        return true;
                    }
                    static inline bool plcStoreDint(uint32_t& destination, int64_t value) {
                        if (value < 0 || value > UINT32_MAX) return false;
                        destination = static_cast<uint32_t>(value);
                        return true;
                    }
                    """);
            if (_usesWordProduct)
                code.AppendLine().AppendLine($$"""
                    // The product of two unsigned words can exceed INT64_MAX.
                    {{WordFunction("bool plcMultiplyWords(Word& destination, int64_t left, int64_t right)")}} {
                        const uint64_t a = left < 0 ? -left : left;
                        const uint64_t b = right < 0 ? -right : right;
                        const uint64_t product = a * b;
                        if (product > UINT32_MAX) return false;
                        const int64_t value = static_cast<int64_t>(product);
                        return plcStoreDint(destination, (left < 0) != (right < 0) ? -value : value);
                    }
                    """);
            if (_usesWideDivision)
                code.AppendLine().AppendLine($$"""
                    {{WordFunction("bool plcDivideWideDint(Word& destination, uint64_t magnitude, bool negative, int64_t divisor)")}} {
                        if (divisor == 0) return false;
                        const uint64_t quotient = magnitude / static_cast<uint64_t>(divisor < 0 ? -divisor : divisor);
                        if (quotient > UINT32_MAX) return false;
                        const int64_t value = static_cast<int64_t>(quotient);
                        return plcStoreDint(destination, negative != (divisor < 0) ? -value : value);
                    }
                    """);
            if (_usesRoundedDivision)
                code.AppendLine().AppendLine($$"""
                    {{WordFunction("bool plcStoreRoundedDint(Word& destination, int64_t numerator, int64_t denominator)")}} {
                        if (denominator == 0) return false;
                        int64_t quotient = numerator / denominator;
                        const int64_t remainder = numerator % denominator;
                        const int64_t magnitude = remainder < 0 ? -remainder : remainder;
                        const int64_t scale = denominator < 0 ? -denominator : denominator;
                        const int64_t distance = scale - magnitude;
                        if (magnitude > distance || (magnitude == distance && quotient % 2 != 0))
                            quotient += (numerator < 0) != (denominator < 0) ? -1 : 1;
                        return plcStoreDint(destination, quotient);
                    }
                    """);
            WriteMathHelpers(code);
        }

        private static string ArithmeticOperator(string operation) => operation switch
        {
            "ADD" => "+",
            "SUB" => "-",
            "MUL" => "*",
            _ => throw new InvalidOperationException("Invalid arithmetic instruction.")
        };

        private static string ComparisonOperator(string operation) => operation switch
        {
            "EQU" => "==",
            "NEQ" => "!=",
            "GRT" => ">",
            "LES" => "<",
            "GEQ" => ">=",
            "LEQ" => "<=",
            _ => throw new InvalidOperationException("Invalid comparison instruction.")
        };

        private static bool ConstantComparison(string operation, int result) => operation switch
        {
            "EQU" => result == 0,
            "NEQ" => result != 0,
            "GRT" => result > 0,
            "LES" => result < 0,
            "GEQ" => result >= 0,
            "LEQ" => result <= 0,
            _ => throw new InvalidOperationException("Invalid comparison instruction.")
        };

        private static string ReverseComparison(string operation) => operation switch
        {
            "GRT" => "LES",
            "LES" => "GRT",
            "GEQ" => "LEQ",
            "LEQ" => "GEQ",
            _ => operation
        };
    }
}
