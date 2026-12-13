namespace LadderEditor.Core;

public static partial class NativeMonitorAdapter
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

    private static readonly string NetworkFrames = $$"""
        struct PlcMonitorFrame {
            uint8_t rx[32], tx[{{MaximumFrame}} + 3];
            uint8_t rxLength, rxCount, rxState, txCount, txOffset;
            uint32_t rxAt;
        };
        static PlcMonitorFrame plcUsbFrame, plcTcpFrame;
        static PlcMonitorFrame* plcCurrentFrame = &plcUsbFrame;
        #define plcMonitorRx (plcCurrentFrame->rx)
        #define plcMonitorRxLength (plcCurrentFrame->rxLength)
        #define plcMonitorRxCount (plcCurrentFrame->rxCount)
        #define plcMonitorRxState (plcCurrentFrame->rxState)
        #define plcMonitorRxAt (plcCurrentFrame->rxAt)
        #define plcMonitorTx (plcCurrentFrame->tx)
        #define plcMonitorTxCount (plcCurrentFrame->txCount)
        #define plcMonitorTxOffset (plcCurrentFrame->txOffset)
        static int plcMonitorRead();
        static int plcMonitorAvailableForWrite();
        static uint8_t plcMonitorSend(const uint8_t* bytes, uint8_t count);
        """;

    private const string NetworkTransport = """
        #undef plcMonitorRx
        #undef plcMonitorRxLength
        #undef plcMonitorRxCount
        #undef plcMonitorRxState
        #undef plcMonitorRxAt
        #undef plcMonitorTx
        #undef plcMonitorTxCount
        #undef plcMonitorTxOffset

        // USB only: LN, payload byte count, version, port LE, mode, optional
        // IP/gateway/mask/DNS, SSID byte count, password byte count, then credentials.
        // An all-zero gateway or DNS address leaves that setting unset.
        struct PlcNetworkJob {
            uint8_t length, payload[118];
        };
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
        static PlcNetworkJob plcUsbProvision;
        static uint8_t plcProvisionState, plcProvisionCount, plcNetworkQueryCount;
        static uint32_t plcProvisionAt;
        static bool plcProvisionBusy, plcNetworkQuery;
        static std::atomic<uint32_t> plcWifiBinding{0};  // config generation, then TCP port
        static std::atomic<uint32_t> plcWifiAddress{0}, plcWifiLinkGeneration{0};

        static uint32_t plcReadIpv4(const uint8_t* address) {
            return (uint32_t(address[0]) << 24) | (uint32_t(address[1]) << 16) | (uint32_t(address[2]) << 8) | address[3];
        }

        static bool plcIsHostAddress(uint32_t address) {
            const uint8_t first = address >> 24;
            return first && first < 224 && first != 127;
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

        static bool plcLoadNetwork(PlcNetworkJob& job) {
            Preferences nvs;
            if (!nvs.begin("plc_native_net", true)) return false;
            const size_t length = nvs.getBytesLength("setup");
            if (!length || length > sizeof(job.payload) || nvs.getBytes("setup", job.payload, length) != length) return false;
            job.length = static_cast<uint8_t>(length);
            return true;
        }

        static bool plcSaveNetwork(const PlcNetworkJob& job) {
            Preferences nvs;
            return nvs.begin("plc_native_net", false) && nvs.putBytes("setup", job.payload, job.length) == job.length;
        }

        static void plcStartWifi(const PlcNetworkConfig& config) {
            // Restart the station to discard a lease from the previous setup.
            WiFi.persistent(false);
            WiFi.mode(WIFI_OFF);
            plcWifiAddress.store(0);
            if (!WiFi.mode(WIFI_STA) || !WiFi.STA.config(config.ip, config.gateway, config.mask, config.dns))
                return;
            WiFi.setAutoReconnect(false);
            WiFi.begin(config.ssid, config.password);
            plcWifiBinding.fetch_or(config.port);
        }

        static void plcRecordWifiEvent(arduino_event_id_t event, arduino_event_info_t info) {
            if (event == ARDUINO_EVENT_WIFI_STA_GOT_IP) {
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
            {
                PlcNetworkConfig config{};
                if (plcLoadNetwork(job) && plcDecodeNetwork(job, config)) plcStartWifi(config);
            }
            memset(&job, 0, sizeof(job));
            uint32_t lastAttemptAt = millis();
            bool wasAssociated = false;
            for (;;) {
                if (xQueueReceive(plcProvisionJobs, &job, pdMS_TO_TICKS(1000)) == pdTRUE) {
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
                } else if (plcWifiBinding.load() & UINT32_C(0xffff)) {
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

        static void plcNetworkSetup() {
            plcProvisionJobs = xQueueCreate(1, sizeof(PlcNetworkJob));
            plcProvisionReplies = xQueueCreate(1, sizeof(bool));
            if (!plcProvisionJobs || !plcProvisionReplies ||
                xTaskCreate(plcNetworkWorker, "plc_wifi", 6144, nullptr, 1, nullptr) != pdPASS) {
                if (plcProvisionJobs) vQueueDelete(plcProvisionJobs);
                if (plcProvisionReplies) vQueueDelete(plcProvisionReplies);
                plcProvisionJobs = plcProvisionReplies = nullptr;
            }
        }

        static const char* plcUsbProvisionReply;

        static void plcEndUsbProvision(uint32_t now) {
            if (!plcProvisionBusy && !plcUsbProvisionReply) {
                plcProvisionBusy = plcProvisionJobs && xQueueSend(plcProvisionJobs, &plcUsbProvision, 0) == pdTRUE;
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

        static int plcNetworkServer = -1, plcNetworkClient = -1;
        static uint32_t plcNetworkAddress, plcNetworkBinding, plcNetworkLinkGeneration;
        static uint32_t plcListenTriedAt, plcAcceptTriedAt, plcClientActiveAt, plcClientSendBlockedAt;
        static bool plcClientSendBlocked;
        static uint8_t plcTcpInput[sizeof(plcTcpFrame.rx) + 3], plcTcpInputOffset, plcTcpInputCount;

        static void plcCloseClient() {
            if (plcNetworkClient >= 0) lwip_close(plcNetworkClient);
            plcNetworkClient = -1;
        }

        static void plcCloseServer() {
            plcCloseClient();
            if (plcNetworkServer >= 0) lwip_close(plcNetworkServer);
            plcNetworkServer = -1;
        }

        static int plcOpenServer(uint16_t port) {
            const int server = lwip_socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
            if (server < 0) return -1;
            sockaddr_in address{};
            address.sin_family = AF_INET;
            address.sin_port = htons(port);
            address.sin_addr.s_addr = htonl(INADDR_ANY);
            int enabled = 1;
            if (lwip_fcntl(server, F_SETFL, O_NONBLOCK) < 0 ||
                lwip_setsockopt(server, SOL_SOCKET, SO_REUSEADDR, &enabled, sizeof(enabled)) < 0 ||
                lwip_bind(server, reinterpret_cast<sockaddr*>(&address), sizeof(address)) < 0 ||
                lwip_listen(server, 1) < 0) {
                lwip_close(server);
                return -1;
            }
            return server;
        }

        static void plcPollNetwork() {
            const uint32_t now = millis();
            const uint32_t binding = plcWifiBinding.load();
            const uint32_t generation = plcWifiLinkGeneration.load();
            const uint32_t address = static_cast<uint16_t>(binding) ? plcWifiAddress.load() : 0;
            if (plcNetworkBinding != binding || plcNetworkAddress != address || plcNetworkLinkGeneration != generation) {
                // A station can rejoin with the same IP between monitor polls.
                plcCloseServer();
                plcNetworkBinding = binding;
                plcNetworkAddress = address;
                plcNetworkLinkGeneration = generation;
                plcListenTriedAt = now - 1000;
            }
            if (plcNetworkServer < 0 && plcNetworkAddress && now - plcListenTriedAt >= 1000) {
                plcListenTriedAt = now;
                plcNetworkServer = plcOpenServer(static_cast<uint16_t>(binding));
                plcAcceptTriedAt = now - 10;
            }
            if (plcNetworkClient >= 0) {
                const bool replyPending = plcTcpFrame.txOffset != plcTcpFrame.txCount;
                // Send progress, or the read that started the reply, refreshes this timestamp.
                if (now - plcClientActiveAt >= (replyPending ? 2000u : 30000u)) plcCloseClient();
            }
            if (plcNetworkServer >= 0 && plcNetworkClient < 0 && now - plcAcceptTriedAt >= 10) {
                plcAcceptTriedAt = now;
                const int client = lwip_accept(plcNetworkServer, nullptr, nullptr);
                if (client >= 0) {
                    if (lwip_fcntl(client, F_SETFL, O_NONBLOCK) < 0) lwip_close(client);
                    else {
                        int enabled = 1;
                        lwip_setsockopt(client, IPPROTO_TCP, TCP_NODELAY, &enabled, sizeof(enabled));
                        plcTcpFrame = {};
                        plcTcpInputOffset = plcTcpInputCount = 0;
                        plcNetworkClient = client;
                        plcClientActiveAt = now;
                        plcClientSendBlocked = false;
                    }
                } else if (errno != EAGAIN && errno != EWOULDBLOCK && errno != EINTR && errno != ECONNABORTED) plcCloseServer();
            }
        }

        static int plcMonitorRead() {
            if (plcCurrentFrame == &plcUsbFrame) return plcUsbNetworkRead();
            if (plcNetworkClient < 0) return -1;
            if (plcTcpInputOffset == plcTcpInputCount) {
                const int count = lwip_recv(plcNetworkClient, plcTcpInput, sizeof(plcTcpInput), MSG_DONTWAIT);
                if (count <= 0) {
                    if (count == 0 || (errno != EAGAIN && errno != EWOULDBLOCK && errno != EINTR))
                        plcCloseClient();
                    return -1;
                }
                plcTcpInputCount = static_cast<uint8_t>(count);
                plcTcpInputOffset = 0;
                plcClientActiveAt = millis();
            }
            return plcTcpInput[plcTcpInputOffset++];
        }

        static int plcMonitorAvailableForWrite() {
            if (plcCurrentFrame == &plcUsbFrame) {
                const int available = Serial.availableForWrite();
                return available > 24 ? 24 : available;
            }
            if (plcNetworkClient < 0 ||
                (plcClientSendBlocked && millis() - plcClientSendBlockedAt < 5)) return 0;
            return sizeof(plcTcpFrame.tx);
        }

        static uint8_t plcMonitorSend(const uint8_t* bytes, uint8_t count) {
            if (plcCurrentFrame == &plcUsbFrame) return Serial.write(bytes, count);
            const int sent = lwip_send(plcNetworkClient, bytes, count, MSG_DONTWAIT);
            if (sent > 0) {
                plcClientActiveAt = millis();
                plcClientSendBlocked = false;
                return static_cast<uint8_t>(sent);
            }
            if (sent == 0 || (errno != EAGAIN && errno != EWOULDBLOCK && errno != EINTR))
                plcCloseClient();
            else {
                plcClientSendBlocked = true;
                plcClientSendBlockedAt = millis();
            }
            return 0;
        }

        static bool plcUsbSendText(const char* text) {
            const size_t length = strlen(text);
            if (Serial.availableForWrite() < static_cast<int>(length)) return false;
            Serial.write(reinterpret_cast<const uint8_t*>(text), length);
            return true;
        }

        static void plcPollUsbNetworkStatus() {
            bool saved;
            if (plcProvisionBusy && xQueueReceive(plcProvisionReplies, &saved, 0) == pdTRUE) {
                plcProvisionBusy = false;
                plcUsbProvisionReply = saved ? "\nPLC_PROVISION READY\n" : "\nPLC_PROVISION ERROR\n";
            }
            if (plcUsbFrame.rxState || plcUsbFrame.txCount != plcUsbFrame.txOffset) return;
            if (plcUsbProvisionReply && plcUsbSendText(plcUsbProvisionReply)) plcUsbProvisionReply = nullptr;
            if (plcProvisionBusy || plcUsbProvisionReply || !plcNetworkQuery || !plcNetworkAddress || plcNetworkBinding != plcWifiBinding.load())
                return;
            IPAddress ip(plcNetworkAddress);
            char status[64];
            snprintf(status, sizeof(status), "\nPLC_NETWORK %u.%u.%u.%u %u %s\n", ip[0], ip[1], ip[2], ip[3],
                static_cast<uint16_t>(plcNetworkBinding), plcNetworkServer >= 0 ? "READY" : "WAITING_TCP");
            if (plcUsbSendText(status)) plcNetworkQuery = false;
        }

        static void plcMonitorPoll() {
            plcCurrentFrame = &plcUsbFrame;
            plcMonitorPollFrame();
            plcPollNetwork();
            plcPollUsbNetworkStatus();
            if (plcNetworkClient >= 0) {
                plcCurrentFrame = &plcTcpFrame;
                plcMonitorPollFrame();
            }
        }
        """;
}
