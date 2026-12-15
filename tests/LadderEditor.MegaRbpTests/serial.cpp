#include <Arduino.h>
#include <array>
#include <cstdio>
#include <cstring>
#include <iostream>
#include <string>

uint32_t clockMs = 0;
uint32_t clockUs = 0;
uint32_t scanWorkUs = 17;
SerialStub Serial;

#include "epoch_mock.h"
// Preserve the host pointer width while running the generated Mega far-flash reader.
#define pgm_get_far_address(symbol) reinterpret_cast<uintptr_t>(symbol)
#define pgm_read_byte_far(address) (*reinterpret_cast<const uint8_t*>(address))
#include "sketch.inc"

#ifdef RBP_ENGINEERING
static void checkEpochStorage() {
    memory.fill(0xff);
    for (uint32_t boot = 1; boot <= 20; ++boot) assert(rbpAdvanceEpoch() == boot);
    assert(writes == 20);
    const auto valid = memory;
    rejectWrite = true;
    assert(!rbpAdvanceEpoch() && memory == valid && writes == 21);
    rejectWrite = false;
#ifdef RBP_USB_EEPROM
    constexpr size_t start = memory.size() - 128;
    // A valid but incomplete journal must never be silently repaired.
    std::memset(memory.data() + start, 0xff, 16);
    assert(!rbpAdvanceEpoch() && writes == 21);
#else
    constexpr size_t start = 0;
    rejectRead = true;
    assert(!rbpAdvanceEpoch() && writes == 21);
    rejectRead = false;
    blobSize = 12;
    assert(!rbpAdvanceEpoch() && writes == 21);
    blobSize = 16;
#endif
    memory = valid;
    memory[start + 15] ^= 1;
    assert(!rbpAdvanceEpoch() && writes == 21); // Torn record.
    RbpEpochRecord end;
    end.set(UINT32_MAX);
    std::memcpy(memory.data() + start, &end, sizeof(end));
    assert(!rbpAdvanceEpoch() && writes == 21);
    memory.fill(0xff);
    memory[start + 3] = 0x11;
    const auto occupied = memory;
    assert(!rbpAdvanceEpoch() && writes == 21 && memory == occupied);
    memory.fill(0xff);
    blobSize = writes = 0;
}
#endif

// The driver controls virtual time and backpressure. The generated sketch
// receives individual octets via its real loop(), never a pre-decoded frame.
int main() {
#ifdef RBP_ENGINEERING
    checkEpochStorage();
#endif
    setup();
    assert(Serial.baud == 115200);
    assert(rbpTxSpacingUs == (rbpGroups == 0 ? 180 : 0));
    loop();
    uint32_t elapsed;
    std::string hex;
    while (std::cin >> elapsed >> Serial.writeCapacity >> hex) {
        clockMs += elapsed;
        loop();
#ifdef RBP_ENGINEERING
        if (hex == "reboot" || hex == "storageFailure") {
            rbpEndSession();
            rbpSerialSession = {};
            rbpGeneration = 0;
            rejectWrite = hex == "storageFailure";
            setup();
        } else if (hex == "fault") {
            plcFaulted = true;
        } else if (hex == "lastTx") {
            rbpSerialSession.lastTx = UINT32_MAX - 1;
        } else
#endif
        if (hex[0] == '!') {
            // Simulate new DINT/REAL values in the fixture, including bad quality.
            // This command is local to the test driver and never reaches the UART.
            unsigned slot, bits;
            if (std::sscanf(hex.c_str(), "!%u:%x", &slot, &bits) != 2 || slot >= rbpSlots) return 3;
            const uint8_t type = rbpDirectoryByte(rbpEntryAt(slot));
            if (type != 1 && type != 2) return 4;
            const uint32_t raw = bits;
            std::memcpy(const_cast<void*>(rbpValues[slot]), &raw, sizeof raw);
        } else if (hex != "-") {
            for (size_t i = 0; i < hex.size(); i += 2) {
                unsigned value;
                if (std::sscanf(hex.c_str() + i, "%2x", &value) != 1) return 2;
                Serial.input.push_back(static_cast<uint8_t>(value));
                loop();
            }
        }
        // micros() advances by scanWorkUs on every call. Allow a full paced
        // Lite reply to drain and check each successive byte, including replay.
        auto lastWrite = clockUs;
        const auto iterations = 300 + (rbpMaxReply + 8) * (rbpTxSpacingUs / scanWorkUs + 1);
        for (uint32_t i = 0; i < iterations; ++i) {
            const auto before = Serial.output.size();
            loop();
            if (rbpTxSpacingUs && Serial.output.size() != before) {
                assert(Serial.output.size() == before + 1);
                assert(before == 0 || clockUs - lastWrite >= rbpTxSpacingUs);
                lastWrite = clockUs;
            }
        }
        for (auto octet : Serial.output) std::printf("%02x", static_cast<unsigned>(octet));
        std::puts("");
        std::fflush(stdout);
        Serial.output.clear();
    }
}
