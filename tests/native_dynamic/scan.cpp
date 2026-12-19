#include <Arduino.h>
#include <cassert>
#include <cstring>
#include "watches.h"

uint32_t clockMs = 0;
uint32_t clockUs = UINT32_MAX - 10;
uint32_t scanWorkUs = 17;
uint8_t pins[40] = {};
SerialStub Serial;

static uint8_t modes[40] = {};
static constexpr uint32_t sriFirstBit = UINT32_C(1) << (sriBitCount - 1);
static uint32_t sriLevels = 0, sriCaptured = 0, sriMask = 0;
static unsigned sriCaptures = 0, sriBitsRead = 0;

void pinMode(uint8_t pin, uint8_t mode) {
    assert(pin < sizeof(pins));
    modes[pin] = mode;
}

void digitalWrite(uint8_t pin, uint8_t value) {
    assert(pin < sizeof(pins));
    if (pin == loadPin && modes[loadPin] == loadMode && pins[loadPin] == LOW && value == HIGH) {
        assert(pins[clockPin] == LOW);
        sriCaptured = sriLevels;
        sriMask = sriFirstBit;
        ++sriCaptures;
    }
    if (pin == clockPin && pins[clockPin] == LOW && value == HIGH) {
        assert(sriMask != 0 && pins[loadPin] == HIGH);
        sriMask >>= 1;
    }
    pins[pin] = value;
}

int digitalRead(uint8_t pin) {
    assert(pin < sizeof(pins));
    if (pin == dataPin) {
        assert(sriMask != 0 && pins[loadPin] == HIGH && pins[clockPin] == LOW);
        ++sriBitsRead;
        return (sriCaptured & sriMask) != 0;
    }
    return pins[pin];
}

#include "rbp_sketch.h"

static bool readable(uint16_t slot) {
    uint8_t kind;
    uint32_t raw;
    return sample(slot, kind, raw);
}

static void checkBitInstructions() {
    // The initial unpowered scan skips both the negative count and invalid index.
    assert(read(bitPopulation0Slot) == 9 && read(bitPopulation1Slot) == 19);
    assert(read(bitLeftSlot) == 7 && read(bitRightSlot) == 8);
    assert(read(bitAndSlot) == 10 && read(bitOrSlot) == 11 && read(bitXorSlot) == 12 && read(bitNotSlot) == 13);
    write(word0Slot, -1);
    write(bitIndexSlot, 0);
    write(bitCountSlot, 1);
    write(bitEnableSlot, 1);
    scan();
    assert(!plcFaulted && read(bitPopulation0Slot) == 32 && read(bitPopulation1Slot) == 19);
    assert(read(bitLeftSlot) == 2 && read(bitRightSlot) == INT32_MAX);
    assert(read(bitAndSlot) == INT32_MIN && read(bitOrSlot) == INT32_MIN + 1);
    assert(read(bitXorSlot) == -2 && read(bitNotSlot) == -2);

    write(bitCountSlot, 0);
    scan();
    assert(!plcFaulted && read(bitLeftSlot) == 1 && read(bitRightSlot) == -1);
    write(bitCountSlot, 31);
    scan();
    assert(!plcFaulted && read(bitLeftSlot) == INT32_MIN && read(bitRightSlot) == 1);
    write(bitCountSlot, 32);
    scan();
    assert(!plcFaulted && read(bitLeftSlot) == 0 && read(bitRightSlot) == 0);

    write(bitEnableSlot, 0);
    write(bitCountSlot, -1);
    write(bitIndexSlot, -1);
    scan();
    assert(!plcFaulted && read(bitPopulation0Slot) == 32 && read(bitLeftSlot) == 0 && read(bitRightSlot) == 0);
    assert(read(bitAndSlot) == INT32_MIN && read(bitOrSlot) == INT32_MIN + 32);
    assert(read(bitXorSlot) == -33 && read(bitNotSlot) == -33);
    write(bitIndexSlot, 0);
    write(bitEnableSlot, 1);
    const auto scans = plcScans;
    scan();
    assert(plcFaulted && plcScans == scans && read(bitLeftSlot) == 0 && read(bitRightSlot) == 0);
}

using Bytes = std::vector<uint8_t>;

// Only short transactions are needed here. Feed complete RBP requests into
// the USB parser between scans, including the paced replies on Lite.
static Bytes exchange(uint8_t service, const Bytes& arguments, uint8_t status = 0) {
    static Bytes session(8);
    static uint8_t tx;
    if (service == 1) {
        session.assign(8, 0);
        tx = 0;
    } else {
        if (!rbpSerialSession.active) exchange(1, {0x81, 0x48, 1, 2, 3, 4, 5, 6, 7, 8});
        ++tx;
    }
    assert(tx < 24 && arguments.size() + 12 <= rbpMaxRequest);
    Bytes request = {0x52, 0x42, 1, 0, 0, static_cast<uint8_t>(12 + arguments.size()), 0x84, 0x48};
    request.insert(request.end(), session.begin(), session.end());
    request.push_back(tx);
    request.push_back(service);
    request.insert(request.end(), arguments.begin(), arguments.end());
    auto crc = rbpCrc(request.data(), request.size());
    Serial.input.assign(request.begin(), request.end());
    Serial.input.push_back(crc >> 8);
    Serial.input.push_back(static_cast<uint8_t>(crc));
    Serial.output.clear();
    for (unsigned i = 0; i < 4096 && (!Serial.input.empty() || rbpSent < rbpUsbLength); ++i) plcMonitorPoll();
    const auto& reply = Serial.output;
    assert(Serial.input.empty() && reply.size() > 20 && reply[0] == 0x52 && reply[1] == 0x42);
    assert(reply[2] == 1 && reply[3] == 1 && (reply[4] * 256u + reply[5]) == reply.size() - 8);
    crc = rbpCrc(reply.data(), reply.size() - 2);
    assert(reply[reply.size() - 2] == crc >> 8 && reply.back() == static_cast<uint8_t>(crc));
    assert(reply[6] == 0x84 && reply[7] == 0x48 && reply[16] == tx && reply[17] == status);
    if (service == 1) session.assign(reply.begin() + 8, reply.begin() + 16);
    assert(std::memcmp(reply.data() + 8, session.data(), 8) == 0);
    return Bytes(reply.begin() + 18, reply.end() - 2);
}

static void setMode(uint8_t requested, uint8_t reported, uint8_t status) {
    Bytes arguments = {0x82, 0x58, 32};
    arguments.insert(arguments.end(), rbpBuildId, rbpBuildId + 32);
    arguments.push_back(requested);
    const auto result = exchange(13, arguments, status);
    assert((plcFaulted ? 2 : plcRunning ? 1 : 0) == reported);
    if (status) assert(result == Bytes{0xf6});
    else {
        assert(plcScans < 24);
        const Bytes expected = {0x82, reported, static_cast<uint8_t>(plcScans)};
        assert(result == expected);
    }
}

static void checkShiftInputs() {
    const uint32_t captured = sriFirstBit | UINT32_C(1);
    const int32_t expected = sriBitCount == 32 ? INT32_MIN + 1 : static_cast<int32_t>(captured);
    assert(modes[loadPin] == loadMode && modes[clockPin] == OUTPUT && modes[dataPin] == INPUT);
    assert(pins[loadPin] == HIGH && pins[clockPin] == LOW && sriCaptures == 0 && sriBitsRead == 0);
    assert(read(sriClockSlot) == 0 && read(sriLoadSlot) == 1 && read(sriObservedSlot) == 17);
    sriLevels = sriActiveLow ? ~captured : captured;
    write(readSriSlot, 1);
    scan();
    assert(sriCaptures == 1 && sriBitsRead == sriBitCount && sriMask == 0);
    assert(read(sriValue0Slot) == 33 && read(sriValue2Slot) == expected && read(sriObservedSlot) == expected);
    assert(read(sriDataSlot) == !sriActiveLow && read(sriLoadSlot) == 1 && read(sriClockSlot) == 0);
    assert(plcMonitorWriteValue(sriLoadSlot, 0, 0, 0xff) == 1 && plcMonitorWriteValue(sriClockSlot, 0, 1, 0xff) == 1);

    sriLevels = sriActiveLow ? UINT32_MAX : 0;
    write(readSriSlot, 0);
    write(sriIndexSlot, -1);
    scan();
    assert(!plcFaulted && sriCaptures == 1 && read(sriValue2Slot) == expected);

    const auto scans = plcScans;
    setMode(0, 0, 0);
    write(readSriSlot, 1);
    scan();
    assert(sriCaptures == 1 && plcScans == scans && pins[loadPin] == HIGH && pins[clockPin] == LOW);

    setMode(1, 1, 0);
    scan();
    assert(plcFaulted && sriCaptures == 1 && read(sriValue2Slot) == expected);
    assert(pins[loadPin] == HIGH && pins[clockPin] == LOW);
}

static void checkRunStop() {
    const auto scans = plcScans;
    assert(pins[heldPin] == HIGH);
    setMode(2, 1, 9);
    setMode(0, 0, 0);
    assert(plcScans == scans && pins[outputPin] == LOW && pins[heldPin] == HIGH);

    clockMs += 8000;
    pins[inputPin] = HIGH;
    write(acc2Slot, 500);
    scan();
    scan();
    assert(plcScans == scans && read(senseSlot) == 1 && read(acc2Slot) == 500);
    assert(pins[outputPin] == LOW && pins[heldPin] == HIGH);

    setMode(1, 1, 0);
    assert(plcScans == scans && pins[outputPin] == LOW);
    scan();
    assert(!plcFaulted && plcScans == scans + 1 && pins[outputPin] == HIGH);
    assert(read(acc2Slot) == 500);
    scan();
    assert(plcScans == scans + 2 && read(acc2Slot) == 520);
}

static void checkSystem() {
    assert(read(onTimeSlot) == 0 && read(observedOnTimeSlot) == 0);
    assert(plcMonitorWriteValue(onTimeSlot, 0, 123, 0xff) == 1);
    assert(plcMonitorWriteValue(onTimeSlot, 2, 1, 31) == 1);
    assert(read(firstScanSlot) == 1 && read(observedFirstScanSlot) == 1);
    assert(read(oneSecondSlot) == 0 && read(oneMinuteSlot) == 0);
    assert(read(scanTimeSlot) == 17 && read(observedScanTimeSlot) == 0);
    assert((read(scanTimeSlot) & 1) == 1 && read(observedScanTimeBitSlot) == 0);
    assert(plcMonitorWriteValue(firstScanSlot, 0, 0, 0xff) == 1);
    assert(plcMonitorWriteValue(scanTimeSlot, 0, 0, 0xff) == 1);
    assert(plcMonitorWriteValue(scanTimeSlot, 2, 0, 0) == 1);

    clockMs = 1000;
    scan();
    assert(read(onTimeSlot) == 1000 && read(observedOnTimeSlot) == 1000);
    clockMs = 1001;
    loop();
    assert(read(onTimeSlot) == 1000); // The next scan is not due yet.
    clockMs = 1020;
    assert(read(firstScanSlot) == 0 && read(observedFirstScanSlot) == 0);
    assert(read(oneSecondSlot) == 1 && read(observedOneSecondSlot) == 1 && read(oneMinuteSlot) == 0);
    assert(read(observedScanTimeSlot) == 17 && read(observedScanTimeBitSlot) == 1);
    scan();
    assert(read(oneSecondSlot) == 0 && read(observedOneSecondSlot) == 0);
    clockMs = 60000;
    scan();
    assert(read(oneSecondSlot) == 1 && read(oneMinuteSlot) == 1 && read(observedOneMinuteSlot) == 1);

    setMode(0, 0, 0);
    assert(read(oneSecondSlot) == 0 && read(oneMinuteSlot) == 0 && read(scanTimeSlot) == 17);
    clockMs += 65000;
    scan();
    assert(read(onTimeSlot) == 125020 && read(observedOnTimeSlot) == 60000);
    setMode(1, 1, 0);
    clockMs = UINT32_MAX;
    scanWorkUs = UINT32_C(0x80000000);
    scan();
    uint8_t type;
    uint32_t raw;
    assert(sample(onTimeSlot, type, raw) && type == 8 && raw == UINT32_MAX);
    assert(sample(observedOnTimeSlot, type, raw) && type == 8 && raw == UINT32_MAX);
    assert(read(observedOnTimeBitSlot) == 1);
    assert(read(firstScanSlot) == 1 && read(oneSecondSlot) == 0 && read(oneMinuteSlot) == 0);
    assert(read(observedScanTimeSlot) == 17 && read(scanTimeSlot) == INT32_MAX);
    scan();
    assert(read(onTimeSlot) == 19 && read(observedOnTimeSlot) == 19 && read(observedOnTimeBitSlot) == 0);
    write(useBadIndexSlot, 1);
    scanWorkUs = 7;
    scan();
    assert(plcFaulted && read(firstScanSlot) == 0 && read(oneSecondSlot) == 0 && read(oneMinuteSlot) == 0);
    assert(read(scanTimeSlot) == INT32_MAX);
    scan();
    assert(read(onTimeSlot) == 59 && read(observedOnTimeSlot) == 19);
}

static void checkCounter() {
    assert(read(countCuSlot) == 1 && read(countAccSlot) == 0 && read(countDnSlot) == 0);
    write(countUpSlot, 0);
    scan();
    write(countUpSlot, 1);
    scan();
    assert(read(countCuSlot) == 1 && read(countSelectedAccSlot) == 1 && read(countDnSlot) == 1);
    scan();
    assert(read(countAccSlot) == 1);

    write(countDownSlot, 1);
    scan();
    assert(read(countCdSlot) == 1 && read(countAccSlot) == 0 && read(countDnSlot) == 0);
    write(countDownSlot, 0);
    scan();
    write(countDownSlot, 1);
    write(countAccSlot, INT32_MIN);
    scan();
    assert(read(countAccSlot) == INT32_MAX && read(countUnSlot) == 1 && read(countDnSlot) == 1);

    write(countUpSlot, 0);
    scan();
    write(countUpSlot, 1);
    scan();
    assert(read(countAccSlot) == INT32_MIN && read(countOvSlot) == 1 && read(countUnSlot) == 1);
    write(resetCounterSlot, 1);
    scan();
    assert(read(countPreSlot) == 1 && read(countAccSlot) == 0 && read(countDnSlot) == 0);
    assert(read(countOvSlot) == 0 && read(countUnSlot) == 0 && read(countCuSlot) == 1 && read(countCdSlot) == 1);
    write(resetCounterSlot, 0);
    scan();
    assert(!plcFaulted && read(countAccSlot) == 0);
}

static void checkRetentiveTimer() {
    write(timeEnableSlot, 1);
    scan();
    scan();
    assert(read(timeAccSlot) == 20 && read(timeEnSlot) == 1 && read(timeTtSlot) == 1);
    write(timeEnableSlot, 0);
    scan();
    assert(read(timeAccSlot) == 20 && read(timeEnSlot) == 0 && read(timeTtSlot) == 0);
    write(timeEnableSlot, 1);
    scan();
    assert(read(timeAccSlot) == 20);
    scan();
    assert(read(timeAccSlot) == 40 && read(timeDnSlot) == 1 && read(timeTtSlot) == 0);

    write(timePreSlot, 10);
    scan();
    assert(read(timeAccSlot) == 40);
    write(timeAccSlot, 5);
    scan();
    assert(read(timeAccSlot) == 5 && read(timeDnSlot) == 0 && read(timeTtSlot) == 1);
    scan();
    assert(read(timeAccSlot) == 10 && read(timeDnSlot) == 1);
    write(timeEnableSlot, 0);
    scan();
    assert(read(timeAccSlot) == 10 && read(timeDnSlot) == 1 && read(timeEnSlot) == 0);
    write(resetTimerSlot, 1);
    scan();
    assert(!plcFaulted && read(timePreSlot) == 10 && read(timeAccSlot) == 0 && read(timeDnSlot) == 0);
}

static void checkLimit() {
    assert(read(limitMatchSlot) == 1);
    write(limitTestSlot, 0);
    scan();
    assert(read(limitMatchSlot) == 0);
    write(limitTestSlot, 2);
    scan();
    assert(read(limitMatchSlot) == 1);

    write(limitLowSlot, 4);
    write(limitTestSlot, 3);
    scan();
    assert(read(limitMatchSlot) == 0);
    write(limitTestSlot, 4);
    scan();
    assert(read(limitMatchSlot) == 1);
    write(limitTestSlot, 2);
    scan();
    assert(!plcFaulted && read(limitMatchSlot) == 1);
}

static void checkProjectArchive() {
    const auto identity = exchange(10, {0x80});
    assert(identity.size() == 35 && identity[0] == 0x81 && identity[1] == 0x58 && identity[2] == 32);
    assert(std::memcmp(identity.data() + 3, rbpBuildId, 32) == 0);
#ifdef RBP_PROJECT_ARCHIVE
    constexpr auto size = sizeof(plcMonitorProject);
    static_assert(size > 260 && size <= UINT16_MAX, "Expected 16-bit archive size and offset");
    auto first = exchange(15, {0x81, 0});
    constexpr auto chunk = rbpMaxReply == 128 ? 96 : 192;
    assert(first.size() == 7 + chunk && first[0] == 0x83 && first[1] == 0x19);
    assert((first[2] * 256u + first[3]) == size && !first[4] && first[5] == 0x58 && first[6] == chunk);
    assert(std::memcmp(first.data() + 7, plcMonitorProject, chunk) == 0);

    constexpr auto offset = size - 5;
    auto last = exchange(15, {0x81, 0x19, static_cast<uint8_t>(offset >> 8), static_cast<uint8_t>(offset)});
    assert(last.size() == 13 && last[0] == 0x83 && last[1] == 0x19 && (last[2] * 256u + last[3]) == size);
    assert(last[4] == 0x19 && (last[5] * 256u + last[6]) == offset && last[7] == 0x45);
    assert(std::memcmp(last.data() + 8, plcMonitorProject + offset, 5) == 0);
    assert(exchange(15, {0x81, 0x1a, 0xff, 0xff, 0xff, 0xff}, 9) == Bytes{0xf6});
#else
    assert(exchange(15, {0x81, 0}, 1) == Bytes{0xf6});
#endif
}

static void checkTiming() {
    const Bytes initial = {0x89, 20, 17, 0, 0, 0, 0, 2, 0, 0};
    assert(exchange(9, {0x80}) == initial);

    Serial.input = {0x52, 0x42, 1, 0, 0, 13, 0x84};
    plcMonitorPoll();
    clockMs += 251;
    scanWorkUs = 23000;
    scan();
    assert(read(scanTimeSlot) == 23000 && plcScans == 2);

    write(coilIndexSlot, 3);
    scanWorkUs = 25000;
    scan();
    assert(plcFaulted && read(scanTimeSlot) == 23000 && plcScans == 2);

    const Bytes expected = {0x89,
        0x19, 0x01, 0x37, // 311 ms uptime
        0x19, 0x61, 0xa8, // 25000 us peak scan, including the faulted scan
        0x19, 0x01, 0x0f, // 271 ms max monitor gap
        2, 1,             // two late scans and one partial frame timeout
        0, 3, 0, 0};      // no bad frames, three requests, no duplicate or busy replies
    assert(exchange(9, {0x80}) == expected);
}

int main(int argc, char** argv) {
    assert(argc == 2);
    startSketch();
    if (std::strcmp(argv[1], "prescan") == 0) {
        write(pulseIndexSlot, 3);
        scan();
        assert(plcFaulted && plcScans == 0 && read(selectorSlot) == 0 && pins[outputPin] == LOW);
        assert(read(firstPulseSlot) == 0 && read(secondPulseSlot) == 0);
        return 0;
    }

    scan();
    // Read the index written by an earlier rung and share data with the concrete element.
    assert(!plcFaulted && plcScans == 1 && pins[outputPin] == HIGH);
    assert(read(selectorSlot) == 2 && read(word0Slot) == 50 && read(word2Slot) == 5);
    assert(read(observedSlot) == 5 && read(selectedWordSlot) == 5);
    assert(read(firstPulseSlot) == 1 && read(secondPulseSlot) == 0 && read(pulseSeenSlot) == 0);
    assert(read(coil0Slot) == 0 && read(selectedPreSlot) == 3000);

    if (std::strcmp(argv[1], "project-archive") == 0) {
        checkProjectArchive();
        return 0;
    }
    if (std::strcmp(argv[1], "timing") == 0) {
        checkTiming();
        return 0;
    }

    if (std::strcmp(argv[1], "sri") == 0) {
        checkShiftInputs();
        return 0;
    }

    if (std::strcmp(argv[1], "run-stop") == 0) {
        checkRunStop();
        return 0;
    }
    if (std::strcmp(argv[1], "system") == 0) {
        checkSystem();
        return 0;
    }
    if (std::strcmp(argv[1], "counter") == 0) {
        checkCounter();
        return 0;
    }
    if (std::strcmp(argv[1], "retentive-timer") == 0) {
        checkRetentiveTimer();
        return 0;
    }
    if (std::strcmp(argv[1], "limit") == 0) {
        checkLimit();
        return 0;
    }
    if (std::strcmp(argv[1], "bit-instructions") == 0) {
        checkBitInstructions();
        return 0;
    }
    if (std::strcmp(argv[1], "clear") == 0) {
        write(clearValueSlot, 1);
        scan();
        assert(!plcFaulted && read(word0Slot) == 50 && read(word2Slot) == 0);
        write(clearValueSlot, 0);
        scan();
        assert(!plcFaulted && read(word2Slot) == 5);
        return 0;
    }

    if (std::strcmp(argv[1], "negative") == 0) {
        // Even a constant-folded comparison must check its operand when powered.
        write(useBadIndexSlot, 1);
    } else if (std::strcmp(argv[1], "false-coil") == 0) {
        assert(read(coilPowerSlot) == 0);
        write(coilIndexSlot, 3);
    } else {
        assert(std::strcmp(argv[1], "scan") == 0);
        const uint32_t scans = plcScans;
        assert(plcMonitorWriteValue(selectedWordSlot, 0, 9, 0xff) == 1);
        write(advanceSlot, 0);
        write(acc0Slot, 111);
        write(acc2Slot, 750);
        write(pulseIndexSlot, 1);
        scan();
        assert(!plcFaulted && plcScans == scans + 1 && read(pulseSeenSlot) == 1);
        assert(read(acc0Slot) == 111 && read(selectedAccSlot) == 750);
        scan();
        assert(read(pulseSeenSlot) == 0 && read(acc2Slot) == 770);
        write(selectorSlot, 0);
        scan();
        assert(read(selectedWordSlot) == 5 && read(word2Slot) == 5 && read(selectedPreSlot) == 1000);
        assert(read(selectedAccSlot) == 111 && read(acc2Slot) == 770);

        write(selectorSlot, 3);
        assert(!readable(selectedWordSlot) && !readable(selectedPreSlot) && !plcFaulted);
    }

    const uint32_t scans = plcScans;
    scan();
    assert(plcFaulted && plcScans == scans && pins[outputPin] == LOW && read(word2Slot) == 5);
    setMode(1, 2, 13);
    scan();
    assert(plcFaulted && plcScans == scans && pins[outputPin] == LOW);
}
