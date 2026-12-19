# Rungbrandt Protocol 1.0

**Review draft 1 · 13 December 2026 · Wire major 1**

RBP lets an editor, an HMI and a PLC ask the same controller for the same live values. A user selects a tag by name. The client saves the tag's identity and exchanges short numeric references on the wire. A controller can serve reads without storing names, keeping change histories or accepting writes.

> The public beta speaks the [existing controller protocols](controller-protocol.md). The [RBP implementation in source builds](rbp-preview.md) includes [build verification and engineering reads](#stage-1-editor-preview), [USB editor controls](#stage-2-usb-controls), [simultaneous USB and Wi-Fi sessions](#stage-3-usb-and-standard-tcp), [paired Secure TCP](#stage-4-paired-secure-tcp), [optional project recovery](#stage-5-project-recovery), [USB controls on Lite](#stage-6-board-support) and [hardware migration to RBP](#stage-7-hardware-migration). Standard TCP, the standalone TLS bench and simulator sharing remain read-only and exclude project recovery. Public `WRITE` and ladder messaging remain proposals.

[Wire format](#2-wire-format) · [Sessions](#3-sessions-and-retries) · [Services](#4-service-directory) · [Tags](#5-tag-directory) · [Values](#6-types-and-live-values) · [Watches](#7-monitoring) · [Errors](#8-errors-and-diagnostics) · [MSG](#9-using-rbp-from-ladder) · [Rollout](#10-implementation-and-migration) · [Tests](#11-conformance)

Companion files include the [CBOR schema](rbp-v1.cddl) and [complete hex frames](rbp-v1-vectors.json). The text governs behavior and byte encodings. The schema checks structure. Examples, target budgets and rollout advice are informative. **MUST**, **SHOULD** and **MAY** mean required, recommended with a documented reason for exceptions, and optional, respectively.

## 1. First exchange

Imagine a fan controller publishing `Output.Fan_Command`. An HMI wants a running indicator and a second PLC wants to read the same command once per batch. Both begin with the same exchange.

| Step | Client | Controller |
| --- | --- | --- |
| 1 | `IDENTIFY` with a fresh nonce | Opens a session and reports the project, directory version, services and limits |
| 2 | `BROWSE` during setup | Returns a page of published names, stable keys, types, permissions and short slots |
| 3 | Save the selected project's ID, tag key and type | No open connection required to keep a binding |
| 4 | `READ [2]` | Returns the Boolean in slot 2 with its quality, mode and scan count |
| 5 | The HMI uses `WATCH` and `CHANGES` when offered | Supplies an initial snapshot, then changed samples on request |
| 6 | After a new download, `IDENTIFY` and `RESOLVE` by key | Returns the new slot or reports that the binding no longer exists |

A PLC `MSG` can end at step 4. An HMI can use ordinary batched reads when watch storage is unavailable. In either case an unanswered request must never turn an unknown input into a displayed `false`.

### Boundary of version 1

RBP 1.0 covers identity, live values, published names, sampled monitoring and diagnostics. Each exchange has one requester and one responder. A controller can act in both roles on separate connections. There are no unsolicited frames. Clients configure a peer explicitly. Tag discovery starts **after** connecting to that peer.

The optional editor services cover mode changes, momentary button leases and retrieval of a stored editable project. Installing programs, fault reset, network provisioning, online edits, peer discovery by broadcast, cyclic I/O and guaranteed delivery of individual transitions remain outside these services. RBP is an independent protocol and makes no claim of EtherNet/IP, CIP, ADS or OPC UA interoperability.

## 2. Wire format

### Links and trust

All links carry the same frames. The deployment MUST select exactly one protocol and security mode per endpoint before any bytes are sent.

| Binding | Contract |
| --- | --- |
| Local serial | One directly attached client. Default UART is 115200, 8 data bits, no parity, 1 stop bit, no flow control. Native USB serial carries the same octets. Physical access determines the configured local role. |
| Local TCP | Bind only to loopback. Use an explicitly configured or locally advertised port. Treat every local process as a possible client. Give unauthenticated clients read-only access at most. |
| Network TCP (general binding) | Use [TLS 1.3](https://www.rfc-editor.org/rfc/rfc8446.html) with mutual certificate authentication before the first frame. Pin each peer's certificate or public key through trusted configuration, verify validity and intended role, and reject unrecognized or expired peers. Disable early data and anonymous sessions. No downgrade to plaintext. |

Keep network listeners closed until provisioned. Version 1 has no assigned TCP port. Configure the address, port, transport and expected identity together. A deployment MAY terminate TLS at a trusted gateway that exclusively owns a local serial link. The gateway MUST enforce each upstream identity's permissions, sessions and replay rules separately and serialize downstream operations. An unauthenticated local link cannot independently identify a remote principal.

A device ID, catalog ID, session token or CRC never grants rights. Keep secrets and credentials outside RBP. Deny by default. Bound connection attempts, session count, pending work and bytes per client. A connection limit or failed TLS handshake can cause a close before RBP is established. Do not expose an older unrestricted listener alongside a protected endpoint on the same untrusted network.

**Preview transports.** The Arduino ESP32 [paired editor](#stage-4-paired-secure-tcp) and the separate [read-only Wi-Fi bench](rbp-esp32-bench.md) explicitly select mutual TLS 1.2. [Standard TCP](rbp-preview.md#standard-tcp-on-esp32) uses plaintext on an isolated test subnet. It offers no authentication or confidentiality and exposes only global values and public metadata. The editor’s Secure TCP and Standard TCP firmware restricts clients to the local IPv4 subnet. Select the endpoint and role before connecting and keep that choice on retries. No negotiation between profiles or automatic downgrade is allowed.

### Frame

Multi-byte fields use network byte order. Offsets count from zero. Each frame is exactly `8 + N` bytes.

| Offset | Size | Field | Encoding |
| --- | ---: | --- | --- |
| 0 | 2 | Magic | `52 42` hex, ASCII `RB` |
| 2 | 1 | Major | `01` |
| 3 | 1 | Kind | `00` request, `01` reply |
| 4 | 2 | N | CBOR payload length in bytes, 1 through 4096 |
| 6 | N | Payload | Exactly one CBOR array |
| 6 + N | 2 | CRC | Unsigned CRC over the six header bytes and the entire payload |

CRC-16 uses polynomial `0x1021`, initial value `0xFFFF`, no reflection, final XOR `0x0000`. For each octet XOR it into the high byte, then shift left eight times, XORing the polynomial after each shift whose previous top bit was set. Keep 16 bits. ASCII `123456789` yields `0x29B1`. The same check applies inside TLS.

A receiver MUST handle fragmented frames and several frames in one stream read. Cap length before allocation. Before negotiation allow up to 64 request bytes and 128 reply bytes. Subsequently enforce the advertised directional maxima. An endpoint MUST continue accepting a bootstrap-sized `IDENTIFY`.

* On TCP close on a bad header, wrong direction, impossible length, bad CRC or an incomplete frame with no progress for 2 seconds.
* On serial, ignore noise until `52 42`. Retain a trailing `52` when searching. Reject invalid headers before reading a body. Drop a bad frame or abandon an incomplete one after a gap of 250 ms and resume the search. Consume the declared body and CRC of a valid header before inspecting its contents. Never execute a partial frame.
* A request is correlatable once a definite four-element array header and valid session, transaction and service fields decode. If that prefix is missing or malformed, close TCP or discard on serial. Never reply to corrupt framing. For a correlated, in-sequence request, malformed arguments or trailing bytes give `BAD_REQUEST`. A client MUST discard an invalid reply and treat an outstanding write as unresolved.

### CBOR subset

Use [RFC 8949](https://www.rfc-editor.org/rfc/rfc8949.html) with definite lengths and shortest encodings of integers and lengths. Use only arrays, byte strings, text strings, integers, Booleans, null and the floating widths in [section 6](#6-types-and-live-values). No maps, tags, half floats, indefinite items, extra fields or trailing bytes. Limit nested arrays to four including the envelope. Check bounds before converting integers or accessing a slot. `null`, zero and `false` are distinct.

The [CDDL file](rbp-v1.cddl) follows [RFC 8610](https://www.rfc-editor.org/rfc/rfc8610.html). In the examples `h'…'` is a byte string. Identifiers, type codes and times are unsigned integers unless explicitly specified. Units are milliseconds except where marked. Do not serialize a host memory image.

### Envelopes

```text
request  [session, tx, service, arguments]
reply    [session, tx, result, data]
```

`session` is exactly eight opaque bytes. `tx` is an unsigned 32-bit transaction number. `service` and `result` are unsigned 16-bit codes. Result zero denotes success. The request determines the shape of a successful reply. Every other result has the failure shape in [section 8](#8-errors-and-diagnostics). A receiver MUST validate the entire message before applying any effect. Every ordinary reply echoes the request's session and transaction. Only `IDENTIFY` requests use the all-zero session and transaction zero. A successful handshake reply keeps transaction zero and supplies the new session. Reject other uses of reserved identifiers without executing them.

Wire major 1 fixes these arrays. Future additive services use new numbers and capability bits. Unknown service bits must be ignored by clients. Reserved services have no implied semantics. Changing an existing layout requires a new wire major. The document's minor number is not a field in the header.

## 3. Sessions and retries

### Starting and ending a session

1. Send `[h'0000000000000000', 0, 1, [nonce]]`. Generate a fresh eight-byte nonce per new handshake. Use the same bytes only for retries of that handshake.
2. A successful reply carries a fresh, nonzero session ID and echoes the nonce inside its data. Verify both before accepting it. A bootstrap error uses the zero session and transaction zero. Only one handshake may be outstanding. A client MUST verify the expected peer, project and catalog before reusing slots.
3. The responder binds the session to the link, principal, active program generation, catalog and effective permissions. Generate session IDs from a nonrepeating persistent boot epoch and session counter, or a cryptographically random 64-bit value with collision checks against active sessions. A target unable to prevent stale session reuse MUST disable external writes.
4. An identical handshake retry before the first ordinary request returns the same reply. An old bootstrap frame must never rewind transaction state. A fresh handshake replaces the prior session only after any in-flight operation finishes. While that operation is pending return bootstrap `BUSY`. Retry a busy handshake with the same nonce and transaction zero after the specified delay. Discard a duplicate of the current handshake once transaction 1 has begun. A replacement never reactivates an expired session.
5. Invalidate a session on disconnect, reboot, idle expiry, program replacement or change to the active definition revision, directory or authorization. Release its watches, cached reply and pending uncommitted work. Once invalid, reject old session traffic with `SESSION_LOST` or close the link. Revalidate at the point of committing a write. A completed write survives session loss.

Measure idle time since the last complete valid request matching the session. Do not expire it in the middle of service execution. Use monotonic time. The client SHOULD send `STATUS` before half the idle limit if otherwise idle. A reconnect always starts a new session and new watch baselines, including when the catalog ID is unchanged. Closing an RBP connection MUST NOT change controller mode.

### One outstanding transaction

After the handshake each session starts with `tx = 1`. The next new request increments the previous transaction by one. Establish a fresh session before wrapping past `4294967295`. A client MUST wait for a terminal reply or abandon the session before issuing a different request. A server MUST keep bounded state for the last accepted request and its complete reply until the next request is accepted or the session ends.

| Received request | Server action |
| --- | --- |
| Expected transaction after the prior reply is cached | Accept once. Execute or reject it. Cache the reply before transmission. |
| Identical payload for the last transaction | Return the cached reply byte for byte. While pending, coalesce duplicates and finish once. |
| Same number, different payload | Reject with `TX_CONFLICT`, invalidate the session and never execute the replacement. |
| Older number, gap or next number while pending | Return `OUT_OF_ORDER` without execution or displacement of the current request. The client must re-identify. |
| Wrong or expired session | Echo the submitted session in `SESSION_LOST`. Never disclose an active session ID. |

Errors on an accepted ordinary transaction consume its number, including `BUSY` and validation failures. Session and sequence errors do not. The replay check precedes rate limiting. An implementation MAY store an equivalent collision-resistant fingerprint instead of the last request if it preserves these semantics. Complete replies include failed transactions and watch deltas.

A client MUST ignore unmatched late replies. For directly attached boards the preview client allows 1000 ms per exchange. For reads it retries a lost reply at most twice inside the caller's total deadline, on the same live session with **identical bytes and the same transaction number**. Never append a new frame after a partial TCP send failure. Close the stream. If a client abandons a transaction it MUST begin a fresh session before continuing.

**Send editor commands 12–14 once.** Clients MUST NOT automatically retry these services, even after `BUSY`. A complete matching service rejection confirms no commit. If a command may have been transmitted and its reply is lost, malformed or interrupted, report an **unknown outcome**, abandon the session and verify the build again before further commands. Do not reissue the action on reconnect. Firmware still caches the last reply. An exact duplicate cannot repeat a toggle, restart a program or extend a button lease.

A lost `WRITE` reply means the outcome is **unknown** unless a matching terminal reply proves the result. Never replay it under a new number or on a new session, including a toggle. A readback can establish the current value but cannot prove the history of a command. Applications needing confirmation after restart should use an application-level command number and acknowledgement. Version 1 supplies duplicate suppression within one session only.

## 4. Service directory

The wire number is decimal. Each bit in `services` is `1 << (number - 1)`. Unknown bits are reserved for future additive services. The table shows just the fourth envelope field. Brackets represent actual CBOR arrays.

| Number | Service | Arguments | Successful data | Support |
| ---: | --- | --- | --- | --- |
| 1 | IDENTIFY | `[nonce]` | `[nonce, device, project, catalog, services, limits]` | Required |
| 2 | STATUS | `[]` | `[mode, scan, uptimeMs, fault]` | Required |
| 3 | BROWSE | `[after, limit]` | `[more, entries]` | Directory |
| 4 | RESOLVE | `[pathOrKey]` | `entry` | Directory |
| 5 | READ | `[slot, …]` | `[mode, scan, samples]` | Required |
| 6 | WRITE | `[assignment, …]` | `[mode, scan]` | Writable |
| 7 | WATCH | `[group, items]` | `[mode, scan, samples]` | Monitoring |
| 8 | CHANGES | `[group]` | `[mode, scan, changes]` | Monitoring |
| 9 | DIAGNOSTICS | `[]` | Nine counters defined in section 8 | Optional |
| 10 | BUILD_ID | `[]` | `[buildHash]` | Editor preview |
| 11 | READ_ENGINEERING | `[buildHash, [engineeringSlot, …]]` | `[mode, scan, samples]` | Direct USB or paired Secure TCP |
| 12 | WRITE_ENGINEERING | `[buildHash, slot, kind, op, raw, bit]` | `[mode, scan]` | Direct USB or paired Secure TCP |
| 13 | SET_MODE | `[buildHash, requestedMode]` | `[mode, scan]` | Direct USB or paired Secure TCP |
| 14 | BUTTON_LEASE | `[buildHash, slot, held, lease]` | `[mode, scan]` | Direct USB or paired Secure TCP, programs with BTN only |
| 15 | READ_PROJECT | `[offset]` | `[totalBytes, offset, chunk]` | Direct USB or paired Secure TCP, stored projects only |

The minimum mask is `0x013`. Services 1–9 together give `0x1FF`. Advertise `BROWSE` and `RESOLVE` together, and `WATCH` and `CHANGES` together. A bit means the service is implemented and enabled on this session. It grants no particular tag access. Return `UNSUPPORTED` for an unadvertised service.

### Stage 1 editor preview

All editor stages keep wire major 1 and the existing `IDENTIFY` layout. Check the advertised mask on every connection.

| Endpoint | Service mask | BUILD_ID (`0x200`) | READ_ENGINEERING (`0x400`) |
| --- | --- | --- | --- |
| Earlier read-only USB Lite on classic Nano and Uno R3 | `0x11F` | No | No |
| Nano, Uno R3 and Pro Mini, USB Lite with controls unavailable | `0x71F` | Yes | Yes |
| USB Lite with controls, no BTN | `0x1F1F` | Yes | Yes |
| USB Lite with controls and BTN | `0x3F1F` | Yes | Yes |
| Simulator loopback and ESP32 TLS 1.2 bench | `0x1DF` | No | No |
| ESP32 family, Standard TCP | `0x3DF` | Yes | No |
| Mega 2560 variants and ESP32 family, USB Stage 1 or editor read-only fallback (including paired Secure TCP on ESP32) | `0x7DF` | Yes | Yes |
| Same boards, USB or paired ESP32 with controls, no BTN | `0x1FDF` | Yes | Yes |
| Same boards, USB or paired ESP32 with controls and BTN | `0x3FDF` | Yes | Yes |

The table shows base masks. [Stage 5](#stage-5-project-recovery) adds `0x4000` to eligible engineering sessions when an editable archive is present.

`BUILD_ID` returns one CBOR byte string inside a one-element array. Decode the native compiler's 64 hexadecimal `BuildId` digits into exactly 32 bytes, preserving order. The successful data starts with `81 58 20` hex followed by those bytes. This SHA-256 identifier covers the native build inputs and firmware profile. A rung edit can change it while leaving the project UUID, published keys and catalog ID unchanged.

Before monitoring a compiled program, the editor checks the peer, project and catalog, requests `BUILD_ID` and compares all 32 bytes with its local build. It verifies each published key, slot, path, type and read-only permission against the compiled directory, rejecting missing or extra entries. Repeat these checks after reconnecting. If the build differs or service 10 is absent, stop editor monitoring. A general-purpose reader can still use the advertised public services. Never guess engineering IDs from a directory or fall back to another protocol.

The build ID is public metadata. It detects accidental mismatches and provides no authentication. USB-only firmware reports a null device ID and disables Wi-Fi on ESP32. Anyone with access to the serial port can request the hash, read available engineering values by number and issue enabled controls. Restrict physical and operating system access accordingly. Standard TCP reports a device ID and exposes global values only. Wi-Fi provisioning runs separately over USB.

### Stage 2 USB controls

On a direct USB link, services 12 (`0x0800`) and 13 (`0x1000`) add single live writes and Run/Stop. Programs containing BTN also offer service 14 (`0x2000`). All three require services 10 and 11. The preview never advertises public `WRITE` (service 6, `0x20`). Every directory entry retains access 1 and `maxWrite` stays zero. The only network exception for services 11–15 is the [Stage 4 paired editor](#stage-4-paired-secure-tcp). All other network clients MUST refuse these services even if a peer advertises them. Gateways MUST NOT forward them.

At startup the firmware advances a durable boot counter once and verifies the stored value before enabling controls. USB session IDs combine this epoch with a per-boot session counter salted by the first handshake nonce. Network sessions use random IDs. Reconnecting does not write persistent storage. Neither does scanning or processing commands.

| Board | Boot counter storage |
| --- | --- |
| ATmega328P and ATmega2560 | Final 128 bytes of EEPROM (896–1023 on ATmega328P, 3968–4095 on ATmega2560). Eight 16-byte records rotate through slot `(epoch - 1) % 8`. Start at 1 only on erased storage (all `FF`). Otherwise require consecutive valid records in their expected positions and erased unused slots. |
| ESP32, ESP32-C3 and ESP32-S3 | One 16-byte NVS blob in namespace `plc_rbp_usb`, key `epoch`. Start at 1 only if the key is absent. This key is separate from network settings. |

Each record contains eight ASCII bytes `RBPUSB01`, a nonzero uint32 epoch and its bitwise complement. Both integers are little-endian in storage. Occupied unrelated storage, malformed records, an unavailable store, failed persistence or verification, or an exhausted counter disables all three commands. Firmware leaves unrelated data intact, advertises `0x71F` on Lite or `0x7DF` on larger boards and returns `UNSUPPORTED` for controls. A [stored project](#stage-5-project-recovery) adds `0x4000` to either mask. Build verification, public and engineering reads and diagnostics remain available. Watch groups remain available on boards that support them. Erasing the store or restoring older contents can permit reuse of earlier session IDs.

### Stage 3 USB and Standard TCP

The ESP32 [combined profile](rbp-preview.md#upgrading-older-firmware) is now a test fixture. It runs one Stage 2 USB session (`pollMs=200`) alongside two read-only Standard TCP sessions (`pollMs=125`). All three report the same 16-byte device ID, project, catalog and build hash. The combined build hash differs from both single-interface builds. Standard TCP is unauthenticated and unencrypted. Use it only on a trusted, isolated subnet. Wi-Fi downloads from the editor use the [paired profile](#stage-4-paired-secure-tcp).

Each session has its own ID, transaction sequence, replay cache and watch baselines. A USB write or mode change affects the controller state both readers observe. Closing or replacing a TCP session MUST NOT release a USB button hold. Standard TCP always advertises `0x3DF` and rejects services 11–15. Clients MUST keep the selected transport on reconnect and verify its capabilities independently.

### Stage 4 paired Secure TCP

The ESP32 family [paired profile](rbp-preview.md#secure-tcp-on-esp32) accepts one USB editor and one Secure TCP editor. A separately enabled Standard TCP port accepts one read-only client. Each endpoint reports `clients=1` and keeps independent session IDs, transaction sequences, replay caches, leases and watch state. All report the same device, project, catalog and exact build. The network endpoints use `pollMs=125` and USB uses `pollMs=200`.

| Endpoint | Admission and services |
| --- | --- |
| USB | Physical access. Same controls as Stage 2, plus local provisioning outside RBP. |
| Secure TCP (default `49444`) | Require a completed mutual TLS handshake with the pinned editor certificate before accepting any RBP frame. Offer the Stage 2 editor services under the same build, permission and restart-counter checks. |
| Standard TCP (off by default, separate port `49443`) | Plaintext. Always advertise `0x3DF` and return `UNSUPPORTED` for services 11–15, including when the client also has a secure connection. |

The Arduino ESP32 3.3.12 profile fixes the version to TLS 1.2 with `TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256`. A client configured for the general TLS 1.3 binding MUST NOT fall back to this profile. Both peers pin the SHA-256 digest of the other peer’s DER leaf certificate and check validity and intended role. The controller verifies the client chain against the provisioned project authority. The client identifies the controller by the exact pin across IP changes. The client MUST also select the editor role explicitly. TLS alone grants no editor permissions.

Provisioning and revocation require a trusted direct USB connection and the matching build. The Windows editor protects a project authority and per-target credentials using current-user DPAPI. A project file contains no private key. The editor provisions the controller's P-256 private key, server certificate, project authority certificate, paired client fingerprint, UTC timestamp and optional reader port. The project signing key and the editor’s private key stay on the PC. The authority lasts ten years and leaf certificates last at most five years, bounded by the authority’s expiry.

The controller saves one build-bound trust record in ESP32 NVS (`plc_rbp_tls/trust`, up to 1,597 bytes before storage overhead). The two DER certificates are limited to 600 bytes each and the encoded key to 256 bytes. Protect physical access to flash and USB. The PC checks its own clock. On reboot the controller estimates UTC from the pairing timestamp plus uptime. This can understate elapsed time. Revoke access explicitly over USB instead of relying on controller-side expiration.

Replacing or revoking the pairing invalidates active network sessions. A missing, corrupt, revoked or mismatched trust record keeps both listeners closed. Revocation persists across reboot. The USB editor remains available for recovery. The preview supports one paired editor identity per controller and no separate HMI enrollment, public `WRITE` or network provisioning.

### Stage 5 project recovery

`READ_PROJECT` (service 15, bit `0x4000`) reads a fixed archive embedded in program flash at download. [Store Project In Download](rbp-preview.md#recover-a-stored-project) is an explicit opt-in. Direct USB engineering sessions on supported AVR and ESP32 boards and paired Secure TCP editor sessions on ESP32 MAY offer this service. It requires services 10 and 11. A restart counter failure inhibits commands but preserves project reads. USB access alone permits copying the archive. Secure TCP additionally requires the paired editor identity.

| Service mask with archive | Controls unavailable | Controls without BTN | Controls with BTN |
| --- | --- | --- | --- |
| ATmega328P USB Lite | `0x471F` | `0x5F1F` | `0x7F1F` |
| Mega 2560 or ESP32 | `0x47DF` | `0x5FDF` | `0x7FDF` |

All other profiles and sessions MUST omit the bit and return `UNSUPPORTED`. This includes **every** Standard TCP connection, even when a simultaneous USB or paired editor can retrieve the archive. Clients MUST enforce the link restriction independently of the advertised mask. The public directory never contains project bytes.

**Transfer.** The request is `[session, tx, 15, [offset]]`. The offset is an unsigned 32-bit byte index starting at zero. Return `BAD_REQUEST` (2) for malformed arguments and `RANGE` (9) when `offset >= totalBytes`. Success is `[session, tx, 0, [totalBytes, offset, chunk]]`. Echo the requested offset.

Derive `chunkLimit` from the session's advertised `maxReply`. Use 96 bytes for `maxReply = 128` (USB Lite) and 192 bytes for `maxReply >= 221` (Mega 2560 and ESP32). This leaves at least 29 bytes for the reply fields and CBOR headers. For any other limit, the controller MUST omit service 15 and the client MUST treat it as unavailable. The CBOR byte string MUST contain exactly `min(chunkLimit, totalBytes - offset)` bytes. The total includes the archive header and digest. The final response ends at the declared total, without an empty response or extra request.

The editor checks the selected transport, peer identity when available, project ID, catalog and `BUILD_ID` for the installed program. This read takes no local build hash so that an empty editor can recover a project. Start at offset zero and advance by each validated chunk length. Check the envelope, offset, stable bounded total and exact chunk length before appending. Discard partial data on error, session loss or identity change. Never splice data across sessions.

**RPA1 archive.** The complete archive fits within 1,064,960 bytes and must fit alongside the firmware in the board's program flash. All offsets below are byte offsets within the archive.

| Offset | Size | Content |
| ---: | ---: | --- |
| 0 | 4 | ASCII `RPA1` |
| 4 | 16 | Nonzero target UUID in network byte order |
| 20 | 1 | Monitor profile, 1 for USB or 3 for USB + Secure TCP. Profile 2 (USB + Standard TCP) is retired. |
| 21 | 2 | Primary port, unsigned big-endian. Zero for USB, otherwise 1–65535. |
| 23 | 2 | Optional Standard TCP reader port, unsigned big-endian. Zero unless enabled on profile 3, then distinct from the primary port. |
| 25 | Variable | `LPN1` payload. Four ASCII magic bytes, one options byte and gzip-compressed UTF-8 controller project JSON. |
| Last 32 | 32 | SHA-256 digest of all preceding archive bytes |

The `LPN1` options byte is 0 for USB (profile 1), 1 for USB + Secure TCP (profile 3) or 2 for a classic Nano with **Old Bootloader** (profile 1 only). On a classic Nano, option 0 restores **Standard**. Reject other values, a flag inconsistent with the profile or board, or an unsupported board. Limit decompressed JSON to 1 MiB. The project contains the downloaded definitions, saved values and selected board's I/O mapping. Exclude Wi-Fi settings and credentials, TLS keys, local paths and other targets. The digest detects corruption. It does not authenticate the controller.

The build identity covers the stored target ID, monitor profile and both port numbers along with the project content. For option 2 only, append `nano-old/` to the archive metadata string used for `BUILD_ID`. Changes to the gzip encoding alone do not change this identity. Before adopting an upload, verify the digest, decode and validate the archive, and regenerate the native build for the selected board. Secure TCP additionally requires the current project's UUID and paired target ID to match the recovered ones. Check the project, catalog, exact build hash and published directory against the running controller as in [Stage 1](#stage-1-editor-preview). Reject mismatches without replacing the open project or writing the board. Continue live reads separately. The read service changes neither the running program nor current tag values, operating mode, pairing or I/O assignments.

### Stage 6 board support

The classic Nano, Uno R3 and Pro Mini (5 V, 16 MHz) share the ATmega328P USB Lite profile. It supports one session, eight slots per read and services 10–14 subject to the [control checks](#stage-2-usb-controls). It omits watch groups. Service 15 is available when the download includes a [stored project](#stage-5-project-recovery). A full-width `READ_ENGINEERING` request takes up to 76 payload bytes including the exact build hash and eight 16-bit slots. The reply limit stays at 128 bytes. The controller spaces outgoing bytes at least 180 µs apart at 115200 baud. Clients MUST use the advertised service mask and limits, including on earlier 64-byte read-only Lite firmware.

The supported ESP32, ESP32-C3 and ESP32-S3 profiles use the same USB and TCP service masks, storage rules and endpoint restrictions. Each board profile and revision contributes to the build ID. A matching tag catalog alone never authorizes editor access. The standalone TLS bench remains specific to the 38-pin DevKitC.

### Stage 7 hardware migration

This stage changes how the desktop selects a connection. The RBP wire version and service masks stay the same. Every new Native Code target starts with RBP over USB. ESP32 Wi-Fi requires paired Secure TCP for the editor. An optional, separate Standard TCP listener accepts one unpaired reader. The editor never uses this listener as an alternate path.

* Retain saved RBP USB and Secure TCP settings. Open pre-RBP, standalone Standard TCP and USB + Standard TCP projects with USB only. Opening a project leaves the device unchanged.
* Use USB or paired Secure TCP for RBP project transfers. The separate [USB setup identity exchange](controller-protocol.md#native-code-monitor) is only for provisioning. A missing RBP response never authorizes a probe for another protocol.

### Identity and limits

`device` is a persistent 16-byte device ID, or null if unavailable. Its lifetime is independent of firmware builds. Never use a board model as a unique device ID. `project` is the project's 16-byte UUID. `catalog` is a 16-byte identifier for the effective slot map. Both are null together on an empty controller. `STATUS` and diagnostics remain available when empty. Supported tag services then return `NO_PROJECT`.

`limits` is a fixed array in the order below. The example is the complete profile used by the vectors, including monitoring. It is a test configuration, not a promise about a particular board.

| Index | Field | Range | Example | Meaning |
| ---: | --- | --- | ---: | --- |
| 0 | maxRequest | 64–4096 | 64 | Largest request payload in bytes |
| 1 | maxReply | 128–4096 | 128 | Largest reply payload in bytes |
| 2 | maxRead | 1–65535 | 8 | Maximum slots per read |
| 3 | maxWrite | 0–65535 | 2 | Maximum assignments per atomic write |
| 4 | groups | 0–255 | 2 | Simultaneous watch groups per session |
| 5 | perGroup | 0–65535 | 4 | Maximum items per group |
| 6 | pollMs | 1–30000 | 125 | Minimum spacing of periodic data polls on this session |
| 7 | idleMs | 5000–65535 | 30000 | Session idle timeout |
| 8 | clients | 1–255 | 1 | Concurrent sessions supported on this endpoint |

`idleMs` MUST exceed twice `pollMs`. `maxWrite` is positive exactly when `WRITE` is offered. Both `groups` and `perGroup` are positive when monitoring is offered and zero otherwise. Validate all limits before allocating. Do not allocate buffers based solely on a peer's claims.

Count limits and encoded byte limits both apply. The sender MUST check actual request size. The server MUST check the largest possible success reply for the selected types **before** accepting a watch or performing a write. Use `LIMIT` when a legal selection could exceed a bound. A client can split reads at the expense of a shared snapshot. It MUST NOT silently split a requested atomic write. Only `BROWSE` paginates.

### Mode, scan and pacing

`mode` is 0 Stop, 1 Run or 2 Fault. `scan` is the unsigned 32-bit count of completed program scans modulo 2³². It can stay constant in Stop or Fault and can wrap in Run. It identifies a scan boundary, not a unique transaction. `uptimeMs` is unsigned monotonic milliseconds since boot modulo 2³². `fault` is null outside Fault, otherwise a 16-bit controller-specific reason, with 0 meaning unspecified.

All periodic `READ`, `READ_ENGINEERING`, `CHANGES`, `STATUS` and `DIAGNOSTICS` requests share one schedule per session. Space starts at least `pollMs` apart. Merge redundant refresh requests from scrolling and UI changes. A one-off operator operation may be sent when the link is idle. Server resource limits still apply. On `BUSY` wait at least the returned delay and reduce demand. Give each session bounded work so a slow reader cannot delay scans or monopolize the link.

## 5. Tag directory

### Publication and identity

Publish selected global scalar leaves, including fixed array elements and structure members. Each entry is `[slot, key, path, type, access]`.

| Field | Contract |
| --- | --- |
| slot | Unsigned 16-bit catalog-local number. Zero and 65535 are legal. Gaps are legal. |
| key | Persistent 16-byte identifier for one project leaf. Computed below. |
| path | Canonical case-preserving ASCII path, 1–255 bytes. |
| type | Scalar type code from section 6. |
| access | 1 read-only or 3 read/write. Use 3 only when `WRITE` is advertised and the effective role and live permissions allow it. Zero means unpublished and is never listed. |

The draft calls for explicit publication with external access disabled by default. The preview publishes all supported global scalar leaves as read-only whenever an RBP monitor is selected. Keep routine-private tags, internal storage, dynamic indices, synthetic bit watches, secrets and project source out of the directory. Expose whole integers and let clients extract display bits. The public directory has no remote bit write or arbitrary memory address. Only a verified editor can change a writable DINT or UDINT bit through [WRITE_ENGINEERING](#write_engineering). System diagnostics travel through `STATUS` and `DIAGNOSTICS`.

Paths start with `Global.` for ordinary globals, `Input.` for physical inputs and `Output.` for physical outputs. Each identifier matches `[A-Za-z_][A-Za-z_0-9]*`. Append `.Member` or `[index]` as declared. An index is a zero-based decimal unsigned 32-bit integer with no leading zeros except `0`. No whitespace, variable subscripts or omitted namespaces. Compare by folding ASCII A–Z to a–z. `Global.Input.Ready` and `Input.Ready` are distinct.

For example, `Global.Fans[2].Status.Speed` selects one scalar leaf. The name is for selection. A durable binding holds the expected device or trusted endpoint, project UUID, leaf key and scalar type. On a new catalog, re-resolve the key and recheck type and access. A rename can preserve a binding. Deleting a tag and adding another with the same name MUST NOT silently redirect that binding. Require a new user selection for a missing key or incompatible type.

### Deriving a key

Use the first 16 bytes of [SHA-256](https://www.rfc-editor.org/rfc/rfc6234.html) over this exact concatenation, computed at build or configuration time.

```text
ASCII "RBP1" || project UUID || root tag UUID || path steps in order
member step = 00 || member UUID
index step  = 01 || index as four unsigned big-endian bytes
```

UUIDs are 16 bytes in [RFC 9562 network order](https://www.rfc-editor.org/rfc/rfc9562.html#section-4). No text, length prefixes, CBOR wrappers or final zero are included. No steps follow a scalar root. Keep UUIDs stable on rename. A new declaration gets a new UUID. Reject duplicate slots, keys or case-folded paths at publication. If a selected leaf cannot fit, fail publication with a diagnostic identifying the leaf. Never truncate names.

With project bytes `101112131415161718191a1b1c1d1e1f` and root UUID of sixteen `22` bytes, the scalar key is `f048df54bfe3f8d9381e086954ed5931`. With the same project, root of sixteen `55` bytes, index 2 and member UUID of sixteen `66` bytes, the key is `068a579a1c62c62c68607eb6ac2154f0`. All byte examples here are hexadecimal.

### Catalog and fallback

Assign an opaque catalog ID at publication, unique for the project and effective directory. Change it whenever any slot, key, path, type or effective access changes. A build pipeline can generate a fresh UUID for each new map, or use the first 16 bytes of SHA-256 of the encoded `[1, project, entries]` in ascending slot order. Clients compare the supplied bytes and never assume a particular generation algorithm. A firmware version alone cannot identify the map.

Bind every session to exactly one map. A controller MUST reject stale sessions before interpreting their slots. A cache key includes peer identity, project, catalog and principal. Invalidate runtime samples, pending operations and watch state after reconnect even if a cached directory is reusable.

A small board MAY omit discovery. In that case supply the commissioning client a trusted build manifest, one unframed CBOR item `[1, project, catalog, entries]` with entries in ascending slot order. The manifest can exceed the link frame size. Verify peer, project and catalog before using it. If the manifest does not match, require a current manifest or live directory. Never guess slots. Only the slot permission map and identities need to live on a board without discovery. This is independent of **Store Project In Download**.

### BROWSE and RESOLVE

* `BROWSE [null, limit]` starts at the first visible slot. A subsequent `[after, limit]` requests slots strictly greater than `after`. `limit` is 1–65535. Return the largest ascending page that fits both `limit` and `maxReply`. `more` is true exactly when visible entries remain. Return `[false, []]` at end. Never return an empty page with `more = true`. A client rejects duplicate or non-increasing slots. Restart on session loss.
* `RESOLVE [pathOrKey]` takes either canonical text or a 16-byte key. Return one entry. If a long text request exceeds `maxRequest`, browse pages and match locally or use a known key. A discovery-capable target MUST fit each single entry in a one-entry page at the widest transaction number.
* Access checks apply to names, keys **and raw slots**. Invisible or absent targets both give `NOT_FOUND`. A read-only visible slot can give `DENIED` on a write. A client cannot obtain more access by bringing its own manifest.

## 6. Types and live values

| Code | PLC | CBOR encoding and range |
| ---: | --- | --- |
| 0 | BOOL | `false` or `true` only |
| 1 | DINT | Integer −2³¹ through 2³¹ − 1 |
| 2 | REAL | Finite IEEE 754 binary32, `FA` plus four big-endian bytes |
| 3 | SINT | Integer −128 through 127 |
| 4 | INT | Integer −32768 through 32767 |
| 5 | LINT | Integer −2⁶³ through 2⁶³ − 1 |
| 6 | USINT | Integer 0 through 255 |
| 7 | UINT | Integer 0 through 65535 |
| 8 | UDINT | Integer 0 through 2³² − 1 |
| 9 | ULINT | Integer 0 through 2⁶⁴ − 1 |
| 10 | LREAL | Finite IEEE 754 binary64, `FB` plus eight big-endian bytes |

A controller publishes only supported types. The present native compiler accepts BOOL, DINT, UDINT and REAL leaves. Nonnegative integers use CBOR major type 0 even for signed PLC types. Negative integers use major type 1. No text conversion, unchecked narrowing, saturation or implicit integer-to-float conversion. `1`, `true` and `1.0` are different wire values. Preserve 64-bit integers exactly.

Encode both floating types at their declared width, even when exactly representable in a shorter form. For example REAL 1.0 is `FA 3F 80 00 00`. Some CBOR libraries automatically shorten floating values. Check the encoded bytes. Preserve signed zero on the wire and compare both zeroes as equal when monitoring. Reject nonfinite writes. Report a nonfinite reading as unavailable.

### READ and data quality

`READ [slot, …]` selects 1 through `maxRead` distinct visible slots. Return `[mode, scan, samples]` in request order, exactly one sample per requested slot. Copy one coherent set of values from a completed scan boundary, or from a stable stopped or faulted state. Do not block the scan to serialize a frame. Replies from different requests can describe different scans.

| Sample | Meaning | Client behavior |
| --- | --- | --- |
| `[0, value]` | Good, a current scalar of the declared type | Replace the displayed value |
| `[1, null]` | Bad, known slot but no valid sample | Mark unavailable. Never substitute zero. |
| No confirmed update by the freshness deadline | Stale, a client-side condition | Mark last-known data stale or blank it |

An inaccessible or invalid slot fails the request with its zero-based item index. Temporary unavailability of a valid slot uses Bad quality instead. A client MUST separately indicate Stop or Fault. A good sample describes the stored value and says nothing about whether the controller is running.

Each consumer sets a freshness deadline per read batch or watch group. A reasonable default is three planned **full refresh intervals** for that group, including rotation through other groups. Measure freshness from the original successful poll's **first send time**, using the client's monotonic clock. An exact retry can recover a cached result. Apply its delta once to maintain the baseline but keep the sample stale if already overdue. A successful poll for one group never refreshes another. On link loss mark cached data stale immediately. A timer or communication error never manufactures a process value.

### READ_ENGINEERING

Service 11 requires service 10 and either a directly attached USB editor connection or a [paired Secure TCP editor](#stage-4-paired-secure-tcp). Other endpoints MUST omit service 11 and return `UNSUPPORTED` if asked. Clients MUST refuse engineering reads on any other link even if the peer advertises the bit. Never forward this service through a gateway.

1. Verify the build on the current session. Use the matching compiler's local engineering map for names, types and unsigned 16-bit native watch IDs. It covers routine-private scalar leaves, System fields and compiled variable-index projections. Read the parent integer to display a bit. Keep these IDs out of `BROWSE`, `RESOLVE`, public `READ` and `WATCH`.
2. Send `[buildHash, [engineeringSlot, …]]` with 1 through `maxRead` distinct engineering IDs. Editor profiles allow 16 per request. The firmware checks the supplied hash on every request before looking up any ID. A different 32-byte hash gives `DENIED` with null detail. A malformed hash, empty list or duplicate ID gives `BAD_REQUEST`. Excess count gives `LIMIT`. An unknown ID, a global slot or a bit alias gives `NOT_FOUND` with the item index. Errors return no partial samples.
3. Decode one coherent snapshot using the [READ quality rules](#read-and-data-quality). Samples follow request order and carry BOOL, DINT, UDINT or REAL values. An out-of-bounds current array index or nonfinite REAL produces `[1, null]` for that sample. An identical retry replays the original snapshot. Public and engineering batches can come from different scans.

For example, if the compiled map identifies private BOOL 34 and System.ScanTime DINT 39, a successful read could return `[1, 140, [[0, true], [0, 17]]]`. The IDs in this example apply only to that build.

Native builds that use UDINT or reference `System.OnTime` append a read-only UDINT slot for `System.OnTime`. For other builds, the editor reads the uptime in milliseconds from `STATUS` when that field is visible. This preserves existing slot numbers and build identities.

<a id="usb-command-rules"></a>

### Editor command rules

Services 12–14 require a direct USB editor or the paired Secure TCP editor. Verify the [exact build and directory](#stage-1-editor-preview) on this session and check the individual service bit. Supply the 32-byte `buildHash` on **every** command. Use the matching compiler's unsigned 16-bit native watch ID for a slot. A public directory alone cannot establish engineering access.

Firmware checks the session, transaction, complete argument list, hash and live permissions before acting. It handles one command between scans or against stable stopped state. Success is `[session, tx, 0, [mode, scan]]` after acceptance of the change, with the resulting mode and last completed scan. Ladder logic can overwrite a value on the next scan. Link loss does not undo a write or change mode. Follow the [single-send rule](#one-outstanding-transaction) for every command, including lease renewals and releases.

Editor command failures from this firmware carry null detail. In addition to session and sequence errors, expect the following results.

| Result | Cause |
| --- | --- |
| 1 UNSUPPORTED | Service absent or disabled, including read-only fallback |
| 2 BAD_REQUEST | Malformed arguments, wrong CBOR representation, extra bytes or unknown operation |
| 6 NOT_FOUND | Slot beyond the compiled range |
| 7 DENIED | Wrong build hash, protected or ineligible slot, stale or competing hold |
| 8 TYPE | Parent kind mismatch or operation incompatible with that kind |
| 9 RANGE | Invalid raw value, bit, timer value, requested mode or zero lease |
| 13 MODE | Value or mode command in Fault, or a press or renewal outside Run |

#### WRITE_ENGINEERING

Service 12 accepts `[buildHash, slot, kind, op, raw, bit]` for one writable, fixed global or private scalar leaf. Use its actual parent type as `kind`. Encode `raw` as an **unsigned CBOR integer** in 0 through 4294967295. This field carries a 32-bit pattern instead of the typed scalar encoding used by `READ`.

| op | Action | kind | raw | bit |
| --- | --- | --- | --- | --- |
| 0 | Set value | 0 BOOL, 1 DINT, 2 REAL or 8 UDINT | BOOL 0 or 1, DINT two's complement bits, finite IEEE 754 binary32 bits or unsigned 32-bit value | 0 |
| 1 | Toggle value | 0 BOOL | 0 | 0 |
| 2 | Set bit | 1 DINT or 8 UDINT | 0 or 1 | 0–31 |
| 3 | Toggle bit | 1 DINT or 8 UDINT | 0 | 0–31 |

Bit operations use the parent DINT or UDINT slot and bit 0 is least significant. Firmware computes the new value at commit time. It rejects bit alias IDs, variable-index projections, hardware inputs, System fields, BTN operands, protected SEQ and LLC members and instruction-owned physical signals. SRI/SRO DINT operands follow ordinary live permissions. Timer PRE and ACC must remain in 0 through 2147483647 ms after any operation. A successful ACC write replaces elapsed time for one scan.

Writes in Run and Stop use the existing native live-value setters. They cannot force a pin, change I/O assignments, alter a binding or instruction definition, or modify a rung draft. Cancelling a draft leaves the live change in place.

#### SET_MODE

Service 13 accepts `[buildHash, requestedMode]`. Stop (0) clears System pulses and button holds and applies configured Stop behavior to outputs, including shift registers. Run (1) schedules first-scan initialization. Asking for the current mode succeeds without repeating initialization. Neither request clears a fault. Stop is volatile. Opening the serial port can reset the board, and the preview firmware boots in Run.

#### BUTTON_LEASE

Service 14 accepts `[buildHash, slot, held, lease]` for a compiled BTN target BOOL. Use a CBOR Boolean for `held` and a fresh nonzero uint32 lease ID for each press.

* Press with `true` in Run. Renew with the same lease ID and a **new transaction** while held. The controller expires the hold at 750 ms since the last accepted press or renewal. The editor waits about 187 ms after each acknowledgement before requesting renewal. These commands share the link's single outstanding transaction but do not use the periodic poll interval.
* Release with `false` and the same ID. A mismatched release has no effect. A quick release before the first scan allows the press through for one scan. Another lease cannot take over an active hold, and the last released or expired ID cannot revive it.
* Stop and Fault clear all holds. Session replacement or invalidation clears that session’s holds. Another session cannot renew or release a hold, even with the same lease ID. A USB cable loss may go undetected until the lease expires locally. An exact duplicate frame never renews the timer.

### WRITE

Service 6 is a proposed public directory operation. The [editor commands](#editor-command-rules) have their own arguments and permissions.

`WRITE [[slot, operation, value], …]` accepts 1 through `maxWrite` assignments. Operation 0 sets a scalar of the declared type. Operation 1 toggles a BOOL and requires `null`. Reject repeated destinations. Toggle uses the value at commit time. A server MAY restrict assignments to one item by advertising `maxWrite = 1`.

1. Validate the complete batch before scheduling. Reject the first invalid item in order. Reserve bounded space or return `BUSY` with no effect.
2. At the commit boundary recheck the session, active revision, permissions, mode, ownership, range and type against the running program. Use the existing live-value path. If any entry fails, none take effect.
3. In Run, commit between scans before the next program evaluation. In Stop, commit against stable state. Reject writes in Fault. If the mode changes while a write is queued, cancel the entire batch with `MODE` even if the original mode later returns. Serialize competing commits, including local editor operations. A program change cancels uncommitted work. Do not block the scan on network I/O.
4. Return `[mode, scan]` **after** the batch commits. `scan` is the last completed scan at commit. If the target must wait for the boundary, hold the request pending without occupying the scan loop. A queued request is not a success. Ladder logic, sampled inputs or another authorized client can change the value again.

Controller-side permission is the intersection of publication, authenticated or local role, and the existing live-value rules. Hiding the editor control is insufficient. Enforce the same checks on serial, TCP and local adapters.

* Physical `Input.*` values on hardware are read-only. A simulator MAY separately authorize simulated inputs. `Output.*` remains subject to ownership and normal live-write rules. A live write never changes a pin assignment, forces a pin or suspends ladder evaluation.
* Keep System, SEQ and LLC status, all BTN-owned operands even when released and instruction-owned physical signals protected. LLC controller Demand, Rotate and Reset and unit Ready and Feedback retain ordinary live permissions. SRI/SRO DINT data operands retain ordinary live-value rules. Respect live timer PRE/ACC access, including the integer range 0 through 2147483647 ms. Ladder operand access alone does not determine live permissions.
* Only published fixed scalar leaves can be changed. A live write cannot create a tag, rebind an operand, edit a literal, change a faceplate option or replace a rung. It remains independent of an online draft and survives draft cancellation. Physical I/O changes still require offline configuration and Download in Stop.

## 7. Monitoring

Monitoring is an optional pair of **client-polled** services. The client assigns a group number from 0 through `groups − 1`. All state belongs to that session. Multiple clients never share their baselines.

### WATCH

`WATCH [group, [[slot, deadband], …]]` creates or replaces an entire group. Items are distinct, fixed in the supplied order and limited to `perGroup`. A null deadband means any value change. A non-null deadband must be a finite positive REAL or LREAL of the watched floating type. Reject a deadband on a Boolean or integer.

Validate the request, snapshot reply and worst possible complete `CHANGES` response before replacing the group. Budget for every position changing at once, the widest transaction and scan counters, and the largest value of each declared type. A failed replacement leaves the previous group intact. On success return a full `[mode, scan, samples]` snapshot in item order and use those samples as the baseline. `WATCH [group, []]` clears the group, even if already absent, and returns an empty snapshot. A cleared group consumes no item storage.

### CHANGES

`CHANGES [group]` returns `[mode, scan, changes]`. Each change is `[index, quality, value]` where `index` is the zero-based position in the watch group, **not** the slot. Emit each changed position once in ascending order. An absent group returns `NO_GROUP`.

* Sample the entire group coherently on each accepted poll. An empty list confirms that the group was sampled. It refreshes the freshness deadline even if no values changed. When a poll cannot be served, return `BUSY` instead of a false confirmation.
* Always send quality changes. Repeated Bad samples cause no further changes. On recovery send the current Good value regardless of deadband.
* Compare Good values to the last **reported** Good value. For a deadband `d` report when `abs(current − reported) >= d`, evaluated in binary64. For example a 0.5 deadband with a reported value of 20.0 suppresses 20.3 and reports 20.5. A small target unable to implement the comparison can omit monitoring.
* Update only emitted baselines when caching the complete reply. An exact retry returns those same changes. A lost reply that cannot be recovered requires re-establishing the session and full baselines. There are no partial delta pages or background queues.

A transition can appear and disappear between two polls. Use a latched flag, event counter or application acknowledgement for a pulse that must be observed. A deadbanded value is the last reported value within tolerance.

## 8. Errors and diagnostics

A failure is `[session, tx, result, detail]`. Result 0 is reserved for success. An item index is a zero-based unsigned 16-bit position in a read, assignment list or watch item list. Use null for errors without an applicable item. Do not send free-form exception text. The client can translate each code and include the local peer, operation and tag in its diagnostic log.

| Result | Name | Detail | Meaning |
| ---: | --- | --- | --- |
| 1 | UNSUPPORTED | null | Unknown or disabled service |
| 2 | BAD_REQUEST | index or null | Invalid arguments, operation, duplicate slot or invalid CBOR subset |
| 3 | SESSION_LOST | null | Unknown, expired or invalidated session. Re-identify. |
| 4 | OUT_OF_ORDER | null | Gap or stale transaction. Re-identify. |
| 5 | TX_CONFLICT | null | Transaction number reused with a different payload |
| 6 | NOT_FOUND | index or null | Absent or unpublished key, name or slot |
| 7 | DENIED | index or null | Operation forbidden on visible data or engineering build hash mismatch |
| 8 | TYPE | index or null | Wrong scalar kind, operation for this kind or floating width |
| 9 | RANGE | index or null | Out-of-range or nonfinite value, invalid deadband or command parameter |
| 10 | LIMIT | null | Count, group number, storage or possible reply exceeds a negotiated bound |
| 11 | BUSY | retry delay, 1–65535 ms | No work accepted. After the delay use a new transaction, except for handshake retries. |
| 12 | NO_GROUP | null | Group has no installed watch list |
| 13 | MODE | null | Operation prohibited in this controller mode |
| 14 | NO_PROJECT | null | No active program |
| 15 | INTERNAL | null | Server could not complete the operation and confirms no change |

Process frame integrity, envelope, session and sequence before service lookup. Then check service availability, argument structure and bounds, project and mode, and finally individual items. Report the first failure in request order within a check. Validate before modifying state. A recognized failure on a newly accepted `WRITE` guarantees no commit. If the server cannot establish this, invalidate the session without claiming failure. A session or sequence rejection following an unanswered request cannot settle the earlier outcome. An unknown result is never success. Treat an unexpected reply shape or code as a protocol error and resynchronize.

### DIAGNOSTICS

Return `[uptimeMs, peakScanUs, maxGapMs, overruns, partialTimeouts, badFrames, requests, duplicates, busy]`. All measurements are controller-wide since boot, across RBP sessions. Except for wrapping `uptimeMs`, counters and maxima saturate at `4294967295`. A field that the target cannot measure is null. Zero is a measured zero.

| Field | Measurement |
| --- | --- |
| uptimeMs | Same time base as STATUS, required |
| peakScanUs | Longest completed scan execution time in microseconds |
| maxGapMs | Longest interval between opportunities to service communication |
| overruns | Scans taking longer than the configured scan period |
| partialTimeouts | Incomplete frames abandoned at the link gap deadline |
| badFrames | Rejected framing, CRC or malformed CBOR, excluding partial timeouts and service errors |
| requests | First executions including accepted handshakes and this request, excluding duplicate retries |
| duplicates | Identical request retries coalesced or answered from cache |
| busy | First replies that returned BUSY |

An HMI or editor should also record local round-trip times, retries, unmatched replies, timeouts and reconnects per peer. Distinguish a missing reply from a controller-reported error. Compare deltas over a known interval. A rise in timeouts alone does not establish link saturation.

## 9. Using RBP from ladder

This section describes the proposed `MSG` client contract. No extra wire service is needed. A peer is a configured transport endpoint with expected identity, trust settings and a bounded request queue. Browsing is a commissioning operation. The program stores bindings, never hard-coded session slots.

### Example

A packaging station reads `Global.Batch.Count` from a conveyor into `InfeedCount`. Configure the named peer `Conveyor`, service `READ`, the remote DINT binding, the local DINT destination and a 1000 ms total timeout. An HMI watching the same counter can independently use `WATCH`. Neither consumer requires the controller's ladder source.

| Phase | Required behavior |
| --- | --- |
| Trigger | On a false-to-true rung transition while idle, clear the previous completion and capture settings and any write source values once. A held rung never repeats. Ignore edges while busy. |
| Queue | Reserve one bounded operation. If full, consume the trigger, clear any prior completion and set `.ER` with local error 256 without sending. The deadline includes queue time, setup, retries and the reply. Never block the scan. |
| Exchange | Confirm the peer and project. Resolve keys against the active catalog. Check types, permissions, limits and local destinations. Submit one READ or one atomic WRITE using the same rules as an HMI. |
| Commit | On a successful read, require all Good samples and distinct, writable, fixed local leaves with matching scalar types. Recheck the active rung generation, local permissions and ownership. Apply all destination values together at a scan boundary. A write completes only on a confirmed remote commit. |
| Failure | Preserve previous destinations, report the error and mark the result invalid. Ignore late completions. On Stop, Fault, cancellation, restart or program change discard uncommitted local results. A remote write already sent may still have taken effect. |

The proposed `MESSAGE` instance exposes controller-owned status fields that ladder logic can read. They include `.EN` (last evaluated rung condition), `.BUSY` (pending), `.DN` (confirmed success), `.ER` (failed), `.ERR` (DINT reason) and `.RTT` (DINT milliseconds for the final wire attempt, zero if unavailable). Publish status together at a boundary. Hold completion until the next rising edge evaluated while idle. `.DN` and `.ER` are mutually exclusive. Reserve 0 for success, 1–15 for server results, 256 for local queue full, 257 for deadline, 258 for link failure, 259 for unknown write outcome, 260 for a binding or type mismatch, 261 for bad sample quality and 262 for cancellation. Unknown write outcome takes precedence after an unconfirmed transmission.

Peer selection, service, bindings, timeout and faceplate options are rung definitions. Use **Edit Rung → Verify → Apply** on targets supporting that edit, with independent controller validation against the active revision. Otherwise use the offline editor and stopped deployment. Keep target restrictions, including ESP32 VM Limited, intact. An HMI write changes a live value only.

## 10. Implementation and migration

### Proposed resource budgets

See [preview limits](rbp-preview.md#preview-limits) for the current implementation. Current USB Lite builds support the [Stage 6 editor](#stage-6-board-support) with a flash directory and 200 ms polling.

The figures below are design targets for firmware experiments. Measure total flash, static RAM, stack headroom, peak scan, monitor gaps and throughput with realistic projects before declaring board support. Each connection needs independent parsing, replay and watch state.

| Candidate | Request / reply bytes | Read / write count | Starting poll | Suggested features |
| --- | --- | --- | --- | --- |
| Nano, Uno, Pro Mini | 76 / 128 | 8 / 1 | 200 ms | One serial session, flash directory, single editor writes |
| Mega | 128 / 256 | 16 / 4 | 200 ms | Serial, directory, optional small watch groups |
| ESP32 | 512 / 1024 | 32 / 16 | 125 ms | USB, authenticated TCP, directory, watches and diagnostics |
| Simulator | 2048 / 4096 | 128 / 128 | 100 ms | Local TCP, directory, watches and diagnostics |

For the compact profile, at the widest transaction number a read of eight 16-bit slots uses at most 41 payload bytes. The corresponding eight widest Good samples need at most 112 reply bytes. Eight changed positions need at most 120 bytes when their indices fit in one byte. Eight watch items with binary64 thresholds can require 124 request bytes. Choose smaller groups, even when count limits would allow eight. The frame adds eight bytes in either direction.

### Coexistence

The [simulator and legacy ESP32 VM](controller-protocol.md) use controller protocol v2 with a four-byte length. Current Native Code monitoring uses RBP on every supported board. Treat the selected protocol as part of the endpoint configuration. Commands with the same number in different protocols have different meanings.

* Use the [Stage 7 migration rules](#stage-7-hardware-migration) for older projects. Never send speculative traffic to an unknown controller or fall back to another protocol after a timeout. Explicit USB provisioning retains its own identity check.
* Keep existing TCP port 47632 available to configured legacy deployments. Simulator RBP lifecycle must be independent from the current simulator adapter's stop-on-last-client behavior.
* Translate native slot values and simulator UUID paths through the same typed live-value interface. Network sessions keep independent replay and watch state. The paired ESP32 editor and optional reader use separate ports.
* A legacy simulator write acknowledgement can mean queued. A bridge MUST wait for confirmation of application or omit `WRITE`. It must not infer commitment by observing a coincidentally equal value. Never advertise replay or access guarantees the entire path cannot enforce.

Run the read-only fixtures against the simulator, serial and network targets. Exercise editor commands over USB and paired Secure TCP separately, including stale sessions, lost replies and failed boot storage. Public `WRITE` and `MSG` require their own commit and recovery tests. Keep admin services, change streams and cyclic exchanges independently versioned if introduced later.

## 11. Conformance

An RBP 1.0 implementation declares its link bindings, mandatory services, optional service pairs, supported scalar types, resource limits and permission model. It MUST implement all advertised behavior, return `UNSUPPORTED` for disabled services and enforce the same checks on every transport. Conformance here means compatibility with this draft. There is no formal certification.

### Worked read

In the [example trace](rbp-v1-vectors.json), transaction 6 reads `Output.Fan_Command` in slot 2. The controller is in Run at scan 140. The sample is Good and true.

```text
Request  [h'0102030405060708', 6, 5, [2]]
Frame    52 42 01 00 00 0e 84 48 01 02 03 04 05 06 07 08 06 05 81 02 b5 56

Reply    [h'0102030405060708', 6, 0, [1, 140, [[0, true]]]]
Frame    52 42 01 01 00 14 84 48 01 02 03 04 05 06 07 08 06 00 83 01 18 8c 81 82 00 f5 20 be
```

The trace is a fictional fan controller with three published scalar roots. Their root UUIDs consist of sixteen repeated bytes `22`, `33` and `88` hex for slots 2, 3 and 8 respectively. Device identity and clock values are illustrative. A real controller supplies its own nonce echo, session, data, timing and CRC. Transaction 10 attempts a two-value write whose second item is read-only. Neither value may change. Transaction 11 toggles once. Repeating its identical frame must return its cached reply and keep the new value.

### Using the fixtures

The JSON array `frames` contains ordered request/reply pairs. The last three pairs marked `isolated` are independent of the fan session. Transaction 42 reads LINT, ULINT, REAL, LREAL and DINT in that order. Transaction 4294967295 reads eight ULINTs at the highest slot numbers. Transaction 99 requests a deliberately unknown service 99, a valid envelope outside the known service union. Its expected result is `UNSUPPORTED`. The `cbor` field uses diagnostic notation with `_2` for binary32 and `_3` for binary64. Spaces in `hex` separate bytes. The `invalid` cases are independent replacements for request 6 after a fresh replay through transaction 5.

1. Decode the hex, verify direction and major, check `N = frame length − 8` and recompute the CRC over all but the final two bytes.
2. Decode exactly one CBOR item and match it to the requested service or the failure rule in the [schema](rbp-v1.cddl). Compare types and widths as well as values. Contextual checks such as a live session, unique slots and exact tag type are additional to the schema.
3. Re-encode the item, header and checksum. Require byte-for-byte equality. For negative cases check the specified failure and verify there is no partial effect.

### Acceptance checks

| Scenario | Required observation |
| --- | --- |
| Stream boundaries | Deliver every frame byte by byte, then in combined reads. No command executes twice. A frame that fails integrity checks never executes. Serial accepts a fresh frame after consuming a failed CRC or observing a 250 ms gap. |
| Bounds | Exercise maximum slots, widest scalars, malformed lengths, excess depth, invalid UTF-8, extra fields and partial timeouts. Memory and processing stay bounded. |
| Session isolation | Two clients on a capable endpoint use the same transaction and group numbers independently. A new session cannot read or mutate the old watch baseline. |
| Binding changes | Reorder slots, rename a tag, recreate a name with a new UUID and revoke a permission. Stale traffic never touches the new occupant. |
| Editor build verification | Change a rung while retaining every public entry. The editor rejects the changed build even when the catalog matches. Recheck the build and directory on a fresh session. |
| Engineering isolation | Reject a wrong build hash, a stale session, invalid IDs and duplicate IDs. Read a dynamic projection with an invalid index as Bad. Verify that public reads and watches cannot select engineering slots and that read-only links never carry engineering reads. |
| Editor controls | Verify value, timer, bit, mode and lease permissions. Confirm each client command is sent once. Inject duplicate frames at the firmware and check for a single toggle and an unchanged lease deadline. Stop, Fault, expiry and session replacement must clear holds. |
| USB boot state | Reboot with the same nonce and reject the prior session. Exercise journal rotation, occupied or corrupt storage, exhausted counters and failed writes. Controls must stay disabled on failure while reads continue. |
| Combined ESP32 | Interleave USB commands and two TCP watches using identical group numbers. Check shared device and build IDs, distinct session IDs, independent replay, and USB lease continuity across a reader reconnect. |
| Paired ESP32 | Reject unpaired, wrong-role and mismatched peers. Verify that a failed handshake never opens a plaintext editor path. Test simultaneous USB, paired TLS and optional Standard TCP. Reuse lease IDs across links and verify ownership. Replace and revoke the pairing during monitoring, then reboot and check that the displaced client cannot reconnect. |
| Project recovery | With storage disabled, verify service 15 is absent. With storage enabled, recover over USB and paired TLS, including when controls are unavailable. Verify all plaintext network sessions refuse it. Test 96-byte and 192-byte boundaries, invalid reply limits, malformed offsets, changed totals, interrupted transfers, bad digests, excessive expansion and a valid archive for a different build. Check both Nano bootloader choices and reject option 2 on other boards. |
| Directory edge | Start at null, page across gaps, include slots 0 and 65535, resolve case variants and reject hidden slots even when addressed numerically. |
| Atomicity | Deny the second item of a write. Verify the first is unchanged. A mode transition before commit produces `MODE`. A revision change invalidates the session. Neither permits a queued write to commit. |
| Lost replies | Drop the first toggle reply and the first changed-values reply. Identical retry gets the original reply. Different bytes with the same transaction fail. Reboot prevents replay. |
| Quality | Exercise Bad → Good, movement below and at a deadband, held values in Stop and an overdue group. No stale value becomes a false zero. |
| Resource pressure | Saturate the work queue, stall a reader and disconnect a peer. Confirm bounded BUSY responses, continued scans and independent client progress. |
| Permissions | Try wrong-role access, untrusted TLS peers, physical input writes, protected operands and an old manifest. No bypass through slots or transport selection. |
| MSG lifecycle | Hold the trigger high, exceed the deadline and replace the program mid-flight. One edge initiates at most one operation and late replies cannot update new destinations. |

### Design references

The common service model draws on [ODVA's CIP overview](https://www.odva.org/technology-standards/key-technologies/common-industrial-protocol-cip/). Name selection and short handles follow the idea in [Beckhoff's symbolic access example](https://infosys.beckhoff.com/content/1033/tcadsdll2/12470792331.html). The monitoring design borrows from [OPC UA data-change filters](https://reference.opcfoundation.org/specs/OPC-10000-4/7.22.2) and [Sparkplug's initial values and report-by-exception model](https://sparkplug.eclipse.org/specification/version/3.0/documents/sparkplug-specification-3.0.0.pdf#page=19). Numbered failures and bounded replay draw on [Modbus exception codes](https://www.modbus.org/docs/Modbus_Application_Protocol_V1_1b3.pdf#page=48) and [CoAP duplicate detection](https://www.rfc-editor.org/rfc/rfc7252.html#section-4.5). RBP defines its own codes, thresholds, transport and session behavior.
