#include <Arduino.h>
#include <array>
#include <cstdio>
#include <cstring>
#include <iostream>
#include <string>
#include <vector>
#include "epoch_mock.h"
#include "pairing_mock.h"

uint32_t clockMs = 0;
uint32_t clockUs = 0;
uint32_t scanWorkUs = 17;
SerialStub Serial;

// Exercise the generated scan loop and complete frame boundary. The real
// Wi-Fi task and its TCP or TLS sockets are outside this host fixture.
static void esp_fill_random(void* out, size_t length);

#include "sketch.inc"

#ifdef RBP_SECURE_TCP
static void checkPairing() {
    // Exercise the real firmware packet assembler and persistence boundary.
    // Simulated keys are only for checking framing and storage transitions.
    std::vector<uint8_t> packet(13 + 500 + 480 + 121 + 32 + 32, 0xcc);
    auto set16 = [](uint8_t* p, size_t value) { p[0] = value; p[1] = value >> 8; };
    packet[0] = 1;
    packet[1] = 1; packet[2] = 2; packet[3] = 3; packet[4] = 0x69;
#ifdef RBP_PLAIN_READER
    const uint16_t port = 49443;
#else
    const uint16_t port = 0;
#endif
    set16(&packet[5], port);
    set16(&packet[7], 500);
    set16(&packet[9], 480);
    set16(&packet[11], 121);
    auto seal = [&] {
        const auto length = packet.size() - 32;
        mbedtls_sha256(packet.data(), length, packet.data()+length, 0);
    };
    auto send = [&](size_t offset, bool corrupt = false) {
        uint8_t frame[117] = {2};
        size_t count = std::min<size_t>(110, packet.size() - offset);
        set16(frame+1, packet.size());
        set16(frame+3, offset);
        memcpy(frame+5, packet.data()+offset, count);
        set16(frame+5+count, rbpCrc(frame, count+5) ^ int(corrupt));
        return plcPairUpload.append(frame, count+7);
    };
    auto transfer = [&] {
        for (size_t i = 0; i < packet.size(); i += 110) if (!send(i)) return false;
        return true;
    };
    PlcRbpPairing result{};
    assert(!plcRbpLoadPairing(result));
    seal();
    assert(transfer() && plcRbpLoadPairing(result));
    assert(result.utc == 0x69030201U && result.plainPort == port && result.caLen == 500 &&
           result.certLen == 480 && result.keyLen == 121 && result.pins[0][0] == 0xcc);
    auto saved = Preferences::record();
    assert(send(0) && !send(220));
    assert(send(0) && !send(110, true));
    assert(send(0));
    clockMs += 8001;
    assert(!send(110));
    packet.back() ^= 1;
    assert(!transfer());
    set16(&packet[5], port ? 0 : 49443);
    seal();
    assert(!transfer());
    set16(&packet[5], port);
    seal();
    rejectWrite = true;
    assert(!transfer());
    rejectWrite = false;
    assert(Preferences::record() == saved && plcRbpPairingGeneration == 1);
    Preferences::record()[0] ^= 1;
    assert(!plcRbpLoadPairing(result));
    Preferences::record() = saved;
    assert(plcRbpLoadPairing(result));
    packet.assign(33, 0);
    seal();
    assert(transfer() && !plcRbpLoadPairing(result) && plcRbpPairingGeneration == 2);
    assert(plcPairUpload.received == 0);
    clockMs = 0;
}
#endif

static void plcMonitorPoll() {
#ifdef RBP_USB_AND_TCP
    plcPollSetupUsb();
#endif
}

static void esp_fill_random(void* out, size_t length) {
#ifdef RBP_USB_AND_TCP
    // Deliberately offer the USB session ID to the first network connection.
    static uint8_t next = 0;
    assert(length == 8);
    if (!next++) std::memcpy(out, rbpSerialSession.sid, length);
    else std::memset(out, next, length);
#else
    // Reject zero and a collision with client 0, then a repeated ID after reset.
    // Four consecutive zero draws simulate a broken RNG.
    static const uint8_t draws[] = { 0, 1, 1, 2, 1, 3, 0, 0, 0, 0, 4, 5, 6 };
    static size_t next;
    assert(length == 8 && next < sizeof(draws));
    memset(out, draws[next++], length);
#endif
}

using Bytes = std::vector<uint8_t>;

// This fixture uses single-byte CBOR transactions and service numbers.
static inline Bytes request(uint8_t sid, uint8_t tx, uint8_t service, const Bytes& args) {
    Bytes frame = { 0x52, 0x42, 1, 0, 0, static_cast<uint8_t>(12 + args.size()),
                    0x84, 0x48, sid, sid, sid, sid, sid, sid, sid, sid, tx, service };
    frame.insert(frame.end(), args.begin(), args.end());
    const auto crc = rbpCrc(frame.data(), frame.size());
    frame.push_back(crc >> 8);
    frame.push_back(crc);
    return frame;
}

static Bytes exchange(unsigned client, const Bytes& request, bool keep = true) {
    std::array<uint8_t, rbpMaxReply + 9> reply = {};
    reply.back() = 0xfa;
    size_t length = SIZE_MAX;
    const bool result = rbpNetworkProcess(client, request.data(), request.size(), reply.data(), length
#ifdef RBP_SECURE_TCP
        , client == 0
#endif
    );
    assert(result == keep && (result || length == 0));
    assert(length <= rbpMaxReply + 8 && reply.back() == 0xfa);
    if (length) {
        assert(length >= 21 && reply[0] == 0x52 && reply[1] == 0x42 && reply[2] == 1 && reply[3] == 1);
        assert(length == (reply[4] << 8) + reply[5] + 8u);
        assert(rbpCrc(reply.data(), length - 2) == ((reply[length - 2] << 8) | reply[length - 1]));
        assert(request.size() > 16 && reply[6] == 0x84 && reply[7] == 0x48 && reply[16] == request[16]);
        if (request[16] != 0) assert(memcmp(reply.data() + 8, request.data() + 8, 8) == 0);
    }
    return Bytes(reply.begin(), reply.begin() + length);
}

static inline void expect(const Bytes& reply, uint8_t result, const Bytes& body = { 0xf6 }) {
    assert(reply.at(17) == result && Bytes(reply.begin() + 18, reply.end() - 2) == body);
}

#ifdef RBP_STANDARD_TCP
// Capture the job at the FreeRTOS queue boundary. No live sockets or NVS.
static PlcNetworkJob queued;
static bool plcQueueNetworkJob() {
    queued = plcUsbProvision;
    return true;
}

static void checkSetup() {
    auto usb = [](Bytes data) {
        Serial.output.clear();
        for (auto b : data) {
            Serial.input.push_back(b);
            plcPollSetupUsb();
        }
        for (int i = 0; i < 30; ++i) plcPollSetupUsb();
        return Serial.output;
    };
    Serial.writeCapacity = 3;
    const Bytes identity = usb({ 'L', 'P', 5, 0x82, 0x19, 0xab, 0xcd, 0 });
    const Bytes header = { 'L', 'P', 76, 0x85, 0x19, 0xab, 0xcd, 0, 1, 1, 0x83, 7, 0x78, 64 };
    assert(identity.size() == 79 && Bytes(identity.begin(), identity.begin() + header.size()) == header);
    assert(memcmp(identity.data() + header.size(), plcMonitorBuildId, 64) == 0 && identity.back() == 0);
    assert(usb({ 'L', 'P', 4, 0x83, 1, 4, 0 }).empty() && plcRunning); // No native Stop.
    const Bytes setup = { 'L', 'N', 16, 1, 0x23, 0xc1, 0, 2, 8, 'A', 'B', 't', 'e', 's', 't', 'o', 'n', 'l', 'y' };
    exchange(0, setup, false); // LAN cannot provision Wi-Fi.
#ifdef RBP_SECURE_TCP
    const auto hello = request(0, 0, 1, { 0x81, 0x48, 1, 2, 3, 4, 5, 6, 7, 8 });
    // Even the correct slot number cannot substitute for TLS authentication.
    uint8_t reply[rbpMaxReply + 8];
    size_t length = SIZE_MAX;
    assert(!rbpNetworkProcess(0, hello.data(), hello.size(), reply, length, false) && length == 0);
    assert(!rbpNetworkProcess(1, hello.data(), hello.size(), reply, length, true) && length == 0);
#ifndef RBP_PLAIN_READER
    assert(!rbpNetworkProcess(1, hello.data(), hello.size(), reply, length, false) && length == 0);
#endif
#endif
    assert(queued.length == 0);
    assert(usb(setup).empty() && queued.length == 16 && plcUsbProvision.length == 0);
    assert(memcmp(queued.payload, setup.data() + 3, 16) == 0);
    assert(usb({ '\n', 'n', 'e', 't', 'w', 'o', 'r', 'k', '\n' }).empty() && plcNetworkQuery);
    PlcRbpSettings settings{};
    settings.job = queued;
    memcpy(settings.build, plcMonitorBuildId, 64);
    assert(settings.valid());
    settings.build[63] ^= 1;
    assert(!settings.valid()); // A new build must wait for USB setup.

    constexpr uint32_t board = 0xc0a8010a, mask = 0xffffff00;
    assert(plcRbpLanPeer(0xc0a80142, board, mask));
    assert(!plcRbpLanPeer(0xc0a80242, board, mask));
    assert(!plcRbpLanPeer(0xc0a80142, board, 0) && !plcRbpLanPeer(0xc0a80142, board, 0xff00ff00));
}
#endif

#ifdef RBP_USB_AND_TCP
// The scan task receives one complete network frame at a time. Let the
// host interleave those calls with individual UART bytes or a stalled reply.
static Bytes mixedCommand(const std::string& command) {
    if (command == "setupState") return { static_cast<uint8_t>(plcNetworkQuery), queued.length };
    if (command == "reset0" || command == "reset1") {
        rbpNetworkReset(command.back() - '0');
        return {};
    }
    const bool network = command.size() > 2 && (command[1] == ':' || command[1] == '!');
    const bool partial = command[0] == '+';
    Bytes data;
    if (command != "-") {
        for (size_t i = network ? 2 : partial ? 1 : 0; i < command.size(); i += 2) {
            unsigned octet;
            assert(std::sscanf(command.c_str() + i, "%2x", &octet) == 1);
            data.push_back(static_cast<uint8_t>(octet));
        }
    }
    if (network) return exchange(command[0] - '0', data, command[1] == ':');
    if (partial) Serial.writeCapacity = 1;
    loop();
    for (const auto octet : data) {
        Serial.input.push_back(octet);
        loop();
    }
    if (!partial) for (unsigned i = 0; i < 300; ++i) loop();
    Bytes output;
    output.swap(Serial.output);
    return output;
}
#endif

int main() {
#ifdef RBP_SECURE_TCP
    checkPairing();
#endif
    setup();
    for (uint8_t i = 0; i < 16; ++i) rbpDeviceId[i] = i + 1;
    loop();
#ifdef RBP_STANDARD_TCP
    checkSetup();
#endif

#ifdef RBP_USB_AND_TCP
    Serial.output.clear();
    plcNetworkQuery = plcProvisionBusy = false;
    queued = {};
    uint32_t elapsed;
    std::string command;
    while (std::cin >> elapsed >> Serial.writeCapacity >> command) {
        clockMs += elapsed;
        for (auto octet : mixedCommand(command)) std::printf("%02x", static_cast<unsigned>(octet));
        std::puts("");
        std::fflush(stdout);
    }
#else
    // Same nonce, group and transactions on both clients. The second client
    // starts watching Amber after it changes, so only the first sees a delta.
    const auto hello = request(0, 0, 1, { 0x81, 0x48, 2, 3, 4, 5, 6, 7, 8, 9 });
    const auto a = exchange(0, hello), b = exchange(1, hello);
    assert(a.at(8) == 1 && b.at(8) == 2 && a.size() >= 47 && a.size() <= 136 && a.size() == b.size());
    assert(a.at(28) == 0x50 && memcmp(a.data() + 29, rbpDeviceId, 16) == 0);
    // IDENTIFY limits end with 125 ms polling, 30 s idle expiry and two clients.
    const Bytes limits = { 0x89, 0x18, 128, 0x19, 1, 0, 16, 0, 4, 16, 0x18, 125, 0x19, 0x75, 0x30, 2 };
    assert(Bytes(a.end() - 2 - limits.size(), a.end() - 2) == limits);
    assert(Bytes(b.end() - 2 - limits.size(), b.end() - 2) == limits);
    const auto services = a.end() - 2 - limits.size() - 3;
#ifdef RBP_STANDARD_TCP
    assert(Bytes(services, services + 3) == Bytes({ 0x19, 3, 0xdf }));
    // USB identification between LAN retries must leave both replay caches intact.
    Serial.input = { 'L', 'P', 3, 0x82, 1, 0 };
    plcPollSetupUsb();
    assert(!Serial.output.empty());
#else
    assert(Bytes(services, services + 3) == Bytes({ 0x19, 1, 0xdf }));
#endif
    assert(exchange(0, hello) == a && exchange(1, hello) == b);
    const Bytes amber = { 0x82, 0, 0x81, 0x82, 1, 0xf6 };
    const Bytes group = { 0x81, 0 };
    expect(exchange(0, request(1, 1, 7, amber)), 0, { 0x83, 1, 1, 0x81, 0x82, 0, 0xf4 });
    clockMs = 4000;
    loop();
    expect(exchange(1, request(2, 1, 7, amber)), 0, { 0x83, 1, 2, 0x81, 0x82, 0, 0xf5 });
    assert(exchange(0, hello).empty());
    const auto pollA = request(1, 2, 8, group), pollB = request(2, 2, 8, group);
    expect(exchange(1, pollA), 3); // Another client's session ID.
    const auto delta = exchange(0, pollA), empty = exchange(1, pollB);
    expect(delta, 0, { 0x83, 1, 2, 0x81, 0x83, 0, 0, 0xf5 });
    expect(empty, 0, { 0x83, 1, 2, 0x80 });

    // Both lost replies replay the previous scan even after the light turns red.
    clockMs = 6000;
    loop();
    expect(exchange(0, request(1, 4, 2, { 0x80 })), 4);
    assert(exchange(0, pollA) == delta && exchange(1, pollB) == empty);
    expect(exchange(0, request(1, 2, 2, { 0x80 })), 5); // TX_CONFLICT invalidates only client 0.
    expect(exchange(0, pollA), 3);
    expect(exchange(1, request(2, 3, 8, group)), 0, { 0x83, 1, 3, 0x81, 0x83, 0, 0, 0xf4 });

    rbpNetworkReset(0);
    assert(exchange(0, hello).at(8) == 3);
    expect(exchange(0, request(3, 1, 8, group)), 12); // No inherited group.
    expect(exchange(0, request(3, 2, 6, { 0x81, 0x83, 1, 0, 0xf5 })), 1); // WRITE unsupported.
    expect(exchange(0, request(3, 3, 5, { 0x81 })), 2); // Malformed arguments still consume tx.
    expect(exchange(0, request(3, 4, 5, { 0x81, 1 })), 0, { 0x83, 1, 3, 0x81, 0x82, 0, 0xf4 });
    rbpNetworkReset(0);
    exchange(0, hello, false); // RNG failed. No session issued.
    assert(exchange(0, hello).at(8) == 4);
    clockMs += 29999;
    expect(exchange(1, request(2, 4, 8, group)), 0, { 0x83, 1, 3, 0x80 });
    ++clockMs;
    expect(exchange(0, request(4, 1, 5, { 0x81, 0 })), 3);

    // Bad framing closes one link. The other keeps its session and baseline.
    assert(exchange(0, hello).at(8) == 5);
    auto bad = hello;
    bad.back() ^= 1;
    exchange(0, bad, false);
    expect(exchange(0, request(5, 1, 5, { 0x81, 0 })), 3);
    bad = hello;
    bad.push_back(0);
    exchange(0, bad, false);
    exchange(0, a, false); // Valid CRC but wrong direction.
    exchange(0, request(0, 0, 1, Bytes(53)), false); // Pre-handshake limit.
    exchange(0, request(0, 1, 5, { 0x81, 0 }), false); // Invalid envelope.
    exchange(0, {}, false);
    exchange(2, hello, false);
    rbpNetworkReset(2);
    expect(exchange(1, request(2, 5, 8, group)), 0, { 0x83, 1, 3, 0x80 });
    rbpNetworkReset(1);
    expect(exchange(1, request(2, 5, 8, group)), 3);
    assert(exchange(1, hello).at(8) == 6);
    expect(exchange(1, request(6, 1, 8, group)), 12);
#ifdef RBP_STANDARD_TCP
    // The LAN build ID is the binary form of the USB provisioning identity.
    Bytes id = { 0x81, 0x58, 32 };
    for (int i = 0; i < 64; i += 2) {
        unsigned octet;
        assert(std::sscanf(plcMonitorBuildId + i, "%2x", &octet) == 1);
        id.push_back(octet);
    }
    expect(exchange(1, request(6, 2, 10, { 0x80 })), 0, id);
    id[0] = 0x82;
    id.insert(id.end(), { 0x81, 8 }); // First system value, even with the right build ID.
    expect(exchange(1, request(6, 3, 11, id)), 1);
    std::puts("PASS ESP32 Standard TCP sessions, watches, replay, expiry, framing, USB setup and subnet checks");
#else
    expect(exchange(1, request(6, 2, 10, { 0x80 })), 1);
    expect(exchange(1, request(6, 3, 11, { 0x80 })), 1);
    std::puts("PASS ESP32 TLS bench sessions, watches, replay, expiry and framing");
#endif
    for (uint8_t service = 12; service <= 14; ++service)
        expect(exchange(1, request(6, service - 8, service, { 0x80 })), 1);
    assert(plcRunning);
#endif
}
