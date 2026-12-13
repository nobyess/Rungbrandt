#ifndef PLC_WIRE_H
#define PLC_WIRE_H

#include "plc_vm.h"

#define PLC_WIRE_PORT 47632
#define PLC_WIRE_REQUEST_MAX (PLC_IMAGE_MAX_BYTES + 64)
#define PLC_WIRE_RESPONSE_MAX 4096
#define PLC_WIRE_MAX_WATCHES 96

typedef struct {
    plc_vm_t *vm;
    void *context;
    void (*lock)(void *context);
    void (*unlock)(void *context);
    uint64_t (*now_ms)(void *context);
    const char *(*download)(void *context, const uint8_t expected_revision[16],
        const uint8_t *program, size_t program_length);
    // Returns a gzip view into scratch, with space before it for the CBOR reply header.
    const char *(*upload)(void *context, uint8_t *scratch, size_t capacity, const uint8_t **source, size_t *length);
    const char *(*enqueue)(void *context, const plc_write_t *writes, size_t count, int *failed_index);
} plc_wire_host_t;

typedef struct {
    int32_t value;
    uint8_t type;
} plc_wire_value_t;

typedef struct {
    uint32_t handle;
    plc_tag_t tag;
    plc_location_t location;
    plc_wire_value_t reported;
    bool dynamic;
    bool located;
} plc_wire_watch_t;

typedef struct {
    plc_wire_watch_t watches[PLC_WIRE_MAX_WATCHES];
    plc_tag_t batch_tags[PLC_MAX_BATCH];
    plc_write_t batch_writes[PLC_MAX_BATCH];
    plc_wire_value_t batch_values[PLC_MAX_BATCH];
    struct {
        uint32_t handle;
        plc_wire_value_t value;
    } changes[PLC_WIRE_MAX_WATCHES];
    uint8_t revision[16];
    uint8_t signature[32];
    uint64_t last_poll_ms;
    uint32_t next_handle;
    size_t watch_count;
    bool loaded;
    bool polled;
} plc_wire_session_t;

// Call once for each connection.
void plc_wire_reset(plc_wire_session_t *session);
// Upload can use the request buffer as larger reply scratch. Other commands keep the buffers separate.
bool plc_wire_request_is_upload(const uint8_t *request, size_t request_length);
// Takes one CBOR payload and returns its reply length. Zero means close the connection.
size_t plc_wire_handle(plc_wire_session_t *session, const plc_wire_host_t *host,
    const uint8_t *request, size_t request_length, uint8_t *response, size_t response_capacity);

#endif
