#ifndef PLC_NUMERIC_H
#define PLC_NUMERIC_H

#include <stdbool.h>
#include <stdint.h>

enum {
    PLC_NUMERIC_REFERENCE = 0,
    PLC_NUMERIC_NONNEGATIVE = 1,
    PLC_NUMERIC_NEGATIVE = 2,
    PLC_NUMERIC_REAL = 3,
    PLC_NUMERIC_DECIMAL = 4,
    PLC_NUMERIC_ABSENT = 255
};

enum {
    PLC_NUMERIC_ADD = 13, PLC_NUMERIC_SUB, PLC_NUMERIC_MUL, PLC_NUMERIC_DIV,
    PLC_NUMERIC_EQU, PLC_NUMERIC_NEQ, PLC_NUMERIC_GRT, PLC_NUMERIC_LES,
    PLC_NUMERIC_GEQ, PLC_NUMERIC_LEQ, PLC_NUMERIC_MOV, PLC_NUMERIC_LIM = 32
};

typedef struct {
    uint64_t payload;
    uint8_t kind;
} plc_number_t;

plc_number_t plc_number_from_dint(int32_t value);
bool plc_number_valid_literal(plc_number_t number);
bool plc_number_fits_fraction(plc_number_t number);
bool plc_number_in_limits(plc_number_t low, plc_number_t test, plc_number_t high);

/* All operands have been validated and references resolved by the caller. */
const char *plc_numeric_execute(uint8_t opcode, plc_number_t left, plc_number_t right, int32_t *result, bool *power);

#endif
