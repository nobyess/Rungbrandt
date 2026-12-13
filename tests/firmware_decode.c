#include "plc_package.h"
#include "plc_vm.h"
#include "plc_wire.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static uint8_t bytes[PLC_IMAGE_MAX_BYTES];
static plc_image_t image;
static plc_vm_t vm;

typedef struct {
    bool input;
    bool output;
} test_io_t;

static void check(bool condition, const char *message)
{
    if (condition) return;
    fprintf(stderr, "%s\n", message);
    exit(EXIT_FAILURE);
}

static bool read_pin(void *context, uint8_t pin, bool *level)
{
    check(pin == 36, "The fixture should sample GPIO36.");
    *level = ((test_io_t *)context)->input;
    return true;
}

static bool write_pin(void *context, uint8_t pin, bool level)
{
    check(pin == 18, "The fixture should drive GPIO18.");
    ((test_io_t *)context)->output = level;
    return true;
}

static size_t read_program(const char *filename)
{
    FILE *file = fopen(filename, "rb");
    check(file != NULL, "Could not open the .NET-generated program.");
    size_t length = fread(bytes, 1, sizeof(bytes), file);
    check(length != 0 && fgetc(file) == EOF && !ferror(file), "Could not read the complete program file.");
    fclose(file);
    return length;
}

static void decode_and_scan(const char *filename, bool includes_source)
{
    size_t length = read_program(filename);

    plc_package_t package;
    const char *error = plc_package_unpack(bytes, length, &package);
    check(error == NULL, error);
    check((package.source != NULL) == includes_source, "The package contains an unexpected source section.");
    error = plc_image_decode(&image, package.image, package.image_length);
    check(error == NULL, error);
    check(image.io_count == 2 && image.numeric_count == 1, "The decoded mappings or numeric descriptor are missing.");

    test_io_t pins = { .input = true };
    plc_io_t io = { .context = &pins, .read = read_pin, .write = write_pin };
    plc_vm_activate(&vm, &image, &io);
    check(vm.mode == PLC_MODE_STOP && !pins.output, "An activated project should start in Stop with the output off.");
    check(plc_vm_run(&vm), "The decoded project should enter Run.");
    plc_vm_scan(&vm, 20);
    check(vm.mode == PLC_MODE_RUN && vm.scans == 1 && pins.output, "The rung should mirror the sampled input on its output.");

    plc_tag_t result = { .tag = { [15] = 0x12 } }; // Stable tag ID from Fixtures.Digital.
    plc_location_t location;
    int32_t value = 0;
    check(plc_vm_locate(&vm, &result, &location), "Could not resolve the DINT result tag.");
    check(plc_vm_read(&vm, location, &value) == PLC_TYPE_DINT && value == 12, "MOV should truncate 12.75 to the DINT value 12.");

    pins.input = false;
    plc_vm_scan(&vm, 20);
    check(!pins.output && vm.scans == 2, "Clearing the input should clear the output on the next scan.");
}

static void check_nearest_even(const char *filename)
{
    size_t length = read_program(filename);
    const char *error = plc_image_decode(&image, bytes, length);
    check(error == NULL, error);
    plc_io_t io = {0};
    plc_vm_activate(&vm, &image, &io);
    check(plc_vm_run(&vm), "The nearest-even fixture should enter Run.");
    plc_vm_scan(&vm, 20);
    check(vm.mode == PLC_MODE_RUN, "The nearest-even fixture should stay in Run.");

    const int32_t expected[] = { 2, 4, -4, 3, 4, 32, 4, 2, INT32_MIN };
    for (size_t i = 0; i < sizeof(expected) / sizeof(expected[0]); i++) {
        plc_tag_t result = { .tag = { [15] = (uint8_t)(0x20 + i) } };
        plc_location_t location;
        int32_t value = 0;
        check(plc_vm_locate(&vm, &result, &location), "Could not resolve a nearest-even DINT result tag.");
        check(plc_vm_read(&vm, location, &value) == PLC_TYPE_DINT && value == expected[i],
            "Unexpected nearest-even DINT result.");
    }
}

static plc_tag_t system_member(uint8_t member, uint8_t timer)
{
    plc_tag_t tag = {
        .tag = { [3] = 23 },
        .step_count = timer ? 2 : 1,
        .steps = {
            { .kind = PLC_STEP_MEMBER, .key.uuid = { [3] = member } },
            { .kind = PLC_STEP_MEMBER, .key.uuid = { [3] = timer } },
        },
    };
    return tag;
}

static void check_value(plc_tag_t tag, uint8_t expected_type, int32_t expected)
{
    plc_location_t location;
    int32_t value;
    check(plc_vm_locate(&vm, &tag, &location), "Could not resolve the System test tag.");
    check(plc_vm_read(&vm, location, &value) == expected_type && value == expected,
        "Unexpected value in the System test fixture.");
}

static void check_clock_flags(bool first, bool second, bool minute)
{
    check_value(system_member(35, 0), PLC_TYPE_BOOL, first);
    check_value(system_member(36, 37), PLC_TYPE_BOOL, second);
    check_value(system_member(36, 38), PLC_TYPE_BOOL, minute);
}

static void check_clock_scan(uint32_t elapsed, bool first, bool second, bool minute)
{
    plc_vm_scan(&vm, elapsed);
    check(vm.mode == PLC_MODE_RUN, "The System fixture should stay in Run.");
    check_clock_flags(first, second, minute);
    check_value((plc_tag_t) { .tag = { [15] = 0x40 } }, PLC_TYPE_BOOL, first);
    check_value((plc_tag_t) { .tag = { [15] = 0x41 } }, PLC_TYPE_BOOL, second);
    check_value((plc_tag_t) { .tag = { [15] = 0x42 } }, PLC_TYPE_BOOL, minute);
}

static void check_system_clocks(const char *filename)
{
    plc_io_t io = {0};
    plc_vm_activate(&vm, NULL, &io);
    check_clock_flags(false, false, false);
    check_value(system_member(39, 0), PLC_TYPE_DINT, 0);

    size_t length = read_program(filename);
    const char *error = plc_image_decode(&image, bytes, length);
    check(error == NULL, error);
    plc_vm_activate(&vm, &image, &io);
    check(plc_vm_run(&vm), "The System fixture should enter Run.");
    check_clock_scan(60000, true, false, false);
    plc_vm_publish_scan_time(&vm, 41);
    check_clock_scan(999, false, false, false);
    check_value((plc_tag_t) { .tag = { [15] = 0x43 } }, PLC_TYPE_DINT, 41);
    check_value((plc_tag_t) { .tag = { [15] = 0x44 } }, PLC_TYPE_BOOL, 1);
    check_clock_scan(1, false, true, false);
    check_clock_scan(59000, false, true, true);

    plc_tag_t first = system_member(35, 0);
    plc_write_t write = { .type = PLC_TYPE_BOOL, .value = 1 };
    check(plc_vm_locate(&vm, &first, &write.destination), "Could not locate the read-only System flag.");
    int failed = -1;
    check(plc_vm_write_batch(&vm, &write, 1, &failed) != NULL && failed == 0, "The live System flag must reject writes.");
    check_clock_scan(20, false, false, false);
    plc_vm_publish_scan_time(&vm, UINT64_MAX);
    plc_vm_stop(&vm);
    check_clock_flags(false, false, false);
    check_value(system_member(39, 0), PLC_TYPE_DINT, INT32_MAX);
    check(plc_vm_run(&vm), "The System fixture should return to Run.");
    check_clock_scan(60000, true, false, false);
}

static void check_clear(const char *filename)
{
    size_t length = read_program(filename);
    const char *error = plc_image_decode(&image, bytes, length);
    check(error == NULL, error);
    plc_io_t io = {0};
    plc_vm_activate(&vm, &image, &io);
    check(plc_vm_run(&vm), "The CLR fixture should enter Run.");

    // Stable IDs shared with the CLR fixture in NumericCases.
    plc_tag_t enable = { .tag = { [15] = 0x51 } };
    plc_tag_t destination = {
        .tag = { [15] = 0x52 }, .step_count = 1,
        .steps = { { .kind = PLC_STEP_INDEX, .key.number = 1 } }
    };
    plc_location_t location;
    int32_t value;
    check(plc_vm_locate(&vm, &destination, &location), "Could not locate the indexed CLR destination.");
    plc_vm_scan(&vm, 20);
    check(vm.mode == PLC_MODE_RUN && plc_vm_read(&vm, location, &value) == PLC_TYPE_DINT && value == -17,
        "Unpowered CLR should preserve the DINT value.");

    plc_write_t write = { .type = PLC_TYPE_BOOL, .value = 1 };
    check(plc_vm_locate(&vm, &enable, &write.destination), "Could not locate the CLR condition tag.");
    error = plc_vm_write_batch(&vm, &write, 1, NULL);
    check(error == NULL, error);
    plc_vm_scan(&vm, 20);
    check(vm.mode == PLC_MODE_RUN && plc_vm_read(&vm, location, &value) == PLC_TYPE_DINT && value == 0,
        "Powered CLR should clear the indexed DINT value.");
    destination.steps[0].key.number = 0;
    check(plc_vm_locate(&vm, &destination, &location) && plc_vm_read(&vm, location, &value) == PLC_TYPE_DINT && value == 42,
        "CLR should preserve the other array element.");
}

typedef struct {
    uint8_t terminals;
    uint8_t latched;
    uint8_t clocks;
    uint8_t reads;
    uint8_t fail_after;
    size_t captures;
    bool loading;
    bool clock;
} test_sri_t;

static bool supply_sri_bit(void *context, uint8_t pin, bool *level)
{
    test_sri_t *sri = context;
    check(pin == PLC_SRI_DATA_GPIO, "Only the physical SRI serial data GPIO may be read.");
    check(sri->captures && !sri->loading && !sri->clock && sri->reads == sri->clocks && sri->reads < 8,
        "SRI should sample one bit before each rising clock edge.");
    if (sri->fail_after && sri->reads == sri->fail_after) return false;
    *level = ((sri->latched >> (7 - sri->reads)) & 1U) != 0;
    sri->reads++;
    return true;
}

static bool drive_sri_pin(void *context, uint8_t pin, bool level)
{
    test_sri_t *sri = context;
    if (pin == PLC_SRI_LOAD_GPIO) {
        check(!sri->clock, "SRI must pulse Load low with Clock idle low.");
        if (level && sri->loading) {
            sri->latched = sri->terminals;
            sri->clocks = 0;
            sri->reads = 0;
            sri->captures++;
        }
        sri->loading = !level;
    } else {
        check(pin == PLC_SRI_CLOCK_GPIO, "Only the physical SRI load and clock GPIOs may be written.");
        if (level) {
            check(!sri->loading && !sri->clock && sri->reads == sri->clocks + 1,
                "SRI may only clock the captured byte after sampling each bit.");
            sri->clocks++;
        }
        sri->clock = level;
    }
    return true;
}

static void scan_sri(test_sri_t *sri, uint32_t elapsed_ms)
{
    size_t captures = sri->captures;
    plc_vm_scan(&vm, elapsed_ms);
    check(sri->captures == captures + 1 && sri->reads == 8 && sri->clocks == 8,
        "A powered SRI must capture exactly one full byte per scan.");
}

static void check_sri(const char *filename)
{
    size_t length = read_program(filename);
    const char *error = plc_image_decode(&image, bytes, length);
    check(error == NULL, error);
    check(image.shift_input_count == 1 && image.io_count == 3, "The fixture should enable one SRI and its three mapped signals.");
    const plc_shift_input_t *shift = &image.shift_inputs[0];
    const uint16_t clock = image.io[shift->clock].slot;
    const uint16_t load = image.io[shift->load].slot;
    size_t channels_offset = PLC_IMAGE_HEADER_BYTES + image.slot_count * 38 + image.reference_count * 9 + image.code_count * 51;
    for (uint16_t i = 0; i < image.slot_count; i++) channels_offset += image.slots[i].path_size;
    test_sri_t sri = { .terminals = 0x51 };
    plc_io_t io = { .context = &sri, .read = supply_sri_bit, .write = drive_sri_pin };
    plc_vm_activate(&vm, &image, &io);
    plc_vm_scan(&vm, 20);
    check(vm.mode == PLC_MODE_STOP && !sri.captures && vm.values[clock] == 0 && vm.values[load] == 1,
        "Stop should leave SRI idle without sampling its serial pin.");
    plc_tag_t word = {
        .tag = { [15] = 0x61 }, .step_count = 1,
        .steps = { { .kind = PLC_STEP_INDEX, .key.number = 1 } }
    };

    check(plc_vm_run(&vm), "The SRI project should enter Run.");
    plc_vm_scan(&vm, 20);
    check(vm.mode == PLC_MODE_RUN && !sri.captures, "An unpowered SRI must leave its signals idle.");
    plc_location_t location;
    int32_t value;
    check(plc_vm_locate(&vm, &word, &location) && plc_vm_read(&vm, location, &value) == PLC_TYPE_DINT && value == 456,
        "An unpowered SRI should preserve the destination.");

    plc_tag_t enable = { .tag = { [15] = 0x60 } };
    plc_write_t write = { .type = PLC_TYPE_BOOL, .value = 1 };
    check(plc_vm_locate(&vm, &enable, &write.destination), "Could not locate the SRI condition tag.");
    error = plc_vm_write_batch(&vm, &write, 1, NULL);
    check(error == NULL, error);
    scan_sri(&sri, 20);
    check(vm.mode == PLC_MODE_RUN && plc_vm_read(&vm, location, &value) == PLC_TYPE_DINT && value == 0xae,
        "A powered SRI should store MSB-first active-low data in the indexed destination.");
    plc_location_t first_location;
    word.steps[0].key.number = 0;
    check(plc_vm_locate(&vm, &word, &first_location) && plc_vm_read(&vm, first_location, &value) == PLC_TYPE_DINT && value == 123,
        "SRI should preserve the other array element.");

    sri.fail_after = 3;
    plc_vm_scan(&vm, 20);
    check(vm.mode == PLC_MODE_FAULT && !sri.clock && !sri.loading &&
        plc_vm_read(&vm, location, &value) == PLC_TYPE_DINT && value == 0xae,
        "A failed SRI transfer must leave the outputs idle and preserve the destination.");

    uint8_t mapped_pin = bytes[channels_offset + 2];
    bytes[channels_offset + 2] = 64;
    check(plc_image_decode(&image, bytes, length) != NULL, "The instruction firmware must reject legacy virtual SRI channels.");
    bytes[channels_offset + 2] = mapped_pin;
    bytes[channels_offset + 6] = 1;
    check(plc_image_decode(&image, bytes, length) != NULL, "SRI must reject serial input debounce.");
    bytes[channels_offset + 6] = 0;
    uint8_t clock_channel = bytes[length - 4];
    bytes[length - 4] = bytes[length - 3];
    bytes[length - 3] = clock_channel;
    check(plc_image_decode(&image, bytes, length) != NULL, "The decoder must reject swapped reserved SRI clock and load pins.");
}

static plc_location_t counter_limit_location(uint8_t tag_id, uint8_t field, bool indexed)
{
    plc_tag_t tag = { .tag = { [15] = tag_id } };
    if (indexed) tag.steps[tag.step_count++] = (plc_path_step_t) { .kind = PLC_STEP_INDEX, .key.number = 1 };
    if (field) tag.steps[tag.step_count++] = (plc_path_step_t) { .kind = PLC_STEP_MEMBER, .key.uuid = { [3] = field } };
    plc_location_t location;
    check(plc_vm_locate(&vm, &tag, &location), "Counter and LIM fixture reference is missing.");
    return location;
}

static int32_t counter_limit_value(uint8_t tag, uint8_t field, bool indexed)
{
    int32_t value;
    check(plc_vm_read(&vm, counter_limit_location(tag, field, indexed), &value), "Could not read fixture value.");
    return value;
}

static void counter_limit_write(uint8_t tag, uint8_t field, bool indexed, uint8_t type, int32_t value)
{
    const plc_write_t write = { .destination = counter_limit_location(tag, field, indexed), .type = type, .value = value };
    const char *error = plc_vm_write_batch(&vm, &write, 1, NULL);
    check(error == NULL, error);
}

static void check_counter_and_limit(const char *filename)
{
    enum {
        UP = 0x70, DOWN, RESET, TIMER_ON, PULSES, RUNTIME = 0x76, READING, IN_WINDOW, OUTSIDE_WINDOW, BOUNDARY_INDEX
    };
    size_t length = read_program(filename);
    const char *error = plc_image_decode(&image, bytes, length);
    check(error == NULL, error);
    check(image.numeric_count == 4, "Two LIM instructions need four numeric records.");
    plc_vm_activate(&vm, &image, NULL);
    check(plc_vm_run(&vm), "Could not start the counter and LIM fixture.");
    plc_vm_scan(&vm, 25);
    check(counter_limit_value(PULSES, 41, true) == 0 && counter_limit_value(PULSES, 42, true) == 1,
        "The first scan should track a held count rung without counting it.");
    check(counter_limit_value(IN_WINDOW, 0, false) == 1 && counter_limit_value(OUTSIDE_WINDOW, 0, false) == 0,
        "LIM should include the ascending limit and exclude the gap in reversed limits.");
    plc_vm_scan(&vm, 25);
    check(counter_limit_value(PULSES, 41, true) == 0, "CTU should count a held rung only once.");

    counter_limit_write(UP, 0, false, PLC_TYPE_BOOL, false);
    counter_limit_write(TIMER_ON, 0, false, PLC_TYPE_BOOL, false);
    counter_limit_write(READING, 0, false, PLC_TYPE_DINT, 3);
    plc_vm_scan(&vm, 25);
    check(counter_limit_value(RUNTIME, 31, false) == 25 && counter_limit_value(RUNTIME, 32, false) == 0 &&
        counter_limit_value(RUNTIME, 33, false) == 0, "RTO should hold ACC with EN and TT off on a false rung.");
    check(counter_limit_value(OUTSIDE_WINDOW, 0, false) == 1, "LIM should include the reversed high limit.");

    counter_limit_write(UP, 0, false, PLC_TYPE_BOOL, true);
    counter_limit_write(TIMER_ON, 0, false, PLC_TYPE_BOOL, true);
    plc_vm_scan(&vm, 25);
    check(counter_limit_value(PULSES, 41, true) == 1 && counter_limit_value(PULSES, 44, true) == 0,
        "CTU should add one on the rising edge.");
    check(counter_limit_value(RUNTIME, 31, false) == 25 && counter_limit_value(RUNTIME, 33, false) == 1,
        "RTO should continue from its previous ACC.");
    counter_limit_write(UP, 0, false, PLC_TYPE_BOOL, false);
    plc_vm_scan(&vm, 25);
    check(counter_limit_value(RUNTIME, 31, false) == 50 && counter_limit_value(RUNTIME, 34, false) == 1,
        "RTO should reach its preset.");
    counter_limit_write(UP, 0, false, PLC_TYPE_BOOL, true);
    counter_limit_write(TIMER_ON, 0, false, PLC_TYPE_BOOL, false);
    plc_vm_scan(&vm, 25);
    check(counter_limit_value(PULSES, 41, true) == 2 && counter_limit_value(PULSES, 44, true) == 1,
        "CTU should set DN at PRE.");
    check(counter_limit_value(RUNTIME, 34, false) == 1, "RTO should hold DN when the rung goes false.");

    counter_limit_write(DOWN, 0, false, PLC_TYPE_BOOL, true);
    plc_vm_scan(&vm, 25);
    check(counter_limit_value(PULSES, 41, true) == 1 && counter_limit_value(PULSES, 44, true) == 0,
        "CTD should use its own edge and clear DN below PRE.");
    counter_limit_write(RESET, 0, false, PLC_TYPE_BOOL, true);
    plc_vm_scan(&vm, 25);
    check(counter_limit_value(PULSES, 40, true) == 2 && counter_limit_value(PULSES, 41, true) == 0 &&
        counter_limit_value(PULSES, 42, true) == 1 && counter_limit_value(PULSES, 43, true) == 1,
        "RES should leave counter PRE and the held edge latches intact.");
    check(counter_limit_value(RUNTIME, 30, false) == 50 && counter_limit_value(RUNTIME, 31, false) == 0 &&
        counter_limit_value(RUNTIME, 34, false) == 0, "RES should clear RTO ACC and DN and preserve PRE.");
    counter_limit_write(RESET, 0, false, PLC_TYPE_BOOL, false);
    plc_vm_scan(&vm, 25);
    check(counter_limit_value(PULSES, 41, true) == 0, "Counter RES should not create a false edge.");
    counter_limit_write(PULSES, 41, true, PLC_TYPE_DINT, INT32_MAX);
    counter_limit_write(UP, 0, false, PLC_TYPE_BOOL, false);
    counter_limit_write(DOWN, 0, false, PLC_TYPE_BOOL, false);
    plc_vm_scan(&vm, 25);
    counter_limit_write(UP, 0, false, PLC_TYPE_BOOL, true);
    plc_vm_scan(&vm, 25);
    check(counter_limit_value(PULSES, 41, true) == INT32_MIN && counter_limit_value(PULSES, 45, true) == 1,
        "CTU should wrap to DINT minimum and set OV.");
    counter_limit_write(DOWN, 0, false, PLC_TYPE_BOOL, true);
    plc_vm_scan(&vm, 25);
    check(counter_limit_value(PULSES, 41, true) == INT32_MAX && counter_limit_value(PULSES, 46, true) == 1,
        "CTD should wrap to DINT maximum and set UN.");
    counter_limit_write(BOUNDARY_INDEX, 0, false, PLC_TYPE_DINT, 2);
    plc_vm_scan(&vm, 25);
    check(vm.mode == PLC_MODE_FAULT, "An out-of-bounds LIM high limit should fault.");

    bytes[length - PLC_NUMERIC_RECORD_SIZE + 2] = UINT8_MAX;
    check(plc_image_decode(&image, bytes, length) != NULL, "The decoder should reject a missing LIM high limit.");
}

static int32_t real_test_bits(float number)
{
    int32_t bits;
    memcpy(&bits, &number, sizeof bits);
    return bits;
}

static plc_wire_session_t wire_session;

static void test_wire_lock(void *context) { (void)context; }

static const char *test_wire_enqueue(void *context, const plc_write_t *writes, size_t count, int *failed_index)
{
    return plc_vm_write_batch(context, writes, count, failed_index);
}

static void check_pid(const char *filename)
{
    enum { LOOP = 0x90, VALVE = 0x93, SAMPLE = 0x94, KP = 50, MIN_OUTPUT = 53, AUTO = 56, MANUAL = 57, INTEGRAL = 59 };
    size_t length = read_program(filename);
    const char *error = plc_image_decode(&image, bytes, length);
    check(error == NULL, error);
    check(image.pid_count == 1, "The decoded PID descriptor is missing.");
    plc_vm_activate(&vm, &image, NULL);
    check(plc_vm_run(&vm), "Could not start the PID fixture.");
    plc_vm_scan(&vm, 250);
    check(counter_limit_value(VALVE, 0, false) == real_test_bits(0.0f), "The PID must wait for a sample pulse.");
    counter_limit_write(SAMPLE, 0, false, PLC_TYPE_BOOL, true);
    plc_vm_scan(&vm, 250);
    plc_vm_scan(&vm, 250);
    check(counter_limit_value(VALVE, 0, false) == real_test_bits(20.0f) &&
        counter_limit_value(LOOP, INTEGRAL, false) == real_test_bits(0.0f), "A held pulse must sample once.");
    counter_limit_write(SAMPLE, 0, false, PLC_TYPE_BOOL, false);
    plc_vm_scan(&vm, 250);
    counter_limit_write(SAMPLE, 0, false, PLC_TYPE_BOOL, true);
    plc_vm_scan(&vm, 500);
    check(counter_limit_value(VALVE, 0, false) == real_test_bits(24.0f), "PID integral must use one second between pulses.");

    // Write the manual output as single-precision CBOR through the same command the desktop sends.
    uint8_t write_request[] = { 0x84, 1, 15, 0x50, [20] = 0x81, 0x83, 0x83, 0x50,
        [40] = 0x50, [56] = LOOP, [57] = 0x81, 0x82, 0, 0x50, [64] = MANUAL,
        [77] = 0, 0xfa, 0x42, 0x16, 0, 0 };
    memcpy(write_request + 4, image.revision, sizeof image.revision);
    const plc_wire_host_t host = { .vm = &vm, .context = &vm, .lock = test_wire_lock,
        .unlock = test_wire_lock, .enqueue = test_wire_enqueue };
    uint8_t reply[128];
    plc_wire_reset(&wire_session);
    check(plc_wire_handle(&wire_session, &host, write_request, sizeof write_request, reply, sizeof reply) == 3 &&
        reply[2] == 0xf5, "The live protocol must accept finite CBOR REAL values.");
    counter_limit_write(LOOP, AUTO, false, PLC_TYPE_BOOL, false);
    counter_limit_write(SAMPLE, 0, false, PLC_TYPE_BOOL, false);
    plc_vm_scan(&vm, 500);
    counter_limit_write(SAMPLE, 0, false, PLC_TYPE_BOOL, true);
    plc_vm_scan(&vm, 500);
    check(counter_limit_value(LOOP, MANUAL, false) == real_test_bits(37.5f) &&
        counter_limit_value(VALVE, 0, false) == real_test_bits(37.5f), "Manual output must follow the tuned value on a pulse.");
    uint8_t read_request[] = { 0x83, 2, 14, 0x81, 0x83, 0x50, [22] = 0x50, [38] = VALVE, [39] = 0x80 };
    const uint8_t real_reply[] = { 0x83, 2, 0xf5, 0x81, 0xfa, 0x42, 0x16, 0, 0 };
    check(plc_wire_handle(&wire_session, &host, read_request, sizeof read_request, reply, sizeof reply) == sizeof real_reply &&
        !memcmp(reply, real_reply, sizeof real_reply), "The live protocol must publish CV as single-precision CBOR.");

    counter_limit_write(LOOP, AUTO, false, PLC_TYPE_BOOL, true);
    counter_limit_write(SAMPLE, 0, false, PLC_TYPE_BOOL, false);
    plc_vm_scan(&vm, 500);
    counter_limit_write(SAMPLE, 0, false, PLC_TYPE_BOOL, true);
    plc_vm_scan(&vm, 500);
    check(counter_limit_value(VALVE, 0, false) == real_test_bits(37.5f), "Returning to Auto must retain the manual command.");
    const plc_write_t invalid = { .destination = counter_limit_location(LOOP, KP, false), .type = PLC_TYPE_REAL,
        .value = INT32_C(0x7f800000) };
    check(plc_vm_write_batch(&vm, &invalid, 1, NULL) != NULL, "The controller must refuse nonfinite tuning writes.");
    counter_limit_write(LOOP, MIN_OUTPUT, false, PLC_TYPE_REAL, real_test_bits(110.0f));
    counter_limit_write(SAMPLE, 0, false, PLC_TYPE_BOOL, false);
    plc_vm_scan(&vm, 500);
    counter_limit_write(SAMPLE, 0, false, PLC_TYPE_BOOL, true);
    plc_vm_scan(&vm, 500);
    check(vm.mode == PLC_MODE_FAULT, "Reversed PID limits must produce a scan fault.");
    bytes[length - 2] = UINT8_MAX;
    check(plc_image_decode(&image, bytes, length) != NULL, "The decoder must reject an invalid PID destination.");
}

int main(int argc, char **argv)
{
    check(argc == 9, "Expected raw, archive, nearest-even, System, CLR, SRI, counter/LIM, and PID images.");
    decode_and_scan(argv[1], false);
    decode_and_scan(argv[2], true);
    check_nearest_even(argv[3]);
    check_system_clocks(argv[4]);
    check_clear(argv[5]);
    check_sri(argv[6]);
    check_counter_and_limit(argv[7]);
    check_pid(argv[8]);
    return EXIT_SUCCESS;
}
