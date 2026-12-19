
// RBP 1.0. The scan loop owns the parser and all sessions.
// One transaction in flight per link. No dynamic allocation or blocking I/O.
static constexpr uint16_t rbpIdleMs = 30000;
static_assert(rbpMaxRequest >= 64 && rbpMaxRequest <= 255 && rbpMaxReply >= 128, "Invalid RBP frame limits");
static_assert(rbpMaxRead < 24 && 17 + 3 * rbpMaxRead <= rbpMaxRequest, "READ must fit one request");
#if defined(RBP_USB_AND_TCP) && (!defined(RBP_STANDARD_TCP) || !defined(RBP_NETWORK_CLIENTS) || !defined(RBP_ENGINEERING))
#error "Combined RBP requires USB engineering and Standard TCP"
#endif
#if defined(RBP_SECURE_TCP) && (!defined(RBP_USB_AND_TCP) || RBP_NETWORK_CLIENTS != 2)
#error "Secure RBP requires a paired slot and a separate optional reader slot"
#endif
#if !defined(RBP_NETWORK_CLIENTS) || defined(RBP_USB_AND_TCP)
#define RBP_USB_SERIAL 1
#endif
#ifdef RBP_ENGINEERING
#ifndef RBP_USB_SERIAL
#error "RBP engineering requires direct USB support"
#endif
static_assert(52 + 3 * rbpMaxRead <= rbpMaxRequest, "READ_ENGINEERING must fit one request");
#endif
#ifdef RBP_PROJECT_ARCHIVE
#ifndef RBP_ENGINEERING
#error "An RBP archive requires an engineering transport"
#endif
// The client derives the same chunk size from HELLO. Keep Lite's existing reply buffer.
static constexpr uint8_t rbpProjectChunk = rbpMaxReply == 128 ? 96 : 192;
// Envelope, session ID, widest tx, status, array, two uint32s and bstr header.
static_assert(29 + rbpProjectChunk <= rbpMaxReply, "READ_PROJECT must fit one reply");
#endif
static_assert(24 + 7 * rbpMaxRead <= rbpMaxReply, "READ must fit one reply");
static_assert((rbpGroups == 0) == (rbpPerGroup == 0), "Incomplete watch profile");
// Widest tx and scan, all positions changed, each [index, quality, DINT or REAL].
// The initial WATCH response omits the index, so it always fits too.
static_assert(rbpPerGroup < 24 && 24 + 8 * rbpPerGroup <= rbpMaxReply, "CHANGES must fit one reply");

#if RBP_WATCH_GROUPS
// A slot number is meaningful only in this session. Count zero releases the group.
struct RbpWatchItem {
    uint16_t slot;
    uint32_t reported, deadband;
};
#endif

struct RbpSession {
    uint8_t last[rbpMaxRequest], cache[rbpMaxReply + 8], reject[25];
    uint16_t cached;
    uint8_t lastSize, sid[8], nonce[8];
    bool active;
    uint32_t lastTx, lastActivity;
#if RBP_WATCH_GROUPS
    RbpWatchItem watched[rbpGroups][rbpPerGroup];
    uint8_t counts[rbpGroups];
#endif
};

// Only the frame being processed needs parser scratch. Never share replay or
// watch state between clients, even when both clients use the same nonce.
static uint8_t rbpSize, rbpCursor;
static uint8_t* rbpOut;
static uint16_t rbpSending, rbpUsed;
static uint32_t rbpBadFrames, rbpRequests, rbpDuplicates;
#ifdef RBP_NETWORK_CLIENTS
static_assert(RBP_NETWORK_CLIENTS > 0 && RBP_NETWORK_CLIENTS <= 255, "Invalid RBP network session count");
static RbpSession rbpSessions[RBP_NETWORK_CLIENTS];
static RbpSession* rbpSession;
static const uint8_t* rbpIn;
#endif
#ifdef RBP_USB_SERIAL
static RbpSession rbpSerialSession;
static uint8_t rbpFrame[rbpMaxRequest + 8];
static uint16_t rbpReceived, rbpSent;
static uint32_t rbpGeneration, rbpLastByte;
#ifdef RBP_USB_AND_TCP
// The USB controller may have accepted only part of a reply. Keep its
// unsent bytes in this session's cache or reject buffer across TCP requests.
static uint16_t rbpUsbLength;
static const uint8_t* rbpUsbReply;
static bool rbpOnUsb() { return rbpSession == &rbpSerialSession; }
#else
static RbpSession* const rbpSession = &rbpSerialSession;
static const uint8_t* const rbpIn = rbpFrame + 6;
static uint16_t& rbpUsbLength = rbpSending;
static uint8_t*& rbpUsbReply = rbpOut;
static constexpr bool rbpOnUsb() { return true; }
#endif
#endif

#ifdef RBP_ENGINEERING
static bool rbpEngineeringLink() {
#ifdef RBP_SECURE_TCP
    // Only authenticated frames can enter slot zero. The optional Standard
    // TCP reader has a separate slot, even if the secure socket is idle.
    return rbpOnUsb() || rbpSession == &rbpSessions[0];
#else
    return rbpOnUsb();
#endif
}
#endif

static void rbpSetReplySize(uint16_t bytes) {
    rbpSending = bytes;
#ifdef RBP_USB_SERIAL
    if (rbpOnUsb()) {
        rbpSent = 0;
#ifdef RBP_USB_AND_TCP
        rbpUsbLength = bytes;
        rbpUsbReply = rbpOut;
#endif
    }
#endif
}

static void rbpEndSession() {
#ifdef RBP_BUTTON_LEASE
#ifdef RBP_SECURE_TCP
    if (rbpEngineeringLink()) plcCancelLinkButtons(!rbpOnUsb());
#else
    if (rbpOnUsb()) plcCancelButtons();
#endif
#endif
    rbpSession->active = false;
    rbpSession->cached = 0;
    rbpSetReplySize(0);
#if RBP_WATCH_GROUPS
    memset(rbpSession->counts, 0, sizeof(rbpSession->counts));
#endif
}

static void rbpCount(uint32_t& value) {
    if (value < UINT32_MAX) ++value;
}

static uint16_t rbpCrc(const uint8_t* bytes, uint16_t count) {
    uint16_t crc = 0xffff;
    while (count--) {
        crc ^= static_cast<uint16_t>(*bytes++) << 8;
        for (uint8_t i = 0; i < 8; ++i) {
            crc = (crc << 1) ^ ((crc & 0x8000) ? 0x1021 : 0);
        }
    }
    return crc;
}

// Read only definite, minimally encoded headers in the expected CBOR major type.
static bool rbpTake(uint8_t expected) {
    if (rbpCursor >= rbpSize || rbpIn[rbpCursor] != expected) return false;
    ++rbpCursor;
    return true;
}

static bool rbpHead(uint8_t major, uint32_t& value) {
    if (rbpCursor >= rbpSize || (rbpIn[rbpCursor] & 0xe0) != major) return false;
    uint8_t arg = rbpIn[rbpCursor++] & 31;
    if (arg < 24) {
        value = arg;
        return true;
    }
    if (arg > 26) return false;
    uint8_t width = 1 << (arg - 24);
    if (rbpCursor + width > rbpSize) return false;
    value = 0;
    for (uint8_t i = 0; i < width; ++i) value = (value << 8) | rbpIn[rbpCursor++];
    return value >= 24 && (width == 1 || value > UINT8_MAX) && (width != 4 || value > UINT16_MAX);
}

static bool rbpWord(uint16_t& value) {
    uint32_t n;
    if (!rbpHead(0, n) || n > UINT16_MAX) return false;
    value = static_cast<uint16_t>(n);
    return true;
}

static void rbpPut(uint8_t octet) {
    rbpOut[rbpUsed++] = octet;
}

static void rbpDword(uint32_t value) {
    rbpPut(value >> 24);
    rbpPut(value >> 16);
    rbpPut(value >> 8);
    rbpPut(value);
}

static void rbpNumber(uint32_t value) {
    if (value < 24) rbpPut(value);
    else if (value <= UINT8_MAX) {
        rbpPut(24);
        rbpPut(value);
    } else if (value <= UINT16_MAX) {
        rbpPut(25);
        rbpPut(value >> 8);
        rbpPut(value);
    } else {
        rbpPut(26);
        rbpDword(value);
    }
}

static void rbpOctets(const uint8_t* bytes) {
    rbpPut(0x48);
    for (uint8_t i = 0; i < 8; ++i) rbpPut(bytes[i]);
}

static void rbpStart(uint8_t* out, const uint8_t* sid, uint32_t tx, uint8_t result) {
    rbpOut = out;
    rbpUsed = 6;
    rbpPut(0x84);
    rbpOctets(sid);
    rbpNumber(tx);
    rbpPut(result);
}

static void rbpFinish() {
    rbpOut[0] = 0x52;
    rbpOut[1] = 0x42;
    rbpOut[2] = rbpOut[3] = 1;
    rbpOut[4] = (rbpUsed - 6) >> 8;
    rbpOut[5] = rbpUsed - 6;
    const uint16_t crc = rbpCrc(rbpOut, rbpUsed);
    rbpPut(crc >> 8);
    rbpPut(crc);
    if (rbpOut == rbpSession->cache) rbpSession->cached = rbpUsed;
    rbpSetReplySize(rbpUsed);
}

// Sequence and session errors never displace the cached transaction.
static void rbpRejectFrame(uint32_t tx, uint8_t result) {
    rbpStart(rbpSession->reject, rbpIn + 2, tx, result);
    rbpPut(0xf6);
    rbpFinish();
}

static void rbpFailure(uint8_t result, uint8_t detail) {
    rbpStart(rbpSession->cache, rbpSession->sid, rbpSession->lastTx, result);
    rbpPut(detail); // null or small item index
}

static void rbpMalformed() {
    rbpCount(rbpBadFrames);
    rbpFailure(2, 0xf6);
}

// Flash image: project and catalog IDs, then one 8-byte index row per slot
// [entry offset, slot by key, slot by folded path], then [type, length, key, path].
static uint16_t rbpDirectoryWord(uint32_t at) {
    return rbpDirectoryByte(at) | (static_cast<uint16_t>(rbpDirectoryByte(at + 1)) << 8);
}

static uint32_t rbpEntryAt(uint16_t slot) {
    const uint32_t at = 32 + UINT32_C(8) * slot;
    return rbpDirectoryWord(at) | (static_cast<uint32_t>(rbpDirectoryWord(at + 2)) << 16);
}

static void rbpIdentifier(uint32_t at) {
    rbpPut(0x50);
    for (uint8_t i = 0; i < 16; ++i) rbpPut(rbpDirectoryByte(at + i));
}

static bool rbpEntry(uint16_t slot) {
    const uint32_t at = rbpEntryAt(slot);
    const uint8_t length = rbpDirectoryByte(at + 1);
    const uint8_t slotBytes = slot < 24 ? 1 : slot <= UINT8_MAX ? 2 : 3;
    const uint16_t bytes = 20 + slotBytes + (length < 24 ? 1 : 2) + length;
    if (rbpUsed + bytes > rbpMaxReply + 6) return false;
    rbpPut(0x85);
    rbpNumber(slot);
    rbpIdentifier(at + 2);
    if (length < 24) rbpPut(0x60 + length);
    else {
        rbpPut(0x78);
        rbpPut(length);
    }
    for (uint8_t i = 0; i < length; ++i) rbpPut(rbpDirectoryByte(at + 18 + i));
    rbpPut(rbpDirectoryByte(at));
    rbpPut(1); // read only
    return true;
}

static void rbpBrowse() {
    uint16_t after, limit, slot = 0;
    if (!rbpTake(0x82)) return rbpMalformed();
    if (!rbpTake(0xf6)) {
        if (!rbpWord(after)) return rbpMalformed();
        slot = after < rbpSlots ? after + 1 : rbpSlots;
    }
    if (!rbpWord(limit) || !limit || rbpCursor != rbpSize) return rbpMalformed();
    rbpPut(0x82);
    const uint16_t page = rbpUsed;
    rbpPut(0xf4);
    rbpPut(0x80); // fewer than 24 entries can fit
    uint8_t count = 0;
    while (count < limit && slot < rbpSlots && rbpEntry(slot)) {
        ++slot;
        ++count;
    }
    if (slot < rbpSlots && !count) return rbpFailure(10, 0xf6);
    rbpOut[page] = slot < rbpSlots ? 0xf5 : 0xf4;
    rbpOut[page + 1] += count;
}

static uint8_t rbpFold(uint8_t c) {
    return c >= 'a' && c <= 'z' ? c - 32 : c;
}

static int rbpCompare(uint16_t slot, bool key, uint8_t length) {
    const uint32_t at = rbpEntryAt(slot);
    const uint8_t stored = key ? 16 : rbpDirectoryByte(at + 1);
    const uint32_t start = at + (key ? 2 : 18);
    for (uint8_t i = 0; i < stored && i < length; ++i) {
        const uint8_t a = rbpDirectoryByte(start + i), b = rbpIn[rbpCursor + i];
        const int diff = key ? a - b : rbpFold(a) - rbpFold(b);
        if (diff) return diff;
    }
    return stored - length;
}

static void rbpResolve() {
    if (!rbpTake(0x81)) return rbpMalformed();
    const bool key = rbpTake(0x50);
    uint32_t length = 16;
    if (!key && !rbpHead(0x60, length)) return rbpMalformed();
    if (!length || length != static_cast<uint32_t>(rbpSize - rbpCursor)) return rbpMalformed();
    if (!key) {
        for (uint8_t i = rbpCursor; i < rbpSize; ++i) if (rbpIn[i] > 127) return rbpMalformed();
    }
    uint16_t lo = 0, hi = rbpSlots;
    while (lo < hi) {
        const uint16_t mid = lo + (hi - lo) / 2;
        const uint16_t slot = rbpDirectoryWord((key ? 36 : 38) + UINT32_C(8) * mid);
        const int comparison = rbpCompare(slot, key, length);
        if (comparison < 0) lo = mid + 1;
        else if (comparison > 0) hi = mid;
        else {
            if (!rbpEntry(slot)) rbpFailure(10, 0xf6);
            return;
        }
    }
    rbpFailure(6, 0xf6);
}

static void rbpModeScan() {
    rbpPut(plcFaulted ? 2 : plcRunning ? 1 : 0);
    rbpNumber(plcScans);
}

// Store exact wire bits and collapse every nonfinite REAL to one Bad sentinel.
static constexpr uint32_t rbpBadReal = UINT32_C(0x7f800000);
static uint32_t rbpRawValue(const void* value, uint8_t type) {
    if (type == 0) return *static_cast<const bool*>(value);
    static_assert(sizeof(float) == 4, "RBP REAL requires binary32");
    uint32_t bits;
    memcpy(&bits, value, 4);
    return type == 2 && (bits & rbpBadReal) == rbpBadReal ? rbpBadReal : bits;
}

static uint32_t rbpValue(uint16_t slot, uint8_t type) {
    return rbpRawValue(pgm_read_ptr(&rbpValues[slot]), type);
}

static void rbpSample(uint8_t type, uint32_t bits) {
    if (type == 2 && bits == rbpBadReal) {
        rbpPut(1);
        rbpPut(0xf6);
        return;
    }
    rbpPut(0);
    if (type == 0) rbpPut(bits ? 0xf5 : 0xf4);
#ifdef RBP_UDINT
    else if (type == 8) rbpNumber(bits);
#endif
    else if (type == 1) {
        const bool negative = bits > INT32_MAX;
        const uint16_t start = rbpUsed;
        rbpNumber(negative ? ~bits : bits);
        if (negative) rbpOut[start] |= 0x20;
    } else {
        rbpPut(0xfa);
        rbpDword(bits);
    }
}

#ifdef RBP_ENGINEERING
// The build ID binds local slot numbers to one sketch. Authorization comes
// from the engineering link. The hash is public metadata.
static bool rbpEngineeringArgs(uint8_t count) {
    if (!rbpTake(0x80 + count) || !rbpTake(0x58) || !rbpTake(32) || rbpCursor + 32 > rbpSize) {
        rbpMalformed();
        return false;
    }
    for (uint8_t i = 0; i < 32; ++i) {
        if (rbpIn[rbpCursor++] != rbpBuildIdByte(i)) {
            rbpFailure(7, 0xf6);
            return false;
        }
    }
    return true;
}

static void rbpControlResult(uint8_t status) {
    if (status != rbpAccepted) {
        rbpFailure(status == rbpFaulted ? 13 : status == rbpInvalid ? 9 : 7, 0xf6);
        return;
    }
    rbpPut(0x82);
    rbpModeScan();
}

static void rbpWriteEngineering() {
    if (!rbpEngineeringArgs(6)) return;
    uint16_t slot, kind, operation, bit;
    uint32_t raw;
    if (!rbpWord(slot) || !rbpWord(kind) || !rbpWord(operation) ||
        !rbpHead(0, raw) || !rbpWord(bit) || rbpCursor != rbpSize || operation > 3) return rbpMalformed();
    if (plcFaulted) return rbpFailure(13, 0xf6);
    if (slot > rbpLastNativeSlot) return rbpFailure(6, 0xf6);
    uint8_t type;
    const void* source;
    if (slot < rbpSlots) type = rbpDirectoryByte(rbpEntryAt(slot));
    else if (!rbpEngineeringSource(slot, type, source)) return rbpFailure(7, 0xf6);
    if (type != kind || (operation == 1 && kind != 0) || (operation >= 2 && kind != 1 && kind != 8))
        return rbpFailure(8, 0xf6);
    if ((operation < 2 && bit) || bit >= 32 || ((operation == 1 || operation == 3) && raw) ||
        ((kind == 0 || operation == 2) && raw > 1) || (kind == 2 && (raw & rbpBadReal) == rbpBadReal))
        return rbpFailure(9, 0xf6);
    // Only generated setters for writable fixed scalar leaves can commit.
    // They enforce timer limits and mark ACC writes for the next scan.
    rbpControlResult(plcMonitorWriteValue(slot, operation, raw, static_cast<uint8_t>(bit)));
}

static void rbpSetMode() {
    if (!rbpEngineeringArgs(2)) return;
    uint16_t mode;
    if (!rbpWord(mode) || rbpCursor != rbpSize) return rbpMalformed();
    if (mode > 1) return rbpFailure(9, 0xf6);
    rbpControlResult(plcMonitorSetMode(static_cast<uint8_t>(mode)));
}

#ifdef RBP_PROJECT_ARCHIVE
// Recovery is read-only and works without a local copy of the project.
// The generated accessor selects near or far flash for each AVR build.
static void rbpReadProject() {
    uint32_t offset;
    if (!rbpTake(0x81) || !rbpHead(0, offset) || rbpCursor != rbpSize) return rbpMalformed();
    if (offset >= plcMonitorProjectBytes) return rbpFailure(9, 0xf6);
    const uint32_t remaining = plcMonitorProjectBytes - offset;
    const uint8_t count = remaining < rbpProjectChunk ? uint8_t(remaining) : rbpProjectChunk;
    rbpPut(0x83);
    rbpNumber(plcMonitorProjectBytes);
    rbpNumber(offset);
    if (count < 24) rbpPut(0x40 + count);
    else {
        rbpPut(0x58);
        rbpPut(count);
    }
    for (uint8_t i = 0; i < count; ++i) rbpPut(plcMonitorProjectByte(offset + i));
}
#endif

#ifdef RBP_BUTTON_LEASE
static void rbpButtonLease() {
    if (!rbpEngineeringArgs(4)) return;
    uint16_t slot;
    uint32_t lease;
    if (!rbpWord(slot)) return rbpMalformed();
    const bool held = rbpTake(0xf5);
    if ((!held && !rbpTake(0xf4)) || !rbpHead(0, lease) || rbpCursor != rbpSize) return rbpMalformed();
    if (!lease) return rbpFailure(9, 0xf6);
    if (held && (!plcRunning || plcFaulted)) return rbpFailure(13, 0xf6);
    if (slot > rbpLastNativeSlot) return rbpFailure(6, 0xf6);
#ifdef RBP_SECURE_TCP
    const uint8_t status = plcSetButtonLease(slot, held, (uint64_t(!rbpOnUsb()) << 32) | lease);
#else
    const uint8_t status = plcSetButtonLease(slot, held, lease);
#endif
    if (status == rbpInvalid) return rbpFailure(7, 0xf6); // Stale or competing hold.
    rbpControlResult(status);
}
#endif
#endif

static void rbpRead(bool engineering) {
#ifdef RBP_ENGINEERING
    if (engineering && !rbpEngineeringArgs(2)) return;
#endif
    uint32_t count;
    if (!rbpHead(0x80, count) || !count) return rbpMalformed();
    if (count > rbpMaxRead) return rbpFailure(10, 0xf6);
    uint16_t slots[rbpMaxRead];
    for (uint8_t i = 0; i < count; ++i) if (!rbpWord(slots[i])) return rbpMalformed();
    if (rbpCursor != rbpSize) return rbpMalformed();
    for (uint8_t i = 0; i < count; ++i) {
        if (!engineering && slots[i] >= rbpSlots) return rbpFailure(6, i);
        for (uint8_t j = 0; j < i; ++j) if (slots[i] == slots[j]) return rbpFailure(2, i);
    }
    rbpPut(0x83);
    rbpModeScan();
    rbpPut(0x80 + count);
    for (uint8_t i = 0; i < count; ++i) {
        rbpPut(0x82);
#ifdef RBP_ENGINEERING
        if (engineering) {
            uint8_t type;
            const void* source;
            if (!rbpEngineeringSource(slots[i], type, source)) return rbpFailure(6, i);
            if (source) rbpSample(type, rbpRawValue(source, type));
            else { // A valid watch with a currently invalid array index.
                rbpPut(1);
                rbpPut(0xf6);
            }
            continue;
        }
#endif
        const uint8_t type = rbpDirectoryByte(rbpEntryAt(slots[i]));
        rbpSample(type, rbpValue(slots[i], type));
    }
}

#if RBP_WATCH_GROUPS
// AVR double is binary32. Subnormals share the lowest normal exponent but
// don't have an implicit leading one.
static uint8_t rbpExponent(uint32_t bits) {
    const uint8_t exponent = bits >> 23;
    return exponent ? exponent : 1;
}

static uint32_t rbpSignificand(uint32_t bits) {
    return (bits >> 23) ? (bits & UINT32_C(0x7fffff)) | UINT32_C(0x800000) : bits;
}

// Compare x with a + b exactly from positive, finite binary32 bit patterns.
// Subtract the larger addend first. The remaining gap can only be closed
// if the smaller addend reaches it within its 24 bits of precision.
static int8_t rbpCompareSum(uint32_t x, uint32_t a, uint32_t b) {
    if (a < b) { const uint32_t t = a; a = b; b = t; }
    if (x <= a) return x == a && !b ? 0 : -1;
    const uint8_t above = rbpExponent(x) - rbpExponent(a);
    if (above > 1) return 1;
    const uint32_t gap = (rbpSignificand(x) << above) - rbpSignificand(a);
    const uint8_t below = rbpExponent(a) - rbpExponent(b);
    const uint32_t small = rbpSignificand(b);
    if (below >= 24 || gap > (small >> below)) return 1;
    return (gap << below) == small ? 0 : -1;
}

static bool rbpChanged(uint8_t type, uint32_t current, uint32_t reported, uint32_t deadband) {
    if (current == reported) return false;
    if (type != 2 || current == rbpBadReal || reported == rbpBadReal) return true;
    uint32_t a = current & UINT32_C(0x7fffffff), b = reported & UINT32_C(0x7fffffff);
    if (a < b) { const uint32_t t = a; a = b; b = t; }
    if (!deadband) return a != 0; // +0 and -0 are equal
    if (!b) return a >= deadband;
    if ((current ^ reported) >> 31) return rbpCompareSum(deadband, a, b) <= 0;
    if (a != deadband) return rbpCompareSum(a, deadband, b) >= 0;

    // Only when a equals the threshold can binary64 round a difference just
    // below it back up to it. Compare b to half the binary64 spacing below a
    // (one power smaller at exact powers of two). Ties round to a.
    const int16_t half = static_cast<int16_t>(a >> 23) - ((a & UINT32_C(0x7fffff)) ? 53 : 54);
    if (half > 0) return b <= (static_cast<uint32_t>(half) << 23);
    return half >= -22 && b <= (UINT32_C(1) << (22 + half)); // subnormal threshold
}

static void rbpWatch() {
    uint32_t group, count;
    if (!rbpTake(0x82) || !rbpHead(0, group) || !rbpHead(0x80, count)) return rbpMalformed();
    if (count > rbpPerGroup) return rbpFailure(10, 0xf6);

    // Validate into a bounded scratch list so even a malformed last item
    // leaves the previous selection and its reported values untouched.
    uint16_t slots[rbpPerGroup];
    uint32_t bands[rbpPerGroup];
    uint8_t error = 0, index = 0;
    for (uint8_t i = 0; i < count; ++i) {
        if (!rbpTake(0x82) || !rbpWord(slots[i])) return rbpMalformed();
        bands[i] = 0;
        const bool filtered = !rbpTake(0xf6);
        const bool wide = filtered && rbpTake(0xfb);
        if (filtered) {
            if (!wide && !rbpTake(0xfa)) return rbpMalformed();
            if (rbpCursor + (wide ? 8 : 4) > rbpSize) return rbpMalformed();
            if (wide) rbpCursor += 8;
            else for (uint8_t j = 0; j < 4; ++j) bands[i] = (bands[i] << 8) | rbpIn[rbpCursor++];
        }
        if (error) continue;
        index = i;
        if (slots[i] >= rbpSlots) error = 6;
        for (uint8_t j = 0; j < i; ++j) if (slots[i] == slots[j]) error = 2;
        if (error || !filtered) continue;
        if (wide || rbpDirectoryByte(rbpEntryAt(slots[i])) != 2) error = 8;
        else if (!bands[i] || bands[i] >= rbpBadReal) error = 9;
    }
    if (rbpCursor != rbpSize) return rbpMalformed();
    if (group >= rbpGroups) return rbpFailure(10, 0xf6);
    if (error) return rbpFailure(error, index);
    rbpPut(0x83);
    rbpModeScan();
    rbpPut(0x80 + count);
    rbpSession->counts[group] = count;
    for (uint8_t i = 0; i < count; ++i) {
        const uint8_t type = rbpDirectoryByte(rbpEntryAt(slots[i]));
        const uint32_t value = rbpValue(slots[i], type);
        rbpSession->watched[group][i] = { slots[i], value, bands[i] };
        rbpPut(0x82);
        rbpSample(type, value);
    }
}

static void rbpChanges() {
    uint32_t group;
    if (!rbpTake(0x81) || !rbpHead(0, group) || rbpCursor != rbpSize) return rbpMalformed();
    if (group >= rbpGroups) return rbpFailure(10, 0xf6);
    if (!rbpSession->counts[group]) return rbpFailure(12, 0xf6);
    rbpPut(0x83);
    rbpModeScan();
    const uint16_t header = rbpUsed;
    rbpPut(0x80);
    for (uint8_t i = 0; i < rbpSession->counts[group]; ++i) {
        auto& item = rbpSession->watched[group][i];
        const uint8_t type = rbpDirectoryByte(rbpEntryAt(item.slot));
        const uint32_t value = rbpValue(item.slot, type);
        if (!rbpChanged(type, value, item.reported, item.deadband)) continue;
        ++rbpOut[header];
        rbpPut(0x83);
        rbpPut(i);
        rbpSample(type, value);
        item.reported = value; // Cached retries bypass sampling and this update.
    }
}
#endif

static void rbpDispatch(uint16_t service) {
    switch (service) {
    case 2:
        if (!rbpTake(0x80) || rbpCursor != rbpSize) return rbpMalformed();
        rbpPut(0x84);
        rbpModeScan();
        rbpNumber(millis());
        rbpPut(plcFaulted ? 0 : 0xf6);
        break;
    case 3: rbpBrowse(); break;
    case 4: rbpResolve(); break;
    case 5: rbpRead(false); break;
#if RBP_WATCH_GROUPS
    case 7: rbpWatch(); break;
    case 8: rbpChanges(); break;
#endif
    case 9:
        if (!rbpTake(0x80) || rbpCursor != rbpSize) return rbpMalformed();
        rbpPut(0x89);
        rbpNumber(millis());
        rbpNumber(plcPeakScanUs);
        rbpNumber(plcMaxMonitorGapMs);
        rbpNumber(plcScanOverruns);
        rbpNumber(plcPartialFrameTimeouts);
        rbpNumber(rbpBadFrames);
        rbpNumber(rbpRequests);
        rbpNumber(rbpDuplicates);
        rbpPut(0); // no queued work or BUSY replies
        break;
#ifdef RBP_BUILD_ID
    case 10:
        if (!rbpTake(0x80) || rbpCursor != rbpSize) return rbpMalformed();
        rbpPut(0x81);
        rbpPut(0x58);
        rbpPut(32);
        for (uint8_t i = 0; i < 32; ++i) rbpPut(rbpBuildIdByte(i));
        break;
#endif
#ifdef RBP_ENGINEERING
    case 11:
    case 12:
    case 13:
#ifdef RBP_BUTTON_LEASE
    case 14:
#endif
#ifdef RBP_PROJECT_ARCHIVE
    case 15:
#endif
        // Transport ownership comes from the scan task, never from a
        // submitted session ID, service mask or matching public build ID.
        if (!rbpEngineeringLink()) return rbpFailure(1, 0xf6);
        if (service == 11) return rbpRead(true);
#ifdef RBP_PROJECT_ARCHIVE
        if (service == 15) return rbpReadProject();
#endif
        if (!rbpBootEpoch) return rbpFailure(1, 0xf6);
        if (service == 12) return rbpWriteEngineering();
#ifdef RBP_BUTTON_LEASE
        if (service == 14) return rbpButtonLease();
#endif
        return rbpSetMode();
#endif
    default: rbpFailure(1, 0xf6); break;
    }
}

static void rbpReplay() {
    rbpCount(rbpDuplicates);
    rbpSession->lastActivity = millis();
    rbpOut = rbpSession->cache;
    rbpSetReplySize(rbpSession->cached);
}

static bool rbpZero(const uint8_t* bytes) {
    for (uint8_t i = 0; i < 8; ++i) if (bytes[i]) return false;
    return true;
}

#ifdef RBP_NETWORK_CLIENTS
static bool rbpRandomSessionId(uint8_t* candidate) {
    // Bound work even if the platform RNG fails. Check the last ID of each
    // slot, including the one being replaced, before accepting a new ID.
    for (uint8_t attempt = 0; attempt < 4; ++attempt) {
        esp_fill_random(candidate, 8);
        if (rbpZero(candidate)) continue;
#ifdef RBP_USB_AND_TCP
        // Reserve this boot's entire USB ID prefix, including future sessions.
        // Zero is the prefix for USB read-only fallback after counter exhaustion.
        uint32_t prefix;
        memcpy(&prefix, candidate, sizeof prefix);
        if (!prefix || prefix == rbpBootEpoch) continue;
#endif
        bool collision = false;
        for (const auto& peer : rbpSessions) {
            if (!memcmp(peer.sid, candidate, 8)) collision = true;
        }
        if (!collision) return true;
    }
    return false;
}
#endif

static bool rbpIdentify() {
    if (rbpSize > 64 || !rbpTake(0x81) || !rbpTake(0x48) || rbpCursor + 8 != rbpSize) {
        rbpCount(rbpBadFrames);
        rbpRejectFrame(0, 2);
        return true;
    }
    const uint8_t* nonce = rbpIn + rbpCursor;
    if (rbpSession->active && !memcmp(rbpSession->nonce, nonce, 8)) {
        if (rbpSession->lastTx == 0) rbpReplay();
        return true; // a delayed handshake may not rewind the transaction stream
    }

    uint8_t candidate[8];
#ifdef RBP_ENGINEERING
    if (rbpOnUsb()) {
        // The epoch advances durably before the first session. Salt the counter
        // once per boot so identical USB boards need not issue identical tokens.
        static uint32_t salt;
        if (rbpGeneration == UINT32_MAX) rbpBootEpoch = 0;
        if (!rbpGeneration) memcpy(&salt, nonce, sizeof(salt));
        do {
            ++rbpGeneration;
            const uint32_t serial = rbpGeneration ^ salt;
            memcpy(candidate, &rbpBootEpoch, 4);
            memcpy(candidate + 4, &serial, 4);
        } while (rbpZero(candidate));
    }
#ifdef RBP_USB_AND_TCP
    else if (!rbpRandomSessionId(candidate)) return false;
#endif
#elif defined(RBP_NETWORK_CLIENTS)
    if (!rbpRandomSessionId(candidate)) return false;
#else
    // These boards have no persistent boot epoch. Rely on the client's fresh random nonce
    // for entropy, mix in the catalog and per-boot state, and never enable writes.
    const uint32_t tick = micros();
    do {
        ++rbpGeneration;
        for (uint8_t i = 0; i < 8; ++i) {
            const uint32_t mix = i < 4 ? rbpGeneration : tick;
            candidate[i] = nonce[i] ^ rbpDirectoryByte(16 + i) ^ (mix >> (8 * (i % 4)));
        }
    } while (rbpZero(candidate) || !memcmp(rbpSession->sid, candidate, 8));
#endif
    rbpEndSession();
    memcpy(rbpSession->nonce, nonce, 8);
    memcpy(rbpSession->sid, candidate, 8);
    rbpSession->active = true;
    rbpSession->lastTx = 0;
    rbpSession->lastActivity = millis();
    rbpCount(rbpRequests);

    rbpStart(rbpSession->cache, rbpSession->sid, 0, 0);
    rbpPut(0x86);
    rbpOctets(rbpSession->nonce);
#ifdef RBP_NETWORK_CLIENTS
    rbpPut(0x50);
    for (uint8_t i = 0; i < 16; ++i) rbpPut(rbpDeviceId[i]);
#else
    rbpPut(0xf6); // no persistent board identity
#endif
    rbpIdentifier(0);
    rbpIdentifier(16);
    uint16_t services = rbpGroups ? 0x1df : 0x11f;
#ifdef RBP_BUILD_ID
    services |= 0x200;
#endif
#ifdef RBP_ENGINEERING
    if (rbpEngineeringLink()) {
        services |= 0x400;
#ifdef RBP_PROJECT_ARCHIVE
        services |= 0x4000;
#endif
        if (rbpBootEpoch) {
            services |= 0x1800;
#ifdef RBP_BUTTON_LEASE
            services |= 0x2000;
#endif
        }
    }
#endif
    rbpNumber(services);
    rbpPut(0x89);
    rbpNumber(rbpMaxRequest);
    rbpNumber(rbpMaxReply);
    rbpNumber(rbpMaxRead);
    rbpPut(0); rbpPut(rbpGroups); rbpPut(rbpPerGroup);
#ifdef RBP_USB_AND_TCP
    rbpNumber(rbpOnUsb() ? rbpUsbPollMs : rbpPollMs);
#else
    rbpNumber(rbpPollMs);
#endif
    rbpNumber(rbpIdleMs);
#ifdef RBP_SECURE_TCP
    rbpPut(1); // One USB editor, one paired editor, one optional TCP reader.
#elif defined(RBP_USB_AND_TCP)
    rbpNumber(rbpOnUsb() ? 1 : RBP_NETWORK_CLIENTS);
#elif defined(RBP_NETWORK_CLIENTS)
    rbpNumber(RBP_NETWORK_CLIENTS);
#else
    rbpPut(1);
#endif
    rbpFinish();
    return true;
}

// A false return means the transport must discard (UART) or close (TCP).
static bool rbpProcess() {
    rbpCursor = 10;
    uint32_t tx;
    uint16_t service;
    const uint8_t* sid = rbpIn + 2;
    if (rbpSize < 12 || rbpIn[0] != 0x84 || rbpIn[1] != 0x48 ||
        !rbpHead(0, tx) || !rbpWord(service) ||
        (tx == 0) != (service == 1) || rbpZero(sid) != (service == 1)) {
        rbpCount(rbpBadFrames);
        return false;
    }
    if (service == 1) return rbpIdentify();
    if (!rbpSession->active || memcmp(sid, rbpSession->sid, 8)) {
        rbpRejectFrame(tx, 3);
    } else if (tx == rbpSession->lastTx) {
        if (rbpSize == rbpSession->lastSize && !memcmp(rbpIn, rbpSession->last, rbpSize)) {
            rbpReplay();
        } else {
            rbpEndSession();
            rbpRejectFrame(tx, 5);
        }
    } else if (tx != rbpSession->lastTx + 1) {
        rbpRejectFrame(tx, 4);
    } else {
        rbpSession->lastTx = tx;
        rbpSession->lastActivity = millis();
        rbpCount(rbpRequests);
        rbpSession->lastSize = rbpSize;
        memcpy(rbpSession->last, rbpIn, rbpSize);
        rbpStart(rbpSession->cache, rbpSession->sid, tx, 0);
        rbpDispatch(service);
        rbpFinish();
    }
    return true;
}

#ifdef RBP_NETWORK_CLIENTS
// Both entry points run synchronously between scans. The transport owns
// stream assembly, authentication, timeouts and connection generations.
// Reset on disconnect and before assigning a slot to another peer.
static void rbpNetworkReset(unsigned clientIndex) {
    if (clientIndex >= RBP_NETWORK_CLIENTS) return;
    rbpSession = &rbpSessions[clientIndex];
    rbpEndSession();
}

// Supply one complete frame and rbpMaxReply + 8 writable bytes.
// On false close the link. On true send replyBytes (zero for a late IDENTIFY).
static bool rbpNetworkProcess(unsigned clientIndex, const uint8_t* fullFrame, size_t frameBytes,
                              uint8_t* reply, size_t& replyBytes
#ifdef RBP_SECURE_TCP
                              , bool authenticated
#endif
                              ) {
    replyBytes = 0;
    if (clientIndex >= RBP_NETWORK_CLIENTS) return false;
#ifdef RBP_SECURE_TCP
    // Authentication comes from the socket owner after successful mutual TLS.
    // Never parse plaintext on the paired slot or accept public access by default.
    if ((clientIndex == 0) != authenticated) return false;
#ifndef RBP_PLAIN_READER
    if (clientIndex != 0) return false;
#endif
#endif
    rbpSession = &rbpSessions[clientIndex];
    if (rbpSession->active && millis() - rbpSession->lastActivity >= rbpIdleMs) rbpEndSession();
    if (!fullFrame || !reply || frameBytes < 9 || fullFrame[0] != 0x52 || fullFrame[1] != 0x42 ||
        fullFrame[2] != 1 || fullFrame[3] != 0 || fullFrame[4] != 0 ||
        fullFrame[5] > (rbpSession->active ? rbpMaxRequest : 64) || frameBytes != 8u + fullFrame[5] ||
        rbpCrc(fullFrame, frameBytes - 2) != ((fullFrame[frameBytes - 2] << 8) | fullFrame[frameBytes - 1])) {
        rbpCount(rbpBadFrames);
        rbpEndSession();
        return false;
    }
    rbpIn = fullFrame + 6;
    rbpSize = fullFrame[5];
    rbpSetReplySize(0);
    const bool valid = rbpProcess();
    rbpIn = nullptr;
    if (!valid) {
        rbpEndSession();
        return false;
    }
    if (rbpSending) memcpy(reply, rbpOut, rbpSending);
    replyBytes = rbpSending;
    return true;
}
#endif

#ifdef RBP_USB_SERIAL
static void rbpFlush() {
    const int available = Serial.availableForWrite();
    if (available <= 0) return;
    // Some Nano USB bridges drop individual bytes in continuous 115200-baud
    // replies. Space writes on Lite and return to the scan loop between bytes.
    if (rbpTxSpacingUs) {
        static uint32_t lastByteUs;
        const uint32_t now = micros();
        if (rbpSent && now - lastByteUs < rbpTxSpacingUs) return;
        lastByteUs = now;
        rbpSent += Serial.write(rbpUsbReply + rbpSent, 1);
        return;
    }
    uint16_t n = rbpUsbLength - rbpSent;
    if (n > 24) n = 24;
    if (n > available) n = available;
    rbpSent += Serial.write(rbpUsbReply + rbpSent, n);
}

static bool rbpPrepareUsb(uint32_t now) {
#ifdef RBP_USB_AND_TCP
    rbpSession = &rbpSerialSession;
    rbpIn = rbpFrame + 6;
#endif
    if (rbpSession->active && now - rbpSession->lastActivity >= rbpIdleMs) {
        rbpEndSession();
    }
    if (rbpSent < rbpUsbLength) {
        rbpFlush();
        return false;
    }
    if (rbpReceived && now - rbpLastByte >= 250) {
        rbpReceived = 0;
        rbpCount(plcPartialFrameTimeouts);
    }
    return true;
}

// The USB frame owns its length until complete. TCP can use all parser
// scratch between two USB bytes, including just after the sixth header byte.
static bool rbpReceiveByte(uint8_t octet, uint32_t now) {
    rbpLastByte = now;
    if (!rbpReceived && octet != 0x52) return false;
    if (rbpReceived == 1 && octet != 0x42) {
        rbpReceived = octet == 0x52 ? 1 : 0;
        return false;
    }
    rbpFrame[rbpReceived++] = octet;
    if (rbpReceived == 6) {
        if (rbpFrame[2] != 1 || rbpFrame[3] != 0 || rbpFrame[4] != 0 ||
            !rbpFrame[5] || rbpFrame[5] > (rbpSession->active ? rbpMaxRequest : 64)) {
            rbpCount(rbpBadFrames);
            // Preserve any new magic sequence within the rejected header.
            uint8_t at = 2;
            while (at < 6 && (rbpFrame[at] != 0x52 || (at < 5 && rbpFrame[at+1] != 0x42))) ++at;
            rbpReceived = 6 - at;
            if (rbpReceived) memmove(rbpFrame, rbpFrame + at, rbpReceived);
        }
    } else if (rbpReceived >= 8 && rbpReceived == 8 + rbpFrame[5]) {
        rbpReceived = 0;
        rbpSize = rbpFrame[5];
        const uint16_t crc = rbpCrc(rbpFrame, 6 + rbpSize);
        if (rbpIn[rbpSize] != (crc >> 8) || rbpIn[rbpSize + 1] != (crc & 0xff)) {
            rbpCount(rbpBadFrames);
            return false;
        }
        rbpProcess();
        if (rbpSent < rbpUsbLength) rbpFlush();
        return true;
    }
    return false;
}

#ifndef RBP_USB_AND_TCP
static void plcMonitorPoll() {
    const uint32_t now = millis();
    if (!rbpPrepareUsb(now)) return;
    for (uint8_t budget = 0; budget < 32; ++budget) {
        const int incoming = Serial.read();
        if (incoming < 0 || rbpReceiveByte(incoming, now)) return;
    }
}
#endif
#endif
