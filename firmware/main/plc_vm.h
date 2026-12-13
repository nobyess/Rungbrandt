#ifndef PLC_VM_H
#define PLC_VM_H

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

enum {
    PLC_IMAGE_HEADER_BYTES = 60,
    PLC_IMAGE_MAX_BYTES = 32768,
    PLC_MAX_SLOTS = 128,
    PLC_MAX_REFS = 256,
    PLC_MAX_CODE = 256,
    PLC_MAX_IO = 24,
    PLC_MAX_SHIFT_OUTPUTS = 8,
    PLC_MAX_SHIFT_INPUTS = 8,
    PLC_MAX_PATH = 6,
    PLC_PID_MEMBER_COUNT = 10,
    PLC_MAX_PIDS = PLC_MAX_SLOTS / PLC_PID_MEMBER_COUNT,
    PLC_MAX_BRANCH_DEPTH = 16,
    PLC_MAX_BATCH = 32,
    PLC_MAX_PENDING = 64,
    PLC_NUMERIC_RECORD_SIZE = 20,
    PLC_NUMERIC_NEAREST_EVEN = 0x8000,
    PLC_WHOLE_SLOT = 0xff
};

enum { PLC_MODE_STOP, PLC_MODE_RUN, PLC_MODE_FAULT };
enum { PLC_TYPE_BOOL = 1, PLC_TYPE_DINT, PLC_TYPE_REAL };
enum {
    PLC_SYSTEM_SCAN_TIME, PLC_SYSTEM_FIRST_SCAN, PLC_SYSTEM_ONE_SECOND, PLC_SYSTEM_ONE_MINUTE,
    PLC_SYSTEM_VALUE_COUNT
};
enum { PLC_STEP_MEMBER, PLC_STEP_INDEX, PLC_STEP_INDEX_TAG, PLC_STEP_BIT };
enum { PLC_IO_INPUT = 1, PLC_IO_OUTPUT };
enum { PLC_PULL_NONE, PLC_PULL_UP, PLC_PULL_DOWN };
enum { PLC_OUTPUT_OFF, PLC_OUTPUT_ON, PLC_OUTPUT_HOLD };
enum { PLC_SRI_LOAD_GPIO = 0, PLC_SRI_CLOCK_GPIO = 2, PLC_SRI_DATA_GPIO = 15 };
enum {
    PLC_SHIFT_NONE, PLC_SHIFT_DATA, PLC_SHIFT_CLOCK, PLC_SHIFT_LATCH, PLC_SHIFT_ENABLE,
    PLC_SHIFT_INPUT_DATA, PLC_SHIFT_INPUT_CLOCK, PLC_SHIFT_INPUT_LOAD
};
enum { PLC_SHIFT_ACTIVE_LOW = 1, PLC_SHIFT_STOP_HOLD = 2, PLC_SHIFT_FAULT_HOLD = 4 };

typedef struct {
    uint8_t kind;
    union {
        uint8_t uuid[16];
        int32_t number;
    } key;
} plc_path_step_t;

typedef struct {
    uint8_t scope[16];
    uint8_t tag[16];
    uint8_t step_count;
    plc_path_step_t steps[PLC_MAX_PATH];
} plc_tag_t;

typedef struct {
    uint16_t slot;
    uint8_t bit;
} plc_location_t;

typedef struct {
    plc_location_t destination;
    uint8_t type;
    int32_t value;
    bool toggle;
} plc_write_t;

typedef struct {
    uint8_t scope[16];
    uint8_t tag[16];
    int32_t initial;
    uint16_t path_offset;
    uint8_t path_size;
    uint8_t path_steps;
    uint8_t type;
    uint8_t flags;
} plc_slot_t;

typedef struct {
    uint16_t base;
    uint16_t index_slot;
    uint16_t stride;
    uint16_t count;
    uint8_t bit;
} plc_operand_t;

typedef struct {
    uint8_t opcode;
    uint16_t reference;
    uint8_t routine[16];
    uint8_t rung[16];
    uint8_t instruction[16];
} plc_instruction_t;

typedef struct {
    uint16_t slot;
    uint8_t pin;
    uint8_t mode;
    bool active_low;
    uint8_t pull;
    uint32_t on_ms;
    uint32_t off_ms;
    uint8_t stop;
    uint8_t fault;
    uint8_t shift_signal;
} plc_io_mapping_t;

typedef struct {
    uint16_t data_reference;
    uint8_t bit_count;
    uint8_t data;
    uint8_t clock;
    uint8_t latch;
    uint8_t enable;
    uint8_t flags;
    uint32_t stop_word;
    uint32_t fault_word;
} plc_shift_output_t;

typedef struct {
    uint16_t destination;
    uint8_t bit_count;
    uint8_t data;
    uint8_t clock;
    uint8_t load;
    bool active_low;
} plc_shift_input_t;

typedef struct {
    uint16_t instruction;
    uint16_t slot;
} plc_button_t;

typedef struct {
    uint16_t loop;
    uint16_t pv;
    uint16_t sp;
    uint16_t cv;
} plc_pid_t;

typedef struct {
    uint8_t revision[16];
    uint8_t signature[32];
    uint16_t slot_count;
    uint16_t reference_count;
    uint16_t code_count;
    uint16_t io_count;
    uint16_t shift_count;
    uint16_t shift_input_count;
    uint16_t numeric_count;
    uint16_t button_count;
    uint16_t pid_count;
    uint16_t system_slots[PLC_SYSTEM_VALUE_COUNT];
    bool nearest_even;
    plc_slot_t slots[PLC_MAX_SLOTS];
    plc_operand_t refs[PLC_MAX_REFS];
    plc_instruction_t code[PLC_MAX_CODE];
    plc_io_mapping_t io[PLC_MAX_IO];
    plc_shift_output_t shifts[PLC_MAX_SHIFT_OUTPUTS];
    plc_shift_input_t shift_inputs[PLC_MAX_SHIFT_INPUTS];
    uint8_t numeric[PLC_MAX_CODE][PLC_NUMERIC_RECORD_SIZE];
    plc_button_t buttons[PLC_MAX_SLOTS];
    plc_pid_t pids[PLC_MAX_PIDS];
    uint8_t paths[PLC_MAX_SLOTS * PLC_MAX_PATH * 17];
} plc_image_t;

typedef struct {
    void *context;
    bool (*read)(void *context, uint8_t pin, bool *level);
    bool (*write)(void *context, uint8_t pin, bool level);
    void (*shift_pause)(void *context, uint8_t microseconds);
} plc_io_t;

typedef struct {
    const char *message;
    uint8_t routine[16];
    uint8_t rung[16];
    uint8_t instruction[16];
} plc_fault_t;

typedef struct {
    uint32_t stable_ms;
    bool candidate;
    bool sampled;
    bool last_output;
    bool output_known;
} plc_channel_state_t;

typedef struct {
    uint32_t requested;
    uint32_t latched;
    bool output_known;
    bool retry;
} plc_shift_state_t;

typedef struct {
    uint64_t expires_ms;
    uint8_t lease[16];
    bool scanned;
    bool release_pending;
} plc_button_state_t;

typedef struct {
    uint32_t last_sample_ms;
    float previous_pv;
    float integral;
    bool sampled;
    bool was_auto;
} plc_pid_state_t;

typedef struct {
    const plc_image_t *image;
    plc_io_t io;
    uint8_t mode;
    uint64_t scans;
    int32_t scan_time_us;
    uint32_t system_minute_ms;
    uint32_t pid_time_ms;
    plc_fault_t fault;
    uint8_t system_flags;
    bool first_scan;
    int32_t values[PLC_MAX_SLOTS];
    bool accumulator_written[PLC_MAX_SLOTS];
    bool toggle_power[PLC_MAX_CODE];
    plc_channel_state_t channels[PLC_MAX_IO];
    plc_shift_state_t shifts[PLC_MAX_SHIFT_OUTPUTS];
    plc_button_state_t buttons[PLC_MAX_SLOTS];
    plc_pid_state_t pids[PLC_MAX_PIDS];
    size_t pending_count;
    plc_write_t pending[PLC_MAX_PENDING];
} plc_vm_t;

/* Decoding mutates only the candidate. The caller swaps in a successfully decoded image while stopped. */
const char *plc_image_decode(plc_image_t *candidate, const uint8_t *bytes, size_t length);

/* The caller configures the GPIO directions and pulls before activating the image.
 * The decoded image must remain immutable and alive until replaced.
 * The caller serializes all accesses to the VM, including scan, controls and network/serial data access.
 */
void plc_vm_activate(plc_vm_t *vm, const plc_image_t *image, const plc_io_t *io);
/* Re-drive cached outputs after reconfiguring the active image's GPIOs. */
void plc_vm_restore_outputs(plc_vm_t *vm);
bool plc_vm_run(plc_vm_t *vm);
void plc_vm_stop(plc_vm_t *vm);
bool plc_vm_clear_fault(plc_vm_t *vm);
void plc_vm_scan(plc_vm_t *vm, uint32_t elapsed_ms);
/* Publish execution duration after a successful Run scan. */
void plc_vm_publish_scan_time(plc_vm_t *vm, uint64_t duration_us);
/* Call at the scan boundary even when outside Run or when the transport is disconnected. */
void plc_vm_expire_buttons(plc_vm_t *vm, uint64_t now_ms);
/* Same-lease holds extend the deadline only. OTU can clear the value during a hold. */
const char *plc_vm_set_button(plc_vm_t *vm, const uint8_t instruction[16], const uint8_t lease[16],
    bool held, uint64_t now_ms);

bool plc_vm_locate(const plc_vm_t *vm, const plc_tag_t *tag, plc_location_t *location);
/* Use the resolved type (BOOL for individual bits); zero denotes an unavailable value.
 * REAL values are represented by their IEEE binary32 bit pattern. */
uint8_t plc_vm_read(const plc_vm_t *vm, plc_location_t location, int32_t *value);

/* Whole batches are validated before commit. Applied before the next scan in Run and immediately otherwise.
 * The transport checks revision and rejects live writes using a variable index before resolving addresses.
 */
const char *plc_vm_write_batch(plc_vm_t *vm, const plc_write_t *writes, size_t count, int *failed_index);

#endif
