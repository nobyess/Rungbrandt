
// Only USB editor firmware includes this code. Persist once in setup(), before
// accepting any session. Zero keeps monitoring available with controls disabled.
static uint32_t rbpBootEpoch;
struct RbpEpochRecord {
    uint8_t magic[8];
    uint32_t epoch, complement;

    bool valid() const {
        return epoch && complement == ~epoch && !memcmp(magic, "RBPUSB01", 8);
    }
    void set(uint32_t next) {
        memcpy(magic, "RBPUSB01", 8);
        epoch = next;
        complement = ~next;
    }
};
static_assert(sizeof(RbpEpochRecord) == 16, "Unexpected USB epoch layout");

#ifdef RBP_USB_EEPROM
// AVR USB editor: the last 128 EEPROM bytes hold eight consecutive boot records.
// Never claim occupied storage or repair a partial or inconsistent journal.
static uint32_t rbpAdvanceEpoch() {
    RbpEpochRecord records[8];
    static_assert(E2END + 1 >= sizeof(records), "USB journal does not fit EEPROM");
    auto base = reinterpret_cast<uint8_t*>(E2END + 1 - sizeof(records));
    eeprom_read_block(records, base, sizeof(records));
    uint32_t latest = 0;
    for (const auto& record : records) {
        if (!record.valid()) {
            const auto bytes = reinterpret_cast<const uint8_t*>(&record);
            for (uint8_t i = 0; i < sizeof(record); ++i) if (bytes[i] != 0xff) return 0;
        } else if (record.epoch > latest) latest = record.epoch;
    }
    if (latest == UINT32_MAX) return 0;
    for (uint8_t i = 0; i < 8; ++i) {
        // Epoch 1 goes in slot 0. Unused slots must still be erased.
        if (i >= latest) {
            if (records[i].valid()) return 0;
        } else if (records[i].epoch != latest - (latest - 1 - i) % 8) return 0;
    }
    const uint8_t slot = latest % 8;
    auto address = base + slot * sizeof(RbpEpochRecord);
    auto& record = records[slot];
    record.set(latest + 1);
    eeprom_update_block(&record, address, sizeof(record));
    RbpEpochRecord verify;
    eeprom_read_block(&verify, address, sizeof(verify));
    return !memcmp(&verify, &record, sizeof(record)) ? record.epoch : 0;
}
#elif defined(RBP_USB_NVS)
// DevKitC: use a separate NVS key. Only a missing key starts an epoch at 1.
static uint32_t rbpAdvanceEpoch() {
    nvs_handle_t handle;
    if (nvs_open("plc_rbp_usb", NVS_READWRITE, &handle) != ESP_OK) return 0;
    RbpEpochRecord record, verify;
    size_t size = sizeof(record);
    const auto status = nvs_get_blob(handle, "epoch", &record, &size);
    uint32_t next = 0;
    if (status == ESP_ERR_NVS_NOT_FOUND) next = 1;
    else if (status == ESP_OK && size == sizeof(record) && record.valid() && record.epoch != UINT32_MAX)
        next = record.epoch + 1;
    if (next) {
        record.set(next);
        size = sizeof(verify);
        if (nvs_set_blob(handle, "epoch", &record, sizeof(record)) != ESP_OK ||
            nvs_commit(handle) != ESP_OK ||
            nvs_get_blob(handle, "epoch", &verify, &size) != ESP_OK ||
            size != sizeof(verify) || memcmp(&verify, &record, size)) next = 0;
    }
    nvs_close(handle);
    return next;
}
#endif
