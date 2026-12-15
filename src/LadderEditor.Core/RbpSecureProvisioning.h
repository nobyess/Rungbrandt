#ifdef ARDUINO_ARCH_ESP32
#include <mbedtls/sha256.h>
#include <mbedtls/platform_util.h>
#endif

#if defined(ARDUINO_ARCH_ESP32) || defined(RBP_HOST_PAIRING)

// Only the USB provisioning worker can change trust. The socket task
// snapshots this record on each generation change, never on the scan task.
struct PlcRbpPairing {
    uint32_t utc;
    uint16_t plainPort, caLen, certLen, keyLen;
    uint8_t ca[600], cert[600], key[256], pins[2][32];
};
static std::atomic<uint32_t> plcRbpPairingGeneration{0};

struct PlcRbpPairPacket {
    char build[64];
    uint8_t bytes[13 + 600 + 600 + 256 + 32 + 32];
    static uint16_t word(const uint8_t* p) {
        return uint16_t(p[0]) | (uint16_t(p[1]) << 8);
    }
    bool valid(size_t count) const {
        uint8_t hash[32];
        if (count < 33 || count > sizeof bytes ||
            mbedtls_sha256(bytes, count - 32, hash, 0) ||
            memcmp(hash, bytes + count - 32, sizeof hash)) return false;
        if (!bytes[0]) return count == 33;
        if (bytes[0] != 1 || count < 13 + 64) return false;
        const uint16_t ca = word(bytes+7), cert = word(bytes+9), key = word(bytes+11);
        if (!ca || ca > 600 || !cert || cert > 600 || !key || key > 256 ||
            count != size_t(13 + ca + cert + key + 64)) return false;
#ifdef RBP_PLAIN_READER
        return word(bytes+5) != 0;
#else
        return word(bytes+5) == 0;
#endif
    }
    bool save(size_t count) {
        if (!valid(count)) return false;
        Preferences prefs;
        if (!prefs.begin("plc_rbp_tls", false)) return false;
        memcpy(build, plcMonitorBuildId, sizeof build);
        const size_t length = sizeof build + count;
        // A persisted tombstone makes an explicit revocation survive a reboot.
        if (prefs.putBytes("trust", this, length) != length) return false;
        plcRbpPairingGeneration.fetch_add(1);
        return true;
    }
    bool load(PlcRbpPairing& result) {
        Preferences prefs;
        if (!prefs.begin("plc_rbp_tls", true)) return false;
        const size_t length = prefs.getBytesLength("trust");
        if (length <= sizeof build || length > sizeof *this ||
            prefs.getBytes("trust", this, length) != length ||
            memcmp(build, plcMonitorBuildId, sizeof build) ||
            !valid(length - sizeof build) || !bytes[0]) return false;
        result.utc = word(bytes+1) | (uint32_t(word(bytes+3)) << 16);
        result.plainPort = word(bytes+5);
        result.caLen = word(bytes+7);
        result.certLen = word(bytes+9);
        result.keyLen = word(bytes+11);
        const uint8_t* p = bytes+13;
        memcpy(result.ca, p, result.caLen);
        p += result.caLen;
        memcpy(result.cert, p, result.certLen);
        p += result.certLen;
        memcpy(result.key, p, result.keyLen);
        p += result.keyLen;
        memcpy(result.pins[0], p, 32);
        memcpy(result.pins[1], p, 32); // One paired editor per target.
        return result.utc >= 1735689600;
    }
};
// Explicit prototype keeps the Arduino preprocessor from moving it above the type.
static bool plcRbpLoadPairing(PlcRbpPairing& result);
static bool plcRbpLoadPairing(PlcRbpPairing& result) {
    PlcRbpPairPacket packet{};
    const bool ok = packet.load(result);
    mbedtls_platform_zeroize(&packet, sizeof packet);
    return ok;
}

// LN v2 carries a bounded chunk, acknowledged after the worker consumes it.
// Losing a chunk leaves the last complete NVS record in force.
struct PlcRbpPairUpload {
    PlcRbpPairPacket packet{};
    uint16_t received = 0, length = 0;
    uint32_t updated = 0;
    void clear() {
        mbedtls_platform_zeroize(&packet, sizeof packet);
        received = length = 0;
    }
    void expire() {
        if (received && millis() - updated >= 8000) clear();
    }
    bool append(const uint8_t* data, uint8_t n) {
        expire();
        if (n < 8 || n > 117 || rbpCrc(data, n-2) != packet.word(data+n-2)) {
            clear();
            return false;
        }
        const uint16_t total = packet.word(data+1), offset = packet.word(data+3);
        if (!offset) {
            clear();
            length = total;
        }
        if (offset != received || total != length || total > sizeof packet.bytes ||
            total < 33 || received + n - 7 > total) {
            clear();
            return false;
        }
        memcpy(packet.bytes + received, data+5, n-7);
        received += n-7;
        updated = millis();
        if (received != length) return true;
        const bool ok = packet.save(length);
        clear();
        return ok;
    }
};
static PlcRbpPairUpload plcPairUpload;
#endif
