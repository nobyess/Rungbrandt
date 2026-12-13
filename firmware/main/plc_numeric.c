#include "plc_numeric.h"

#include <float.h>
#include <limits.h>
#include <string.h>

_Static_assert(sizeof(double) == sizeof(uint64_t) && DBL_MANT_DIG == 53 && DBL_MAX_EXP == 1024,
    "PLC real literals require IEEE binary64.");

typedef struct { int64_t numerator, denominator; } plc_fraction_t;

static plc_fraction_t read_decimal(plc_number_t number)
{
    const uint32_t bits = (uint32_t)number.payload;
    const int64_t numerator = bits <= INT32_MAX ? (int64_t)bits : (int64_t)bits - (INT64_C(1) << 32);
    return (plc_fraction_t) { .numerator = numerator, .denominator = (uint32_t)(number.payload >> 32) };
}

plc_number_t plc_number_from_dint(int32_t value)
{
    if (value < 0) return (plc_number_t) { .payload = (uint64_t)-(int64_t)value, .kind = PLC_NUMERIC_NEGATIVE };
    return (plc_number_t) { .payload = (uint64_t)value, .kind = PLC_NUMERIC_NONNEGATIVE };
}

bool plc_number_valid_literal(plc_number_t number)
{
    switch (number.kind) {
    case PLC_NUMERIC_NONNEGATIVE:
        return true;
    case PLC_NUMERIC_NEGATIVE:
        return number.payload != 0 && number.payload <= (UINT64_C(1) << 63);
    case PLC_NUMERIC_REAL:
        return (number.payload & UINT64_C(0x7ff0000000000000)) != UINT64_C(0x7ff0000000000000);
    case PLC_NUMERIC_DECIMAL: {
        const uint32_t denominator = (uint32_t)(number.payload >> 32);
        return denominator != 0 && denominator <= INT32_MAX;
    }
    default:
        return false;
    }
}

bool plc_number_fits_fraction(plc_number_t number)
{
    return number.kind == PLC_NUMERIC_DECIMAL || number.kind == PLC_NUMERIC_REFERENCE ||
        (number.kind == PLC_NUMERIC_NONNEGATIVE && number.payload <= INT32_MAX) ||
        (number.kind == PLC_NUMERIC_NEGATIVE && number.payload <= (uint64_t)INT32_MAX + 1);
}

static double read_real(plc_number_t number)
{
    double real;
    memcpy(&real, &number.payload, sizeof real);
    return real;
}

static double as_real(plc_number_t number)
{
    if (number.kind == PLC_NUMERIC_REAL) return read_real(number);
    uint64_t magnitude = number.payload;
    // The simulator's BigInteger-to-double conversion discards excess significand bits.
    if (magnitude >= (UINT64_C(1) << 53)) {
        unsigned shift = 11 - (unsigned)__builtin_clzll(magnitude);
        magnitude &= UINT64_MAX << shift;
    }
    return number.kind == PLC_NUMERIC_NEGATIVE ? -(double)magnitude : (double)magnitude;
}

static int compare_magnitude(uint64_t left, uint64_t right)
{
    return (left > right) - (left < right);
}

static int compare_integer_to_real(plc_number_t integer, double real)
{
    bool negative = integer.kind == PLC_NUMERIC_NEGATIVE;
    bool real_negative = real < 0.0;
    if (negative != real_negative) return negative ? -1 : 1;

    double magnitude = real_negative ? -real : real;
    if (magnitude >= 0x1p64) return negative ? 1 : -1;

    uint64_t integral = (uint64_t)magnitude;
    int order = compare_magnitude(integer.payload, integral);
    if (order == 0 && magnitude != (double)integral) order = -1;
    return negative ? -order : order;
}

static int compare_integer_to_decimal(plc_number_t integer, plc_fraction_t decimal)
{
    const bool negative = integer.kind == PLC_NUMERIC_NEGATIVE;
    const bool decimal_negative = decimal.numerator < 0;
    if (negative != decimal_negative) return negative ? -1 : 1;

    const uint32_t magnitude = (uint32_t)(decimal_negative ? -decimal.numerator : decimal.numerator);
    const uint32_t divisor = (uint32_t)decimal.denominator;
    int order = compare_magnitude(integer.payload, magnitude / divisor);
    if (order == 0 && magnitude % divisor) order = -1;
    return negative ? -order : order;
}

static int compare_numbers(plc_number_t left, plc_number_t right)
{
    if (left.kind == PLC_NUMERIC_DECIMAL) {
        const plc_fraction_t decimal = read_decimal(left);
        if (right.kind != PLC_NUMERIC_DECIMAL) return -compare_integer_to_decimal(right, decimal);
        const plc_fraction_t other = read_decimal(right);
        const int64_t first = decimal.numerator * other.denominator;
        const int64_t second = other.numerator * decimal.denominator;
        return (first > second) - (first < second);
    }
    if (right.kind == PLC_NUMERIC_DECIMAL) return compare_integer_to_decimal(left, read_decimal(right));
    if (left.kind == PLC_NUMERIC_REAL) {
        double real = read_real(left);
        if (right.kind != PLC_NUMERIC_REAL) return -compare_integer_to_real(right, real);
        double other = read_real(right);
        return (real > other) - (real < other);
    }
    if (right.kind == PLC_NUMERIC_REAL) return compare_integer_to_real(left, read_real(right));
    if (left.kind != right.kind) return left.kind == PLC_NUMERIC_NEGATIVE ? -1 : 1;
    int order = compare_magnitude(left.payload, right.payload);
    return left.kind == PLC_NUMERIC_NEGATIVE ? -order : order;
}

bool plc_number_in_limits(plc_number_t low, plc_number_t test, plc_number_t high)
{
    const bool at_or_above_low = compare_numbers(test, low) >= 0;
    const bool at_or_below_high = compare_numbers(test, high) <= 0;
    return compare_numbers(low, high) <= 0
        ? at_or_above_low && at_or_below_high
        : at_or_above_low || at_or_below_high;
}

static uint64_t dint_limit(bool negative)
{
    return negative ? (uint64_t)INT32_MAX + 1 : INT32_MAX;
}

static bool write_integer(uint64_t magnitude, bool negative, int32_t *result)
{
    if (magnitude > dint_limit(negative)) return false;
    *result = negative ? (int32_t)-(int64_t)magnitude : (int32_t)magnitude;
    return true;
}

static plc_fraction_t as_fraction(plc_number_t number)
{
    if (number.kind == PLC_NUMERIC_DECIMAL) return read_decimal(number);
    const int64_t magnitude = (int64_t)number.payload;
    return (plc_fraction_t) { .numerator = number.kind == PLC_NUMERIC_NEGATIVE ? -magnitude : magnitude, .denominator = 1 };
}

static bool write_nearest_fraction(int64_t numerator, int64_t denominator, int32_t *result)
{
    const bool negative = (numerator < 0) != (denominator < 0);
    const uint64_t magnitude = numerator < 0 ? -(uint64_t)numerator : (uint64_t)numerator;
    const uint64_t divisor = denominator < 0 ? -(uint64_t)denominator : (uint64_t)denominator;
    uint64_t quotient = magnitude / divisor;
    const uint64_t remainder = magnitude % divisor;
    const uint64_t complement = divisor - remainder;
    if (remainder > complement || (remainder == complement && (quotient & 1))) ++quotient;
    return write_integer(quotient, negative, result);
}

static bool calculate_fraction(uint8_t opcode, plc_number_t first, plc_number_t second, int32_t *result)
{
    const plc_fraction_t left = as_fraction(first), right = as_fraction(second);
    // Validated DINT operands and signed-32-bit numerators with positive signed-32-bit
    // denominators keep each product and the sum of two cross products within int64_t.
    switch (opcode) {
    case PLC_NUMERIC_ADD:
        return write_nearest_fraction(left.numerator * right.denominator + right.numerator * left.denominator,
            left.denominator * right.denominator, result);
    case PLC_NUMERIC_SUB:
        return write_nearest_fraction(left.numerator * right.denominator - right.numerator * left.denominator,
            left.denominator * right.denominator, result);
    case PLC_NUMERIC_MUL:
        return write_nearest_fraction(left.numerator * right.numerator, left.denominator * right.denominator, result);
    case PLC_NUMERIC_DIV:
        return write_nearest_fraction(left.numerator * right.denominator, left.denominator * right.numerator, result);
    case PLC_NUMERIC_MOV:
        return write_nearest_fraction(left.numerator, left.denominator, result);
    default:
        return false;
    }
}

static bool add_integers(plc_number_t left, plc_number_t right, bool subtract, int32_t *result)
{
    bool left_negative = left.kind == PLC_NUMERIC_NEGATIVE;
    bool right_negative = (right.kind == PLC_NUMERIC_NEGATIVE) != subtract;
    if (left_negative == right_negative) {
        uint64_t limit = dint_limit(left_negative);
        if (left.payload > limit || right.payload > limit - left.payload) return false;
        return write_integer(left.payload + right.payload, left_negative, result);
    }
    if (left.payload >= right.payload) return write_integer(left.payload - right.payload, left_negative, result);
    return write_integer(right.payload - left.payload, right_negative, result);
}

static bool calculate_integer(uint8_t opcode, plc_number_t left, plc_number_t right, int32_t *result)
{
    bool negative = (left.kind == PLC_NUMERIC_NEGATIVE) != (right.kind == PLC_NUMERIC_NEGATIVE);
    switch (opcode) {
    case PLC_NUMERIC_ADD:
    case PLC_NUMERIC_SUB:
        return add_integers(left, right, opcode == PLC_NUMERIC_SUB, result);
    case PLC_NUMERIC_MUL: {
        if (!left.payload || !right.payload) return write_integer(0, false, result);
        uint64_t limit = dint_limit(negative);
        if (left.payload > limit || right.payload > limit) return false;
        return write_integer((uint64_t)(uint32_t)left.payload * (uint32_t)right.payload, negative, result);
    }
    case PLC_NUMERIC_DIV: {
        uint64_t quotient = (left.payload | right.payload) <= UINT32_MAX
            ? (uint32_t)left.payload / (uint32_t)right.payload : left.payload / right.payload;
        return write_integer(quotient, negative, result);
    }
    case PLC_NUMERIC_MOV:
        return write_integer(left.payload, left.kind == PLC_NUMERIC_NEGATIVE, result);
    default:
        return false;
    }
}

static bool calculate_real(uint8_t opcode, double left, double right, int32_t *result)
{
    double value;
    switch (opcode) {
    case PLC_NUMERIC_ADD: value = left + right; break;
    case PLC_NUMERIC_SUB: value = left - right; break;
    case PLC_NUMERIC_MUL: value = left * right; break;
    case PLC_NUMERIC_DIV: value = left / right; break;
    case PLC_NUMERIC_MOV: value = left; break;
    default: return false;
    }
    // These open bounds allow fractional values that truncate to INT32_MIN or INT32_MAX.
    if (!(value > -2147483649.0 && value < 2147483648.0)) return false;
    *result = (int32_t)value;
    return true;
}

const char *plc_numeric_execute(uint8_t opcode, plc_number_t left, plc_number_t right, int32_t *result, bool *power)
{
    if (opcode >= PLC_NUMERIC_EQU && opcode <= PLC_NUMERIC_LEQ) {
        int order = compare_numbers(left, right);
        switch (opcode) {
        case PLC_NUMERIC_EQU: *power = order == 0; break;
        case PLC_NUMERIC_NEQ: *power = order != 0; break;
        case PLC_NUMERIC_GRT: *power = order > 0; break;
        case PLC_NUMERIC_LES: *power = order < 0; break;
        case PLC_NUMERIC_GEQ: *power = order >= 0; break;
        case PLC_NUMERIC_LEQ: *power = order <= 0; break;
        }
        return NULL;
    }

    const bool zero = right.kind == PLC_NUMERIC_REAL ? read_real(right) == 0.0 :
        right.kind == PLC_NUMERIC_DECIMAL ? (uint32_t)right.payload == 0 : !right.payload;
    if (opcode == PLC_NUMERIC_DIV && zero)
        return "Division by zero.";

    bool ok;
    if (left.kind == PLC_NUMERIC_DECIMAL || right.kind == PLC_NUMERIC_DECIMAL)
        ok = calculate_fraction(opcode, left, right, result);
    else if (left.kind == PLC_NUMERIC_REAL || right.kind == PLC_NUMERIC_REAL)
        ok = calculate_real(opcode, as_real(left), as_real(right), result);
    else
        ok = calculate_integer(opcode, left, right, result);
    if (ok) return NULL;
    switch (opcode) {
    case PLC_NUMERIC_ADD: return "ADD result is outside the DINT range.";
    case PLC_NUMERIC_SUB: return "SUB result is outside the DINT range.";
    case PLC_NUMERIC_MUL: return "MUL result is outside the DINT range.";
    case PLC_NUMERIC_DIV: return "DIV result is outside the DINT range.";
    case PLC_NUMERIC_MOV: return "MOV result is outside the DINT range.";
    default: return "Unsupported numeric instruction.";
    }
}
