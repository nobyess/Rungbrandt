#include <Arduino.h>
#include <fstream>
#include <iostream>
#include <string>

uint32_t clockMs = UINT32_MAX - 1000; // Cross millis() wrap during the run.
uint32_t clockUs = 0;
uint32_t scanWorkUs = 17;
SerialStub Serial;

#include "rbp_sketch.h"

int main(int argc, char** argv) {
    assert(argc == 2);
    std::ifstream trace(argv[1]);
    assert(trace);
    startSketch();
    std::string action;
    uint16_t slot;
    int32_t value;
    unsigned step = 0;
    while (trace >> action >> slot >> value) {
        if (action == "scan") {
            ++step;
            clockMs += slot - 20; // scan() already advances the clock by 20 ms.
            scan();
            assert(plcFaulted == (value != 0));
        } else if (action == "mode") {
            assert(plcMonitorSetMode(slot) == rbpAccepted);
        } else if (action == "write") {
            write(slot, value);
        } else if (action == "locked") {
            assert(plcMonitorWriteValue(slot, 0, value, 0xff) != rbpAccepted);
        } else {
            assert(action == "read" || action == "readReal");
            std::string name;
            trace >> name;
            int32_t actual;
            if (action == "readReal") {
                uint8_t kind;
                uint32_t bits;
                assert(sample(slot, kind, bits) && kind == 2);
                actual = static_cast<int32_t>(bits);
            } else actual = read(slot);
            if (actual != value) {
                std::cerr << "Scan " << step << " " << name << " (slot " << slot << ")"
                          << " expected " << value << ", read " << actual << '\n';
                return 1;
            }
        }
    }
    assert(trace.eof() && step > 0 && plcFaulted);
}
