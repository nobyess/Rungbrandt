#include "plc_vm.h"
#include "plc_numeric.h"

#include <float.h>
#include <limits.h>
#include <math.h>
#include <string.h>

_Static_assert(sizeof(float) == sizeof(int32_t) && FLT_MANT_DIG == 24 && FLT_MAX_EXP == 128,
    "PLC REAL values require IEEE binary32.");

enum {
    OP_RUNG = 1, OP_SPLIT, OP_PARALLEL, OP_JOIN, OP_XIC, OP_XIO, OP_OTE, OP_TON, OP_TOFF,
    OP_OTL, OP_OTU, OP_ONS, OP_SHIFT_OUTPUT = 24, OP_TOG, OP_BTN, OP_SHIFT_INPUT,
    OP_CTU, OP_CTD, OP_RES, OP_RTO, OP_PID = 33
};
enum {
    SLOT_INPUT = 1, SLOT_TIMER_TIME = 2, SLOT_TIMER_ACC = 4, SLOT_SHIFT_SIGNAL = 8,
    SLOT_PHYSICAL = 16, SLOT_BUTTON = 32, SLOT_SYSTEM = 64
};
enum { TIMER_ACC = 1, TIMER_EN, TIMER_TT, TIMER_DN, TIMER_SIZE };
enum { COUNTER_ACC = 1, COUNTER_CU, COUNTER_CD, COUNTER_DN, COUNTER_OV, COUNTER_UN, COUNTER_SIZE };
enum {
    PID_KP, PID_KI, PID_KD, PID_MIN, PID_MAX, PID_REVERSE, PID_AUTO, PID_MANUAL, PID_ERROR, PID_INTEGRAL
};
enum { TIMER_FIRST_MEMBER = 30, COUNTER_FIRST_MEMBER = 40 };
enum { PID_FIRST_MEMBER = 50 };
enum { BUTTON_LEASE_MS = 750 };
enum { SYSTEM_SECOND_MS = 1000, SYSTEM_MINUTE_MS = 60000 };

typedef struct {
    const uint8_t *next;
    const uint8_t *end;
} reader_t;

static const uint8_t zero_uuid[16];
static const uint8_t system_uuid[16] = { 0, 0, 0, 23 };
static const uint8_t system_paths[PLC_SYSTEM_VALUE_COUNT][34] = {
    [PLC_SYSTEM_SCAN_TIME] = { PLC_STEP_MEMBER, 0, 0, 0, 39 },
    [PLC_SYSTEM_FIRST_SCAN] = { PLC_STEP_MEMBER, 0, 0, 0, 35 },
    [PLC_SYSTEM_ONE_SECOND] = { PLC_STEP_MEMBER, 0, 0, 0, 36, [17] = PLC_STEP_MEMBER, 0, 0, 0, 37 },
    [PLC_SYSTEM_ONE_MINUTE] = { PLC_STEP_MEMBER, 0, 0, 0, 36, [17] = PLC_STEP_MEMBER, 0, 0, 0, 38 }
};
static const uint8_t timer_accumulated_uuid[16] = { 0, 0, 0, 31 };

static const uint8_t *take(reader_t *reader, size_t size)
{
    if (size > (size_t)(reader->end - reader->next)) {
        return NULL;
    }
    const uint8_t *bytes = reader->next;
    reader->next += size;
    return bytes;
}

static uint16_t read_u16(const uint8_t *bytes)
{
    return (uint16_t)(bytes[0] | ((uint16_t)bytes[1] << 8));
}

static uint32_t read_u32(const uint8_t *bytes)
{
    return bytes[0] | ((uint32_t)bytes[1] << 8) | ((uint32_t)bytes[2] << 16) | ((uint32_t)bytes[3] << 24);
}

static uint64_t read_u64(const uint8_t *bytes)
{
    return read_u32(bytes) | ((uint64_t)read_u32(bytes + 4) << 32);
}

static int32_t signed_bits(uint32_t bits)
{
    return bits <= INT32_MAX ? (int32_t)bits : -1 - (int32_t)(UINT32_MAX - bits);
}

static float read_real(int32_t bits)
{
    float real;
    memcpy(&real, &bits, sizeof real);
    return real;
}

static int32_t real_bits(float real)
{
    int32_t bits;
    memcpy(&bits, &real, sizeof bits);
    return bits;
}

static bool same_uuid(const uint8_t *a, const uint8_t *b)
{
    return memcmp(a, b, 16) == 0;
}

static uint8_t find_system_field(const uint8_t *path, uint8_t size)
{
    for (uint8_t field = 0; field < PLC_SYSTEM_VALUE_COUNT; field++) {
        const uint8_t expected = field == PLC_SYSTEM_SCAN_TIME || field == PLC_SYSTEM_FIRST_SCAN ? 17 : 34;
        if (size == expected && memcmp(path, system_paths[field], size) == 0) return field;
    }
    return PLC_SYSTEM_VALUE_COUNT;
}

static uint8_t system_type(uint8_t field)
{
    return field == PLC_SYSTEM_SCAN_TIME ? PLC_TYPE_DINT : PLC_TYPE_BOOL;
}

static bool board_pin_available(uint8_t pin, uint8_t mode, uint8_t pull)
{
    // ESP32-DevKitC-32 profile revision 1. GPIO12 is further restricted to
    // shift-register serial data after the optional descriptor table is read.
    switch (pin) {
    case PLC_SRI_LOAD_GPIO: case PLC_SRI_CLOCK_GPIO:
    case 12:
        return mode == PLC_IO_OUTPUT && pull == PLC_PULL_NONE;
    case PLC_SRI_DATA_GPIO:
        return mode == PLC_IO_INPUT && pull == PLC_PULL_NONE;
    case 4: case 13: case 14: case 18: case 19: case 21: case 22: case 23:
    case 25: case 26: case 27: case 32: case 33:
        return true;
    case 34: case 35: case 36: case 39:
        return mode == PLC_IO_INPUT && pull == PLC_PULL_NONE;
    default:
        return false;
    }
}

static const char *decode_slots(reader_t *reader, plc_image_t *image)
{
    size_t used = 0;
    for (uint16_t index = 0; index < image->slot_count; index++) {
        const uint8_t *fields = take(reader, 38);
        if (!fields) {
            return "Incomplete slot.";
        }
        plc_slot_t *slot = &image->slots[index];
        slot->type = fields[0];
        slot->path_steps = fields[1];
        slot->initial = signed_bits(read_u32(fields + 2));
        memcpy(slot->scope, fields + 6, 16);
        memcpy(slot->tag, fields + 22, 16);
        if (slot->path_steps > PLC_MAX_PATH ||
            (slot->type != PLC_TYPE_BOOL && slot->type != PLC_TYPE_DINT && slot->type != PLC_TYPE_REAL) ||
            (slot->type == PLC_TYPE_BOOL && slot->initial != 0 && slot->initial != 1) ||
            (slot->type == PLC_TYPE_REAL && !isfinite(read_real(slot->initial))) ||
            same_uuid(slot->tag, zero_uuid)) {
            return "Invalid slot type, path or value.";
        }

        slot->path_offset = (uint16_t)used;
        for (uint8_t step = 0; step < slot->path_steps; step++) {
            const uint8_t *kind = take(reader, 1);
            if (!kind || (*kind != PLC_STEP_MEMBER && *kind != PLC_STEP_INDEX)) {
                return "Invalid slot path step.";
            }
            size_t size = *kind == PLC_STEP_MEMBER ? 16 : 4;
            const uint8_t *key = take(reader, size);
            if (!key || (*kind == PLC_STEP_MEMBER && same_uuid(key, zero_uuid)) ||
                (*kind == PLC_STEP_INDEX && read_u32(key) > INT32_MAX)) {
                return "Invalid slot path key.";
            }
            image->paths[used++] = *kind;
            memcpy(image->paths + used, key, size);
            used += size;
        }
        slot->path_size = (uint8_t)(used - slot->path_offset);
        if (same_uuid(slot->tag, system_uuid)) {
            uint8_t field = find_system_field(image->paths + slot->path_offset, slot->path_size);
            if (field == PLC_SYSTEM_VALUE_COUNT || !same_uuid(slot->scope, zero_uuid) ||
                slot->type != system_type(field) || slot->initial != 0) {
                return "Invalid read-only System value slot.";
            }
            slot->flags |= SLOT_SYSTEM;
            image->system_slots[field] = index;
        }
        for (uint16_t previous = 0; previous < index; previous++) {
            const plc_slot_t *other = &image->slots[previous];
            if (same_uuid(other->scope, slot->scope) && same_uuid(other->tag, slot->tag) &&
                other->path_size == slot->path_size &&
                memcmp(image->paths + other->path_offset, image->paths + slot->path_offset, slot->path_size) == 0) {
                return "Duplicate tag slot.";
            }
        }
    }
    return NULL;
}

static const char *decode_references(reader_t *reader, plc_image_t *image)
{
    for (uint16_t index = 0; index < image->reference_count; index++) {
        const uint8_t *fields = take(reader, 9);
        if (!fields) {
            return "Incomplete operand.";
        }
        plc_operand_t *ref = &image->refs[index];
        *ref = (plc_operand_t) {
            .base = read_u16(fields), .index_slot = read_u16(fields + 2),
            .stride = read_u16(fields + 4), .count = read_u16(fields + 6),
            .bit = fields[8]
        };
        if (ref->base >= image->slot_count || !ref->count ||
            (ref->bit != PLC_WHOLE_SLOT && ref->bit > 31)) {
            return "Invalid operand location.";
        }
        if (ref->index_slot == UINT16_MAX) {
            if (ref->stride || ref->count != 1) {
                return "Invalid fixed operand.";
            }
        } else if (ref->index_slot >= image->slot_count ||
            image->slots[ref->index_slot].type != PLC_TYPE_DINT || ref->stride == 0 ||
            ref->base + (uint32_t)(ref->count - 1) * ref->stride >= image->slot_count) {
            return "Invalid indexed operand.";
        }
    }
    return NULL;
}

static const char *decode_channels(reader_t *reader, plc_image_t *image)
{
    uint64_t claimed_pins = 0;
    bool claimed_slots[PLC_MAX_SLOTS] = { false };
    for (uint16_t index = 0; index < image->io_count; index++) {
        const uint8_t *fields = take(reader, 16);
        if (!fields) {
            return "Incomplete I/O mapping.";
        }
        plc_io_mapping_t *mapping = &image->io[index];
        *mapping = (plc_io_mapping_t) {
            .slot = read_u16(fields), .pin = fields[2], .mode = fields[3], .active_low = fields[4] != 0,
            .pull = fields[5], .on_ms = read_u32(fields + 6), .off_ms = read_u32(fields + 10),
            .stop = fields[14], .fault = fields[15]
        };
        if (mapping->slot >= image->slot_count ||
            (mapping->mode != PLC_IO_INPUT && mapping->mode != PLC_IO_OUTPUT) || fields[4] > 1 ||
            mapping->pull > PLC_PULL_DOWN || mapping->stop > PLC_OUTPUT_HOLD || mapping->fault > PLC_OUTPUT_HOLD ||
            (mapping->mode == PLC_IO_OUTPUT && mapping->pull != PLC_PULL_NONE) ||
            !board_pin_available(mapping->pin, mapping->mode, mapping->pull)) {
            return "I/O mapping is not supported on ESP32-DevKitC-32.";
        }
        plc_slot_t *slot = &image->slots[mapping->slot];
        uint64_t mask = UINT64_C(1) << mapping->pin;
        if ((claimed_pins & mask) || claimed_slots[mapping->slot] ||
            slot->type != PLC_TYPE_BOOL || slot->path_steps != 0 || !same_uuid(slot->scope, zero_uuid)) {
            return "I/O mappings need distinct pins and scalar global BOOL tags.";
        }
        claimed_pins |= mask;
        claimed_slots[mapping->slot] = true;
        slot->flags |= SLOT_PHYSICAL;
        if (mapping->mode == PLC_IO_INPUT) {
            slot->flags |= SLOT_INPUT;
        }
    }
    return NULL;
}

static const char *decode_shifts(reader_t *reader, plc_image_t *image)
{
    if (reader->next != reader->end) {
        const uint8_t *count = take(reader, 2);
        if (!count) return "Incomplete shift register output table.";
        image->shift_count = read_u16(count);
        if (image->shift_count > PLC_MAX_SHIFT_OUTPUTS || (!image->shift_count && reader->next == reader->end))
            return "Invalid shift register output table size.";
    }

    for (uint16_t index = 0; index < image->shift_count; index++) {
        const uint8_t *fields = take(reader, 16);
        if (!fields) return "Incomplete shift register output.";
        plc_shift_output_t *shift = &image->shifts[index];
        *shift = (plc_shift_output_t) {
            .data_reference = read_u16(fields), .bit_count = fields[2], .data = fields[3],
            .clock = fields[4], .latch = fields[5], .enable = fields[6], .flags = fields[7],
            .stop_word = read_u32(fields + 8), .fault_word = read_u32(fields + 12)
        };
        if (shift->data_reference >= image->reference_count || shift->bit_count < 1 || shift->bit_count > 32 ||
            (shift->flags & ~(PLC_SHIFT_ACTIVE_LOW | PLC_SHIFT_STOP_HOLD | PLC_SHIFT_FAULT_HOLD))) {
            return "Invalid shift register data operand, bit count or settings.";
        }
        const plc_operand_t *data = &image->refs[shift->data_reference];
        if (data->bit != PLC_WHOLE_SLOT) return "Shift register output data must be a DINT.";
        for (uint16_t i = 0; i < data->count; i++) {
            if (image->slots[data->base + (uint32_t)i * data->stride].type != PLC_TYPE_DINT)
                return "Shift register output data must be a DINT.";
        }

        const uint8_t channels[] = { shift->data, shift->clock, shift->latch, shift->enable };
        for (uint8_t signal = PLC_SHIFT_DATA; signal <= PLC_SHIFT_ENABLE; signal++) {
            const uint8_t channel = channels[signal - PLC_SHIFT_DATA];
            if (signal == PLC_SHIFT_ENABLE && channel == UINT8_MAX) continue;
            if (channel >= image->io_count) return "Shift register signal has no digital output.";
            plc_io_mapping_t *mapping = &image->io[channel];
            if (mapping->mode != PLC_IO_OUTPUT || mapping->active_low || mapping->shift_signal != PLC_SHIFT_NONE)
                return "Shift register signals need distinct, non-inverted digital outputs.";
            mapping->shift_signal = signal;
            image->slots[mapping->slot].flags |= SLOT_SHIFT_SIGNAL;
        }
    }
    for (uint16_t i = 0; i < image->io_count; i++) {
        const plc_io_mapping_t *mapping = &image->io[i];
        if (mapping->pin == 12 && mapping->shift_signal != PLC_SHIFT_DATA)
            return "GPIO12 is reserved except for shift register serial data.";
    }
    return NULL;
}

static const char *decode_numeric(reader_t *reader, plc_image_t *image)
{
    if (reader->next == reader->end) return NULL;
    const uint8_t *count = take(reader, 2);
    if (!count) return "Incomplete numeric operand table.";
    const uint16_t encoded_count = read_u16(count);
    image->nearest_even = (encoded_count & PLC_NUMERIC_NEAREST_EVEN) != 0;
    image->numeric_count = encoded_count & ~PLC_NUMERIC_NEAREST_EVEN;
    if (image->numeric_count > PLC_MAX_CODE || (!image->numeric_count && (image->nearest_even || reader->next == reader->end)))
        return "Invalid numeric operand table size.";
    size_t size = (size_t)image->numeric_count * PLC_NUMERIC_RECORD_SIZE;
    const uint8_t *fields = take(reader, size);
    if (!fields) return "Incomplete numeric operands.";
    memcpy(image->numeric, fields, size);
    return NULL;
}

static const char *decode_shift_inputs(reader_t *reader, plc_image_t *image)
{
    if (reader->next != reader->end) {
        const uint8_t *count = take(reader, 2);
        if (!count) return "Incomplete SRI descriptor table.";
        image->shift_input_count = read_u16(count);
        if (image->shift_input_count > PLC_MAX_SHIFT_INPUTS || (!image->shift_input_count && reader->next == reader->end))
            return "Invalid SRI descriptor table size.";
    }
    for (uint16_t index = 0; index < image->shift_input_count; index++) {
        const uint8_t *fields = take(reader, 8);
        if (!fields) return "Incomplete SRI descriptor.";
        plc_shift_input_t *shift = &image->shift_inputs[index];
        *shift = (plc_shift_input_t) {
            .destination = read_u16(fields), .bit_count = fields[2], .data = fields[3],
            .clock = fields[4], .load = fields[5], .active_low = fields[6] != 0
        };
        if (shift->bit_count < 1 || shift->bit_count > 32 || fields[6] > 1 || fields[7] != 0)
            return "Invalid SRI bit count or settings.";
        const uint8_t channels[] = { shift->data, shift->clock, shift->load };
        for (uint8_t signal = PLC_SHIFT_INPUT_DATA; signal <= PLC_SHIFT_INPUT_LOAD; signal++) {
            const uint8_t channel = channels[signal - PLC_SHIFT_INPUT_DATA];
            const uint8_t mode = signal == PLC_SHIFT_INPUT_DATA ? PLC_IO_INPUT : PLC_IO_OUTPUT;
            if (channel >= image->io_count) return "SRI signal needs a mapped digital I/O tag.";
            plc_io_mapping_t *mapping = &image->io[channel];
            if (mapping->mode != mode || mapping->active_low || mapping->pull != PLC_PULL_NONE ||
                mapping->on_ms || mapping->off_ms || mapping->shift_signal != PLC_SHIFT_NONE)
                return "SRI needs distinct, non-inverted digital signals without pull resistors or debounce.";
            mapping->shift_signal = signal;
            image->slots[mapping->slot].flags |= SLOT_SHIFT_SIGNAL;
        }
    }

    for (uint16_t index = 0; index < image->io_count; index++) {
        const plc_io_mapping_t *mapping = &image->io[index];
        if ((mapping->pin == PLC_SRI_LOAD_GPIO && mapping->shift_signal != PLC_SHIFT_INPUT_LOAD) ||
            (mapping->pin == PLC_SRI_CLOCK_GPIO && mapping->shift_signal != PLC_SHIFT_INPUT_CLOCK) ||
            (mapping->pin == PLC_SRI_DATA_GPIO && mapping->shift_signal != PLC_SHIFT_INPUT_DATA))
            return "GPIO0, GPIO2 and GPIO15 are reserved for SRI Load, Clock and Serial Data respectively.";
    }
    return NULL;
}

static const char *decode_pids(reader_t *reader, plc_image_t *image)
{
    if (reader->next == reader->end) return NULL;
    const uint8_t *count = take(reader, 2);
    if (!count) return "Incomplete PID descriptor table.";
    image->pid_count = read_u16(count);
    if (!image->pid_count || image->pid_count > PLC_MAX_PIDS) return "Invalid PID descriptor table size.";
    for (uint16_t index = 0; index < image->pid_count; index++) {
        const uint8_t *fields = take(reader, 8);
        if (!fields) return "Incomplete PID descriptor.";
        image->pids[index] = (plc_pid_t) {
            .loop = read_u16(fields), .pv = read_u16(fields + 2), .sp = read_u16(fields + 4), .cv = read_u16(fields + 6)
        };
    }
    return NULL;
}

static plc_number_t encoded_number(const uint8_t *bytes)
{
    return (plc_number_t) { .kind = bytes[0], .payload = read_u64(bytes + 1) };
}

static const uint8_t *slot_final_member(const plc_image_t *image, const plc_slot_t *slot)
{
    if (!slot->path_steps) return NULL;
    const uint8_t *step = image->paths + slot->path_offset;
    for (uint8_t index = 1; index < slot->path_steps; index++) {
        step += *step == PLC_STEP_MEMBER ? 17 : 5;
    }
    return *step == PLC_STEP_MEMBER ? step + 1 : NULL;
}

static bool counter_status_member(const uint8_t *member)
{
    if (!member || member[3] < COUNTER_FIRST_MEMBER + COUNTER_ACC ||
        member[3] >= COUNTER_FIRST_MEMBER + COUNTER_SIZE) return false;
    const uint8_t expected[16] = { [3] = member[3] };
    return same_uuid(member, expected);
}

static bool pid_status_member(const uint8_t *member)
{
    if (!member || (member[3] != PID_FIRST_MEMBER + PID_ERROR && member[3] != PID_FIRST_MEMBER + PID_INTEGRAL))
        return false;
    const uint8_t expected[16] = { [3] = member[3] };
    return same_uuid(member, expected);
}

static bool visible_slot(const plc_slot_t *slot, const plc_instruction_t *instruction)
{
    return same_uuid(slot->scope, zero_uuid) || same_uuid(slot->scope, instruction->routine);
}

static bool valid_scalar_reference(const plc_image_t *image, const plc_instruction_t *instruction,
    uint16_t index, uint8_t type, bool destination)
{
    if (index >= image->reference_count) return false;
    const plc_operand_t *ref = &image->refs[index];
    if (ref->bit != PLC_WHOLE_SLOT ||
        (ref->index_slot != UINT16_MAX && !visible_slot(&image->slots[ref->index_slot], instruction))) return false;

    for (uint16_t i = 0; i < ref->count; i++) {
        const plc_slot_t *slot = &image->slots[ref->base + (uint32_t)i * ref->stride];
        if (slot->type != type || !visible_slot(slot, instruction)) return false;
        if (!destination) continue;

        if (slot->flags & (SLOT_SYSTEM | SLOT_PHYSICAL | SLOT_BUTTON | SLOT_TIMER_ACC)) return false;
        const uint8_t *member = slot_final_member(image, slot);
        if (counter_status_member(member) || pid_status_member(member) ||
            (member && same_uuid(member, timer_accumulated_uuid))) return false;
    }
    return true;
}

static bool valid_numeric_source(const plc_image_t *image, const plc_instruction_t *instruction, plc_number_t source)
{
    if (source.kind == PLC_NUMERIC_REFERENCE) {
        return source.payload < image->reference_count &&
            valid_scalar_reference(image, instruction, (uint16_t)source.payload, PLC_TYPE_DINT, false);
    }
    if ((source.kind == PLC_NUMERIC_REAL && image->nearest_even) ||
        (source.kind == PLC_NUMERIC_DECIMAL && !image->nearest_even)) return false;
    return source.kind != PLC_NUMERIC_ABSENT && plc_number_valid_literal(source);
}

static bool numeric_comparison(uint8_t opcode)
{
    return (opcode >= PLC_NUMERIC_EQU && opcode <= PLC_NUMERIC_LEQ) || opcode == PLC_NUMERIC_LIM;
}

static const char *validate_numeric_instruction(const plc_image_t *image, const plc_instruction_t *instruction)
{
    const uint8_t *record = image->numeric[instruction->reference];
    uint16_t destination = read_u16(record);
    if (numeric_comparison(instruction->opcode)) {
        if (destination != UINT16_MAX) return "A comparison does not take a destination.";
    } else if (!valid_scalar_reference(image, instruction, destination, PLC_TYPE_DINT, true)) {
        return "Numeric destination must be a writable DINT.";
    }

    plc_number_t left = encoded_number(record + 2), right = encoded_number(record + 11);
    if (!valid_numeric_source(image, instruction, left)) return "Numeric source must be a DINT or a numeric literal.";
    if (instruction->opcode == PLC_NUMERIC_MOV) {
        if (right.kind != PLC_NUMERIC_ABSENT || right.payload) return "MOV takes one source operand.";
    } else if (!valid_numeric_source(image, instruction, right)) {
        return "Numeric source must be a DINT or a numeric literal.";
    }
    if (instruction->opcode == PLC_NUMERIC_LIM) {
        const uint8_t *high_record = image->numeric[instruction->reference + 1];
        plc_number_t high = encoded_number(high_record + 2), absent = encoded_number(high_record + 11);
        if (read_u16(high_record) != UINT16_MAX || !valid_numeric_source(image, instruction, high) ||
            absent.kind != PLC_NUMERIC_ABSENT || absent.payload) {
            return "LIM high limit must be a DINT or a numeric literal.";
        }
    }
    if (!numeric_comparison(instruction->opcode) && (left.kind == PLC_NUMERIC_DECIMAL || right.kind == PLC_NUMERIC_DECIMAL) &&
        (!plc_number_fits_fraction(left) || (instruction->opcode != PLC_NUMERIC_MOV && !plc_number_fits_fraction(right)))) {
        return "A decimal arithmetic operand cannot exceed the DINT range.";
    }
    return NULL;
}

static bool valid_instance_storage(const plc_image_t *image, uint16_t base, unsigned size, uint8_t first_member)
{
    if ((unsigned)base + size > image->slot_count) {
        return false;
    }
    const plc_slot_t *first = &image->slots[base];
    if (first->path_steps == 0 || first->path_size < 17) {
        return false;
    }
    size_t parent_size = first->path_size - 17;
    const uint8_t *prefix = image->paths + first->path_offset;
    for (unsigned i = 0; i < size; i++) {
        const plc_slot_t *slot = &image->slots[base + i];
        const uint8_t *path = image->paths + slot->path_offset;
        uint8_t member[16] = { 0, 0, 0, (uint8_t)(first_member + i) };
        uint8_t type = first_member == PID_FIRST_MEMBER
            ? (i == PID_REVERSE || i == PID_AUTO ? PLC_TYPE_BOOL : PLC_TYPE_REAL)
            : (i <= TIMER_ACC ? PLC_TYPE_DINT : PLC_TYPE_BOOL);
        if (!same_uuid(first->scope, slot->scope) || !same_uuid(first->tag, slot->tag) ||
            slot->path_steps != first->path_steps || slot->path_size != first->path_size ||
            memcmp(prefix, path, parent_size) != 0 || path[parent_size] != PLC_STEP_MEMBER ||
            !same_uuid(path + parent_size + 1, member) ||
            slot->type != type ||
            (first_member == TIMER_FIRST_MEMBER && type == PLC_TYPE_DINT && slot->initial < 0)) {
            return false;
        }
    }
    return true;
}

static bool valid_timer(plc_image_t *image, uint16_t base)
{
    if (!valid_instance_storage(image, base, TIMER_SIZE, TIMER_FIRST_MEMBER)) return false;
    image->slots[base].flags |= SLOT_TIMER_TIME;
    image->slots[base + TIMER_ACC].flags |= SLOT_TIMER_TIME | SLOT_TIMER_ACC;
    return true;
}

static bool valid_instance_reference(plc_image_t *image, const plc_instruction_t *instruction)
{
    const plc_operand_t *ref = &image->refs[instruction->reference];
    if (ref->bit != PLC_WHOLE_SLOT ||
        (ref->index_slot != UINT16_MAX && !visible_slot(&image->slots[ref->index_slot], instruction))) return false;
    const bool only_counter = instruction->opcode == OP_CTU || instruction->opcode == OP_CTD;
    const bool counter = only_counter || (instruction->opcode == OP_RES &&
        valid_instance_storage(image, ref->base, COUNTER_SIZE, COUNTER_FIRST_MEMBER));
    for (uint16_t i = 0; i < ref->count; i++) {
        const uint16_t slot = (uint16_t)(ref->base + (uint32_t)i * ref->stride);
        if (!visible_slot(&image->slots[slot], instruction)) return false;
        if (counter ? !valid_instance_storage(image, slot, COUNTER_SIZE, COUNTER_FIRST_MEMBER) : !valid_timer(image, slot))
            return false;
    }
    return true;
}

static const char *validate_pid_instruction(const plc_image_t *image, const plc_instruction_t *instruction,
    bool loops_used[PLC_MAX_SLOTS])
{
    const plc_pid_t *pid = &image->pids[instruction->reference];
    if (pid->loop >= image->reference_count) return "PID needs a dedicated loop tag.";
    const plc_operand_t *loop = &image->refs[pid->loop];
    if (loop->index_slot != UINT16_MAX || loop->bit != PLC_WHOLE_SLOT ||
        image->slots[loop->base].path_steps != 1 || !visible_slot(&image->slots[loop->base], instruction) ||
        !valid_instance_storage(image, loop->base, PLC_PID_MEMBER_COUNT, PID_FIRST_MEMBER) || loops_used[loop->base])
        return "PID needs a dedicated loop tag.";
    if (!valid_scalar_reference(image, instruction, pid->pv, PLC_TYPE_REAL, false) ||
        !valid_scalar_reference(image, instruction, pid->sp, PLC_TYPE_REAL, false) ||
        !valid_scalar_reference(image, instruction, pid->cv, PLC_TYPE_REAL, true))
        return "PID needs REAL PV and SP tags and a writable REAL CV tag.";
    loops_used[loop->base] = true;
    return NULL;
}

static const char *validate_code(plc_image_t *image)
{
    bool has_parallel[PLC_MAX_BRANCH_DEPTH];
    bool shifts_used[PLC_MAX_SHIFT_OUTPUTS] = { false };
    bool shift_inputs_used[PLC_MAX_SHIFT_INPUTS] = { false };
    bool numeric_used[PLC_MAX_CODE] = { false };
    bool pids_used[PLC_MAX_PIDS] = { false };
    bool pid_loops_used[PLC_MAX_SLOTS] = { false };
    bool other_writers[PLC_MAX_SLOTS] = { false };
    size_t depth = 0;
    if (image->code_count == 0 || image->code[0].opcode != OP_RUNG) {
        return "The program must start with a rung.";
    }
    for (uint16_t index = 0; index < image->code_count; index++) {
        const plc_instruction_t *instruction = &image->code[index];
        uint8_t opcode = instruction->opcode;
        if (opcode == OP_SHIFT_OUTPUT) {
            if (instruction->reference >= image->shift_count || shifts_used[instruction->reference])
                return "Shift register output needs its own signal assignments.";
            shifts_used[instruction->reference] = true;
            continue;
        }
        if (opcode == OP_SHIFT_INPUT) {
            if (instruction->reference >= image->shift_input_count || shift_inputs_used[instruction->reference])
                return "SRI needs its own signal assignments.";
            if (!valid_scalar_reference(image, instruction, image->shift_inputs[instruction->reference].destination, PLC_TYPE_DINT, true))
                return "SRI destination must be a writable DINT.";
            shift_inputs_used[instruction->reference] = true;
            continue;
        }
        if (opcode == OP_PID) {
            if (instruction->reference >= image->pid_count || pids_used[instruction->reference])
                return "PID needs its own operand descriptor.";
            const char *error = validate_pid_instruction(image, instruction, pid_loops_used);
            if (error) return error;
            pids_used[instruction->reference] = true;
            continue;
        }
        if ((opcode >= PLC_NUMERIC_ADD && opcode <= PLC_NUMERIC_MOV) || opcode == PLC_NUMERIC_LIM) {
            if (instruction->reference >= image->numeric_count || numeric_used[instruction->reference] ||
                (opcode == PLC_NUMERIC_LIM && (instruction->reference + 1 >= image->numeric_count ||
                    numeric_used[instruction->reference + 1])))
                return "Numeric instruction needs its own operand descriptor.";
            const char *error = validate_numeric_instruction(image, instruction);
            if (error) return error;
            numeric_used[instruction->reference] = true;
            if (opcode == PLC_NUMERIC_LIM) numeric_used[instruction->reference + 1] = true;
            continue;
        }
        if (opcode < OP_RUNG || (opcode > OP_ONS && opcode != OP_TOG && opcode != OP_BTN &&
            (opcode < OP_CTU || opcode > OP_RTO))) {
            return "Unsupported ladder instruction.";
        }
        if (opcode <= OP_JOIN) {
            if (instruction->reference != UINT16_MAX) {
                return "Unexpected operand on a wiring instruction.";
            }
            switch (opcode) {
            case OP_RUNG:
                if (depth) return "Rung ends inside a branch.";
                break;
            case OP_SPLIT:
                if (depth == PLC_MAX_BRANCH_DEPTH) return "Branch nesting exceeds the controller limit.";
                has_parallel[depth++] = false;
                break;
            case OP_PARALLEL:
                if (!depth) return "Parallel path has no branch.";
                has_parallel[depth - 1] = true;
                break;
            case OP_JOIN:
                if (!depth || !has_parallel[depth - 1]) return "Join needs two branch paths.";
                depth--;
                break;
            }
            continue;
        }
        if (instruction->reference >= image->reference_count) {
            return "Instruction references a missing operand.";
        }
        if (opcode == OP_TON || opcode == OP_TOFF || (opcode >= OP_CTU && opcode <= OP_RTO)) {
            if (!valid_instance_reference(image, instruction)) return "Invalid timer or counter storage.";
            continue;
        }

        const plc_operand_t *ref = &image->refs[instruction->reference];
        if (opcode == OP_BTN) {
            plc_slot_t *slot = &image->slots[ref->base];
            if (ref->index_slot != UINT16_MAX || ref->bit != PLC_WHOLE_SLOT || slot->type != PLC_TYPE_BOOL ||
                slot->path_steps || (slot->flags & SLOT_PHYSICAL) ||
                (!same_uuid(slot->scope, zero_uuid) && !same_uuid(slot->scope, instruction->routine))) {
                return "A momentary button needs a local or global scalar BOOL without a physical I/O mapping.";
            }
            if ((slot->flags & SLOT_BUTTON) || other_writers[ref->base]) {
                return "Only one momentary button and OTU instructions may write this button tag.";
            }
            if (same_uuid(instruction->instruction, zero_uuid)) return "A momentary button needs an instruction ID.";
            for (uint16_t i = 0; i < image->button_count; i++) {
                if (same_uuid(instruction->instruction, image->code[image->buttons[i].instruction].instruction))
                    return "A momentary button needs a unique instruction ID.";
            }
            slot->flags |= SLOT_BUTTON;
            image->buttons[image->button_count++] = (plc_button_t) { .instruction = index, .slot = ref->base };
            continue;
        }

        bool writes_bool = opcode == OP_OTE || opcode == OP_OTL || opcode == OP_OTU || opcode == OP_TOG || opcode == OP_ONS;
        for (uint16_t i = 0; i < ref->count; i++) {
            uint16_t slot_index = (uint16_t)(ref->base + (uint32_t)i * ref->stride);
            const plc_slot_t *slot = &image->slots[slot_index];
            if (slot->type != (ref->bit == PLC_WHOLE_SLOT ? PLC_TYPE_BOOL : PLC_TYPE_DINT)) {
                return "Contact and coil operands need a BOOL or a DINT bit.";
            }
            if (writes_bool && (slot->flags & SLOT_SYSTEM)) {
                return "System values are read-only.";
            }
            if (writes_bool && (slot->flags & SLOT_INPUT)) {
                return "An output instruction cannot write a physical input.";
            }
            if (writes_bool && (slot->flags & SLOT_SHIFT_SIGNAL)) {
                return "A shift register owns this signal.";
            }
            if (writes_bool && counter_status_member(slot_final_member(image, slot))) {
                return "Counter status is read-only in ladder.";
            }
            if (writes_bool && opcode != OP_OTU) {
                if (slot->flags & SLOT_BUTTON) return "Only one momentary button and OTU instructions may write this button tag.";
                other_writers[slot_index] = true;
            }
        }
    }
    for (uint16_t index = 0; index < image->shift_count; index++) {
        if (!shifts_used[index]) return "Unexpected shift register output descriptor.";
    }
    for (uint16_t index = 0; index < image->shift_input_count; index++) {
        if (!shift_inputs_used[index]) return "Unexpected SRI descriptor.";
    }
    for (uint16_t index = 0; index < image->numeric_count; index++) {
        if (!numeric_used[index]) return "Unexpected numeric operand descriptor.";
    }
    for (uint16_t index = 0; index < image->pid_count; index++) {
        if (!pids_used[index]) return "Unexpected PID operand descriptor.";
    }
    return depth ? "Unclosed branch." : NULL;
}

const char *plc_image_decode(plc_image_t *candidate, const uint8_t *bytes, size_t length)
{
    if (!candidate || !bytes || length < PLC_IMAGE_HEADER_BYTES || length > PLC_IMAGE_MAX_BYTES || memcmp(bytes, "PLC1", 4) != 0) {
        return "Invalid PLC1 image header.";
    }
    memset(candidate, 0, sizeof(*candidate));
    for (uint8_t field = 0; field < PLC_SYSTEM_VALUE_COUNT; field++) candidate->system_slots[field] = PLC_MAX_SLOTS;
    memcpy(candidate->revision, bytes + 4, 16);
    memcpy(candidate->signature, bytes + 20, 32);
    candidate->slot_count = read_u16(bytes + 52);
    candidate->reference_count = read_u16(bytes + 54);
    candidate->code_count = read_u16(bytes + 56);
    candidate->io_count = read_u16(bytes + 58);
    if (candidate->slot_count > PLC_MAX_SLOTS || candidate->reference_count > PLC_MAX_REFS ||
        candidate->code_count > PLC_MAX_CODE || candidate->io_count > PLC_MAX_IO || same_uuid(candidate->revision, zero_uuid)) {
        return "Image exceeds controller limits or has no revision.";
    }

    reader_t reader = { .next = bytes + PLC_IMAGE_HEADER_BYTES, .end = bytes + length };
    const char *error = decode_slots(&reader, candidate);
    if (error) return error;
    error = decode_references(&reader, candidate);
    if (error) return error;
    for (uint16_t index = 0; index < candidate->code_count; index++) {
        const uint8_t *fields = take(&reader, 51);
        if (!fields) return "Incomplete ladder instruction.";
        plc_instruction_t *instruction = &candidate->code[index];
        instruction->opcode = fields[0];
        instruction->reference = read_u16(fields + 1);
        memcpy(instruction->routine, fields + 3, 16);
        memcpy(instruction->rung, fields + 19, 16);
        memcpy(instruction->instruction, fields + 35, 16);
    }
    error = decode_channels(&reader, candidate);
    if (error) return error;
    error = decode_shifts(&reader, candidate);
    if (error) return error;
    error = decode_numeric(&reader, candidate);
    if (error) return error;
    error = decode_shift_inputs(&reader, candidate);
    if (error) return error;
    error = decode_pids(&reader, candidate);
    if (error) return error;
    if (reader.next != reader.end) return "Unexpected data after the PLC1 image.";
    return validate_code(candidate);
}

static bool find_slot(const plc_image_t *image, const uint8_t scope[16], const uint8_t tag[16],
    const uint8_t *path, uint8_t path_size, uint16_t *index)
{
    for (uint16_t i = 0; i < image->slot_count; i++) {
        const plc_slot_t *slot = &image->slots[i];
        if ((same_uuid(slot->scope, scope) || same_uuid(slot->scope, zero_uuid)) && same_uuid(slot->tag, tag) &&
            slot->path_size == path_size && (!path_size || memcmp(image->paths + slot->path_offset, path, path_size) == 0)) {
            *index = i;
            return true;
        }
    }
    return false;
}

static void encode_index(uint8_t path[5], uint32_t index)
{
    path[0] = PLC_STEP_INDEX;
    for (unsigned byte = 0; byte < 4; byte++) {
        path[1 + byte] = (uint8_t)(index >> (byte * 8));
    }
}

bool plc_vm_locate(const plc_vm_t *vm, const plc_tag_t *tag, plc_location_t *location)
{
    const bool system = same_uuid(tag->tag, system_uuid);
    if ((!vm->image && !system) || tag->step_count > PLC_MAX_PATH) {
        return false;
    }
    uint8_t path[PLC_MAX_PATH * 17];
    uint8_t used = 0, bit = PLC_WHOLE_SLOT;
    for (uint8_t i = 0; i < tag->step_count; i++) {
        const plc_path_step_t *step = &tag->steps[i];
        switch (step->kind) {
        case PLC_STEP_MEMBER:
            path[used++] = PLC_STEP_MEMBER;
            memcpy(path + used, step->key.uuid, 16);
            used += 16;
            break;
        case PLC_STEP_INDEX:
            if (step->key.number < 0) return false;
            encode_index(path + used, (uint32_t)step->key.number);
            used += 5;
            break;
        case PLC_STEP_INDEX_TAG: {
            uint16_t index;
            if (system || !find_slot(vm->image, tag->scope, step->key.uuid, NULL, 0, &index) ||
                vm->image->slots[index].type != PLC_TYPE_DINT || vm->values[index] < 0) {
                return false;
            }
            encode_index(path + used, (uint32_t)vm->values[index]);
            used += 5;
            break;
        }
        case PLC_STEP_BIT:
            if (i + 1 != tag->step_count || step->key.number < 0 || step->key.number > 31) return false;
            bit = (uint8_t)step->key.number;
            break;
        default:
            return false;
        }
    }

    if (system) {
        uint8_t field = find_system_field(path, used);
        if (field == PLC_SYSTEM_VALUE_COUNT || (bit != PLC_WHOLE_SLOT && system_type(field) != PLC_TYPE_DINT))
            return false;
        // The live value exists whether or not the loaded ladder uses it.
        *location = (plc_location_t) { .slot = PLC_MAX_SLOTS + field, .bit = bit };
        return true;
    }

    uint16_t slot;
    if (!find_slot(vm->image, tag->scope, tag->tag, used ? path : NULL, used, &slot) ||
        (bit != PLC_WHOLE_SLOT && vm->image->slots[slot].type != PLC_TYPE_DINT)) {
        return false;
    }
    *location = (plc_location_t) { .slot = slot, .bit = bit };
    return true;
}

uint8_t plc_vm_read(const plc_vm_t *vm, plc_location_t location, int32_t *value)
{
    uint8_t type;
    int32_t word;
    if (location.slot >= PLC_MAX_SLOTS && location.slot < PLC_MAX_SLOTS + PLC_SYSTEM_VALUE_COUNT) {
        uint8_t field = (uint8_t)(location.slot - PLC_MAX_SLOTS);
        type = system_type(field);
        word = field == PLC_SYSTEM_SCAN_TIME ? vm->scan_time_us : (vm->system_flags >> field) & 1;
    } else if (vm->image && location.slot < vm->image->slot_count) {
        type = vm->image->slots[location.slot].type;
        word = vm->values[location.slot];
    } else {
        return 0;
    }
    if (location.bit == PLC_WHOLE_SLOT) {
        *value = word;
        return type;
    }
    if (type != PLC_TYPE_DINT || location.bit > 31) {
        return 0;
    }
    *value = (int32_t)(((uint32_t)word >> location.bit) & 1U);
    return PLC_TYPE_BOOL;
}

static void set_value(plc_vm_t *vm, plc_location_t destination, int32_t value)
{
    if (destination.bit == PLC_WHOLE_SLOT) {
        vm->values[destination.slot] = value;
    } else {
        uint32_t word = (uint32_t)vm->values[destination.slot];
        uint32_t mask = UINT32_C(1) << destination.bit;
        vm->values[destination.slot] = signed_bits(value ? word | mask : word & ~mask);
    }
}

static void write_live(plc_vm_t *vm, const plc_write_t *write)
{
    int32_t value = write->value;
    if (write->toggle) {
        plc_vm_read(vm, write->destination, &value);
        value = !value;
    }
    set_value(vm, write->destination, value);
    if (vm->image->slots[write->destination.slot].flags & SLOT_TIMER_ACC) {
        vm->accumulator_written[write->destination.slot] = true;
    }
}

const char *plc_vm_write_batch(plc_vm_t *vm, const plc_write_t *writes, size_t count, int *failed_index)
{
    if (failed_index) *failed_index = -1;
    if (!vm->image) return "Download a project before writing live values.";
    if (!writes || !count || count > PLC_MAX_BATCH) return "Invalid live write batch size.";
    if (vm->mode == PLC_MODE_RUN && count > PLC_MAX_PENDING - vm->pending_count) {
        return "Live write queue is full. Try again after the next scan.";
    }

    for (size_t i = 0; i < count; i++) {
        const plc_write_t *write = &writes[i];
        plc_location_t location = write->destination;
        int32_t unused;
        const char *error = NULL;
        uint8_t type = plc_vm_read(vm, location, &unused);
        if (!type) {
            error = "Select an available live tag.";
        } else if (location.slot >= PLC_MAX_SLOTS || (vm->image->slots[location.slot].flags & SLOT_SYSTEM)) {
            error = "System values are read-only.";
        } else if (vm->image->slots[location.slot].flags & SLOT_INPUT) {
            error = "The physical pin owns this input value.";
        } else if (vm->image->slots[location.slot].flags & SLOT_SHIFT_SIGNAL) {
            error = "A shift register owns this signal.";
        } else if (vm->image->slots[location.slot].flags & SLOT_BUTTON) {
            error = "The momentary button owns this tag. Use the button or an OTU instruction.";
        } else if (type != write->type || (write->toggle && type != PLC_TYPE_BOOL) ||
            (type == PLC_TYPE_BOOL && !write->toggle && write->value != 0 && write->value != 1)) {
            error = "Write value does not match the tag type.";
        } else if (type == PLC_TYPE_REAL && !isfinite(read_real(write->value))) {
            error = "REAL live values must be finite.";
        } else if ((vm->image->slots[location.slot].flags & SLOT_TIMER_TIME) &&
            ((location.bit == PLC_WHOLE_SLOT && write->value < 0) ||
                (location.bit == 31 && (write->toggle || write->value != 0)))) {
            error = "Timer PRE and ACC must be nonnegative.";
        }
        if (error) {
            if (failed_index) *failed_index = (int)i;
            return error;
        }
    }

    if (vm->mode == PLC_MODE_RUN) {
        memcpy(vm->pending + vm->pending_count, writes, count * sizeof(*writes));
        vm->pending_count += count;
    } else {
        for (size_t i = 0; i < count; i++) write_live(vm, &writes[i]);
    }
    return NULL;
}

static void apply_pending(plc_vm_t *vm)
{
    for (size_t i = 0; i < vm->pending_count; i++) {
        write_live(vm, &vm->pending[i]);
    }
    vm->pending_count = 0;
}

static bool write_shift_pin(plc_vm_t *vm, uint8_t channel, bool level)
{
    const plc_io_mapping_t *mapping = &vm->image->io[channel];
    if (!vm->io.write || !vm->io.write(vm->io.context, mapping->pin, level)) return false;
    vm->values[mapping->slot] = level;
    return true;
}

static void pause_shift(const plc_vm_t *vm, uint8_t microseconds)
{
    if (vm->io.shift_pause) vm->io.shift_pause(vm->io.context, microseconds);
}

static bool transfer_shift_word(plc_vm_t *vm, const plc_shift_output_t *shift, uint32_t word, bool initialize)
{
    const bool has_enable = shift->enable != UINT8_MAX;
    if (initialize && has_enable && !write_shift_pin(vm, shift->enable, true)) return false;
    if (!write_shift_pin(vm, shift->clock, false) || !write_shift_pin(vm, shift->latch, false)) return false;

    const uint32_t wire_bits = shift->flags & PLC_SHIFT_ACTIVE_LOW ? ~word : word;
    for (uint8_t remaining = shift->bit_count; remaining > 0; remaining--) {
        const bool bit = (wire_bits >> (remaining - 1)) & 1U;
        if (!write_shift_pin(vm, shift->data, bit)) return false;
        pause_shift(vm, 1);
        if (!write_shift_pin(vm, shift->clock, true)) return false;
        pause_shift(vm, 1);
        if (!write_shift_pin(vm, shift->clock, false)) return false;
    }
    if (!write_shift_pin(vm, shift->latch, true)) return false;
    pause_shift(vm, 1);
    if (!write_shift_pin(vm, shift->latch, false)) return false;
    return !initialize || !has_enable || write_shift_pin(vm, shift->enable, false);
}

static bool drive_shifts(plc_vm_t *vm, bool restore)
{
    bool ok = true;
    for (uint16_t i = 0; i < vm->image->shift_count; i++) {
        const plc_shift_output_t *shift = &vm->image->shifts[i];
        plc_shift_state_t *state = &vm->shifts[i];
        uint32_t word = state->requested;
        if (vm->mode != PLC_MODE_RUN) {
            const bool fault = vm->mode == PLC_MODE_FAULT;
            const bool hold = shift->flags & (fault ? PLC_SHIFT_FAULT_HOLD : PLC_SHIFT_STOP_HOLD);
            word = hold ? (state->output_known ? state->latched : 0) : (fault ? shift->fault_word : shift->stop_word);
        }
        word &= UINT32_MAX >> (32 - shift->bit_count);
        const bool initialize = restore || !state->output_known || state->retry;
        if (!initialize && state->latched == word) continue;
        if (!transfer_shift_word(vm, shift, word, initialize)) {
            if (shift->enable != UINT8_MAX) write_shift_pin(vm, shift->enable, true);
            state->retry = true;
            if (vm->mode == PLC_MODE_RUN) return false;
            ok = false;
            continue;
        }
        state->latched = word;
        state->output_known = true;
        state->retry = false;
    }
    return ok;
}

static bool drive_outputs(plc_vm_t *vm, bool restore)
{
    bool ok = true;
    for (uint16_t i = 0; i < vm->image->io_count; i++) {
        const plc_io_mapping_t *mapping = &vm->image->io[i];
        if (mapping->mode != PLC_IO_OUTPUT || mapping->shift_signal != PLC_SHIFT_NONE) continue;
        plc_channel_state_t *state = &vm->channels[i];
        bool desired = vm->values[mapping->slot] != 0;
        if (vm->mode != PLC_MODE_RUN) {
            uint8_t policy = vm->mode == PLC_MODE_FAULT ? mapping->fault : mapping->stop;
            desired = policy == PLC_OUTPUT_HOLD ? state->output_known && state->last_output : policy == PLC_OUTPUT_ON;
        }
        if (restore || !state->output_known || state->last_output != desired) {
            if (!vm->io.write || !vm->io.write(vm->io.context, mapping->pin, desired != mapping->active_low)) {
                state->output_known = false;
                ok = false;
                continue;
            }
            state->output_known = true;
            state->last_output = desired;
        }
    }
    if (!ok && vm->mode == PLC_MODE_RUN) return false;
    return drive_shifts(vm, restore) && ok;
}

static void unlatch_button(plc_vm_t *vm, uint16_t index)
{
    plc_button_state_t *button = &vm->buttons[index];
    vm->values[vm->image->buttons[index].slot] = 0;
    button->expires_ms = 0;
    button->release_pending = false;
    // Retain the last lease ID so a delayed heartbeat cannot latch the bit again.
}

static void cancel_buttons(plc_vm_t *vm)
{
    for (uint16_t i = 0; i < vm->image->button_count; i++) unlatch_button(vm, i);
}

void plc_vm_expire_buttons(plc_vm_t *vm, uint64_t now_ms)
{
    if (!vm->image) return;
    for (uint16_t i = 0; i < vm->image->button_count; i++) {
        uint64_t expires_ms = vm->buttons[i].expires_ms;
        if (expires_ms && (now_ms >= expires_ms || vm->mode != PLC_MODE_RUN)) unlatch_button(vm, i);
    }
}

const char *plc_vm_set_button(plc_vm_t *vm, const uint8_t instruction[16], const uint8_t lease[16],
    bool held, uint64_t now_ms)
{
    if (!vm->image || same_uuid(lease, zero_uuid)) return "Select a loaded momentary button and a valid hold ID.";
    if (held && vm->mode != PLC_MODE_RUN) return "Put the controller in Run to press the momentary button.";

    plc_vm_expire_buttons(vm, now_ms);
    for (uint16_t i = 0; i < vm->image->button_count; i++) {
        const plc_button_t *binding = &vm->image->buttons[i];
        if (!same_uuid(vm->image->code[binding->instruction].instruction, instruction)) continue;

        plc_button_state_t *button = &vm->buttons[i];
        bool same_lease = same_uuid(button->lease, lease);
        if (!held) {
            if (same_lease && button->expires_ms) {
                if (button->scanned) unlatch_button(vm, i);
                else button->release_pending = true;
            }
            return NULL;
        }
        if (same_lease) {
            if (!button->expires_ms || button->release_pending)
                return "The momentary button hold ended. Release it and press again.";
            button->expires_ms = now_ms + BUTTON_LEASE_MS;
            return NULL;
        }
        if (button->expires_ms) return "This momentary button already has an active hold.";

        *button = (plc_button_state_t) { .expires_ms = now_ms + BUTTON_LEASE_MS };
        memcpy(button->lease, lease, sizeof(button->lease));
        vm->values[binding->slot] = 1;
        return NULL;
    }
    return "The momentary button is unavailable in the loaded project.";
}

static void finish_button_scan(plc_vm_t *vm)
{
    for (uint16_t i = 0; i < vm->image->button_count; i++) {
        plc_button_state_t *button = &vm->buttons[i];
        if (button->release_pending) unlatch_button(vm, i);
        else if (button->expires_ms) button->scanned = true;
    }
}

static void write_system_slot(plc_vm_t *vm, uint8_t field, int32_t value)
{
    if (!vm->image) return;
    const uint16_t slot = vm->image->system_slots[field];
    if (slot < vm->image->slot_count && (vm->image->slots[slot].flags & SLOT_SYSTEM))
        vm->values[slot] = value;
}

static void publish_system_flags(plc_vm_t *vm, uint8_t flags)
{
    vm->system_flags = flags;
    for (uint8_t field = PLC_SYSTEM_FIRST_SCAN; field < PLC_SYSTEM_VALUE_COUNT; field++)
        write_system_slot(vm, field, (flags >> field) & 1U);
}

static void update_system_flags(plc_vm_t *vm, uint32_t elapsed_ms)
{
    // The two pulses depend only on phase within a minute, even after a long scan.
    const uint32_t before = vm->system_minute_ms;
    const uint32_t after = before + elapsed_ms % SYSTEM_MINUTE_MS;
    uint8_t flags = vm->first_scan ? (1U << PLC_SYSTEM_FIRST_SCAN) : 0;
    if (elapsed_ms >= SYSTEM_SECOND_MS || after / SYSTEM_SECOND_MS != before / SYSTEM_SECOND_MS)
        flags |= 1U << PLC_SYSTEM_ONE_SECOND;
    if (elapsed_ms >= SYSTEM_MINUTE_MS || after >= SYSTEM_MINUTE_MS)
        flags |= 1U << PLC_SYSTEM_ONE_MINUTE;
    vm->system_minute_ms = after >= SYSTEM_MINUTE_MS ? after - SYSTEM_MINUTE_MS : after;
    publish_system_flags(vm, flags);
}

static void enter_fault(plc_vm_t *vm, const char *message, const plc_instruction_t *instruction)
{
    if (vm->mode != PLC_MODE_FAULT) {
        vm->mode = PLC_MODE_FAULT;
        publish_system_flags(vm, 0);
        vm->fault = (plc_fault_t) { .message = message };
        if (instruction) {
            memcpy(vm->fault.routine, instruction->routine, 16);
            memcpy(vm->fault.rung, instruction->rung, 16);
            memcpy(vm->fault.instruction, instruction->instruction, 16);
        }
    }
    cancel_buttons(vm);
    drive_outputs(vm, false);
}

static bool read_sri(plc_vm_t *vm, const plc_shift_input_t *shift, uint32_t *bits)
{
    const plc_io_t *io = &vm->io;
    if (!io->read || !write_shift_pin(vm, shift->clock, false) || !write_shift_pin(vm, shift->load, false)) return false;
    pause_shift(vm, 1);
    if (!write_shift_pin(vm, shift->load, true)) return false;
    // The DevKitC boot pin is open drain and rises through its pull-up.
    pause_shift(vm, vm->image->io[shift->load].pin == PLC_SRI_LOAD_GPIO ? 10 : 1);
    const plc_io_mapping_t *data = &vm->image->io[shift->data];
    // QH already presents the most significant bit after loading.
    for (uint8_t bit = 0; bit < shift->bit_count; bit++) {
        bool level;
        if (!io->read(io->context, data->pin, &level)) return false;
        vm->values[data->slot] = level;
        *bits = (*bits << 1) | (level != shift->active_low);
        if (!write_shift_pin(vm, shift->clock, true)) return false;
        pause_shift(vm, 1);
        if (!write_shift_pin(vm, shift->clock, false)) return false;
        pause_shift(vm, 1);
    }
    return true;
}

static bool sample_inputs(plc_vm_t *vm, uint32_t elapsed_ms)
{
    for (uint16_t i = 0; i < vm->image->io_count; i++) {
        const plc_io_mapping_t *mapping = &vm->image->io[i];
        if (mapping->mode != PLC_IO_INPUT || mapping->shift_signal != PLC_SHIFT_NONE) continue;
        bool level;
        if (!vm->io.read || !vm->io.read(vm->io.context, mapping->pin, &level)) {
            return false;
        }
        bool logical = level != mapping->active_low;
        plc_channel_state_t *state = &vm->channels[i];
        uint32_t debounce = logical ? mapping->on_ms : mapping->off_ms;
        if (!state->sampled || state->candidate != logical) {
            state->candidate = logical;
            state->sampled = true;
            state->stable_ms = 0;
        } else if (state->stable_ms < debounce) {
            uint32_t remaining = debounce - state->stable_ms;
            state->stable_ms += elapsed_ms < remaining ? elapsed_ms : remaining;
        }
        if (state->stable_ms >= debounce) {
            vm->values[mapping->slot] = logical;
        }
    }
    return true;
}

void plc_vm_activate(plc_vm_t *vm, const plc_image_t *image, const plc_io_t *io)
{
    plc_io_t driver = io ? *io : (plc_io_t) { 0 };
    memset(vm, 0, sizeof(*vm));
    vm->image = image;
    vm->io = driver;
    if (!image) return;
    for (uint16_t i = 0; i < image->slot_count; i++) {
        vm->values[i] = image->slots[i].flags & (SLOT_INPUT | SLOT_BUTTON) ? 0 : image->slots[i].initial;
    }
    for (uint16_t i = 0; i < image->shift_input_count; i++) {
        const plc_shift_input_t *shift = &image->shift_inputs[i];
        vm->values[image->io[shift->clock].slot] = 0;
        vm->values[image->io[shift->load].slot] = 1;
    }
    if (!drive_outputs(vm, false)) enter_fault(vm, "Could not set a physical output.", NULL);
}

void plc_vm_restore_outputs(plc_vm_t *vm)
{
    if (vm->image && !drive_outputs(vm, true)) enter_fault(vm, "Could not restore a physical output.", NULL);
}

bool plc_vm_run(plc_vm_t *vm)
{
    if (!vm->image || vm->mode != PLC_MODE_STOP) return false;
    vm->mode = PLC_MODE_RUN;
    vm->first_scan = true;
    vm->system_minute_ms = 0;
    vm->pid_time_ms = 0;
    memset(vm->toggle_power, 0, sizeof(vm->toggle_power));
    memset(vm->pids, 0, sizeof(vm->pids));
    return true;
}

void plc_vm_stop(plc_vm_t *vm)
{
    if (vm->mode != PLC_MODE_RUN) return;
    vm->mode = PLC_MODE_STOP;
    publish_system_flags(vm, 0);
    apply_pending(vm);
    cancel_buttons(vm);
    if (!drive_outputs(vm, false)) enter_fault(vm, "Could not set a physical output.", NULL);
}

bool plc_vm_clear_fault(plc_vm_t *vm)
{
    if (!vm->image || vm->mode != PLC_MODE_FAULT) return false;
    vm->mode = PLC_MODE_STOP;
    vm->fault = (plc_fault_t) { 0 };
    cancel_buttons(vm);
    if (!drive_outputs(vm, false)) enter_fault(vm, "Could not set a physical output.", NULL);
    return vm->mode == PLC_MODE_STOP;
}

static bool resolve_operand(const plc_vm_t *vm, const plc_operand_t *ref, plc_location_t *location)
{
    uint16_t slot = ref->base;
    if (ref->index_slot != UINT16_MAX) {
        int32_t index = vm->values[ref->index_slot];
        if (index < 0 || index >= ref->count) return false;
        slot = (uint16_t)(slot + (uint32_t)index * ref->stride);
    }
    *location = (plc_location_t) { .slot = slot, .bit = ref->bit };
    return true;
}

static bool read_numeric_operand(const plc_vm_t *vm, const uint8_t *bytes, plc_number_t *number)
{
    *number = encoded_number(bytes);
    if (number->kind != PLC_NUMERIC_REFERENCE) return true;
    plc_location_t source;
    if (!resolve_operand(vm, &vm->image->refs[number->payload], &source)) return false;
    *number = plc_number_from_dint(vm->values[source.slot]);
    return true;
}

static const char *execute_numeric(plc_vm_t *vm, const plc_instruction_t *instruction, bool *power)
{
    const uint8_t *record = vm->image->numeric[instruction->reference];
    plc_number_t left, right;
    if (!read_numeric_operand(vm, record + 2, &left) || !read_numeric_operand(vm, record + 11, &right))
        return "Array index is outside its bounds.";

    if (instruction->opcode == PLC_NUMERIC_LIM) {
        plc_number_t high;
        if (!read_numeric_operand(vm, vm->image->numeric[instruction->reference + 1] + 2, &high))
            return "Array index is outside its bounds.";
        *power = plc_number_in_limits(left, right, high);
        return NULL;
    }

    uint16_t reference = read_u16(record);
    int32_t value;
    if (reference == UINT16_MAX) return plc_numeric_execute(instruction->opcode, left, right, &value, power);
    plc_location_t destination;
    if (!resolve_operand(vm, &vm->image->refs[reference], &destination))
        return "Array index is outside its bounds.";
    const char *error = plc_numeric_execute(instruction->opcode, left, right, &value, power);
    if (error) return error;
    vm->values[destination.slot] = value;
    return NULL;
}

static bool initialize_one_shots(plc_vm_t *vm)
{
    for (uint16_t i = 0; i < vm->image->code_count; i++) {
        const plc_instruction_t *instruction = &vm->image->code[i];
        if (instruction->opcode != OP_ONS) continue;
        plc_location_t storage;
        if (!resolve_operand(vm, &vm->image->refs[instruction->reference], &storage)) {
            enter_fault(vm, "Array index is outside its bounds.", instruction);
            return false;
        }
        set_value(vm, storage, 1);
    }
    return true;
}

static float clamp_real(float value, float minimum, float maximum)
{
    return value < minimum ? minimum : value > maximum ? maximum : value;
}

static const char *execute_pid(plc_vm_t *vm, uint16_t index)
{
    const char *range_error = "PID calculation is outside the REAL range.";
    const plc_pid_t *pid = &vm->image->pids[index];
    plc_location_t pv_location, sp_location, cv_location;
    if (!resolve_operand(vm, &vm->image->refs[pid->pv], &pv_location) ||
        !resolve_operand(vm, &vm->image->refs[pid->sp], &sp_location) ||
        !resolve_operand(vm, &vm->image->refs[pid->cv], &cv_location))
        return "Array index is outside its bounds.";

    plc_pid_state_t *state = &vm->pids[index];
    int32_t *loop = &vm->values[vm->image->refs[pid->loop].base];
    const float minimum = read_real(loop[PID_MIN]), maximum = read_real(loop[PID_MAX]);
    if (minimum > maximum) return "PID OutputMin must be less than or equal to OutputMax.";
    const float pv = read_real(vm->values[pv_location.slot]), sp = read_real(vm->values[sp_location.slot]);
    const float raw_error = sp - pv;
    const float direction = loop[PID_REVERSE] ? 1.0f : -1.0f;
    const float error = direction * raw_error;
    const float dt = state->sampled ? (float)(vm->pid_time_ms - state->last_sample_ms) / 1000.0f : 0.0f;
    const float kp = read_real(loop[PID_KP]), ki = read_real(loop[PID_KI]), kd = read_real(loop[PID_KD]);
    const float p = kp * error;
    const float d = kd == 0.0f || dt <= 0.0f ? 0.0f : kd * (direction * (state->previous_pv - pv)) / dt;
    if (!isfinite(raw_error) || !isfinite(p) || !isfinite(d)) return range_error;

    const bool automatic = loop[PID_AUTO] != 0;
    float output, integral = state->integral;
    if (!automatic || (state->sampled && !state->was_auto)) {
        const float applied = read_real(automatic ? vm->values[cv_location.slot] : loop[PID_MANUAL]);
        if (!isfinite(applied)) return range_error;
        output = clamp_real(applied, minimum, maximum);
        integral = output - p - d;
    } else {
        float increment = ki != 0.0f && dt > 0.0f ? ki * error * dt : 0.0f;
        const float base = p + integral + d;
        if (!isfinite(increment) || !isfinite(base)) return range_error;
        if (increment > 0.0f && base + increment > maximum) {
            const float headroom = maximum - base;
            increment = headroom > 0.0f ? (increment < headroom ? increment : headroom) : 0.0f;
        } else if (increment < 0.0f && base + increment < minimum) {
            const float headroom = minimum - base;
            increment = headroom < 0.0f ? (increment > headroom ? increment : headroom) : 0.0f;
        }
        integral += increment;
        const float unconstrained = p + integral + d;
        if (!isfinite(unconstrained)) return range_error;
        output = clamp_real(unconstrained, minimum, maximum);
    }
    if (!isfinite(integral) || !isfinite(output)) return range_error;

    vm->values[cv_location.slot] = real_bits(output);
    loop[PID_ERROR] = real_bits(raw_error);
    loop[PID_INTEGRAL] = real_bits(integral);
    *state = (plc_pid_state_t) {
        .last_sample_ms = vm->pid_time_ms, .previous_pv = pv, .integral = integral,
        .sampled = true, .was_auto = automatic
    };
    return NULL;
}

static int32_t timer_elapsed(int32_t preset, int32_t accumulated, uint32_t milliseconds)
{
    uint64_t sum = (uint64_t)accumulated + milliseconds;
    return sum < (uint32_t)preset ? (int32_t)sum : preset;
}

static bool execute_timer(plc_vm_t *vm, uint8_t opcode, uint16_t base, bool power, uint32_t elapsed_ms)
{
    int32_t *timer = &vm->values[base];
    int32_t preset = timer[0], accumulated = timer[TIMER_ACC];
    bool enabled = timer[TIMER_EN] != 0, timing = timer[TIMER_TT] != 0;
    if (preset < 0 || accumulated < 0) return false;

    bool acc_written = vm->accumulator_written[base + TIMER_ACC];
    uint32_t elapsed = acc_written ? 0 : elapsed_ms;
    bool done;
    if (opcode == OP_TON || opcode == OP_RTO) {
        const bool retentive = opcode == OP_RTO;
        if (power && (!retentive || accumulated < preset))
            accumulated = timer_elapsed(preset, accumulated, enabled ? elapsed : 0);
        else if (!power && !retentive) accumulated = 0;
        done = power ? accumulated >= preset : retentive && timer[TIMER_DN] != 0;
        timing = power && !done;
    } else if (power) {
        accumulated = 0;
        timing = false;
        done = true;
    } else if (enabled || timing) {
        accumulated = enabled && !acc_written ? 0 : timer_elapsed(preset, accumulated, elapsed);
        timing = accumulated < preset;
        done = timing;
    } else {
        timing = false;
        done = false;
    }
    timer[TIMER_ACC] = accumulated;
    timer[TIMER_EN] = power;
    timer[TIMER_TT] = timing;
    timer[TIMER_DN] = done;
    return true;
}

static void execute_counter(plc_vm_t *vm, uint8_t opcode, uint16_t base, bool power, bool first_scan)
{
    int32_t *counter = &vm->values[base];
    bool up = opcode == OP_CTU;
    unsigned enabled = up ? COUNTER_CU : COUNTER_CD;
    if (power && !counter[enabled] && !first_scan) {
        int32_t accumulated = counter[COUNTER_ACC];
        if (up && accumulated == INT32_MAX) {
            counter[COUNTER_ACC] = INT32_MIN;
            counter[COUNTER_OV] = true;
        } else if (!up && accumulated == INT32_MIN) {
            counter[COUNTER_ACC] = INT32_MAX;
            counter[COUNTER_UN] = true;
        } else {
            counter[COUNTER_ACC] = accumulated + (up ? 1 : -1);
        }
    }
    counter[enabled] = power;
    counter[COUNTER_DN] = counter[COUNTER_ACC] >= counter[0];
}

static void reset_instance(plc_vm_t *vm, uint16_t base)
{
    int32_t *instance = &vm->values[base];
    if (vm->image->slots[base].flags & SLOT_TIMER_TIME) {
        memset(instance + TIMER_ACC, 0, (TIMER_SIZE - TIMER_ACC) * sizeof(*instance));
    } else {
        // The direction enables track input edges. Resetting a held count must not add another edge.
        instance[COUNTER_ACC] = 0;
        instance[COUNTER_DN] = false;
        instance[COUNTER_OV] = false;
        instance[COUNTER_UN] = false;
    }
}

void plc_vm_scan(plc_vm_t *vm, uint32_t elapsed_ms)
{
    if (!vm->image) return;
    if (vm->mode == PLC_MODE_RUN) {
        memset(vm->accumulator_written, 0, sizeof(vm->accumulator_written));
        apply_pending(vm);
    }
    if (!sample_inputs(vm, elapsed_ms)) {
        enter_fault(vm, "Could not read a physical input.", NULL);
        return;
    }
    if (vm->mode != PLC_MODE_RUN) {
        if (!drive_outputs(vm, false)) enter_fault(vm, "Could not set a physical output.", NULL);
        return;
    }

    const bool first_scan = vm->first_scan;
    if (first_scan && !initialize_one_shots(vm)) return;
    uint32_t program_elapsed = first_scan ? 0 : elapsed_ms;
    if (vm->image->pid_count) vm->pid_time_ms += program_elapsed;
    update_system_flags(vm, program_elapsed);
    vm->first_scan = false;
    struct { bool incoming, prior; } branches[PLC_MAX_BRANCH_DEPTH];
    size_t depth = 0;
    bool power = true;
    for (uint16_t i = 0; i < vm->image->code_count; i++) {
        const plc_instruction_t *instruction = &vm->image->code[i];
        switch (instruction->opcode) {
        case OP_RUNG:
            power = true;
            break;
        case OP_SPLIT:
            branches[depth].incoming = power;
            branches[depth++].prior = false;
            break;
        case OP_PARALLEL:
            branches[depth - 1].prior |= power;
            power = branches[depth - 1].incoming;
            break;
        case OP_JOIN:
            power |= branches[--depth].prior;
            break;
        case OP_BTN:
            power &= vm->values[vm->image->refs[instruction->reference].base] != 0;
            break;
        case OP_PID: {
            const bool rising = power && !vm->toggle_power[i];
            vm->toggle_power[i] = power;
            if (rising) {
                const char *error = execute_pid(vm, instruction->reference);
                if (error) {
                    enter_fault(vm, error, instruction);
                    return;
                }
            }
            break;
        }
        case PLC_NUMERIC_ADD:
        case PLC_NUMERIC_SUB:
        case PLC_NUMERIC_MUL:
        case PLC_NUMERIC_DIV:
        case PLC_NUMERIC_EQU:
        case PLC_NUMERIC_NEQ:
        case PLC_NUMERIC_GRT:
        case PLC_NUMERIC_LES:
        case PLC_NUMERIC_GEQ:
        case PLC_NUMERIC_LEQ:
        case PLC_NUMERIC_MOV:
        case PLC_NUMERIC_LIM:
            if (power) {
                const char *error = execute_numeric(vm, instruction, &power);
                if (error) {
                    enter_fault(vm, error, instruction);
                    return;
                }
            }
            break;
        case OP_SHIFT_OUTPUT: {
            const uint16_t shift = instruction->reference;
            uint32_t word = 0;
            if (power) {
                const plc_operand_t *source = &vm->image->refs[vm->image->shifts[shift].data_reference];
                plc_location_t location;
                if (!resolve_operand(vm, source, &location)) {
                    enter_fault(vm, "Array index is outside its bounds.", instruction);
                    return;
                }
                word = (uint32_t)vm->values[location.slot];
            }
            vm->shifts[shift].requested = word;
            break;
        }
        case OP_SHIFT_INPUT: {
            if (!power) break;
            const plc_shift_input_t *shift = &vm->image->shift_inputs[instruction->reference];
            plc_location_t destination;
            if (!resolve_operand(vm, &vm->image->refs[shift->destination], &destination)) {
                enter_fault(vm, "Array index is outside its bounds.", instruction);
                return;
            }
            uint32_t bits = 0;
            if (!read_sri(vm, shift, &bits)) {
                write_shift_pin(vm, shift->clock, false);
                write_shift_pin(vm, shift->load, true);
                enter_fault(vm, "Could not read the SRI shift register.", instruction);
                return;
            }
            set_value(vm, destination, signed_bits(bits));
            break;
        }
        default: {
            const uint8_t opcode = instruction->opcode;
            if (opcode == OP_TOG) {
                bool rising = power && !vm->toggle_power[i];
                vm->toggle_power[i] = power;
                if (!rising) break;
            }
            if (!power && (opcode == OP_OTL || opcode == OP_OTU || opcode == OP_RES)) break;
            plc_location_t location;
            if (!resolve_operand(vm, &vm->image->refs[instruction->reference], &location)) {
                enter_fault(vm, "Array index is outside its bounds.", instruction);
                return;
            }
            if (opcode == OP_TON || opcode == OP_TOFF || opcode == OP_RTO) {
                if (!execute_timer(vm, opcode, location.slot, power, program_elapsed)) {
                    enter_fault(vm, "Timer PRE and ACC must be nonnegative.", instruction);
                    return;
                }
            } else if (opcode == OP_CTU || opcode == OP_CTD) {
                execute_counter(vm, opcode, location.slot, power, first_scan);
            } else if (opcode == OP_RES) {
                reset_instance(vm, location.slot);
            } else if (opcode == OP_OTE) {
                set_value(vm, location, power);
            } else if (opcode == OP_OTL || opcode == OP_OTU) {
                set_value(vm, location, opcode == OP_OTL);
            } else {
                int32_t value;
                plc_vm_read(vm, location, &value);
                if (opcode == OP_TOG) set_value(vm, location, !value);
                else if (opcode == OP_ONS) {
                    set_value(vm, location, power);
                    power &= value == 0;
                }
                else power &= opcode == OP_XIC ? value != 0 : value == 0;
            }
            break;
        }
        }
    }
    if (!drive_outputs(vm, false)) {
        enter_fault(vm, "Could not set a physical output.", NULL);
        return;
    }
    finish_button_scan(vm);
    vm->scans++;
}

void plc_vm_publish_scan_time(plc_vm_t *vm, uint64_t duration_us)
{
    vm->scan_time_us = duration_us > INT32_MAX ? INT32_MAX : (int32_t)duration_us;
    write_system_slot(vm, PLC_SYSTEM_SCAN_TIME, vm->scan_time_us);
}
