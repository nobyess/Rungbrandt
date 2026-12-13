#pragma once

#include <cstddef>
#include <cstdint>
#include <deque>
#include <vector>

#define PROGMEM
#define pgm_read_byte(address) (*(address))
#define pgm_read_ptr(address) (*(address))
#define LOW 0
#define HIGH 1
#define OUTPUT 1
#define INPUT 0
#define OUTPUT_OPEN_DRAIN 0x13
#define PULLUP 0x04

extern uint32_t clockMs;
extern uint32_t clockUs;
extern uint32_t scanWorkUs;
extern uint8_t pins[40];

inline uint32_t millis() { return clockMs; }
inline uint32_t micros() {
    const auto now = clockUs;
    clockUs += scanWorkUs;
    return now;
}
inline void delay(unsigned long) {}
inline void delayMicroseconds(unsigned int) {}
void pinMode(uint8_t pin, uint8_t mode);
void digitalWrite(uint8_t pin, uint8_t value);
int digitalRead(uint8_t pin);

struct SerialStub {
    std::deque<uint8_t> input;
    std::vector<uint8_t> output;
    void begin(unsigned long) {}
    int availableForWrite() { return 64; }
    std::size_t write(const uint8_t* bytes, std::size_t size) {
        output.insert(output.end(), bytes, bytes + size);
        return size;
    }
    int read() {
        if (input.empty()) return -1;
        const auto value = input.front();
        input.pop_front();
        return value;
    }
};

extern SerialStub Serial;
