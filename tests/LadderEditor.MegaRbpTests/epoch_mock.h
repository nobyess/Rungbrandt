#pragma once

// The same generated sketches run against byte-addressed EEPROM or an NVS
// blob, with deterministic read and write failures and no controller attached.
static std::array<uint8_t, E2END + 1> memory;
static bool rejectWrite, rejectRead;
static unsigned writes;
static inline void eeprom_read_block(void* out, const void* address, size_t length) {
    const auto offset = reinterpret_cast<uintptr_t>(address);
    assert(offset >= memory.size() - 128 && offset + length <= memory.size());
    std::memcpy(out, memory.data() + offset, length);
}
static inline void eeprom_update_block(const void* bytes, void* address, size_t length) {
    const auto offset = reinterpret_cast<uintptr_t>(address);
    assert(offset >= memory.size() - 128 && offset + length <= memory.size() && length == 16);
    ++writes;
    if (!rejectWrite) std::memcpy(memory.data() + offset, bytes, length);
}
using nvs_handle_t = int;
enum { ESP_OK, ESP_ERR_NVS_NOT_FOUND, NVS_READWRITE };
static size_t blobSize;
static inline int nvs_open(const char* name, int mode, nvs_handle_t* handle) {
    assert(!std::strcmp(name, "plc_rbp_usb") && mode == NVS_READWRITE);
    *handle = 1;
    return ESP_OK;
}
static inline int nvs_get_blob(int, const char* key, void* bytes, size_t* length) {
    assert(!std::strcmp(key, "epoch") && *length == 16);
    if (rejectRead) return -1;
    if (!blobSize) return ESP_ERR_NVS_NOT_FOUND;
    std::memcpy(bytes, memory.data(), blobSize);
    *length = blobSize;
    return ESP_OK;
}
static inline int nvs_set_blob(int, const char* key, const void* bytes, size_t length) {
    assert(!std::strcmp(key, "epoch") && length == 16);
    ++writes;
    if (rejectWrite) return -1;
    std::memcpy(memory.data(), bytes, blobSize = length);
    return ESP_OK;
}
static inline int nvs_commit(int) { return ESP_OK; }
static inline void nvs_close(int) {}
