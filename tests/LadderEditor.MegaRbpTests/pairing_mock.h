#pragma once
#include <atomic>
#define RBP_HOST_PAIRING 1

// Mock the ESP32 platform boundary, not the production frame decoder. This
// deterministic digest exercises the integrity gate. The .NET tests check
// actual certificate generation and SHA-256 against the crypto provider.
static inline int mbedtls_sha256(const uint8_t* input, size_t count, uint8_t* output, int) {
    memset(output, 0, 32);
    for (size_t i = 0; i != count; ++i) output[i % 32] ^= input[i];
    return 0;
}
static inline void mbedtls_platform_zeroize(void* p, size_t n) { memset(p, 0, n); }

struct Preferences {
    static std::vector<uint8_t>& record() {
        static std::vector<uint8_t> value;
        return value;
    }
    bool begin(const char* name, bool) { return !strcmp(name, "plc_rbp_tls"); }
    size_t getBytesLength(const char* key) { return strcmp(key, "trust") ? 0 : record().size(); }
    size_t getBytes(const char* key, void* dst, size_t size) {
        if (getBytesLength(key) != size) return 0;
        memcpy(dst, record().data(), size);
        return size;
    }
    size_t putBytes(const char* key, const void* src, size_t size) {
        if (strcmp(key, "trust") || rejectWrite) return 0;
        const uint8_t* bytes = static_cast<const uint8_t*>(src);
        record().assign(bytes, bytes+size);
        return size;
    }
};
