using static LadderEditor.Core.UsbSetupProtocol;

namespace LadderEditor.Core;

internal static class Esp32NetworkSetup
{
    internal const string NetworkIncludes = """
        #ifdef ARDUINO_ARCH_ESP32
        #include <Preferences.h>
        #include <WiFi.h>
        #include <atomic>
        #include <ctype.h>
        #include <errno.h>
        #include <fcntl.h>
        #include <freertos/FreeRTOS.h>
        #include <freertos/queue.h>
        #include <freertos/task.h>
        #include <lwip/sockets.h>
        #include <string.h>
        #endif
        """;

    private static string Provisioning => $$"""
        // USB only: LN, payload byte count, version, port LE, mode, optional
        // IP/gateway/mask/DNS, SSID byte count, password byte count, then credentials.
        // An all-zero gateway or DNS address leaves that setting unset.
        struct PlcNetworkJob {
            uint8_t length, payload[118];
        };
        static PlcNetworkJob plcUsbProvision;
        static uint8_t plcProvisionState, plcProvisionCount, plcNetworkQueryCount;
        static uint32_t plcProvisionAt;
        static bool plcProvisionBusy, plcNetworkQuery;
        static bool plcQueueNetworkJob();

        static bool plcIsHostAddress(uint32_t address) {
            const uint8_t first = address >> 24;
            return first && first < 224 && first != 127;
        }

        {{RbpNetworkProfile}}
        #ifdef ARDUINO_ARCH_ESP32
        struct PlcNetworkConfig {
            char ssid[33], password[65];
            IPAddress ip, gateway, mask, dns;
            uint16_t port;
        };
        static bool plcDecodeNetwork(const PlcNetworkJob& job, PlcNetworkConfig& config);
        static bool plcLoadNetwork(PlcNetworkJob& job);
        static bool plcSaveNetwork(const PlcNetworkJob& job);
        static void plcStartWifi(const PlcNetworkConfig& config);
        static QueueHandle_t plcProvisionJobs, plcProvisionReplies;
        static std::atomic<uint32_t> plcWifiBinding{0};  // config generation, then TCP port
        static std::atomic<uint32_t> plcWifiAddress{0}, plcWifiLinkGeneration{0};

        static uint32_t plcReadIpv4(const uint8_t* address) {
            return (uint32_t(address[0]) << 24) | (uint32_t(address[1]) << 16) | (uint32_t(address[2]) << 8) | address[3];
        }

        static bool plcDecodeNetwork(const PlcNetworkJob& job, PlcNetworkConfig& config) {
            const uint8_t* data = job.payload;
            if (job.length < 6 || data[0] != 1 || data[3] > 1) return false;
            config.port = uint16_t(data[1]) | (uint16_t(data[2]) << 8);
            if (!config.port) return false;
            uint8_t cursor = 4;
            if (data[3]) {
                if (job.length < 22) return false;
                const uint32_t ip = plcReadIpv4(data + 4), gateway = plcReadIpv4(data + 8), mask = plcReadIpv4(data + 12);
                const uint32_t dns = plcReadIpv4(data + 16);
                const uint32_t host = ~mask;
                if (!plcIsHostAddress(ip) || !mask || (host & (host + 1)) || (dns && !plcIsHostAddress(dns)))
                    return false;
                if (gateway && (!plcIsHostAddress(gateway) || (ip & mask) != (gateway & mask) || ip == gateway))
                    return false;
                if (host > 1 && (!(ip & host) || (ip & host) == host ||
                    (gateway && (!(gateway & host) || (gateway & host) == host))))
                    return false;
                config.ip = IPAddress(data + 4);
                config.gateway = IPAddress(data + 8);
                config.mask = IPAddress(data + 12);
                config.dns = IPAddress(data + 16);
                cursor += 16;
            }
            const size_t ssidLength = data[cursor++], passwordLength = data[cursor++];
            if (!ssidLength || ssidLength > 32 || passwordLength < 8 || passwordLength > 64 ||
                cursor + ssidLength + passwordLength != job.length || memchr(data + cursor, 0, ssidLength))
                return false;
            memcpy(config.ssid, data + cursor, ssidLength);
            cursor += ssidLength;
            for (uint8_t i = 0; i < passwordLength; ++i) {
                const uint8_t octet = data[cursor + i];
                if (passwordLength == 64 ? !isxdigit(octet) : octet < ' ' || octet > '~') return false;
                config.password[i] = static_cast<char>(octet);
            }
            return true;
        }

        {{RbpNetworkStorage}}

        static void plcStartWifi(const PlcNetworkConfig& config) {
            // Restart the station to discard a lease from the previous setup.
            WiFi.persistent(false);
            WiFi.mode(WIFI_OFF);
            plcWifiAddress.store(0);
            if (!WiFi.mode(WIFI_STA) || !WiFi.STA.config(config.ip, config.gateway, config.mask, config.dns))
                return;
            WiFi.setAutoReconnect(false);
            WiFi.setSleep(false);
            WiFi.setMinSecurity(WIFI_AUTH_WPA2_PSK);
            WiFi.begin(config.ssid, config.password);
            plcWifiBinding.fetch_or(config.port);
        }

        static void plcRecordWifiEvent(arduino_event_id_t event, arduino_event_info_t info) {
            if (event == ARDUINO_EVENT_WIFI_STA_GOT_IP) {
                plcWifiMask.store(info.got_ip.ip_info.netmask.addr);
                plcWifiAddress.store(info.got_ip.ip_info.ip.addr);
            } else if (event == ARDUINO_EVENT_WIFI_STA_DISCONNECTED ||
                       event == ARDUINO_EVENT_WIFI_STA_LOST_IP || event == ARDUINO_EVENT_WIFI_STA_STOP) {
                plcWifiAddress.store(0);
                plcWifiLinkGeneration.fetch_add(1);
            }
        }

        static void plcNetworkWorker(void*) {
            PlcNetworkJob job{};
            WiFi.onEvent(plcRecordWifiEvent);
            #ifdef RBP_SECURE_TCP
            plcRbpPairingGeneration.store(1);
            #endif
            {
                PlcNetworkConfig config{};
                if (plcLoadNetwork(job) && plcDecodeNetwork(job, config)) plcStartWifi(config);
            }
            memset(&job, 0, sizeof(job));
            uint32_t lastAttemptAt = millis();
            bool wasAssociated = false;
            for (;;) {
                if (xQueueReceive(plcProvisionJobs, &job, pdMS_TO_TICKS(1000)) == pdTRUE) {
                    #ifdef RBP_SECURE_TCP
                    if (job.payload[0] == 2) {
                        const bool paired = plcPairUpload.append(job.payload, job.length);
                        mbedtls_platform_zeroize(&job, sizeof job);
                        xQueueOverwrite(plcProvisionReplies, &paired);
                        continue;
                    }
                    #endif
                    PlcNetworkConfig config{};
                    const bool saved = plcDecodeNetwork(job, config) && plcSaveNetwork(job);
                    memset(&job, 0, sizeof(job));
                    if (saved) {
                        const uint32_t generation = (plcWifiBinding.load() >> 16) + 1;
                        // Invalidate the listener before acknowledging the new credentials.
                        plcWifiBinding.store(generation << 16);
                    }
                    xQueueOverwrite(plcProvisionReplies, &saved);
                    if (saved) {
                        plcStartWifi(config);
                        lastAttemptAt = millis();
                        wasAssociated = false;
                    }
                }
                #ifdef RBP_SECURE_TCP
                else if (plcPairUpload.received) plcPairUpload.expire();
                #endif
                else if (plcWifiBinding.load() & UINT32_C(0xffff)) {
                    const uint32_t now = millis();
                    const bool associated = WiFi.STA.connected();
                    // An associated station can still be waiting for DHCP.
                    if (!associated && (wasAssociated || now - lastAttemptAt >= 5000)) {
                        lastAttemptAt = now;
                        WiFi.STA.connect();
                    }
                    wasAssociated = associated;
                }
            }
        }

        static void plcStartProvisioning() {
            plcProvisionJobs = xQueueCreate(1, sizeof(PlcNetworkJob));
            plcProvisionReplies = xQueueCreate(1, sizeof(bool));
            if (!plcProvisionJobs || !plcProvisionReplies ||
                xTaskCreate(plcNetworkWorker, "plc_wifi", 6144, nullptr, 1, nullptr) != pdPASS) {
                if (plcProvisionJobs) vQueueDelete(plcProvisionJobs);
                if (plcProvisionReplies) vQueueDelete(plcProvisionReplies);
                plcProvisionJobs = plcProvisionReplies = nullptr;
            }
        }

        static bool plcQueueNetworkJob() {
            return plcProvisionJobs && xQueueSend(plcProvisionJobs, &plcUsbProvision, 0) == pdTRUE;
        }
        #endif

        static const char* plcUsbProvisionReply;

        static void plcEndUsbProvision(uint32_t now) {
            if (!plcProvisionBusy && !plcUsbProvisionReply) {
                plcProvisionBusy = plcQueueNetworkJob();
                if (!plcProvisionBusy) plcUsbProvisionReply = "\nPLC_PROVISION ERROR\n";
            }
            memset(&plcUsbProvision, 0, sizeof(plcUsbProvision));
            plcProvisionAt = now;
            plcProvisionState = plcProvisionCount = 0;
        }

        static int plcUsbNetworkRead() {
            const uint32_t now = millis();
            if (plcProvisionState && now - plcProvisionAt >= 500) {
                memset(&plcUsbProvision, 0, sizeof(plcUsbProvision));
                plcProvisionState = plcProvisionCount = 0;
            }
            const int received = Serial.read();
            if (received < 0) return received;
            const uint8_t octet = static_cast<uint8_t>(received);
            if (plcProvisionState) {
                plcProvisionAt = now;
                if (plcProvisionState == 1) {
                    if (octet < 6 || octet > sizeof(plcUsbProvision.payload)) {
                        plcProvisionState = 0;
                        return -2;
                    }
                    plcUsbProvision.length = octet;
                    plcProvisionState = 2;
                } else {
                    plcUsbProvision.payload[plcProvisionCount++] = octet;
                    if (plcProvisionCount == plcUsbProvision.length) plcEndUsbProvision(now);
                }
                return -2;
            }
            if (plcUsbFrame.rxState == 1 && octet == 'N') {
                plcProvisionState = 1;
                plcProvisionAt = now;
                plcUsbFrame.rxState = 0;
                plcNetworkQueryCount = 0;
                return -2;
            }
            if (plcUsbFrame.rxState == 0) {
                static constexpr char query[] = "network";
                if (octet == '\n') {
                    if (plcNetworkQueryCount == sizeof(query) - 1) plcNetworkQuery = true;
                    plcNetworkQueryCount = 0;
                } else if (octet != '\r') {
                    if (plcNetworkQueryCount < sizeof(query) - 1 && octet == query[plcNetworkQueryCount]) ++plcNetworkQueryCount;
                    else plcNetworkQueryCount = UINT8_MAX;
                }
            }
            return received;
        }
        """;

    private const string NetworkStatus = """
        static bool plcUsbSendText(const char* text) {
            const size_t length = strlen(text);
            if (Serial.availableForWrite() < static_cast<int>(length)) return false;
            Serial.write(reinterpret_cast<const uint8_t*>(text), length);
            return true;
        }

        static void plcPollUsbNetworkStatus(uint32_t address, uint32_t binding, bool ready) {
            bool saved;
            if (plcProvisionBusy && xQueueReceive(plcProvisionReplies, &saved, 0) == pdTRUE) {
                plcProvisionBusy = false;
                plcUsbProvisionReply = saved ? "\nPLC_PROVISION READY\n" : "\nPLC_PROVISION ERROR\n";
            }
            #ifdef RBP_USB_AND_TCP
            if (rbpReceived || rbpSent < rbpUsbLength || plcProvisionState) return;
            #endif
            if (plcUsbFrame.rxState || plcUsbFrame.txCount != plcUsbFrame.txOffset) return;
            if (plcUsbProvisionReply && plcUsbSendText(plcUsbProvisionReply)) plcUsbProvisionReply = nullptr;
            if (plcProvisionBusy || plcUsbProvisionReply || !plcNetworkQuery || !address || binding != plcWifiBinding.load())
                return;
            IPAddress ip(address);
            char status[64];
            snprintf(status, sizeof(status), "\nPLC_NETWORK %u.%u.%u.%u %u %s\n", ip[0], ip[1], ip[2], ip[3],
                static_cast<uint16_t>(binding), ready ? "READY" : "WAITING_TCP");
            if (plcUsbSendText(status)) plcNetworkQuery = false;
        }
        """;

    private const string RbpNetworkProfile = """
        // One NVS record binds the credentials to this exact firmware. A different
        // download cannot silently expose a new project's tags on the old LAN.
        struct PlcRbpSettings {
            char build[64];
            PlcNetworkJob job;
            bool valid() const {
                return !memcmp(build, plcMonitorBuildId, sizeof build) && job.length >= 6 && job.length <= sizeof job.payload;
            }
        };
        static_assert(sizeof(plcMonitorBuildId) == 65, "Expected a SHA-256 build ID");

        // Canonical IPv4 numbers in host byte order. Reject invalid masks as
        // well as routed sources, even if DHCP supplied an unusable mask.
        static bool plcRbpLanPeer(uint32_t peer, uint32_t local, uint32_t mask) {
            const uint32_t host = ~mask;
            return mask && !(host & (host + 1)) && plcIsHostAddress(peer) && !((peer ^ local) & mask);
        }
        """;

    private const string RbpNetworkStorage = """
        static std::atomic<uint32_t> plcWifiMask{0};
        static bool plcLoadNetwork(PlcNetworkJob& job) {
            Preferences nvs;
            PlcRbpSettings saved{};
            if (!nvs.begin("plc_rbp_net", true) || nvs.getBytesLength("setup") != sizeof saved ||
                nvs.getBytes("setup", &saved, sizeof saved) != sizeof saved || !saved.valid()) return false;
            job = saved.job;
            return true;
        }

        static bool plcSaveNetwork(const PlcNetworkJob& job) {
            Preferences nvs;
            PlcRbpSettings saved{};
            memcpy(saved.build, plcMonitorBuildId, sizeof saved.build);
            saved.job = job;
            return nvs.begin("plc_rbp_net", false) && nvs.putBytes("setup", &saved, sizeof saved) == sizeof saved;
        }
        """;

    internal static string RbpProvisioning => $$"""
        struct PlcSetupFrame {
            uint8_t rx[5], tx[84];
            uint8_t rxLength, rxCount, rxState, txCount, txOffset;
            uint32_t rxAt;
        };
        static PlcSetupFrame plcUsbFrame;

        {{Provisioning}}

        #ifdef ARDUINO_ARCH_ESP32
        {{NetworkStatus}}
        #endif

        // ConfigureAsync verifies the flashed build by LP IDENTIFY before sending
        // LN. No other native commands are supported here or on the LAN.
        static void plcIdentifySetup() {
            auto& f = plcUsbFrame;
            const uint8_t n = f.rxLength;
            if (n < 3 || n > sizeof f.rx || f.rx[0] != 0x82 || f.rx[n - 1] != {{Identify}}) return;
            if (!((n == 3 && f.rx[1] < 24) || (n == 4 && f.rx[1] == 24 && f.rx[2] >= 24) ||
                  (n == 5 && f.rx[1] == 25 && f.rx[2]))) return;

            // Reuse CBOR scratch only on the scan task, outside an RBP transaction.
            rbpOut = f.tx;
            rbpUsed = 0;
            rbpPut({{SyncFirst}});
            rbpPut({{SyncSecond}});
            rbpPut(0);
            rbpPut(0x85);
            for (uint8_t i = 1; i < n; ++i) rbpPut(f.rx[i]);
            rbpModeScan();
            rbpPut(0x83);
            rbpNumber({{UsbSetupProtocol.Version}});
            rbpPut(0x78);
            rbpPut(64);
            for (uint8_t i = 0; i < 64; ++i) rbpPut(plcMonitorBuildId[i]);
            rbpPut(0); // No project archive.
            f.tx[2] = rbpUsed - 3;
            f.txCount = rbpUsed;
            f.txOffset = 0;
        }

        static void plcPollSetupUsb() {
            auto& f = plcUsbFrame;
            #ifdef RBP_USB_AND_TCP
            const uint32_t now = millis();
            if (!rbpPrepareUsb(now)) return;
            #endif
            if (f.rxState && millis() - f.rxAt >= 250) f.rxState = 0;
            for (uint8_t budget = 0; budget < 32 && f.txOffset == f.txCount; ++budget) {
                #ifdef RBP_USB_AND_TCP
                // A binary frame owns the stream through its CRC. Embedded
                // LP, LN and network text cannot trigger USB setup commands.
                const int next = rbpReceived ? Serial.read() : plcUsbNetworkRead();
                if (next >= 0 && !f.rxState && (rbpReceived || next == 'R')) {
                    plcNetworkQueryCount = 0;
                    plcNetworkQuery = false; // discard an old query awaiting a DHCP lease
                    if (rbpReceiveByte(next, now)) return;
                    continue;
                }
                #else
                const int next = plcUsbNetworkRead();
                #endif
                if (next == -2) continue;
                if (next < 0) break;
                f.rxAt = millis();
                if (f.rxState == 0) f.rxState = next == {{SyncFirst}} ? 1 : 0;
                else if (f.rxState == 1) f.rxState = next == {{SyncSecond}} ? 2 : next == {{SyncFirst}} ? 1 : 0;
                else if (f.rxState == 2) {
                    f.rxLength = next;
                    f.rxCount = 0;
                    f.rxState = next ? 3 : 0;
                } else {
                    // Consume the whole frame even for unsupported commands.
                    if (f.rxCount < sizeof f.rx) f.rx[f.rxCount] = next;
                    if (++f.rxCount == f.rxLength) {
                        f.rxState = 0;
                        plcIdentifySetup();
                    }
                }
            }
            if (f.txOffset != f.txCount) {
                const int space = Serial.availableForWrite();
                if (space > 0) f.txOffset += Serial.write(f.tx + f.txOffset, std::min(space, f.txCount - f.txOffset));
            }
        }
        """;
}
