# Controller protocol v2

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

## Native Code monitor

The Native Code monitor uses the same wire format over USB serial and, for ESP32-DevKitC-32, Wi-Fi TCP. A frame starts with `4C 50` and a one-byte payload length, then a definite-length CBOR array. A request is `[sequence, command, ...arguments]` and a version 4 or 5 response is `[sequence, command, mode, scanCount, payload]`. Mode is 0 for Stop, 1 for Run, and 2 for Fault. Version 3 replies report a Boolean fault flag in the mode field. The monitor identifies the compiled build before the editor reads or writes values. The editor requests numeric slots for visible values in batches of up to eight. Version 5 adds four read-only System slots after the user watches. Both transports share the same commands for Identify, Read Values, Write Value, and momentary button leases. Wi-Fi provisioning is a separate USB-only operation.

Version 4 supports Set Mode (`[sequence, 4, requestedMode]`). Request 0 to stop or 1 to run. The controller processes the transition between scans and acknowledges its resulting mode. For this command, the reply payload is 0 for accepted, 2 for an invalid mode, or 3 for a faulted controller.
