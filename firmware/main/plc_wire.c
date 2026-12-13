#include "plc_wire.h"

#include <limits.h>
#include <string.h>

enum {
    CMD_IDENTIFY = 1, CMD_READ_STATUS = 2, CMD_RUN = 4, CMD_STOP = 5, CMD_CLEAR_FAULT = 6,
    CMD_VERIFY = 10, CMD_APPLY = 11, CMD_DOWNLOAD = 12, CMD_UPLOAD = 13, CMD_READ_VALUES = 14,
    CMD_WRITE_VALUES = 15, CMD_UPDATE_WATCH = 16, CMD_READ_CHANGES = 17, CMD_BUTTON = 18,
    MIN_POLL_MS = 50, DEFAULT_POLL_MS = 100, MAX_POLL_MS = 5000
};

typedef struct {
    const uint8_t *bytes;
    size_t length;
    size_t at;
} reader_t;

typedef struct {
    uint8_t *bytes;
    size_t capacity;
    size_t at;
    bool failed;
} writer_t;

typedef struct {
    uint8_t revision[16];
    uint8_t signature[32];
    uint64_t scans;
    plc_fault_t fault;
    uint8_t mode;
    bool loaded;
} status_t;

static bool read_head(reader_t *reader, uint8_t *major, uint64_t *value)
{
    if (reader->at == reader->length) return false;
    uint8_t byte = reader->bytes[reader->at++];
    *major = byte >> 5;
    unsigned size = byte & 31;
    if (size < 24) {
        *value = size;
        return true;
    }
    if (size > 27) return false; // Definite lengths only.
    unsigned count = 1u << (size - 24);
    if (count > reader->length - reader->at) return false;
    *value = 0;
    while (count-- != 0) *value = (*value << 8) | reader->bytes[reader->at++];
    return true;
}

static bool read_int(reader_t *reader, int32_t *value)
{
    uint8_t major;
    uint64_t argument;
    if (!read_head(reader, &major, &argument) || major > 1 || argument > INT32_MAX) return false;
    *value = major == 0 ? (int32_t)argument : -(int32_t)argument - 1;
    return true;
}

static bool read_count(reader_t *reader, size_t limit, size_t *count)
{
    uint8_t major;
    uint64_t argument;
    if (!read_head(reader, &major, &argument) || major != 4 || argument > limit ||
        argument > reader->length - reader->at) return false;
    *count = (size_t)argument;
    return true;
}

static bool read_exact_array(reader_t *reader, size_t fields)
{
    size_t count;
    return read_count(reader, fields, &count) && count == fields;
}

static bool read_blob(reader_t *reader, uint8_t type, const uint8_t **bytes, size_t *length)
{
    uint8_t major;
    uint64_t argument;
    if (!read_head(reader, &major, &argument) || major != type || argument > reader->length - reader->at) return false;
    *bytes = reader->bytes + reader->at;
    *length = (size_t)argument;
    reader->at += *length;
    return true;
}

static bool read_uuid(reader_t *reader, uint8_t value[16])
{
    const uint8_t *bytes;
    size_t length;
    if (!read_blob(reader, 2, &bytes, &length) || length != 16) return false;
    memcpy(value, bytes, length);
    return true;
}

static bool read_reference(reader_t *reader, plc_tag_t *tag)
{
    size_t count;
    if (!read_exact_array(reader, 3) || !read_uuid(reader, tag->scope) || !read_uuid(reader, tag->tag) ||
        !read_count(reader, PLC_MAX_PATH, &count)) return false;
    tag->step_count = (uint8_t)count;
    for (size_t i = 0; i < count; i++) {
        plc_path_step_t *step = &tag->steps[i];
        int32_t kind;
        if (!read_exact_array(reader, 2) || !read_int(reader, &kind) || kind < PLC_STEP_MEMBER || kind > PLC_STEP_BIT)
            return false;
        step->kind = (uint8_t)kind;
        bool valid = kind == PLC_STEP_MEMBER || kind == PLC_STEP_INDEX_TAG
            ? read_uuid(reader, step->key.uuid) : read_int(reader, &step->key.number);
        if (!valid) return false;
    }
    return true;
}

static bool read_scalar(reader_t *reader, plc_wire_value_t *value)
{
    if (reader->at == reader->length) return false;
    uint8_t byte = reader->bytes[reader->at];
    uint8_t major;
    uint64_t argument;
    *value = (plc_wire_value_t){0};
    if (!read_head(reader, &major, &argument)) return false;
    if (major < 2) {
        if (argument <= INT32_MAX) {
            value->type = PLC_TYPE_DINT;
            value->value = major == 0 ? (int32_t)argument : -(int32_t)argument - 1;
        }
        return true;
    }
    if (byte == 0xf4 || byte == 0xf5) {
        value->type = PLC_TYPE_BOOL;
        value->value = byte == 0xf5;
        return true;
    }
    if (byte == 0xfa) {
        value->type = PLC_TYPE_REAL;
        const uint32_t bits = (uint32_t)argument;
        memcpy(&value->value, &bits, sizeof bits);
        return true;
    }
    // The frame is valid CBOR, so report these unsupported scalars as write errors.
    return byte == 0xf6 || byte == 0xf9 || byte == 0xfb;
}

static bool read_addition(reader_t *reader, plc_tag_t *tag, bool *has_deadband)
{
    if (!read_exact_array(reader, 2) || !read_reference(reader, tag) || reader->at == reader->length) return false;
    uint8_t byte = reader->bytes[reader->at];
    if (byte == 0xf6) {
        reader->at++;
        *has_deadband = false;
        return true;
    }
    if (byte != 0xf9 && byte != 0xfa && byte != 0xfb) return false;
    uint8_t major;
    uint64_t argument;
    *has_deadband = true;
    return read_head(reader, &major, &argument);
}

static void write_bytes(writer_t *writer, const void *bytes, size_t count)
{
    if (writer->failed || count > writer->capacity - writer->at) {
        writer->failed = true;
        return;
    }
    memcpy(writer->bytes + writer->at, bytes, count);
    writer->at += count;
}

static void write_byte(writer_t *writer, uint8_t byte)
{
    write_bytes(writer, &byte, 1);
}

static void write_head(writer_t *writer, uint8_t major, uint64_t value)
{
    uint8_t prefix = (uint8_t)(major << 5);
    if (value < 24) {
        write_byte(writer, prefix | (uint8_t)value);
        return;
    }
    unsigned size = value <= UINT8_MAX ? 0 : value <= UINT16_MAX ? 1 : value <= UINT32_MAX ? 2 : 3;
    unsigned count = 1u << size;
    uint8_t encoded[9] = { (uint8_t)(prefix | (24u + size)) };
    for (unsigned i = count; i != 0; i--) {
        encoded[i] = (uint8_t)value;
        value >>= 8;
    }
    write_bytes(writer, encoded, count + 1);
}

static void write_int(writer_t *writer, int32_t value)
{
    if (value < 0) write_head(writer, 1, (uint64_t)(-(int64_t)value - 1));
    else write_head(writer, 0, (uint32_t)value);
}

static void write_blob(writer_t *writer, uint8_t type, const void *bytes, size_t count)
{
    write_head(writer, type, count);
    write_bytes(writer, bytes, count);
}

static void write_text(writer_t *writer, const char *text)
{
    write_blob(writer, 3, text, strlen(text));
}

static void write_value(writer_t *writer, plc_wire_value_t value)
{
    switch (value.type) {
        case PLC_TYPE_BOOL: write_byte(writer, value.value != 0 ? 0xf5 : 0xf4); break;
        case PLC_TYPE_DINT: write_int(writer, value.value); break;
        case PLC_TYPE_REAL: {
            const uint32_t bits = (uint32_t)value.value;
            const uint8_t real[] = { 0xfa, (uint8_t)(bits >> 24), (uint8_t)(bits >> 16),
                (uint8_t)(bits >> 8), (uint8_t)bits };
            write_bytes(writer, real, sizeof real);
            break;
        }
        default: write_byte(writer, 0xf6); break;
    }
}

static void write_reply(writer_t *writer, int32_t id, bool success, unsigned fields)
{
    write_head(writer, 4, fields);
    write_int(writer, id);
    write_byte(writer, success ? 0xf5 : 0xf4);
}

static void write_error(writer_t *writer, int32_t id, const char *message)
{
    write_reply(writer, id, false, 3);
    write_text(writer, message);
}

static void write_failed_batch(writer_t *writer, int32_t id, const char *error, int32_t index)
{
    write_reply(writer, id, false, 4);
    write_text(writer, error);
    write_int(writer, index);
}

static status_t read_status(const plc_vm_t *vm)
{
    status_t status = { .scans = vm->scans, .fault = vm->fault, .mode = vm->mode, .loaded = vm->image != NULL };
    if (status.loaded) {
        memcpy(status.revision, vm->image->revision, sizeof status.revision);
        memcpy(status.signature, vm->image->signature, sizeof status.signature);
    }
    return status;
}

static void write_status(writer_t *writer, const status_t *status)
{
    write_head(writer, 4, 5);
    write_blob(writer, 2, status->revision, sizeof status->revision);
    write_head(writer, 0, status->mode);
    write_head(writer, 0, status->scans <= INT64_MAX ? status->scans : INT64_MAX);
    if (status->fault.message != NULL) {
        write_head(writer, 4, 4);
        write_blob(writer, 2, status->fault.routine, sizeof status->fault.routine);
        write_blob(writer, 2, status->fault.rung, sizeof status->fault.rung);
        write_blob(writer, 2, status->fault.instruction, sizeof status->fault.instruction);
        write_text(writer, status->fault.message);
    } else write_byte(writer, 0xf6);

    if (status->loaded) {
        static const char hex[] = "0123456789ABCDEF";
        char signature[64];
        for (size_t i = 0; i < sizeof status->signature; i++) {
            signature[i * 2] = hex[status->signature[i] >> 4];
            signature[i * 2 + 1] = hex[status->signature[i] & 15];
        }
        write_blob(writer, 3, signature, sizeof signature);
    } else write_byte(writer, 0xf6);
}

void plc_wire_reset(plc_wire_session_t *session)
{
    session->loaded = false;
    memset(session->revision, 0, sizeof session->revision);
    memset(session->signature, 0, sizeof session->signature);
    session->watch_count = 0;
    session->next_handle = 1;
    session->polled = false;
}

static bool sync_status(plc_wire_session_t *session, const status_t *status)
{
    if (session->loaded == status->loaded && memcmp(session->revision, status->revision, 16) == 0 &&
        memcmp(session->signature, status->signature, 32) == 0) return false;
    plc_wire_reset(session);
    session->loaded = status->loaded;
    memcpy(session->revision, status->revision, 16);
    memcpy(session->signature, status->signature, 32);
    return true;
}

static bool is_dynamic(const plc_tag_t *tag)
{
    for (size_t i = 0; i < tag->step_count; i++) if (tag->steps[i].kind == PLC_STEP_INDEX_TAG) return true;
    return false;
}

static plc_wire_value_t read_tag(const plc_vm_t *vm, const plc_tag_t *tag)
{
    plc_location_t location;
    plc_wire_value_t value = {0};
    if (plc_vm_locate(vm, tag, &location)) value.type = plc_vm_read(vm, location, &value.value);
    return value;
}

static plc_wire_value_t read_watch(const plc_vm_t *vm, const plc_wire_watch_t *watch)
{
    if (watch->dynamic) return read_tag(vm, &watch->tag);
    plc_wire_value_t value = {0};
    if (watch->located) value.type = plc_vm_read(vm, watch->location, &value.value);
    return value;
}

static void write_changes(writer_t *writer, int32_t id, const status_t *status, const plc_wire_session_t *session, size_t count)
{
    write_reply(writer, id, true, 4);
    write_status(writer, status);
    write_head(writer, 4, count);
    for (size_t i = 0; i < count; i++) {
        write_head(writer, 4, 2);
        write_head(writer, 0, session->changes[i].handle);
        write_value(writer, session->changes[i].value);
    }
}

static bool update_watch(plc_wire_session_t *session, const plc_wire_host_t *host, reader_t *reader,
    writer_t *writer, int32_t id)
{
    uint8_t revision[16];
    int32_t interval;
    size_t remove_count;
    if (!read_uuid(reader, revision) || !read_int(reader, &interval) ||
        !read_count(reader, PLC_WIRE_MAX_WATCHES, &remove_count)) return false;
    int32_t removals[PLC_WIRE_MAX_WATCHES];
    for (size_t i = 0; i < remove_count; i++) if (!read_int(reader, &removals[i])) return false;
    size_t add_count;
    if (!read_count(reader, PLC_WIRE_MAX_WATCHES, &add_count)) return false;
    reader_t additions = *reader;
    bool has_deadband = false;
    for (size_t i = 0; i < add_count; i++) {
        plc_tag_t tag;
        bool specified;
        if (!read_addition(reader, &tag, &specified)) return false;
        has_deadband |= specified;
    }
    if (reader->at != reader->length) return false;

    if (interval < MIN_POLL_MS || interval > MAX_POLL_MS) {
        write_error(writer, id, "Choose a watch interval from 50 to 5000 ms.");
        return true;
    }
    if (has_deadband) {
        write_error(writer, id, "Choose exact change monitoring on this controller.");
        return true;
    }

    host->lock(host->context);
    status_t status = read_status(host->vm);
    bool known_revision = session->loaded && memcmp(session->revision, revision, 16) == 0;
    bool reset = sync_status(session, &status);
    if (memcmp(revision, status.revision, 16) != 0 || (reset && (known_revision || remove_count != 0))) {
        host->unlock(host->context);
        write_changes(writer, id, &status, session, 0);
        return true;
    }

    bool removed[PLC_WIRE_MAX_WATCHES] = {0};
    for (size_t i = 0; i < remove_count; i++) {
        size_t index = 0;
        while (index < session->watch_count && session->watches[index].handle != (uint32_t)removals[i]) index++;
        if (removals[i] <= 0 || index == session->watch_count || removed[index]) {
            host->unlock(host->context);
            write_error(writer, id, "A removed watch handle is duplicated or unavailable.");
            return true;
        }
        removed[index] = true;
    }
    if (session->watch_count - remove_count + add_count > PLC_WIRE_MAX_WATCHES ||
        (uint64_t)session->next_handle + add_count > INT32_MAX) {
        host->unlock(host->context);
        write_error(writer, id, "The watch limit was reached. Remove unused watches or reconnect.");
        return true;
    }

    size_t retained = 0;
    for (size_t i = 0; i < session->watch_count; i++) {
        if (removed[i]) continue;
        if (retained != i) session->watches[retained] = session->watches[i];
        retained++;
    }
    session->watch_count = retained;
    for (size_t i = 0; i < add_count; i++) {
        plc_wire_watch_t *watch = &session->watches[session->watch_count++];
        bool unused;
        // The complete immutable additions list was validated before taking the lock.
        (void)read_addition(&additions, &watch->tag, &unused);
        watch->handle = session->next_handle++;
        watch->dynamic = is_dynamic(&watch->tag);
        watch->located = !watch->dynamic && plc_vm_locate(host->vm, &watch->tag, &watch->location);
        watch->reported = read_watch(host->vm, watch);
        session->changes[i].handle = watch->handle;
        session->changes[i].value = watch->reported;
    }
    host->unlock(host->context);
    write_changes(writer, id, &status, session, add_count);
    return true;
}

static void read_changes(plc_wire_session_t *session, const plc_wire_host_t *host, writer_t *writer, int32_t id)
{
    uint64_t now = host->now_ms(host->context);
    size_t count = 0;
    host->lock(host->context);
    status_t status = read_status(host->vm);
    sync_status(session, &status);
    if (session->watch_count != 0 && (!session->polled || now - session->last_poll_ms >= MIN_POLL_MS)) {
        session->polled = true;
        session->last_poll_ms = now;
        for (size_t i = 0; i < session->watch_count; i++) {
            plc_wire_watch_t *watch = &session->watches[i];
            plc_wire_value_t value = read_watch(host->vm, watch);
            if (value.type == watch->reported.type && value.value == watch->reported.value) continue;
            watch->reported = value;
            session->changes[count].handle = watch->handle;
            session->changes[count++].value = value;
        }
    }
    host->unlock(host->context);
    write_changes(writer, id, &status, session, count);
}

static bool read_batch(plc_wire_session_t *session, const plc_wire_host_t *host, reader_t *reader,
    writer_t *writer, int32_t id)
{
    size_t count;
    if (!read_count(reader, PLC_MAX_BATCH, &count)) return false;
    for (size_t i = 0; i < count; i++) if (!read_reference(reader, &session->batch_tags[i])) return false;
    if (reader->at != reader->length) return false;

    host->lock(host->context);
    for (size_t i = 0; i < count; i++) session->batch_values[i] = read_tag(host->vm, &session->batch_tags[i]);
    host->unlock(host->context);
    write_reply(writer, id, true, 3);
    write_head(writer, 4, count);
    for (size_t i = 0; i < count; i++) write_value(writer, session->batch_values[i]);
    return true;
}

static bool write_batch(plc_wire_session_t *session, const plc_wire_host_t *host, reader_t *reader,
    writer_t *writer, int32_t id)
{
    uint8_t revision[16];
    size_t count;
    if (!read_uuid(reader, revision) || !read_count(reader, PLC_MAX_BATCH, &count)) return false;
    for (size_t i = 0; i < count; i++) {
        size_t fields;
        int32_t op;
        plc_wire_value_t value = {0};
        if (!read_count(reader, 3, &fields) || fields < 2 || !read_reference(reader, &session->batch_tags[i]) ||
            !read_int(reader, &op)) return false;
        if (op == 0 && fields == 3) {
            if (!read_scalar(reader, &value)) return false;
        } else if (op == 1 && fields == 2) value.type = PLC_TYPE_BOOL;
        else return false;
        session->batch_writes[i] = (plc_write_t){ .type = value.type, .value = value.value, .toggle = op == 1 };
    }
    if (reader->at != reader->length) return false;

    const char *error = NULL;
    int failed_index = -1;
    host->lock(host->context);
    if (host->vm->image == NULL || memcmp(revision, host->vm->image->revision, sizeof revision) != 0)
        error = "The loaded program changed. Refresh the controller before writing live values.";
    else if (count == 0) error = "Include at least one live write.";
    for (size_t i = 0; error == NULL && i < count; i++) {
        plc_tag_t *tag = &session->batch_tags[i];
        plc_write_t *write = &session->batch_writes[i];
        if (write->type == 0) error = "This controller accepts BOOL, DINT and REAL values.";
        else if (is_dynamic(tag)) error = "Use a fixed array index to write a live value.";
        else if (!plc_vm_locate(host->vm, tag, &write->destination)) error = "The tag reference is unavailable.";
        if (error != NULL) failed_index = (int)i;
    }
    if (error == NULL) error = host->enqueue(host->context, session->batch_writes, count, &failed_index);
    host->unlock(host->context);
    if (error != NULL) write_failed_batch(writer, id, error, failed_index);
    else write_reply(writer, id, true, 2);
    return true;
}

static size_t request_fields(int32_t command)
{
    switch (command) {
        case CMD_VERIFY: case CMD_APPLY: case CMD_READ_VALUES: return 3;
        case CMD_DOWNLOAD: case CMD_WRITE_VALUES: return 4;
        case CMD_UPDATE_WATCH: case CMD_BUTTON: return 6;
        default: return 2;
    }
}

bool plc_wire_request_is_upload(const uint8_t *request, size_t request_length)
{
    reader_t reader = { .bytes = request, .length = request_length };
    int32_t id, command;
    return read_exact_array(&reader, 2) && read_int(&reader, &id) && read_int(&reader, &command) &&
        command == CMD_UPLOAD && reader.at == reader.length;
}

size_t plc_wire_handle(plc_wire_session_t *session, const plc_wire_host_t *host,
    const uint8_t *request, size_t request_length, uint8_t *response, size_t response_capacity)
{
    if (request_length == 0 || request_length > PLC_WIRE_REQUEST_MAX) return 0;
    reader_t reader = { .bytes = request, .length = request_length };
    writer_t writer = { .bytes = response, .capacity = response_capacity };
    size_t fields;
    int32_t id, command;
    if (!read_count(&reader, 6, &fields) || fields < 2 || !read_int(&reader, &id) || !read_int(&reader, &command) ||
        fields != request_fields(command) || (fields == 2 && reader.at != reader.length) ||
        (request == response && command != CMD_UPLOAD)) return 0;

    const char *error = NULL;
    switch (command) {
        case CMD_IDENTIFY:
        case CMD_READ_STATUS: {
            host->lock(host->context);
            status_t status = read_status(host->vm);
            host->unlock(host->context);
            if (command == CMD_READ_STATUS) {
                sync_status(session, &status);
                write_reply(&writer, id, true, 3);
                write_status(&writer, &status);
                break;
            }
            write_reply(&writer, id, true, 8);
            write_head(&writer, 0, 2);
            write_text(&writer, "0.15.0-esp32");
            write_head(&writer, 0, 12);
            write_blob(&writer, 2, status.revision, sizeof status.revision);
            write_head(&writer, 4, 7);
            write_head(&writer, 0, MIN_POLL_MS);
            write_head(&writer, 0, DEFAULT_POLL_MS);
            write_head(&writer, 0, MAX_POLL_MS);
            write_head(&writer, 0, PLC_MAX_BATCH);
            write_head(&writer, 0, PLC_WIRE_MAX_WATCHES);
            write_head(&writer, 0, PLC_MAX_PATH);
            write_head(&writer, 0, 1);
            write_head(&writer, 4, 4);
            write_text(&writer, "esp32-plc-image/1");
            write_text(&writer, "esp32-devkitc-32");
            write_head(&writer, 0, 1);
            write_head(&writer, 0, PLC_IMAGE_MAX_BYTES);
            break;
        }
        case CMD_RUN:
        case CMD_STOP:
        case CMD_CLEAR_FAULT:
            host->lock(host->context);
            if (command == CMD_RUN && !plc_vm_run(host->vm))
                error = host->vm->image == NULL ? "Download a project before running." : "Run is available while the controller is stopped.";
            if (command == CMD_STOP) plc_vm_stop(host->vm);
            if (command == CMD_CLEAR_FAULT && !plc_vm_clear_fault(host->vm)) error = "The controller has no active fault.";
            host->unlock(host->context);
            if (error == NULL) write_reply(&writer, id, true, 2);
            break;
        case CMD_VERIFY:
        case CMD_APPLY: {
            const uint8_t *unused;
            size_t length;
            if (!read_blob(&reader, 3, &unused, &length) || reader.at != reader.length) return 0;
            error = "Online edits are unavailable on this firmware. Stop and download the project.";
            break;
        }
        case CMD_DOWNLOAD: {
            uint8_t revision[16];
            const uint8_t *program;
            size_t length;
            if (!read_uuid(&reader, revision) || !read_blob(&reader, 2, &program, &length) || reader.at != reader.length) return 0;
            error = length == 0 || length > PLC_IMAGE_MAX_BYTES ? "The download must contain a bounded ESP32 program." :
                host->download(host->context, revision, program, length);
            if (error == NULL) write_reply(&writer, id, true, 2);
            break;
        }
        case CMD_UPLOAD: {
            const uint8_t *source;
            size_t length;
            error = host->upload ? host->upload(host->context, response, response_capacity, &source, &length) :
                "Project upload is unavailable on this firmware.";
            if (error == NULL) {
                write_reply(&writer, id, true, 3);
                write_head(&writer, 2, length);
                if (writer.failed || length > writer.capacity - writer.at) return 0;
                memmove(writer.bytes + writer.at, source, length);
                writer.at += length;
            }
            break;
        }
        case CMD_READ_VALUES:
            if (!read_batch(session, host, &reader, &writer, id)) return 0;
            break;
        case CMD_WRITE_VALUES:
            if (!write_batch(session, host, &reader, &writer, id)) return 0;
            break;
        case CMD_UPDATE_WATCH:
            if (!update_watch(session, host, &reader, &writer, id)) return 0;
            break;
        case CMD_READ_CHANGES:
            read_changes(session, host, &writer, id);
            break;
        case CMD_BUTTON: {
            uint8_t revision[16], instruction[16], lease[16];
            plc_wire_value_t held;
            if (!read_uuid(&reader, revision) || !read_uuid(&reader, instruction) || !read_uuid(&reader, lease) ||
                !read_scalar(&reader, &held) || held.type != PLC_TYPE_BOOL || reader.at != reader.length) return 0;
            host->lock(host->context);
            if (!host->vm->image || memcmp(revision, host->vm->image->revision, sizeof revision) != 0)
                error = "The loaded program changed. Refresh the controller before pressing a momentary button.";
            else error = plc_vm_set_button(host->vm, instruction, lease, held.value != 0, host->now_ms(host->context));
            host->unlock(host->context);
            if (error == NULL) write_reply(&writer, id, true, 2);
            break;
        }
        default:
            error = "Unknown controller command.";
            break;
    }
    if (error != NULL) write_error(&writer, id, error);
    return writer.failed ? 0 : writer.at;
}
