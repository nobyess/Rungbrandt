# Regression checks

From the repository root, run the checks with the .NET 10 SDK.

```powershell
dotnet run --project tests/LadderEditor.RegressionTests
```

The runner checks project and target round-trips, save and undo snapshots, legacy import, simulator online edits, operand picker rules, cross-routine diagnostics, integer analog mappings, build and download artifacts, and ESP32 preflight. It verifies current RBP archives against the running build ID and rejects a mismatch. It reports each check and exits with a failure status if any check fails.

It also loads the same embedded projects as **Help → Examples** and runs them in the simulator. The checks exercise the traffic light cycle, car wash stages, pump rotation and failover, room temperature and fan speed limits, batch counting and reset, and the fan proof alarm.

Instruction checks cover SEQ instance state, stepping, reset and loop behavior, plus OSF startup, release pulses, shared-word bits and online rebinding. MOD, ABS and SCP checks include signed results, reversed and extrapolated ranges, live limits, rounding, and fault handling.

MIN, MAX and CLAMP checks cover mixed numeric types, exact integer comparisons, equal limits and invalid live limits. HYS checks cover both switching directions, holding the output between thresholds, false rungs, and applying Reverse while preserving live values.

## RBP simulator preview

```sh
dotnet run --project tests/LadderEditor.RbpTests
```

The runner starts temporary read-only loopback listeners on OS-assigned ports. It checks published paths and stable keys, fixed indices, type widths, filtering, concurrent sessions, CRC rejection, retries, pagination and stale slots after a new download. It also tests the Explorer and console polling loops across a reconnect, rename, reorder and incompatible replacement. See [the two-process check](../docs/rbp-preview.md) to exercise Explorer against the desktop simulator.

<a id="rbp-client-and-avr-firmware"></a>

## RBP client and native firmware

```sh
dotnet run --project tests/Rbp.ClientTests
dotnet run --project tests/LadderEditor.MegaRbpTests
dotnet run --project tests/LadderEditor.MegaRbpTests -- --firmware
dotnet run --project tests/LadderEditor.MegaRbpTests -- --soak
dotnet run --project tests/LadderEditor.MegaRbpTests -- --arduino-cli arduino-cli
```

The client tests replay the draft’s wire examples over a scripted duplex stream. They cover serial disconnection during reads and writes, malformed replies, lost change replies, quality, bad indices, deadbands and byte counts. The [Stage 1 editor checks](../docs/rbp-v1.md#stage-1-editor-preview) verify the 32-byte build ID, USB startup retries and engineering slot encodings. The [editor command checks](../docs/rbp-v1.md#editor-command-rules) cover wire encoding, capability checks, build verification, cancellation, explicit rejection and missing or malformed confirmations. A lost reply to any of services 12–14 must end the session without resending the command. A loopback peer advertises engineering services over plaintext TCP to verify that the client refuses to send them. The simulator suite also fills eight watch groups and checks that the 1,025th tag still receives regular reads alongside telemetry.

The firmware suite checks the three Mega profiles, both classic Nano bootloader settings, the Uno R3, the 5 V 16 MHz Pro Mini, the 38-pin ESP32 DevKitC USB build and USB defaults and migration from pre-RBP projects. Use `--firmware` with g++ or `CXX` to exercise generated C++ with virtual time, interrupted frames, stalled output, lost replies and a rebuilt tag directory.

- **Editor verification** changes a private rung without changing the public directory. The editor must reject the mismatched build. The matched session exercises visible watch groups, private and System reads, bad quality, stale values and diagnostics.
- **AVR and DevKitC USB** check the native slot map, including IDs above 255, gaps for bit aliases and variable array indexes. The harness tests invalid hashes, duplicate and unknown IDs, session loss and exact retries. An invalid current index produces a Bad sample. Public reads and watches must reject private IDs.
- **USB controls** exercise live BOOL, DINT, UDINT, bit, REAL and timer writes, native slot protections, malformed requests, Run/Stop and Fault. The editor serializes polls and commands, drops stale values, cancels a queued renewal on release and prevents a queued command from following a lost reply.
- **Unsigned math and time** compare simulator and generated Nano and ESP32 code at the signed and unsigned 32-bit limits. Cases include bit 31, both rounding modes, overflow, out-of-range indexes and `System.OnTime` rollover.
- **Button leases and duplicate frames** exercise quick taps, renewal, competing IDs, release, Stop and session invalidation. The harness injects duplicates directly into firmware. An identical transaction must return the original reply without repeating a toggle or extending the 750 ms deadline.
- **Restart protection** uses simulated 1 KiB EEPROM on ATmega328P, 4 KiB EEPROM on Mega and DevKitC NVS. Check journal rotation, occupied and damaged records, exhausted counters and storage errors. Reboot with the same handshake nonce and reject old traffic. Failed persistence must leave service mask `0x71F` on Lite or `0x7DF` on larger boards (`0x471F` or `0x47DF` with a stored project), reject commands with `UNSUPPORTED` and preserve public and private reads.
- **[Stage 3 USB and Standard TCP](../docs/rbp-v1.md#stage-3-usb-and-standard-tcp)** is a bench-only fixture that interleaves partial USB frames and two simulated readers. Check shared device and build IDs, separate session IDs, masks, watches and replay. Both readers see USB changes but cannot issue controls or cancel a USB button hold by reconnecting.
- **[Stage 4 paired Secure TCP](../docs/rbp-v1.md#stage-4-paired-secure-tcp)** exercises the editor with the optional reader enabled and disabled. The C++ harness checks distinct session IDs and capabilities, private reads, duplicate command replay and competing button leases. A loopback TLS relay exercises the paired editor against the simulated firmware. The physical test below covers the ESP32 TLS listener.
- **[Stage 5 project recovery](../docs/rbp-v1.md#stage-5-project-recovery)** uses `Rbp.ClientTests` for offset, length, cancellation, interruption and transport checks. Run the Mega suite with `--firmware` for generated controller code, including a USB archive above 64 KiB and a DevKitC with simultaneous USB, paired TLS and an unpaired reader. Check the final partial chunk, duplicate replies and invalid offsets. The plaintext reader must neither advertise nor accept service 15.
- **RBP Lite on Nano, Uno and Pro Mini** checks eight-value reads, live controls, button leases and the absence of watch groups. USB recovery reads optional archives in 96-byte chunks and verifies the build ID and Nano bootloader selection. A full engineering read with eight slot IDs above 255 and the largest transaction ID must fit the 76-byte request and 128-byte reply budgets. The Nano editor test checks discovery, path limits, reconnects and polling with ordinary reads. The editor directs users with older read-only Lite firmware to RBP Explorer.

A 64-tag Mega comparison drives two copies of the firmware through the same 300 polls. It checks reconstructed values against full reads and counts request and reply bytes, including watch setup. Use `--soak` for 9,000 polls at 200 ms of virtual time each. This measures protocol behavior over 30 simulated minutes. Test physical USB timing and cable loss separately.

The optional `--arduino-cli` argument takes an executable name or path and requires Arduino AVR Boards. It compiles the AVR profiles. The ESP32 compilation commands are below. None of these checks opens a physical port or flashes a controller.

For a [USB bench check](../docs/rbp-preview.md#try-it-over-usb), record both the client and controller counters before and after the run. On Lite, the host test checks the 180 microsecond spacing between successive reply bytes. A real adapter can still drop bytes. Compare client timeouts and retries with controller duplicates, bad frames and scan overruns. Confirm the tag keys after reconnecting.

<a id="esp32-network-bench"></a>

## ESP32 USB and network bench

```sh
dotnet run --project tests/LadderEditor.Esp32RbpTests
dotnet run --project tests/LadderEditor.Esp32RbpTests -- --usb-sketch artifacts/esp32-usb/RbpUsb
arduino-cli compile --fqbn esp32:esp32:esp32:FlashSize=4M,PartitionScheme=default artifacts/esp32-usb/RbpUsb
dotnet run --project tests/LadderEditor.Esp32RbpTests -- --standard-tcp-sketch artifacts/standard-tcp/RbpStandard
arduino-cli compile --fqbn esp32:esp32:esp32:FlashSize=4M,PartitionScheme=default artifacts/standard-tcp/RbpStandard
dotnet run --project tests/LadderEditor.Esp32RbpTests -- --combined-sketch artifacts/esp32-combined/RbpCombined
arduino-cli compile --fqbn esp32:esp32:esp32:FlashSize=4M,PartitionScheme=default artifacts/esp32-combined/RbpCombined
dotnet run --project tests/LadderEditor.Esp32RbpTests -- --secure-sketch artifacts/esp32-secure/RbpSecure
arduino-cli compile --fqbn esp32:esp32:esp32:FlashSize=4M,PartitionScheme=default artifacts/esp32-secure/RbpSecure
dotnet run --project tests/LadderEditor.Esp32RbpTests -- --dual-sketch artifacts/esp32-dual/RbpDual
arduino-cli compile --fqbn esp32:esp32:esp32:FlashSize=4M,PartitionScheme=default artifacts/esp32-dual/RbpDual
dotnet run --project tests/LadderEditor.Esp32RbpTests -- --archive-sketch artifacts/esp32-archive/RbpArchive
arduino-cli compile --fqbn esp32:esp32:esp32:FlashSize=4M,PartitionScheme=default artifacts/esp32-archive/RbpArchive
dotnet run --project tools/RbpEsp32Bench -- --self-test
```

The ESP32 generator checks USB defaults, migration of older targets, distinct build identities and a common public catalog for the unmapped sample. The USB-only profile disables Wi-Fi. Secure TCP builds support USB and paired network controls. Both `--dual-sketch` and `--archive-sketch` enable an unpaired reader alongside Secure TCP. The latter also embeds an editable project. The `--standard-tcp-sketch` and `--combined-sketch` fixtures exercise reader isolation on the bench only. The editor offers paired Wi-Fi with up to one optional reader. The Arduino CLI commands compile each profile locally with the Espressif ESP32 core. None of these steps flashes a board.

The ESP32 suite also round-trips stored projects for all AVR profiles and all supported DevKitC connection options. It checks that storage is opt-in, Standard TCP-only builds exclude archives, and recovery restores the target and ports while keeping local credentials separate. A bad digest, changed port metadata, oversized transfer or wrong build ID must fail verification.

The pairing tests check certificate roles, project and target isolation, controller key matching, timestamps, USB provisioning chunks and revocation frames. Windows also tests protected local credential storage in a temporary directory.

The bench self-test checks ephemeral certificate chains, USB provisioning bytes and traffic light snapshots at timer boundaries. The client suite tests Standard TCP, changed device rejection, both mutual TLS versions and failed pairings on loopback. The Mega suite's `--firmware` checks exercise USB setup, subnet filtering and two simulated network clients using overlapping watch IDs, independent baselines, replay, expiry and slot reuse. They verify that Standard TCP reports the same build ID as USB setup, the TLS bench retains its original services and both read-only network profiles reject engineering reads and controls.

For a physical test, use a USB-only, unwired board and an isolated test subnet. Flashing replaces the current sketch. Follow the [paired Secure TCP walkthrough](../docs/rbp-preview.md#secure-tcp-on-esp32) on a 38-pin DevKitC.

1. Leave Standard TCP disabled. Confirm that **OK** connects the editor over USB, then disconnect and connect to the verified IP over Secure TCP. Confirm that Explorer cannot use the secure port as a plaintext reader.
2. Download again with **Standard TCP (read only)** enabled on a separate port. Watch the timer in Explorer as the paired editor changes its preset. Verify that the editor never falls back to the reader port.
3. Disconnect the editor. With Explorer still monitoring, revoke the pairing over USB and confirm loss of both network services. Restart the board, check that USB control remains available and pair again without downloading. If using a second PC, verify that replacing the editor identity rejects reconnection from the old PC.

See [Standard TCP in Explorer](../docs/rbp-preview.md#standard-tcp-on-esp32) to check the optional reader or the [TLS bench instructions](../docs/rbp-esp32-bench.md) for the separate read-only TLS firmware.

### Check project recovery in the editor

Use an unwired test board with permission to replace its program. Keep a backup of the original project. For Wi-Fi profiles use an isolated network.

1. Follow [Store Project In Download](../docs/rbp-preview.md#recover-a-stored-project). Verify that the option stays disabled on Lite. On the Mega or ESP32, check that storage starts off, then enable it and download. Confirm **Upload** appears over USB and, on a paired build, Secure TCP. Check both reader settings.
2. Change a live timer value with outputs unmapped. Upload the stored project, save a copy, and check that the saved preset still matches the original download. Check live readings separately. Confirm the editor rejects a connection to the Standard TCP reader port.
3. Disconnect and start a blank project. Add the matching board and leave Wi-Fi off. Choose **Connect** on the COM port and check **Project Mismatch → Upload**. Cancel once and confirm the current file stays open. Retry and recover. Check ladder, comments, saved values, active board mapping, monitor and ports. Verify that Wi-Fi credentials and private keys were never transferred.
4. On the paired computer, open another revision of the same project and target. Verify recovery over Secure TCP. A PC without the pairing must use USB. Repeat with storage disabled on a new download and confirm that Upload disappears.
5. Open a saved project from before RBP, then one from each earlier Standard TCP profile. Verify each opens with USB only. Confirm a saved Secure TCP project retains its settings. See [upgrading older firmware](../docs/rbp-preview.md#upgrading-older-firmware).

## Arduino tool discovery

Run the desktop tool discovery checks on Windows or Linux with the .NET 10 SDK.

```sh
dotnet run --project tests/LadderEditor.ToolchainTests
```

The runner uses temporary copies of its own executable to simulate multiple Arduino CLI installations. It checks configuration paths with spaces, board and core discovery, missing tools, selection priority, build identity, settings persistence and cancellation. A counting provider verifies that startup and Arduino Setup and Add Target share discovery, target status reads run no commands, and a fresh build check takes precedence over late discovery results. The fake CLI also records a simulated upload and checks that a configuration change blocks reuse of a previous build. This suite requires no Arduino software, attached controller or desktop session. CI runs the .NET suites on Windows and Linux.

To compile a generated sketch with your installed Arduino CLI, run any of these optional checks. Each uses your local Arduino configuration and requires the corresponding board package.

```sh
dotnet run --project tests/LadderEditor.ToolchainTests -- --nano
dotnet run --project tests/LadderEditor.ToolchainTests -- --avr
dotnet run --project tests/LadderEditor.ToolchainTests -- --esp32
dotnet run --project tests/LadderEditor.ToolchainTests -- --c3 --s3
dotnet run --project tests/LadderEditor.ToolchainTests -- --rbp
```

By default each selected board uses RBP over USB only. Use `--rbp` alone to compile the extended Supply Fan configuration on every supported profile. Combine it with a family or board filter to narrow the run, for example `--rbp --c3`. AVR builds use the USB editor. ESP32 builds include USB, paired Secure TCP and the read-only Standard TCP listener. The test includes a project archive wherever supported.

These checks compile the Nano Supply Fan sample in a temporary directory. `--avr` covers five AVR designs plus the saved RobotDyn profile, including high-numbered Mega pins. `--esp32` compiles all five classic ESP32 designs using their own Arduino board settings and checks the generated firmware files. Use `--c3` for the three C3 designs and `--s3` for the four S3 designs. To test one profile, specify its ID, for example `--board=esp32-s3-supermini-fh4r2`. The checks remap I/O in memory as needed. They never connect to a board or upload firmware.

## Optional firmware checks

Run the optional firmware checks with GCC or Clang on your path. Set `CC` and `CXX` to override the default `gcc` and `g++` executables.

```powershell
dotnet run --project tests/LadderEditor.RegressionTests -- --firmware
```

This builds the portable ESP32 VM, image decoder, and package reader with the host C compiler in a temporary directory. It generates both a raw program and an archive from the .NET compiler, loads each with the C decoder, and exercises a scan using simulated pins. The host C++ checks run generated Nano and ESP32 RBP USB sketches to verify variable array reads and writes, timer and one-shot state, and fault outputs. They also exercise SEQ, OSF, MOD, ABS and SCP in both arithmetic modes. The trace runner compares LLC, HYS, MIN, MAX and CLAMP against the simulator scan by scan.
