# RBP Explorer

RBP Explorer discovers and reads global tags from the simulator or a board running RBP firmware. **Explorer is always read-only.** The ladder editor also offers [USB controls](#usb-controls-in-the-editor) on all supported Arduino AVR and ESP32 boards, plus [paired Secure TCP controls](#secure-tcp-on-esp32) on ESP32, ESP32-C3 and ESP32-S3. The editor, Explorer and [console client](../tools/RbpClient/) share the [Rbp.Client](../src/Rbp.Client/) library.

The Windows beta includes RBP in the editor. To use the separate Explorer window shown below, [run it from source](#try-it-with-traffic-light-sequencer).

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="screenshots/rbp-explorer-dark.png">
  <img alt="RBP Explorer monitoring the Traffic Light Sequencer. All eight tags report Good quality, with the cycle timer selected and no communication errors." src="screenshots/rbp-explorer-light.png" width="100%">
</picture>

## Try it with Traffic Light Sequencer

1. From the repository root, launch the editor with `dotnet run --project src/LadderEditor` using the .NET 10 SDK.
2. Choose **Help → Examples → Traffic Light Sequencer**, then **Build and Connect → Simulator → Build & Download**. Confirm **Download** and choose **OK** when it finishes. Check that the simulator shows **Running**.
3. In **Connect & Monitor**, choose **Start sharing** in the **RBP sharing** row. It shows `127.0.0.1:47633`. The other address under Controller Status belongs to the editor’s existing connection.
4. In another terminal at the repository root, run `dotnet run --project tools/Rbp.Explorer`. Select **Simulator** and click **Connect**. No Arduino tools or hardware are needed.

Watch `Global.Cycle.ACC` count milliseconds. Green lasts four seconds, amber lasts two and red lasts four. Filter by `Output.` to see only the three lights. Select a row to copy its path or stable key. The filter only changes what you see. Explorer continues polling the entire directory.

Choose **Stop sharing** while watching, then **Start sharing** again. Values should clear to **Stale** until Explorer verifies the new session and gets fresh samples. The simulator keeps scanning while its editor connection remains in Run.

<a id="choose-a-hardware-monitor"></a>

## Connect a hardware target

In current source builds, all new Native Code targets use RBP over USB. **Program & Deploy → USB port** selects where to download. After a successful download, **OK** verifies the program and connects the editor on that same port. To connect later, use **Connect & Monitor → Port/Address**.

| Target | Connection options | Editable project in flash |
| --- | --- | --- |
| Classic Nano, Uno R3 or 5 V / 16 MHz Pro Mini | [USB](#try-it-over-usb) using RBP Lite, up to eight values per read | Optional |
| Mega 2560, including Pro Embed variants | [USB](#try-it-over-usb), up to 16 values per read | Optional |
| ESP32, ESP32-C3 or ESP32-S3 | [USB](#try-it-over-usb), plus [Secure TCP](#secure-tcp-on-esp32) if you select **Enable Wi-Fi (Secure TCP)** | Optional |

For an ESP32 with Wi-Fi enabled, you can also allow one [Standard TCP reader](#standard-tcp-on-esp32) on a separate port. It can read all global tags without authentication or encryption. Leave it off unless the network is trusted and isolated.

**Anyone with access to an RBP USB control port can operate the controller.** The build check catches project mismatches. It does not authenticate the USB operator. Restrict physical and operating system access to trusted users and applications. Review the [restart counter storage](#if-usb-controls-are-unavailable) before downloading.

All RBP firmware starts the program in Run on reset. Change logic and bindings offline and download the revised build. The editor can [recover a stored project](#recover-a-stored-project) when you opt in before downloading. Explorer only reads public values and metadata.

## Upgrading older firmware

**Save a local copy of the project before replacing firmware.** Opening a file leaves the running program and its network services unchanged. A download replaces the program and any stored project. Opening the USB port can reset the controller into Run.

| Saved connection | How to continue |
| --- | --- |
| RBP USB or Secure TCP | The target keeps its settings. Connect with the matching project. To retrieve a supported RBP archive, use [Upload](#upload-from-a-controller). |
| Read-only RBP USB firmware without exact build verification | Explorer can still read the global tags. Install a current build to use the editor. |
| Older **Rungbrandt** monitor, standalone Standard TCP or USB + Standard TCP | The project opens with USB only. Download a current build before connecting in the editor. |

Review the board, bootloader, I/O mappings and storage preference. If you want Wi-Fi on an ESP32, select **Enable Wi-Fi (Secure TCP)**. To share global values on an isolated subnet, explicitly enable **Standard TCP (read only)**. Select the USB port and choose **Build & Download** when ready. Native Code uses RBP exclusively. The editor never retries a failed connection with another protocol.

## Recover a stored project

**Download** replaces the program on the board. **Upload** retrieves an editable copy from the board. If a compatible USB or paired Secure TCP build holds your only copy, choose **Connect** first. A new download would overwrite it.

### Include the project in a download

1. Select your AVR or ESP32 target. On a classic Nano, select the correct **Bootloader**. On ESP32, configure [paired Wi-Fi](#secure-tcp-on-esp32) if needed.
2. Check **Program & Deploy → Store Project In Download**. The option is off by default. Choose **Build** to check the size without connecting a board.
3. If the firmware and compressed copy exceed the available flash, the build stops before flashing. Reduce the project size or clear the checkbox and rebuild to install the program alone.
4. Once the build fits, select the USB port and choose **Build & Download**. Confirm the board and port before downloading. Keep a separate backup. A new download replaces any previously stored project.

**Anyone with USB access can copy the stored project.** On Secure TCP builds the paired engineering PC can also retrieve it, whether or not the separate read-only listener is enabled. Standard TCP never exposes the project. A restart counter failure can disable controls while leaving project retrieval available.

### Upload from a controller

If you are already online over USB or paired Secure TCP, choose **Program & Deploy → Upload**. If the local version differs, **Connect → Project Mismatch → Upload** opens the board's copy. Secure TCP requires the paired Windows account and the same project and target identities. To recover without the local file or pairing, use USB.

1. On Windows, choose **File → New Project** and add the exact board model under **Build and Connect → + Target**. A USB connection works without pairing or Wi-Fi details, even if the board is already running Secure TCP. Leave **Build & Download** alone during recovery.
2. Under **Connect & Monitor → Port/Address**, select the board’s COM port and choose **Connect**. Opening USB can reset the controller into Run.
3. Choose **Upload** in **Project Mismatch** and respond to any prompt to save your current work. If Upload is missing, cancel and check the board, firmware and port. Firmware downloaded without a stored copy cannot supply one.
4. The editor verifies the transfer, selected board, project, exact build and published tags before opening the project and going online. Use **Save As** to keep the recovered file. On a replacement PC, disconnect and [pair over USB](#replace-or-revoke-a-pairing) if you need Secure TCP.

The archive holds the ladder, comments, tag definitions and their values at download, the active board's I/O mapping, target identity, connection type and port numbers. For a classic Nano, **Upload** also restores the **Standard** or **Old Bootloader** selection. Live values come from the running program. Upload never installs a program or writes those saved values to the controller. It carries no pairing credentials, Wi-Fi settings, local paths or other targets. The editor can retain matching local settings from the same project. On a new PC, enter Wi-Fi settings again before your next network firmware download.

<a id="try-it-with-a-mega-2560"></a>

## Try it over USB

Use an isolated test board with USB only. For the Pro Mini use an appropriate USB-to-serial adapter. On C3 and S3 boards check the [board’s USB connector](editor-guide.md#esp32-native-code) against the selected model. Opening the serial port can reset some boards.

1. Open **Help → Examples → Traffic Light Sequencer**. Disconnect from the simulator and add your board under **Build and Connect → + Target**. Install [the matching Arduino board package](editor-guide.md#arduino-setup) if needed.
2. Use the default USB settings in **Program & Deploy**. For a Nano that requires **Old Bootloader**, select it here to set the flashing speed. Leave the three outputs unmapped. The three pin warnings are expected and the values remain readable. **Build** lets you compile without a board.
3. On Windows, close other serial monitors and select the board's COM port under **Program & Deploy → USB port**. Choose **Build & Download**, then **Download**. Confirm the target and port before replacing the firmware.
4. Choose **OK** to verify the running build and connect in the editor. Open **Main** to watch the lights cycle and [try the controls](#usb-controls-in-the-editor). Choose **Disconnect** before opening Explorer, or close the download result with **X** to leave the port free.
5. Run `dotnet run --project tools/Rbp.Explorer`. Choose **USB serial**, select the same port and click **Connect**. Allow time for the board to restart. The client uses 115200 baud, 8 data bits, no parity and one stop bit. Selecting a port alone sends no traffic.
6. Check the same eight tags as on the simulator. Let it run for a few minutes and copy the diagnostics using the button beside **Communication**. Disconnect and reconnect the USB cable on the bench. If the port name changes, cancel the retry and select the new port explicitly.

Only one application can use the USB port at a time. To return to the editor, disconnect Explorer, select the COM port under **Connect & Monitor** and choose **Connect**.

### USB controls in the editor

All current builds support these controls over USB. A paired ESP32 editor can also use them over Wi-Fi. The editor reads global and private tags, `System` fields and variable-index operands using the matching project's compiled references. The public directory that Explorer reads still contains only global tags.

- **Change a value.** In the Traffic Light Sequencer example with the outputs unmapped, double-click the timer's `PRE` value in **Main**. Enter `12000` and press **Enter**. Red now lasts six seconds. Restore `10000` for the original four seconds. This changes the current timer value. The saved project and the rung definition stay the same.
- **Stop and resume.** In **Connect & Monitor**, choose **Stop** to pause scans and apply the configured Stop behavior to outputs. Choose **Run** to resume. Disconnecting leaves the controller in its current mode unless the board resets. Opening the port can cause a reset.
- **Operate a button.** In a program with a `BTN` instruction, press and hold the button in Run. The editor automatically renews the hold. Release ends it. If contact is lost, the hold expires 750 ms after the last renewal the controller received. Stop, Fault or closing the controlling session also clears the hold. Other sessions cannot take it over. Reconnecting does not press the button again.

Live writes include writable BOOL, DINT, UDINT and REAL values, fixed array elements, DINT and UDINT bits and timer `PRE` and `ACC`. Use **Toggle** or `SW` for a writable Boolean. Hardware inputs, `System` fields and variable-index references are read-only. The controller rejects writes while faulted.

**If a reply is lost, the command may already have taken effect.** The editor never automatically repeats a write, mode change, button press, renewal or release. If you see **outcome unknown**, check the board before reconnecting. Opening USB can reset the board into Run. The editor waits for a manual reconnect after an unconfirmed command or a dropped USB connection in Stop or Fault. It can reconnect automatically after a read failure in Run. Each connection verifies the build again. Check fresh readings and the controller mode before issuing another command.

### If USB controls are unavailable

If the editor reports read-only access over USB or paired Secure TCP, check the board's restart counter. Both control links require the board to save and verify a new counter value at startup. This keeps USB commands from an earlier boot out of the new session.

- **Nano, Uno R3, Pro Mini and Mega 2560** use the last 128 bytes of EEPROM only when the area is blank or contains a consistent set of its own restart records. The firmware leaves unrelated data and incomplete records untouched.
- **ESP32, ESP32-C3 and ESP32-S3** store the counter under the `epoch` key in its own `plc_rbp_usb` nonvolatile storage (NVS) namespace.

If the firmware cannot save and verify the next counter value, monitoring continues in read-only mode for that boot. Check how the board uses this storage before making changes.

## Secure TCP on ESP32

Use this preview to run a paired editor over Wi-Fi and, optionally, read global tags in Explorer at the same time. It supports one USB editor, one paired network editor and one optional unpaired reader. All connections see the same controller state.

### Pair during download

1. On Windows, open **Help → Examples → Traffic Light Sequencer**. Use a supported ESP32 board with USB power only and no mapped pins. Save the project. Confirm your PC’s date and time. Install the [Espressif ESP32 board package](editor-guide.md#arduino-setup) if needed. The PC and controller must be able to reach each other on the same IPv4 subnet.
2. Add your exact ESP32 model under **Build and Connect → + Target**. Select **Enable Wi-Fi (Secure TCP)** under **Program & Deploy**.
3. Select the USB COM port and enter your 2.4 GHz Wi-Fi settings. Use DHCP or manual IPv4. A fresh Secure TCP configuration uses `49444`. Leave **Standard TCP (read only)** off for paired access only.
4. Choose **Build & Download** and confirm **Download**. This replaces the running sketch and the board’s previous editor pairing. The editor transfers credentials over USB, checks the secure connection and verifies the running build. **OK** connects over USB. Note the verified Secure TCP address.
5. To switch to Wi-Fi, choose **Disconnect**. Leave the board powered. In **Connect & Monitor → Port/Address**, enter the board’s IP or `IP:port` and choose **Connect**. Confirm that Controller Status shows **Secure TCP · TLS 1.2**. Try [changing the live timer preset](#usb-controls-in-the-editor). A new DHCP address does not require another pairing.

### Add a read-only display

**Only enable the optional Standard TCP reader on a trusted, isolated network.** Anyone on the local subnet can read every published global value without authentication or encryption, including values written by the paired editor.

Select **Standard TCP (read only)** and use a separate port, initially `49443`. Download the revised firmware. The reader cannot control the board or take the paired editor’s connection slot. The editor never retries a failed secure connection on this port. Follow the [Explorer walkthrough](#standard-tcp-on-esp32) to check both connections together.

### Replace or revoke a pairing

The controller accepts one paired editor identity at a time. A second PC needs the matching project and physical USB access. With the editor disconnected, select the board’s download COM port and choose **Pairing → Manage…**. **Credentials on this PC** means local credentials exist. Connecting verifies whether the board still accepts them.

- **Pair this PC** replaces the previous editor identity on the board. Use this after replacing a computer or losing its local credentials. On dual builds this also reopens the optional reader at the displayed Standard TCP port.
- **Revoke** removes this PC’s saved pairing, invalidates the board’s pairing and closes both network services until paired again. USB controls remain available.

Both actions require the exact running build. Neither replaces the ladder program. Opening USB can reset the board into Run. If the file is missing, [upload the stored project](#recover-a-stored-project) over USB first or open a matching backup.

### What the preview stores

Rungbrandt creates a random project authority on first pairing. Each USB pairing or secure download issues fresh controller and editor credentials. The editor replaces the saved pairing only after the board confirms the transfer. Use one project target per physical controller. Pairing a second board with the same target replaces this PC’s access to the first one.

Windows account protection (DPAPI) protects these files under `%LOCALAPPDATA%\LadderEditor\RbpPairings`. They stay outside the project file and generated sketch. The board saves its private key, certificates, editor fingerprint and Wi-Fi configuration in nonvolatile storage (NVS). Protect the board and its USB port. Assume someone with physical access could read flash or replace the pairing.

This Arduino ESP32 profile explicitly uses mutual TLS 1.2. The [general RBP network binding](rbp-v1.md#links-and-trust) specifies TLS 1.3. The profiles never negotiate a downgrade. After a power cycle the board estimates time from the last pairing timestamp plus uptime, so it can underestimate the time since pairing. The Windows client uses its own clock. This preview has no independent HMI enrollment or automatic certificate renewal. See the [pairing limits](rbp-v1.md#stage-4-paired-secure-tcp) before deployment.

## Standard TCP on ESP32

**Use a trusted, isolated test network.** Standard TCP provides no authentication or encryption. Anyone on the board’s IPv4 subnet can read all global tag names and values. A peer could also impersonate a device or occupy the available reader slot. Keep the port off the internet. A matching project or device ID helps detect mistakes but cannot establish trust.

<a id="read-only-standard-tcp"></a>
<a id="usb-controls-with-wi-fi-readers"></a>

1. Follow [Pair during download](#pair-during-download) with **Standard TCP (read only)** enabled. Use distinct Secure TCP and Standard TCP ports. The defaults are `49444` and `49443` respectively.
2. Keep the editor connected by USB or Secure TCP. Run `dotnet run --project tools/Rbp.Explorer`, choose **Standard TCP** and enter the controller IP and reader port separately. Click **Connect**.
3. Try [changing the live timer preset](#usb-controls-in-the-editor) in the editor. Watch `Global.Cycle.PRE` update in Explorer. Only one Standard TCP client can connect at a time.

To try the console instead, disconnect Explorer and substitute the verified address and reader port in these commands.

```sh
dotnet run --project tools/RbpClient -- --standard-tcp --host 192.168.1.42 --port 49443 --list
dotnet run --project tools/RbpClient -- --standard-tcp --host 192.168.1.42 --watch Output.Green Output.Amber Output.Red Global.Cycle.ACC --count 10 --stats
```

The board stores Wi-Fi settings in flash for this build and reconnects after power loss. The last verified address can change with DHCP. Check your DHCP leases if the address stops working. If a connection fails, also check wireless client isolation and whether another client holds the reader slot. Explorer marks disconnected values stale and checks the device, project and saved tag keys before resuming.

Closing a reader leaves the controller mode unchanged and the listener active. To disable the reader, clear **Standard TCP (read only)** and download again. To disable Wi-Fi entirely, clear **Enable Wi-Fi (Secure TCP)** and download the USB-only build.

## Reading diagnostics

- **Controller** shows project and catalog IDs, mode, completed scans, uptime, peak scan duration, scan overruns and communication counters from the device. Hover over either shortened ID to see it in full. A dash means unavailable. Simulator packet counters cover the current sharing session. Arduino counters cover the current boot.
- **Communication** reports the client’s requests, errors, retries, timeouts, CRC failures and reconnections since the last manual connect. The plot shows round-trip time for up to 60 recent updates. Timing includes retries. Polling slows on slow replies or a busy peer and gradually returns to the advertised interval.
- **Waiting** means the first sample is pending. **Bad** means the controller could not supply a usable value. **Stale** means the sample expired or the link was lost. Only **Good** samples display a value. The table can span multiple scans when the directory exceeds one batch.
- The copy button beside **Communication** includes the controller’s watch limits and cumulative bytes sent and received. Totals include discovery, protocol framing, telemetry and retries.

## How change monitoring works

Explorer and the console client automatically use `WATCH` and `CHANGES` when the controller offers both. Each group starts with a complete snapshot. Subsequent polls return the positions that changed, including changes in quality. An empty response confirms every value in that group is still current. The client rebuilds the full group for display. A reconnect discards the old groups, verifies tag identities and starts again with complete snapshots.

RBP Lite saves RAM by leaving out watch groups. Explorer automatically uses `READ` for every value on Lite and for tags beyond the watch capacity on larger controllers. On Lite, reading 64 values in batches of eight takes at least 1.6 seconds per sweep, plus time for telemetry. A controller with 64 watched tags in four groups at 200 ms per poll takes at least 800 ms to sample all four groups. The client also reserves every tenth poll for status or diagnostics. Change monitoring reduces bytes most when few values change. A short pulse can still fall between polls. Use a latched bit or an event counter when every transition matters.

### Using the client library

For a custom HMI, use `RbpMonitor.WatchAsync` for automatic discovery, group rotation and reconnects. For fine control, a connected `Connection` also supports explicit groups. In this example the controller publishes a REAL named `Global.Temperature`. The first snapshot sets a baseline, and subsequent changes must accumulate to at least 0.5 from the last reported value.

```csharp
var temperature = await connection.ResolveAsync("Global.Temperature", null, token);
var initial = await connection.WatchAsync(0, [new WatchItem(temperature, 0.5)], token);
var next = await connection.ChangesAsync(0, token);
// next.Samples is the full group. next.Changes contains just the reported changes.
await connection.WatchAsync(0, [], token); // Release the group.
```

Check the peer's `WatchGroups` and `WatchItems` limits before installing a group. A deadband must be positive, finite and representable at the tag's REAL or LREAL width. Leave it unset for exact changes. Quality changes always pass through. Check `IsStale` before displaying a batch and handle a null sample as bad quality. Custom groups belong to one session and must be recreated after reconnecting.

## Console checks

```powershell
dotnet run --project tools/RbpClient -- --list
dotnet run --project tools/RbpClient -- --watch Output.Green Output.Amber Output.Red Global.Cycle.ACC
dotnet run --project tools/RbpClient -- --watch Output.Green Output.Amber Output.Red --count 10 --stats
dotnet run --project tools/RbpClient -- --read Global.Cycle.PRE Global.Cycle.ACC
dotnet run --project tools/RbpClient -- --status
dotnet run --project tools/RbpClient -- --diagnostics
```

Press **Ctrl+C** to stop a watch or add `--count 10` for ten successful sweeps. Add `--stats` to show the number of values transferred per batch and cumulative byte counts on standard error. Use `--port N` for a different local TCP port. For a USB board, disconnect Explorer first and add `--serial COM5` or `--serial /dev/ttyACM0`, replacing the example with the actual device. Quote array paths such as `"Global.Fans[0].Status.Speed"`.

## Reconnecting after a download

**In the editor**, reconnect with the exact project, board and connection settings that produced the firmware. The editor checks the build ID and the complete public tag directory before displaying values, including after a connection loss. A changed rung can leave every public tag intact and still cause a build mismatch. If verification fails, check the address and target, then open the matching project or [upload the stored copy](#recover-a-stored-project). Use **Build & Download** only when you intend to replace the firmware. Older preview firmware without build verification needs a fresh download for editor monitoring.

**In Explorer**, bindings follow public tag keys across compatible changes. Try this with the simulator.

Use a copy of an example. Leave Explorer connected to the simulator. Disconnect the editor, move a global tag above another and rename it, then download the same project and enable sharing again. Explorer should follow the tag by key even when the slot and name change. If a monitored tag disappears, gets a new key or changes type, or the project changes, automatic monitoring ends. Check the directory with a fresh **Connect**. See the [automated checks](../tests/README.md#rbp-simulator-preview).

## Preview limits

| Endpoint | Connections | Maximum tags per read | Watch groups × tags per group | Minimum poll interval | Request / reply payload |
| --- | ---: | ---: | ---: | ---: | ---: |
| Simulator, loopback TCP | 4 | 128 | 8 × 128 | 100 ms | 2048 / 4096 bytes |
| ESP32, C3 or S3, Standard TCP (optional) | 1 | 16 | 4 × 16 | 125 ms | 128 / 256 bytes |
| ESP32, C3 or S3, Secure TCP | 1 | 16 | 4 × 16 | 125 ms | 128 / 256 bytes |
| [ESP32 DevKitC Wi-Fi bench](rbp-esp32-bench.md), console only | 2 | 16 | 4 × 16 | 125 ms | 128 / 256 bytes |
| Mega 2560, ESP32, C3 or S3, USB serial | 1 | 16 | 4 × 16 | 200 ms | 128 / 256 bytes |
| Classic Nano, Uno R3 and Pro Mini, USB serial (Lite) | 1 | 8 | None | 200 ms | 76 / 128 bytes |

- USB, paired Secure TCP and the optional Standard TCP reader each have their own connection slot.
- Simulator sharing is off by default. All endpoints publish all global scalar values, including fixed array elements, structure members and Input/Output values. Private tags, System, ladder logic and settings stay out of the directory. Other applications on this PC can read shared simulator tags until sharing ends, the editor disconnects or the editor closes.
- The AVR boards store tag names and stable keys in program flash. Paths may use up to 84 ASCII bytes on Lite and 212 on the Mega. The controller publishes BOOL, DINT, UDINT and REAL values. Anyone with access to its serial port can read them. USB-only firmware supplies no persistent device ID. Each ESP32 reports the same board ID over USB and Wi-Fi in combined builds. Check the physical board and port, particularly when two boards have the same project.
- All endpoints support discovery, reads, status and diagnostics. Every profile except Lite adds change monitoring. The request byte limit still applies when many deadbands are supplied. The [editor services](rbp-v1.md#4-service-directory) verify the exact build on Standard TCP, Secure TCP and all current hardware USB builds. Only direct USB control builds and a paired Secure TCP editor provide private and System reads and editor controls. Writes through the public directory and the ladder `MSG` instruction remain proposals. The ESP32 TLS bench uses a separate console.

### Sizing a Nano project

The same traffic light program was compiled at three sizes for a classic Nano with the old bootloader and **Store Project In Download** off. Each intersection adds four rungs, one timer and three lamps. Each timer publishes five members, so eight intersections give 64 readable values in eight requests.

| Rungs | Public values | Flash used (30,720 bytes) | Static RAM used (2,048 bytes) |
| ---: | ---: | ---: | ---: |
| 4 | 8 | 9,830 | 641 |
| 32 | 64 | 14,202 | 739 |
| 64 | 128 | 19,502 | 852 |

At 32 rungs the new USB editor firmware costs 2,980 more bytes of flash and 49 more bytes of static RAM than the earlier read-only Lite build. These are compiler results. Live timing below was measured on the earlier read-only build.

On a Nano with a CH340 USB adapter, continuous replies occasionally lost a byte. Lite spaces outgoing bytes at least 180 microseconds apart while the ladder keeps scanning. The port still runs at 115200 baud. With this change, Explorer read the full directory about every 1.8 seconds on the test board, including time for telemetry.

The result depends on the instructions, tag names and data types. To see how much flash [project recovery](#recover-a-stored-project) needs, compare **Build** with storage off and on. The difference includes both the compressed copy and the code that reads it. Leave room in RAM for the stack and temporary values. Longer directories also take longer to refresh.
