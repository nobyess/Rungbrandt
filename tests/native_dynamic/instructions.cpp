#include <Arduino.h>
#include <cassert>
#include <cstring>
#include "watches.h"

uint32_t clockMs = 0;
uint32_t clockUs = 0;
uint32_t scanWorkUs = 17;
SerialStub Serial;

#include "sketch.inc"

static void scan() {
    loop();
    clockMs += 20;
}

static int32_t read(uint16_t slot) {
    uint8_t kind;
    uint64_t raw;
    assert(plcMonitorValue(slot, kind, raw));
    return static_cast<int32_t>(raw);
}

static float readReal(uint16_t slot) {
    uint8_t kind;
    uint64_t raw;
    assert(plcMonitorValue(slot, kind, raw) && kind == 3);
    const uint32_t bits = static_cast<uint32_t>(raw);
    float value;
    std::memcpy(&value, &bits, sizeof(value));
    return value;
}

static void write(uint16_t slot, int32_t value) {
    assert(plcMonitorWriteValue(slot, 0, static_cast<uint32_t>(value), 0xff) == 0);
}

static void checkFallingEdge() {
    write(SignalOnSlot, 1);
    scan();
    assert(read(PriorStateSlot) && !read(ReleasedSlot) && read(ContinuitySlot));
    assert(read(FlagsSlot) == 9);
    scan();
    assert(read(PriorStateSlot) && !read(ReleasedSlot) && read(ContinuitySlot));
    write(SignalOnSlot, 0);
    scan();
    assert(!read(PriorStateSlot) && read(ReleasedSlot) && !read(ContinuitySlot));
    assert(read(FlagsSlot) == 10);
    scan();
    assert(!read(PriorStateSlot) && !read(ReleasedSlot) && !read(ContinuitySlot));
    assert(read(FlagsSlot) == 8);

    // A transition during Stop must not turn into a pulse on entering Run.
    write(SignalOnSlot, 1);
    scan();
    assert(read(PriorStateSlot));
    assert(plcMonitorSetMode(0) == 0);
    write(SignalOnSlot, 0);
    assert(plcMonitorSetMode(1) == 0);
    scan();
    assert(!plcFaulted && !read(PriorStateSlot) && !read(ReleasedSlot));
    assert(read(FlagsSlot) == 8);
}

static void checkSequencer() {
    auto batch = [](bool enabled, bool step, bool back, bool reset, int position) {
        write(RunBatchSlot, enabled);
        write(Batch_StepSlot, step);
        write(Batch_BackSlot, back);
        write(Batch_ResetSlot, reset);
        scan();
        assert(!plcFaulted && read(Batch_POSSlot) == position);
        assert(read(Batch_OutputSlot) == (1 << (position - 1)));
        assert(read(Batch_ENSlot) == enabled && read(BatchPoweredSlot) == enabled);
        assert(read(Batch_HomeSlot) == (position == 1) && read(Batch_DNSlot) == (position == 3));
    };

    assert(read(Batch_POSSlot) == 1 && read(Batch_OutputSlot) == 1 && !read(Batch_ENSlot));
    assert(plcMonitorWriteValue(Batch_POSSlot, 0, 2, 0xff) == 1);
    assert(plcMonitorWriteValue(Batch_OutputSlot, 3, 0, 1) == 1);
    assert(plcMonitorWriteValue(Batch_DNSlot, 1, 0, 0xff) == 1);
    batch(true, true, false, false, 2);
    batch(true, true, false, false, 2); // Held Step.
    batch(true, false, false, false, 2);
    batch(true, true, true, false, 2); // Simultaneous edges cancel.
    batch(true, false, false, false, 2);
    batch(true, true, false, false, 3);
    batch(true, false, false, false, 3);
    batch(true, true, false, false, 3); // Loop off, hold at the end.
    batch(true, false, true, false, 2);
    batch(false, true, false, false, 2);
    batch(true, true, false, false, 2); // Re-enabling cannot consume a held command.
    batch(false, false, true, true, 1); // Reset even on a false rung.
    batch(true, true, false, true, 1);
    batch(true, true, false, false, 1);
    batch(true, false, true, false, 1);

    // Independent instance, wrapping in either direction through the sign bit.
    write(Ring_BackSlot, 1);
    scan();
    assert(read(Ring_POSSlot) == 32 && read(Ring_DNSlot));
    assert(read(Ring_OutputSlot) == INT32_MIN && read(LastBitSlot));
    write(Ring_BackSlot, 0);
    write(Ring_StepSlot, 1);
    scan();
    assert(read(Ring_POSSlot) == 1 && read(Ring_HomeSlot) && !read(LastBitSlot));
    batch(true, true, false, false, 2);
    assert(plcMonitorSetMode(0) == 0 && plcMonitorSetMode(1) == 0);
    batch(true, true, false, false, 1); // Run starts at home even with Step held.
    batch(true, true, false, false, 1);
}

static void checkMath() {
    scan();
    assert(!plcFaulted && read(RemainderSlot) == -2 && read(MagnitudeSlot) == 19);
    assert(read(ScaledSlot) == (nearestEven ? 4 : 3));
    // Exact decimal scaling gives 5.5. Binary floating point can fall just below the tie.
    assert(read(DecimalScaledSlot) == (nearestEven ? 6 : 5));
    assert(read(DecimalRemainderSlot) == (nearestEven ? -2 : -1));
    assert(readReal(RealRemainderSlot) == -0.25f);
    assert(readReal(RealMagnitudeSlot) == 7.75f);
    assert(readReal(RealScaledSlot) == -2.5f);

    write(DividendSlot, INT32_MIN);
    write(DivisorSlot, -1);
    write(RawValueSlot, 5);
    scan();
    assert(!plcFaulted && read(RemainderSlot) == 0 && read(ScaledSlot) == 2);

    // Round the final result (-5 + 1.5), including the odd offset.
    write(RawValueSlot, 3);
    write(LowOutSlot, -5);
    write(HighOutSlot, 0);
    scan();
    assert(!plcFaulted && read(ScaledSlot) == (nearestEven ? -4 : -3));

    // Descending input range, extrapolated beyond the first endpoint.
    write(DividendSlot, 17);
    write(DivisorSlot, -5);
    write(RawValueSlot, 12);
    write(LowInSlot, 10);
    write(HighInSlot, 0);
    write(LowOutSlot, 0);
    write(HighOutSlot, 100);
    scan();
    assert(!plcFaulted && read(RemainderSlot) == 2 && read(ScaledSlot) == -20);

    // Both spans exceed a DINT and the intermediate product exceeds INT64_MAX.
    write(RawValueSlot, 2000000000);
    write(LowInSlot, INT32_MIN);
    write(HighInSlot, INT32_MAX);
    write(LowOutSlot, INT32_MAX);
    write(HighOutSlot, INT32_MIN);
    scan();
    assert(!plcFaulted && read(ScaledSlot) == -2000000001);
}

int main(int argc, char** argv) {
    assert(argc == 2);
    setup();
    scan();
    // OSF starts with stale true bits. Math starts disabled with a zero divisor and zero span.
    assert(!plcFaulted && !read(PriorStateSlot) && !read(ReleasedSlot));
    assert(read(RemainderSlot) == 11 && read(MagnitudeSlot) == 12 && read(ScaledSlot) == 13);
    assert(!read(DecimalScaledSlot) && !read(DecimalRemainderSlot));
    assert(!readReal(RealRemainderSlot) && !readReal(RealMagnitudeSlot) && !readReal(RealScaledSlot));
    if (std::strcmp(argv[1], "seq") == 0) {
        checkSequencer();
        return 0;
    }
    if (std::strcmp(argv[1], "osf-alias") == 0) {
        write(IndexSlot, 1);
        scan();
        assert(plcFaulted);
        return 0;
    }
    const bool normal = std::strcmp(argv[1], "scan") == 0;
    if (normal) checkFallingEdge();

    write(CalculateSlot, 1);
    write(DividendSlot, -17);
    write(DivisorSlot, 5);
    write(SignedValueSlot, -19);
    write(RawValueSlot, 7);
    write(HighInSlot, 10);
    write(HighOutSlot, 5);
    if (normal) {
        checkMath();
        return 0;
    }

    uint16_t destination = ScaledSlot;
    if (std::strcmp(argv[1], "mod-zero") == 0) {
        write(DivisorSlot, 0);
        destination = RemainderSlot;
    } else if (std::strcmp(argv[1], "abs-overflow") == 0) {
        write(SignedValueSlot, INT32_MIN);
        destination = MagnitudeSlot;
    } else if (std::strcmp(argv[1], "scale-zero") == 0) {
        write(LowInSlot, 10);
    } else {
        assert(std::strcmp(argv[1], "scale-overflow") == 0);
        write(RawValueSlot, INT32_MAX);
        write(HighOutSlot, 20);
    }
    const auto before = read(destination);
    const auto scans = plcScans;
    scan();
    assert(plcFaulted && plcScans == scans && read(destination) == before);
}
