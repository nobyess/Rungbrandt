#ifdef ARDUINO_ARCH_ESP32
// The Wi-Fi and socket tasks never touch ladder memory. They exchange
// complete frames with the scan task. A TLS slot never accepts raw frames.
#include <atomic>
#include <errno.h>
#include <fcntl.h>
#include <lwip/sockets.h>
#include <mbedtls/sha256.h>
#if defined(RBP_SECURE_TCP) && (!defined(RBP_STANDARD_TCP) || !defined(RBP_USB_AND_TCP) || RBP_NETWORK_CLIENTS != 2)
#error Secure TCP requires USB provisioning and two distinct network slots.
#endif
#if !defined(RBP_STANDARD_TCP) || defined(RBP_SECURE_TCP)
#define RBP_HAS_TLS 1
#include <esp_timer.h>
#include <mbedtls/ssl.h>
#include <mbedtls/oid.h>
#include <mbedtls/platform_util.h>
#endif

struct RbpBench {
    enum Stage { Reset, Idle, Request, Response, Reject };
    enum Fault { None, Header, Partial };
    struct Slot {
        std::atomic<Stage> stage{Reset};
        std::atomic<bool> busy{false};
        RbpBench* owner = nullptr;
        uint32_t generation = 0;
        uint8_t input[rbpMaxRequest + 8], output[rbpMaxReply + 8];
        size_t received = 0, length = 0, sent = 0;
        int fd = -1;
        uint32_t progress = 0;
#ifdef RBP_HAS_TLS
        bool usesTls() const {
#ifdef RBP_SECURE_TCP
            return this == &owner->slots[0];
#else
            return true; // Both slots on the dedicated TLS bench.
#endif
        }
        std::atomic<uint32_t> lowStack{16384};
        mbedtls_ssl_context tls{};
        // This core has no mbedTLS threading layer. Each task owns its
        // certificate chain, private key and config as well as the socket.
        mbedtls_x509_crt authority{}, server{};
        mbedtls_pk_context key{};
        mbedtls_ssl_config config{};
        bool authenticated = false;
#endif
        Fault fault = None;
    } slots[RBP_NETWORK_CLIENTS];

    // Only the scan task invokes the protocol engine. Atomic ownership transfers
    // the fixed buffers. A disconnect cancels publication until Reset is acknowledged.
    void poll() {
#ifdef RBP_STANDARD_TCP
        plcPollSetupUsb();
        const uint32_t binding = plcWifiBinding.load();
        const uint32_t address = uint16_t(binding) ? plcWifiAddress.load() : 0;
        const bool ready = address && readyAddress.load() == address && readyBinding.load() == binding &&
                           readyLink.load() == plcWifiLinkGeneration.load() && pairingCurrent();
        plcPollUsbNetworkStatus(address, binding, ready);
#endif
        static unsigned next;
        for (unsigned n = 0; n < RBP_NETWORK_CLIENTS; ++n) {
            const unsigned index = next;
            next = (next + 1) % RBP_NETWORK_CLIENTS;
            auto& slot = slots[index];
            Stage stage = slot.stage.load();
            if (stage == Reset) {
                if (slot.fault == Header) rbpCount(rbpBadFrames);
                if (slot.fault == Partial) rbpCount(plcPartialFrameTimeouts);
                rbpNetworkReset(index);
                slot.stage.store(Idle);
            } else if (stage == Request) {
#ifdef RBP_SECURE_TCP
                // The TLS worker publishes authenticated only after verifying
                // both the chain and the client pin. Never infer it from a port.
                const bool authenticated = index == 0 && slot.authenticated;
                const bool ok = active(slot.generation) && (index != 0 || authenticated) &&
                    rbpNetworkProcess(index, slot.input, slot.received, slot.output, slot.length, authenticated);
#else
                const bool ok = rbpNetworkProcess(index, slot.input, slot.received, slot.output, slot.length);
#endif
                slot.stage.compare_exchange_strong(stage, ok ? Response : Reject);
                return;
            }
        }
    }

    uint16_t port = 0;
    std::atomic<uint32_t> linkGeneration{0};
#ifdef RBP_STANDARD_TCP
    std::atomic<uint32_t> readyAddress{0}, readyBinding{0}, readyLink{0};
    uint32_t subnetMask = 0;
    bool pairingCurrent() const {
#ifdef RBP_SECURE_TCP
        const uint32_t epoch = readyPairing.load();
        return epoch && epoch == plcRbpPairingGeneration.load();
#else
        return true;
#endif
    }
#endif
#ifdef RBP_HAS_TLS
    static constexpr uint32_t taskStack = 16384;
    uint32_t startUtc = 0;
#ifdef RBP_SECURE_TCP
    std::atomic<uint32_t> readyPairing{0};
    uint32_t loadedPairing = 0, missingPairing = 0;
    uint16_t plainPort = 0;
#else
    std::atomic<uint32_t> frames{0};
#endif
    int64_t startUs = 0;
    uint8_t pins[2][32]{};
    int64_t validThrough = 0;

    // Some Arduino builds omit MBEDTLS_HAVE_TIME_DATE. Check the entire
    // chain against the USB host clock advanced by the monotonic ESP timer.
    // After power loss, persisted pairing time is only a lower bound. It
    // cannot measure powered-off time. Clients must check their own clocks.
    int64_t utc() const { return startUtc + (esp_timer_get_time() - startUs) / 1000000; }
    static int64_t stamp(const mbedtls_x509_time& t) {
        return ((((int64_t(t.year) * 100 + t.mon) * 100 + t.day) * 100 + t.hour) * 100 + t.min) * 100 + t.sec;
    }
    int64_t clockStamp() const {
        const time_t now = utc();
        struct tm t{};
        if (!gmtime_r(&now, &t)) return INT64_MAX;
        return stamp({t.tm_year + 1900, t.tm_mon + 1, t.tm_mday, t.tm_hour, t.tm_min, t.tm_sec});
    }
    bool current(const mbedtls_x509_crt& cert) const {
        const int64_t value = clockStamp();
        return stamp(cert.valid_from) <= value && value <= stamp(cert.valid_to);
    }
    static bool hasRole(const mbedtls_x509_crt& cert, const char* oid, size_t n) {
        for (auto* usage = &cert.ext_key_usage; usage; usage = usage->next)
            if (usage->buf.len == n && !memcmp(usage->buf.p, oid, n)) return true;
        return false;
    }
    bool authorized(const mbedtls_x509_crt& cert) const {
        uint8_t digest[32];
        return hasRole(cert, MBEDTLS_OID_CLIENT_AUTH, MBEDTLS_OID_SIZE(MBEDTLS_OID_CLIENT_AUTH)) &&
               !mbedtls_sha256(cert.raw.p, cert.raw.len, digest, 0) &&
               (!memcmp(digest, pins[0], sizeof digest) || !memcmp(digest, pins[1], sizeof digest));
    }
    static int verify(void* context, mbedtls_x509_crt* cert, int depth, uint32_t* flags) {
        auto& self = *static_cast<RbpBench*>(context);
        if (!self.current(*cert)) *flags |= MBEDTLS_X509_BADCERT_OTHER;
        if (depth == 0 && !self.authorized(*cert)) {
#ifndef RBP_SECURE_TCP
            Serial.println("RBP BENCH REJECT PIN");
#endif
            *flags |= MBEDTLS_X509_BADCERT_OTHER;
        }
        return 0; // Never clear the library's chain or signature errors.
    }
    static int randomBytes(void*, unsigned char* data, size_t n) {
        esp_fill_random(data, n);
        return 0;
    }
    static bool failed(const char* step, int code = 0) {
#ifndef RBP_SECURE_TCP
        Serial.printf("RBP BENCH ERROR SETUP %s %d\n", step, code);
#endif
        return false;
    }
    bool configure(Slot& slot, const uint8_t* ca, size_t caLen, const uint8_t* leaf, size_t leafLen,
                   const uint8_t* secret, size_t secretLen) {
        auto& authority = slot.authority;
        auto& server = slot.server;
        auto& key = slot.key;
        auto& config = slot.config;
        mbedtls_x509_crt_init(&authority);
        mbedtls_x509_crt_init(&server);
        mbedtls_pk_init(&key);
        mbedtls_ssl_config_init(&config);
        uint32_t flags = 0;
        if (int rc = mbedtls_x509_crt_parse_der(&authority, ca, caLen)) return failed("CA", rc);
        if (int rc = mbedtls_x509_crt_parse_der(&server, leaf, leafLen)) return failed("CERT", rc);
        if (!current(authority) || !current(server)) return failed("CLOCK");
        validThrough = std::min(stamp(authority.valid_to), stamp(server.valid_to));
        if (!hasRole(server, MBEDTLS_OID_SERVER_AUTH, MBEDTLS_OID_SIZE(MBEDTLS_OID_SERVER_AUTH))) return failed("ROLE");
        if (mbedtls_x509_crt_verify(&server, &authority, nullptr, nullptr, &flags, nullptr, nullptr))
            return failed("CHAIN", flags);
        if (int rc = mbedtls_pk_parse_key(&key, secret, secretLen, nullptr, 0, randomBytes, nullptr)) return failed("KEY", rc);
        if (int rc = mbedtls_pk_check_pair(&server.pk, &key, randomBytes, nullptr)) return failed("PAIR", rc);
        if (int rc = mbedtls_ssl_config_defaults(&config, MBEDTLS_SSL_IS_SERVER, MBEDTLS_SSL_TRANSPORT_STREAM,
                                                 MBEDTLS_SSL_PRESET_DEFAULT)) return failed("TLS", rc);
        static const int suites[] = { MBEDTLS_TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256, 0 };
        mbedtls_ssl_conf_min_tls_version(&config, MBEDTLS_SSL_VERSION_TLS1_2);
        mbedtls_ssl_conf_max_tls_version(&config, MBEDTLS_SSL_VERSION_TLS1_2);
        mbedtls_ssl_conf_ciphersuites(&config, suites);
        mbedtls_ssl_conf_authmode(&config, MBEDTLS_SSL_VERIFY_REQUIRED);
        mbedtls_ssl_conf_rng(&config, randomBytes, nullptr);
        mbedtls_ssl_conf_ca_chain(&config, &authority, nullptr);
        mbedtls_ssl_conf_verify(&config, verify, this);
        if (int rc = mbedtls_ssl_conf_own_cert(&config, &server, &key)) return failed("IDENTITY", rc);
        return true;
    }

    static void releaseConfig(Slot& slot) {
        mbedtls_ssl_config_free(&slot.config);
        mbedtls_pk_free(&slot.key);
        mbedtls_x509_crt_free(&slot.server);
        mbedtls_x509_crt_free(&slot.authority);
    }

#ifdef RBP_SECURE_TCP
    // Only the listener task changes trust. An old worker must relinquish the
    // slot before the listener frees its certificate chain or changes the pins.
    void retirePairing(uint32_t epoch) {
        auto& secure = slots[0];
        if (loadedPairing && loadedPairing != epoch && !secure.busy.load()) {
            releaseConfig(secure);
            loadedPairing = 0;
            memset(pins, 0, sizeof pins);
        }
    }
    bool loadPairing(uint32_t epoch) {
        if (!epoch || epoch == missingPairing) return false;
        if (loadedPairing)
            return loadedPairing == epoch && plainPort != port && clockStamp() <= validThrough;
        auto& secure = slots[0];
        PlcRbpPairing pair{};
        // Missing, revoked or foreign records keep both ports closed until
        // a new USB pairing. Avoid reopening NVS on every listener retry.
        const bool found = plcRbpLoadPairing(pair);
        if (!found) missingPairing = epoch;
        bool ok = found && epoch == plcRbpPairingGeneration.load() &&
                  pair.utc && pair.caLen && pair.caLen <= sizeof pair.ca &&
                  pair.certLen && pair.certLen <= sizeof pair.cert &&
                  pair.keyLen && pair.keyLen <= sizeof pair.key;
#ifdef RBP_PLAIN_READER
        ok = ok && pair.plainPort && pair.plainPort != port;
#else
        ok = ok && !pair.plainPort;
#endif
        if (ok) {
            startUtc = pair.utc;
            startUs = epoch == 1 ? 0 : esp_timer_get_time();
            plainPort = pair.plainPort;
            static_assert(sizeof pins == sizeof pair.pins, "Unexpected RBP pin count");
            memcpy(pins, pair.pins, sizeof pins);
            ok = configure(secure, pair.ca, pair.caLen, pair.cert, pair.certLen, pair.key, pair.keyLen) &&
                 epoch == plcRbpPairingGeneration.load();
            if (ok) loadedPairing = epoch;
            else releaseConfig(secure);
        }
        mbedtls_platform_zeroize(&pair, sizeof pair);
        return ok;
    }
#else
    struct Packet {
        uint8_t data[1700];
        size_t length = 0, pos = 0;
        bool receive() {
            uint8_t header[6];
            Serial.setTimeout(2000);
            for (;;) {
                Serial.println("RBP BENCH READY");
                const uint32_t started = millis();
                while (!Serial.available() && millis() - started < 2000) delay(10);
                if (Serial.available()) break;
            }
            if (Serial.readBytes(header, sizeof header) != sizeof header || memcmp(header, "RBN1", 4)) return false;
            length = (header[4] << 8) | header[5];
            return length >= 6 && length <= sizeof data && Serial.readBytes(data, length) == length;
        }
        const uint8_t* field(size_t& count, size_t limit) {
            if (length - pos < 2) return nullptr;
            count = (data[pos] << 8) | data[pos+1];
            pos += 2;
            if (!count || count > limit || count > length - pos) return nullptr;
            pos += count;
            return data + pos - count;
        }
        ~Packet() { mbedtls_platform_zeroize(data, sizeof data); }
    };

    bool provision() {
        Packet packet;
        if (!packet.receive()) return failed("USB");
        startUs = esp_timer_get_time();
        for (int i = 0; i < 4; ++i) startUtc = (startUtc << 8) | packet.data[i];
        port = (packet.data[4] << 8) | packet.data[5];
        packet.pos = 6;
        size_t sn, pn, caLen, leafLen, secretLen;
        auto* ssid = packet.field(sn, 32);
        auto* password = packet.field(pn, 63);
        auto* ca = packet.field(caLen, 600);
        auto* leaf = packet.field(leafLen, 600);
        auto* secret = packet.field(secretLen, 256);
        if (!ssid || !password || pn < 8 || memchr(ssid, 0, sn) || memchr(password, 0, pn) ||
            !ca || !leaf || !secret || packet.length - packet.pos != sizeof pins) return failed("PACKET");
        memcpy(pins, packet.data + packet.pos, sizeof pins);
        WiFi.persistent(false);
        if (!WiFi.mode(WIFI_STA)) return failed("RADIO");
        for (auto& slot : slots)
            if (!configure(slot, ca, caLen, leaf, leafLen, secret, secretLen)) return false;
        if (!port) {
            Serial.println("RBP BENCH PREFLIGHT OK");
            return false; // A port of zero checks setup without joining a network.
        }
        char name[33]{}, pass[64]{};
        memcpy(name, ssid, sn);
        memcpy(pass, password, pn);
        // This USB-powered bench favors consistent polling latency over modem sleep.
        WiFi.setSleep(false);
        WiFi.setMinSecurity(WIFI_AUTH_WPA2_PSK);
        WiFi.setAutoReconnect(true);
        WiFi.onEvent([this](arduino_event_id_t, arduino_event_info_t) { ++linkGeneration; },
                     ARDUINO_EVENT_WIFI_STA_DISCONNECTED);
        Serial.println("RBP BENCH JOINING");
        WiFi.begin(name, pass);
        mbedtls_platform_zeroize(pass, sizeof pass);
        return true;
    }
#endif

    static int sendBytes(void* socket, const unsigned char* data, size_t n) {
        const int result = lwip_send(*static_cast<int*>(socket), data, n, MSG_DONTWAIT);
        if (result >= 0) return result;
        return errno == EWOULDBLOCK || errno == EAGAIN ? MBEDTLS_ERR_SSL_WANT_WRITE : MBEDTLS_ERR_SSL_INTERNAL_ERROR;
    }
    static int readBytes(void* socket, unsigned char* data, size_t n) {
        const int result = lwip_recv(*static_cast<int*>(socket), data, n, MSG_DONTWAIT);
        if (result >= 0) return result;
        return errno == EWOULDBLOCK || errno == EAGAIN ? MBEDTLS_ERR_SSL_WANT_READ : MBEDTLS_ERR_SSL_INTERNAL_ERROR;
    }
    static bool tlsWaiting(int result) {
        return result == MBEDTLS_ERR_SSL_WANT_READ || result == MBEDTLS_ERR_SSL_WANT_WRITE;
    }
#else
    static constexpr uint32_t taskStack = 6144;
#endif

    static int writeFragment(Slot& slot) {
        const auto* bytes = slot.output + slot.sent;
        const size_t size = slot.length - slot.sent;
#ifdef RBP_HAS_TLS
        if (slot.usesTls()) return mbedtls_ssl_write(&slot.tls, bytes, size);
#endif
        return lwip_send(slot.fd, bytes, size, MSG_DONTWAIT);
    }
    static int readFragment(Slot& slot, size_t size) {
        auto* bytes = slot.input + slot.received;
#ifdef RBP_HAS_TLS
        if (slot.usesTls()) return mbedtls_ssl_read(&slot.tls, bytes, size);
#endif
        return lwip_recv(slot.fd, bytes, size, MSG_DONTWAIT);
    }
    static bool waiting(Slot& slot, int result) {
#ifdef RBP_HAS_TLS
        if (slot.usesTls()) return tlsWaiting(result);
#endif
        return result < 0 && (errno == EWOULDBLOCK || errno == EAGAIN || errno == EINTR);
    }
    static void drop(Slot& slot) {
        if (slot.fd < 0) return;
        slot.stage.store(Reset);
#ifdef RBP_HAS_TLS
        if (slot.usesTls()) mbedtls_ssl_free(&slot.tls);
#endif
        lwip_close(slot.fd);
        slot.fd = -1;
        slot.busy.store(false);
    }
    bool active(uint32_t generation) const {
#ifdef RBP_STANDARD_TCP
        if (!pairingCurrent() || readyBinding.load() != plcWifiBinding.load() || readyAddress.load() != plcWifiAddress.load() ||
            readyLink.load() != plcWifiLinkGeneration.load()) return false;
#endif
        return generation == linkGeneration.load();
    }
    static void clientTask(void* arg) {
        auto& slot = *static_cast<Slot*>(arg);
        auto& owner = *slot.owner;
#ifdef RBP_HAS_TLS
        if (!slot.usesTls() || !mbedtls_ssl_setup(&slot.tls, &slot.config)) {
            if (slot.usesTls()) mbedtls_ssl_set_bio(&slot.tls, &slot.fd, sendBytes, readBytes, nullptr);
#endif
            while (owner.active(slot.generation) && owner.service(slot))
                delay(2);
#ifdef RBP_HAS_TLS
        }
#endif
#ifndef RBP_STANDARD_TCP
        slot.lowStack.store(std::min(slot.lowStack.load(), uint32_t(uxTaskGetStackHighWaterMark(nullptr))));
#endif
        drop(slot);
        vTaskDelete(nullptr);
    }
    void acceptOne(int listener, uint32_t generation, bool plainReader = false) {
#ifdef RBP_STANDARD_TCP
        sockaddr_in peer{};
        socklen_t size = sizeof peer;
        const int fd = lwip_accept(listener, reinterpret_cast<sockaddr*>(&peer), &size);
        if (fd < 0) return;
        // Bind only to the station interface and reject routed peers. The
        // optional plain reader has no client authentication.
        if (size != sizeof peer || peer.sin_family != AF_INET ||
            !plcRbpLanPeer(ntohl(peer.sin_addr.s_addr), ntohl(readyAddress.load()), ntohl(subnetMask))) {
            lwip_close(fd);
            return;
        }
#else
        const int fd = lwip_accept(listener, nullptr, nullptr);
        if (fd < 0) return;
#endif
        for (auto& slot : slots) {
#ifdef RBP_SECURE_TCP
            // Slot zero is exclusively for TLS. A busy TLS slot must never
            // cause this connection to be processed by the plaintext worker.
            if (plainReader != (&slot != &slots[0])) continue;
#endif
            if (slot.busy.load() || slot.stage.load() != Idle) continue;
            slot.busy.store(true);
            slot.generation = generation;
            slot.owner = this;
            slot.fd = fd;
            slot.received = slot.sent = 0;
            slot.progress = millis();
            slot.fault = None;
            int one = 1;
            lwip_setsockopt(fd, IPPROTO_TCP, TCP_NODELAY, &one, sizeof one);
            const timeval timeout{0, 250000};
            lwip_setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, sizeof timeout);
            uint32_t stack = taskStack;
#ifdef RBP_HAS_TLS
            slot.authenticated = false;
            if (slot.usesTls()) mbedtls_ssl_init(&slot.tls);
            else stack = 6144;
#endif
            if (lwip_fcntl(fd, F_SETFL, O_NONBLOCK) ||
                xTaskCreatePinnedToCore(clientTask, "rbp-peer", stack, &slot, 1, nullptr, 0) != pdPASS)
                drop(slot);
            return;
        }
        lwip_close(fd);
    }

    // At most one TLS step or bounded frame fragment per peer per worker turn.
    bool service(Slot& slot) {
        const uint32_t elapsed = millis() - slot.progress;
#ifdef RBP_HAS_TLS
        if (slot.usesTls() && !slot.authenticated) {
            if (elapsed >= 8000) return false;
            const int rc = mbedtls_ssl_handshake_step(&slot.tls);
            if (tlsWaiting(rc)) return true;
            if (rc) {
#ifndef RBP_SECURE_TCP
                Serial.printf("RBP BENCH TLS %d\n", rc);
#endif
                return false;
            }
            if (!mbedtls_ssl_is_handshake_over(&slot.tls)) return true;
            const auto* peer = mbedtls_ssl_get_peer_cert(&slot.tls);
            if (mbedtls_ssl_get_verify_result(&slot.tls) || !peer || !authorized(*peer)) return false;
            slot.authenticated = true;
            // Expensive operations inside a single handshake step must be
            // preemptible by a reader that is already authenticated.
            vTaskPrioritySet(nullptr, 2);
            slot.lowStack.store(std::min(slot.lowStack.load(), uint32_t(uxTaskGetStackHighWaterMark(nullptr))));
            slot.progress = millis();
            return true;
        }
        if (slot.usesTls()) {
            const auto* peer = mbedtls_ssl_get_peer_cert(&slot.tls);
            if (!peer || !current(*peer) || clockStamp() > validThrough) return false;
        }
#endif
        if (elapsed >= rbpIdleMs) return false;
        const Stage stage = slot.stage.load();
        if (stage == Reject || stage == Reset) return false;
        if (stage == Request) return true;
        if (stage == Response) {
            if (elapsed >= 2000) return false;
            if (slot.sent < slot.length) {
                const int n = writeFragment(slot);
                if (n <= 0) return waiting(slot, n);
                slot.sent += n;
                slot.progress = millis();
                if (slot.sent < slot.length) return true;
            }
#ifndef RBP_STANDARD_TCP
            ++frames;
#endif
            slot.received = slot.sent = 0;
            slot.stage.store(Idle);
            return true;
        }
        if (slot.received && elapsed >= 2000) {
            slot.fault = Partial;
            return false;
        }
        const size_t needed = slot.received < 6 ? 6 : 8 + slot.input[5];
        const int n = readFragment(slot, needed - slot.received);
        if (n <= 0) return waiting(slot, n);
        slot.received += n;
        slot.progress = millis();
        if (slot.received == 6) {
            if (memcmp(slot.input, "RB\x01\x00\x00", 5) || !slot.input[5] || slot.input[5] > rbpMaxRequest) {
                slot.fault = Header;
                return false;
            }
        } else if (slot.received > 6 && slot.received == needed) {
            slot.stage.store(Request);
        }
        return true;
    }

    int listenOn(uint32_t address, uint16_t listenPort) const {
        const int fd = lwip_socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
        if (fd < 0) return -1;
        const int one = 1;
        lwip_setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &one, sizeof one);
        sockaddr_in local{};
        local.sin_family = AF_INET;
        local.sin_port = htons(listenPort);
        local.sin_addr.s_addr = address;
        if (lwip_fcntl(fd, F_SETFL, O_NONBLOCK) ||
            lwip_bind(fd, reinterpret_cast<sockaddr*>(&local), sizeof local) ||
            lwip_listen(fd, RBP_NETWORK_CLIENTS)) {
            lwip_close(fd);
            return -1;
        }
        return fd;
    }

    void serve() {
#ifdef RBP_STANDARD_TCP
        uint32_t lastListen = 0, binding = 0, link = 0;
#ifdef RBP_SECURE_TCP
        uint32_t pairing = 0;
#ifdef RBP_PLAIN_READER
        int reader = -1;
#endif
#endif
#else
        if (!provision()) return;
        uint32_t stats = millis(), lastOnline = stats;
#endif
        int listener = -1;
        uint32_t generation = 0, bound = 0, lastAccept = 0;
        for (;;) {
            delay(10);
#ifdef RBP_STANDARD_TCP
            const uint32_t nextBinding = plcWifiBinding.load();
            const uint32_t nextLink = plcWifiLinkGeneration.load();
            const uint32_t address = uint16_t(nextBinding) ? plcWifiAddress.load() : 0;
            const uint32_t mask = plcWifiMask.load();
            bool changed = binding != nextBinding || link != nextLink || bound != address || subnetMask != mask;
#ifdef RBP_SECURE_TCP
            const uint32_t nextPairing = plcRbpPairingGeneration.load();
            changed |= pairing != nextPairing || (listener >= 0 && clockStamp() > validThrough);
            pairing = nextPairing;
#endif
            if (changed) {
                readyAddress.store(0);
#ifdef RBP_SECURE_TCP
                readyPairing.store(0);
#ifdef RBP_PLAIN_READER
                if (reader >= 0) lwip_close(reader);
                reader = -1;
#endif
#endif
                binding = nextBinding;
                link = nextLink;
                port = uint16_t(binding);
                subnetMask = mask;
                lastListen = millis() - 1000;
            }
#else
            if (utc() - startUtc >= 3600 || clockStamp() > validThrough) {
                Serial.println("RBP BENCH ERROR EXPIRED");
                break;
            }
            const uint32_t address = WiFi.isConnected() ? uint32_t(WiFi.localIP()) : 0;
            const bool changed = generation != linkGeneration.load() || bound != address;
#endif
            if (changed) {
                generation = ++linkGeneration;
                if (listener >= 0) lwip_close(listener);
                listener = -1;
                bound = address;
            }
#ifdef RBP_STANDARD_TCP
            // USB setup and Wi-Fi reconnect run independently. Keep waiting
            // through outages and retry temporary listener allocation failures.
#ifdef RBP_SECURE_TCP
            retirePairing(pairing);
#endif
            if (!address || !subnetMask) continue;
            if (listener < 0) {
                if (millis() - lastListen < 1000) continue;
                lastListen = millis();
#ifdef RBP_SECURE_TCP
                if (!loadPairing(pairing)) continue;
#endif
                listener = listenOn(address, port);
                if (listener < 0) continue;
#ifdef RBP_SECURE_TCP
#ifdef RBP_PLAIN_READER
                reader = listenOn(address, plainPort);
                if (reader < 0) {
                    lwip_close(listener);
                    listener = -1;
                    continue;
                }
#endif
                readyPairing.store(pairing);
#endif
                readyBinding.store(binding);
                readyLink.store(link);
                readyAddress.store(address);
            }
#else
            if (!address) {
                if (millis() - lastOnline > 30000) {
                    Serial.println("RBP BENCH ERROR WIFI");
                    break;
                }
                delay(50);
                continue;
            }
            lastOnline = millis();
            if (listener < 0) {
                listener = listenOn(address, port);
                if (listener < 0) {
                    Serial.println("RBP BENCH ERROR SOCKET");
                    break;
                }
                Serial.print("RBP BENCH ONLINE ");
                Serial.println(WiFi.localIP());
            }
#endif
            if (millis() - lastAccept >= 100) {
                lastAccept = millis();
                acceptOne(listener, generation);
#if defined(RBP_SECURE_TCP) && defined(RBP_PLAIN_READER)
                acceptOne(reader, generation, true);
#endif
            }
#ifndef RBP_STANDARD_TCP
            if (millis() - stats >= 10000) {
                stats = millis();
                uint32_t low = uxTaskGetStackHighWaterMark(nullptr);
                for (auto& slot : slots) low = std::min(low, slot.lowStack.load());
                Serial.printf("RBP BENCH STATS frames=%u heap=%u low=%u stack=%u\n",
                              frames.load(), ESP.getFreeHeap(), ESP.getMinFreeHeap(), unsigned(low));
            }
#endif
        }
        ++linkGeneration;
        if (listener >= 0) lwip_close(listener);
    }
    static void task(void* context) {
        auto& self = *static_cast<RbpBench*>(context);
        self.serve();
#ifndef RBP_STANDARD_TCP
        for (auto& slot : self.slots) {
            while (slot.busy.load()) delay(5);
            releaseConfig(slot);
        }
        WiFi.mode(WIFI_OFF);
#endif
        vTaskDelete(nullptr);
    }
};
static RbpBench rbpBench;

static void plcNetworkSetup() {
    // Stable board identity is independent of project and TLS credentials.
    const uint64_t mac = ESP.getEfuseMac();
    uint8_t digest[32];
    if (mbedtls_sha256(reinterpret_cast<const uint8_t*>(&mac), sizeof mac, digest, 0)) {
#ifdef RBP_STANDARD_TCP
        Serial.println("PLC_PROVISION ERROR");
#else
        Serial.println("RBP BENCH ERROR SETUP");
#endif
        return;
    }
    memcpy(rbpDeviceId, digest, sizeof rbpDeviceId);
    if (xTaskCreatePinnedToCore(RbpBench::task, "rbp-wifi", RbpBench::taskStack, &rbpBench, 1, nullptr, 0) != pdPASS) {
#ifdef RBP_STANDARD_TCP
        Serial.println("PLC_PROVISION ERROR");
#else
        Serial.println("RBP BENCH ERROR TASK");
#endif
        return;
    }
#ifdef RBP_STANDARD_TCP
    plcStartProvisioning();
#endif
}

static void plcMonitorPoll() { rbpBench.poll(); }
#undef RBP_HAS_TLS
#endif
