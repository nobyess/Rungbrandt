#pragma once

#include <array>
#include <cstring>

// These fixtures exercise USB on a classic Nano or a DevKitC. The Nano
// exposes 1 KiB EEPROM and the ESP32 stores its boot counter in NVS.
#define E2END 1023
#include "../LadderEditor.MegaRbpTests/epoch_mock.h"
#include "sketch.inc"

static void startSketch() {
    memory.fill(0xff);
    setup();
    assert(rbpBootEpoch && Serial.baud == 115200);
}

static void scan() {
    loop();
    clockMs += 20;
}

// Look up global slots through the published directory and private, indexed
// or System fields through the separately compiled engineering map.
static bool sample(uint16_t slot, uint8_t& type, uint32_t& bits) {
    if (slot < rbpSlots) {
        type = rbpDirectoryByte(rbpEntryAt(slot));
        bits = rbpValue(slot, type);
    } else {
        const void* source = nullptr;
        if (!rbpEngineeringSource(slot, type, source) || !source) return false;
        bits = rbpRawValue(source, type);
    }
    return true;
}

static int32_t read(uint16_t slot) {
    uint8_t type;
    uint32_t bits;
    assert(sample(slot, type, bits) && (type < 2 || type == 8));
    return static_cast<int32_t>(bits);
}

static void write(uint16_t slot, int32_t value) {
    assert(plcMonitorWriteValue(slot, 0, static_cast<uint32_t>(value), 0) == rbpAccepted);
}
