# Controller protocol v2

> Controller v2 runs the simulator and legacy ESP32 VM. Current source builds use [RBP](rbp-preview.md) with `RB` frames for all Native Code monitoring. The `LP` identity exchange remains part of [ESP32 USB setup](#native-code-monitor). RBP editor controls include private and System reads, live writes, Run/Stop and momentary button holds. They require [direct USB](rbp-preview.md#usb-controls-in-the-editor) on a supported AVR or ESP32 board, or [paired Secure TCP](rbp-preview.md#secure-tcp-on-esp32) on a supported ESP32.
>
> The ATmega328P boards use RBP Lite. Current Lite firmware supports the same USB editor commands with 76-byte request and 128-byte reply payload limits. It reads up to eight values per request and omits `WATCH` and `CHANGES`. [Optional project recovery](rbp-v1.md#stage-5-project-recovery) uses 96-byte chunks on Lite. Older firmware may offer fewer services. Check the advertised service mask on each connection.
>
> All supported ESP32, ESP32-C3 and ESP32-S3 boards start with USB only. Enabling Wi-Fi adds one paired Secure TCP editor and an optional Standard TCP reader alongside USB. Standard TCP has no authentication or encryption. Use it only on an isolated subnet. Simulator sharing and the separate 38-pin DevKitC TLS bench also expose read-only global values.
>
> Select the protocol before connecting. [RBP services](rbp-v1.md#4-service-directory) 10 and 11 identify the build and read engineering values. Editor services 12, 13 and 14 write a live value, set the controller mode and manage a button hold. On the Mega 2560 and supported ESP32 boards, service 15 retrieves an [optional editable project](rbp-v1.md#stage-5-project-recovery) over direct USB or paired Secure TCP where available. Controller v2 assigns these numbers differently. After a timeout, never switch protocols or automatically repeat an RBP control command. Check the actual value or mode after reconnecting.

The desktop editor and Simulator use request and reply messages over TCP. Legacy ESP32 VM Limited firmware implements the same framing and has a configurable hardware port that defaults to `47632`. A frame is a 4-byte unsigned big-endian payload length followed by one CBOR array. The current desktop framing limit is 1 MiB. Use definite-length arrays. UUID fields are 16-byte CBOR byte strings in standard UUID byte order. Each request starts with its ID and command number. Each reply repeats the request ID, then a CBOR Boolean indicating success. See [Native Code monitor](#native-code-monitor) for current hardware targets.

## Commands

In the table, `id` is the request ID. Arrays shown below use CBOR diagnostic notation.

| Command | Request | Successful reply |
| --- | --- | --- |
| Identify | `[id, 1]` | `[id, true, 2, runtimeVersion, bytecodeVersion, revision, limits]` |
| Read status | `[id, 2]` | `[id, true, status]` |
| Run | `[id, 4]` | `[id, true]` |
| Stop | `[id, 5]` | `[id, true]` |
| Clear Fault | `[id, 6]` | `[id, true]` |
| Verify Online Change (reserved) | `[id, 10, changeJson]` | `[id, true]` when enabled |
| Apply Online Change (reserved) | `[id, 11, changeJson]` | `[id, true]` when enabled |
| Download | `[id, 12, expectedRevision, projectJson]` | `[id, true]` |
| Upload | `[id, 13]` | `[id, true, projectJson]` |
| ReadValues | `[id, 14, [reference, …]]` | `[id, true, [scalar, …]]` |
| WriteValues | `[id, 15, expectedRevision, [write, …]]` | `[id, true]` |
| UpdateWatch | `[id, 16, expectedRevision, pollMs, [removedHandle, …], [addition, …]]` | `[id, true, status, [[handle, scalar], …]]` |
| ReadChanges | `[id, 17]` | `[id, true, status, [[handle, scalar], …]]` |
| Set Momentary Button | `[id, 18, expectedRevision, instructionId, leaseId, held]` | `[id, true]` |

An application error is `[id, false, message]`. For WriteValues it is `[id, false, message, failedIndex]`, where the index starts at zero and `-1` identifies an error affecting the entire request. Invalid framing or malformed CBOR ends the connection.

The built-in Simulator disables Verify Online Change and Apply Online Change, including online tag creation. These command numbers remain reserved for the online-edit engine. The Simulator accepts program changes through Download in Stop and continues to accept live value requests.

`status` is `[revision, mode, scanCount, faultOrNull, programSignatureOrNull]`. Mode numbers are 0 for Stop, 1 for Run, and 2 for Fault. A fault is `[routineId, rungId, instructionId, message]`. The revision is the all-zero UUID when the controller is empty. The program signature is a text hash of logic and tag definitions for comparing the open project to the controller project.

`limits` is `[minimumPollMs, defaultPollMs, maximumPollMs, maxBatchValues, maxWatches, maxReferenceDepth, maxClients]`. The simulator advertises `[50, 100, 5000, 128, 512, 32, 4]`. Clients use the advertised bounds when choosing request sizes and timing.

## Live values

- A `reference` is `[routineId, tagId, [step, …]]`. Use the all-zero routine UUID for Global scope. A step is `[0, memberUuid]`, `[1, fixedIndex]`, `[2, indexTagUuid]`, or `[3, bitNumber]`. Array indices and bit numbers start at zero.
- A `scalar` is a native CBOR Boolean, integer, float, or `null` for an unavailable reading. Integer values use the CBOR integer encoding, including for unsigned 64-bit PLC values. REAL and LREAL values travel at their declared 32-bit or 64-bit width. The destination type controls the valid value range on writes.
- ReadValues returns one value for every reference in request order. Mixed routine scopes are supported in a batch.
- A `write` is `[reference, 0, scalar]` to assign or `[reference, 1]` to toggle a Boolean. All entries are validated as a group and applied in request order. While running, a success reply acknowledges a batch queued for the next scan boundary. In Stop, it is applied before the reply. Fixed-index elements and bits are valid write targets. Variable-index references support reads.

For request 42, a successful read of two Boolean values could return `[42, true, [true, false]]`. The complete frame in hex is `00 00 00 07 83 18 2A F5 82 F5 F4`.

Set Momentary Button uses a fresh lease UUID on each press and the same UUID on renewals and release. The controller latches the BTN operand on the first held request in Run. Renewals extend the 750 ms controller-side deadline and preserve the tag's current value, so an OTU remains effective. Release, expiry, Stop, Fault, and a program replacement clear the BTN operand. This command is available in ESP32 bytecode version 3 and simulator bytecode version 6 or later.

BTN passes incoming rung power only while its operand is true at that point in the scan. This behavior starts in ESP32 bytecode version 6 and simulator bytecode version 7.

## Watches

Each TCP connection owns its handles and last-reported values. An `addition` is `[reference, deadbandOrNull]`. UpdateWatch removes the named handles and returns the new handles and current values in addition order. ReadChanges samples the current watch list and reports values that differ from that client's last reply. A positive real deadband reports the next value at or beyond that distance from the last reported value. The status is returned even when the list of changes is empty.

The client sets its polling cadence using the advertised range. The simulator can answer an early ReadChanges request with status and an empty change list. Updating the watch list returns new baselines immediately. Watch comparison happens on request, outside the scan. Short-lived transitions can occur between requests.

A new project revision or signature invalidates the connection's handles. A request racing with a project change can return the current status with an empty watch list. The client uses that status to rebuild its watch set. Closing the connection releases its handles and baselines.

## ESP32 program images

The DevKitC firmware adds one optional Identify field after `limits`. It sends `["esp32-plc-image/1", "esp32-devkitc-32", 1, maximumImageBytes]`, containing the image format, board profile ID, profile revision, and supported image size. For this endpoint, Download sends a CBOR byte string containing the compiled image in place of `projectJson`. The simulator continues to use the original text form. The editor checks the board profile before packing an image.

The firmware validates the entire image before replacing the installed program. Download requires Stop and the expected active revision. A successful reply acknowledges the image saved in flash and selected in Stop. The image contains typed scalar slots, ladder bytecode, source IDs, and digital pin mappings. Refer to the [firmware build instructions](../firmware/README.md) for the packer and board support.

ESP32 firmware 0.9.0 accepts a project package in the same Download byte string. The package is `PLCP`, a 32-bit little-endian image length, the original `PLC1` image, and a gzip-compressed UTF-8 project document. The complete package must fit the advertised image byte limit. It replaces the saved image and editable project together. Upload returns `[id, true, gzipProjectBytes]` when the active program has a saved project document. The editor checks the revision and signature before adopting it. The document carries the values saved at download time. Live values are available through the usual read and watch commands. Editor target settings and network credentials are excluded from the transferred document.

Firmware advertising bytecode version 2 accepts a shift-register output table after the digital pin mappings. Its descriptors identify the data operand, pin mappings, bit count, relay polarity, and Stop and Fault patterns. Programs that use the original instructions retain the original image layout.

Firmware advertising bytecode version 4 exposes `System.ScanTime` as a read-only DINT in microseconds. It is available through ReadValues and watches with global scope, system tag UUID `00000017-0000-0000-0000-000000000000`, and member UUID `00000027-0000-0000-0000-000000000000`. An ESP32 image can include the corresponding DINT slot when the ladder reads it. The slot starts at zero and the firmware updates it after each completed Run scan.

Firmware advertising bytecode version 5 adds ONS and numeric instructions. ONS uses a standard writable BOOL reference. An image with numeric operations appends a 16-bit count and 20-byte operation descriptors after the shift table. If the program has no shifts, it uses a zero shift count before the numeric table. Each numeric descriptor has a 16-bit destination reference and two 9-byte sources. Each source has a kind byte followed by a little-endian 64-bit payload. The kinds are 0 for a tag reference, 1 for a nonnegative integer, 2 for a negative integer magnitude, 3 for an IEEE 754 double, and 255 for MOV's unused second source. Comparisons use `0xFFFF` for the destination.

Bytecode version 7 uses bit 15 of the numeric descriptor count for nearest-even arithmetic. The lower bits still hold the count. With the flag set, source kind 4 carries an exact fraction. The low 32 bits hold a signed numerator and the high 32 bits hold a positive denominator no greater than `INT32_MAX`. The fraction kind preserves the decimal intent of literals such as `2.0` even when the denominator is 1. Integer-only division still truncates. Images with the flag clear retain legacy conversion behavior.

<a id="native-code-monitor"></a>

## Native Code USB setup

The editor uses RBP for monitoring and stored project transfers on all supported boards. During ESP32 Wi-Fi setup, a separate USB Identify exchange checks the flashed build before `LN` network provisioning. Setup never opens a second live monitor or negotiates a fallback after a failed RBP connection.

A setup identity frame starts with `4C 50` (`LP`) and a one-byte payload length, then a definite-length CBOR array. The maximum reply payload is 128 bytes. The request is `[sequence, 0]` and the reply is `[sequence, 0, mode, scanCount, identity]`. The identity is `[7, buildId, 0]`. The final field stays zero even when RBP stores a project. The setup client verifies the sequence, command, framing and expected 64-digit hexadecimal build ID. See [hardware migration](rbp-v1.md#stage-7-hardware-migration) for the connections used after setup.
