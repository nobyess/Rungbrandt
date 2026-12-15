# Roadmap

Ideas and proposals for future versions.

## Future ideas

- **Shared communications for editors, HMIs and PLCs.** In source builds, [Stage 7](rbp-preview.md#choose-a-hardware-monitor) makes RBP the hardware monitor on every supported board. New targets use USB. ESP32 adds [paired Secure TCP](rbp-preview.md#secure-tcp-on-esp32) and an optional read-only Standard TCP reader. Every supported board offers [project recovery](rbp-preview.md#recover-a-stored-project) when the editable copy fits in flash. Future work includes separate HMI enrollment and per-tag access. The [protocol draft](rbp-v1.md) describes proposed writes to published tags and includes [wire examples](rbp-v1-vectors.json).

- **Interactive switches.** Explore maintained toggle and selector switches that drive simulated tag values directly from the ladder.
- **PLC-to-PLC messaging instruction (`MSG`).** Trigger a batch read or write to a configured peer PLC. Choose remote tags by name in the editor and save their IDs and member or array paths with the project. Run the exchange outside the scan, then publish read results and status at a scan boundary. Expose Busy, Done, and Error flags with a configurable timeout.
- **Online rung edits on the ESP32.** Explore bringing **Edit Rung → Verify → Apply** to hardware. Validate compiled program changes and signal ownership before activation. Switch programs between scans while preserving live tag values and compatible instruction state. Apply physical I/O mapping changes through a stopped deployment. Check the active revision on reconnect and save the verified program to flash separately in Stop.
- **Firmware flashing from the controller picker.** Offer ESP32 firmware releases that match the selected board profile and the editor's supported protocol and bytecode versions. Show the installed and selected releases and describe the effects on stored controller data. Start with USB serial flashing through Espressif esptool.
- **Direct ESP-IDF builds for ESP32 Native Code.** Compare the Arduino CLI and ESP-IDF builds of the same generated ladder program with Wi-Fi enabled and disabled. Measure firmware size, minimum free heap, and worst-case scan timing during live monitoring. Weigh the control over SDK features and scan scheduling against toolchain setup and the work of maintaining ESP32-specific GPIO, UART, Wi-Fi, and flashing support.
- **Tag-based controller control in `System`.** Explore a shared tag interface across the Simulator and Native Code targets. Write `1` to `System.Run` to request Run or `0` to request Stop, using the controller's existing transition checks and acknowledgment. Read back the actual mode from `System.Status` (`0` Stop, `1` Run, `2` Fault), with `System.FaultCode` and `System.FaultRung` for diagnostics. Keep Clear Fault explicit and have it return the controller to Stop. Evaluate write access for the editor and peer PLCs, how control writes fit into batches, and firmware compatibility before choosing a release scope.
- **Controller health in the `System` tag.** Expose read-only diagnostics in ladder logic and the editor's live watch view.
  - `System.Scan.MaxDurationUs` reports the longest scan since entering Run.
  - `System.Scan.TargetPeriodUs` reports the configured scan interval. `System.Scan.OverrunCount` counts missed scan deadlines since entering Run.
  - `System.Health.UptimeSeconds` and `System.Health.ResetReason` report time since startup and why the controller last restarted, including watchdog resets. On hardware, `System.Health.FreeHeapBytes` and `System.Health.MinFreeHeapBytes` report current and lowest available heap since startup.

### Stepper Axis module

Add a **Stepper Axis** to the project’s **Modules** page and associate it with one named global `STEPPER` tag, such as `LiftAxis`. Ladder logic and online monitoring use the same tag on every target. A target supplies the STEP/DIR hardware assignments for the axis. This is a proposal for a first release.

| Member | Access | Meaning |
| --- | --- | --- |
| `Enable` | Read/write | Allows the axis to move in Run after it is armed. |
| `TargetPosition` | Read/write | Absolute destination in signed steps. |
| `Speed` | Read/write | Requested maximum speed in steps per second. |
| `Acceleration` | Read/write | Requested acceleration and deceleration in steps per second squared. |
| `CurrentPosition` | Read-only | Commanded position calculated from the STEP pulses emitted in each direction. |
| `Busy` | Read-only | A move or controlled stop is in progress. |
| `Done` | Read-only | The move reached its accepted target. Clear when a new move begins or the axis aborts. |
| `Aborted` | Read-only | An active move was interrupted. Keep the indication until a new move is accepted. |
| `ErrorCode` | Read-only | Proposed codes are `0` no error, `1` reference missing, `2` invalid settings, `3` target out of range, and `4` pulse engine failure. |

**Position and motion.** Require a position reference before the first move. Provide an explicit **Set Position** operation while the axis is disabled and stationary, with zero as a common value. An explicitly configured known zero at startup is an option for a machine that reliably starts at zero. Start disarmed after power-up and require a fresh enable. While enabled and idle, accept the latest target, speed, and acceleration at a scan boundary. Finish an active move using that snapshot. Once idle, read `TargetPosition` again and accept it if it differs from the reached position.

**Stops and diagnostics.** Turning `Enable` off during a move starts controlled deceleration. Report the final commanded position and `Aborted` when deceleration finishes, then require a fresh enable. PLC Stop or Fault cancels pulse generation immediately, returns STEP to idle, applies the configured safe driver state, and disarms the axis. An aborted move by itself is a status. Use `ErrorCode` for invalid requests or pulse-engine failures. Report commanded position from the emitted pulses even for partial moves. Detecting a stall or loss of physical position requires hardware feedback. Homing and closed-loop feedback can follow in a later version.

**I/O and target support.** Put a target selector and STEP, DIR, and optional Driver Enable rows on the module detail page. Select existing global `Output.*` BOOL tags and compatible pins for those signals. Save each assignment in the same target mapping records that **Build and Connect** displays, with the axis name as the pin owner in I/O Mapping. Validate required signals, tag types, pin roles, and exclusive ownership of the signal tags, pins, and timing resources. Reserve module-owned outputs from ladder and live writes. Keep pin bindings and driver settings, including polarity and pulse timing, in offline configuration that takes effect through stopped deployment.

- **Classic Arduino Nano.** Start with one axis using Timer1 for hardware-timed STEP on D9 (OC1A) or D10 (OC1B). Select compatible digital outputs for DIR and optional Driver Enable. Detect uses that conflict with Timer1. [Arduino Nano pinout](https://docs.arduino.cc/static/11f0c2880b9a2f2add7890e0de0ff192/A000005-full-pinout.pdf#page=2)
- **ESP32-DevKitC-32.** Use a GPIO-routable hardware pulse peripheral. Evaluate RMT and confirm timing and stop behavior with Wi-Fi and live monitoring active before publishing limits. [ESP32 RMT documentation](https://docs.espressif.com/projects/esp-idf/en/v5.1/esp32/api-reference/peripherals/rmt.html)
- **Simulator.** Use the same command, status, and reference rules. Advance a model of the commanded pulses from simulated time so ladder logic can be exercised without pin assignments.

**Implementation and acceptance**

1. Define the module configuration, built-in tag, validation, and tag permissions. Add module and target mapping controls. Check save and reopen, upload and download, board changes, and diagnostics for missing assignments, conflicting pins or timing resources, and writes to owned signals. Keep the existing board profile code for the first release. Consider JSON profiles once more boards justify them.
2. Build one shared native move engine with board-specific pulse adapters and a deterministic simulator model. Hand commands to the engine and publish a coherent status snapshot at scan boundaries. Keep the pulse scheduler independent of the ladder scan and communications. Test reference checks, signed targets, zero-length moves, latest-target behavior, invalid settings and range checks, and recovery after an abort or engine error.
3. Bench-test Nano and ESP32 STEP counts, pulse widths, direction setup and hold time, deceleration, and Stop or Fault during motion. Verify no unexpected pulses at startup or on return to Run, and a fresh enable after each interruption. Measure pulse jitter and scan timing under live traffic, including USB monitoring on Nano and Wi-Fi on ESP32, then record supported rates and resource limits in the board profiles.
