# Legacy ESP32-DevKitC-32 VM bench firmware

Rungbrandt uses the Virtual Machine for the Simulator and Native Code for hardware targets. See [ESP32 Native Code](../docs/editor-guide.md#esp32-native-code) for deployment from the current editor. This page covers legacy hardware firmware, its repository tools, and provisioning through older editor releases.

## Flash & Set Up from a legacy editor release

1. Open an **ESP32-DevKitC-32** target with **VM Limited** under **Build and Connect**. In **Program & Deploy → Wi-Fi setup**, enter the Wi-Fi access point and WPA2 password. Use **DHCP** or enter the IP address and subnet mask in **Manual IPv4**. Gateway and DNS are optional. Set **TCP port** from `1` to `65535`. The default is `47632`.
2. Use **Apply Network Settings** and save the project. Windows encrypts the password for your user account. If you open the project on another PC or as another Windows user, re-enter the password there.
3. Plug in the board, select its COM port, and choose **Flash & Set Up** at the bottom of **Program & Deploy**. The editor writes the firmware and network settings over USB, fills in the address in **Connect** from the address and TCP port confirmed by the board, and verifies the TCP connection. Save the project to keep that address. If automatic reset fails, hold **BOOT**, tap **EN**, release **BOOT**, and retry with **Board is already in download mode** checked.
4. A newly provisioned board starts in **Stop**. Use **Download** if its ladder differs from the open project. A firmware update can restore a previously downloaded program from the controller's separate program partition.

Firmware 0.7.0 and later accept plain TCP connections after joining Wi-Fi. Use it on a controls network you trust. The project password is protected on Windows. On the board, the Wi-Fi credentials are in the ESP32 provisioning partition.

Firmware 0.9.0 can upload the editable project document from a download that included it. The program image and compressed document share one persistent record and a combined limit of 32,768 bytes. Legacy compiled images still run and restore after reboot. To enable editable upload for a legacy image, download the corresponding project again with its document included.

### Momentary Button (BTN)

On firmware 0.8.0 and later, BTN passes incoming rung power only while its bound BOOL is true. Pressing the button sets the BOOL. Release, lease expiry, or an OTU clears it. An OTU earlier in the scan clears continuity when the scan reaches the BTN. The editor checks for bytecode version 6 before downloading projects with BTN.

### Shift Register Output (SRO)

SRO requires firmware 0.3.0 or later. In the target's **I/O Mapping** frame, map a digital output tag to each signal, then select those tags directly on the SRO block. For the ES32D26 carrier, the relay example maps **Serial Data** to GPIO12, **Clock** to GPIO22, **Latch** to GPIO23, and **Output Enable** to GPIO13. Set those four pins to Active High and use **Active Low** on the block to set the relay polarity. GPIO12 is available only as SRO Serial Data on this profile. Verify cold startup and channel order on the actual carrier. [ESP32 boot pin reference](https://docs.espressif.com/projects/esptool/en/latest/esp32/advanced-topics/boot-mode-selection.html#other-pins)

Use a DINT tag such as `OutputDint` for **Data** and set **Bit Count** to `8` for a single 74HC595. The block sends the low eight bits, most significant bit first, then latches the entire byte after the scan. The firmware transfers a new word when the relay pattern changes. A false rung requests all off. **Hold Last** keeps the last successfully latched pattern in both Stop and Fault. Clearing the checkbox turns all channels off in either mode. A dash in the checkbox indicates a custom setting saved by an earlier editor. The controller uses that setting until you change **Hold Last**. Test relay commands by writing the Data tag. SRO owns the currently assigned signal tags.

On ESP32 VM Limited, apply rung definition changes by editing offline and using **Download** while the controller is stopped. To test SRO in the running program, write the selected **Data** tag's current value while connected.

### Shift Register Input (SRI)

Insert **SRI** from the **Interface** ribbon. Assign a writable DINT to **Destination**, set **Bit Count** from 1 to 32, and select direct BOOL tags for **Serial Data**, **Clock**, and **Load**. A true rung captures a word MSB first and updates the destination before the next instruction. A false rung retains the destination. **Active Low** converts a low serial bit to `1`. In the simulator, the Serial Data tag value stays steady throughout each capture.

For the ES32D26, map an `Input.*` BOOL to **GPIO15** for Serial Data and `Output.*` BOOLs to **GPIO2** for Clock and **GPIO0** for Load. Use **Active High** on the mappings and leave Serial Data pull and debounce disabled. Set **Bit Count** to `8` and enable **Active Low** on the SRI faceplate. GPIO0 uses open-drain drive with a pull-up so the BOOT circuit can pull it low. [ES32D26 board example](https://eletechsup.com/blogs/news/es32d26-esphome-yaml) · [ESP32 boot-mode guide](https://docs.espressif.com/projects/esptool/en/latest/esp32/advanced-topics/boot-mode-selection.html)

For **VM Limited**, use firmware **0.13.0** or later, then download the project in **Stop**. On **Native Code** targets, flash the changed project. For a bench test, leave relay loads disconnected, put the controller in **Run**, and watch the destination while actuating the carrier's NPN inputs one at a time. If you used the earlier automatic SRI input bank, clear those assignments in I/O Mapping and use the SRI faceplate to read the packed word.

### Package the optional legacy firmware

With ESP-IDF v5.5.6 active, build the reusable firmware and copy the resulting `esp32-devkitc-32.bin` into `firmware/artifacts` as `esp32-devkitc-32-flash-setup.bin`.

```powershell
./firmware/Build-Firmware.ps1 -EmptyFirmware
```

Place `esptool.exe` and its license notice as `esptool-LICENSE.txt` in the same folder. An editor build with the legacy firmware assets included copies all three into its `Firmware` directory. The bundled tool comes from Espressif's `esptool-v5.4.0-windows-amd64.zip` archive. Its SHA-256 is `b7f6b9dd301a210b31f4829118c909c84aae23107f9ca1fdc14ccf4d7384be2e`. [Espressif esptool 5.4.0](https://github.com/espressif/esptool/releases/tag/v5.4.0)

## Supply Fan bench image

A bench image runs the editor's compiled ladder program on an ESP32-DevKitC-32 with 4 MB flash. It embeds the supplied ESP32 project and starts it in **Stop**. For the Supply Fan wiring below, use a Supply Fan project with an active ESP32-DevKitC-32 target and the matching assignments. The board samples digital inputs, runs the ladder on a 20 ms scan target, and publishes outputs after each scan. The same program can be downloaded later over the legacy VM's plain TCP controller connection.

## Supply Fan bench test

Use a low-voltage LED and pushbutton for this test. Map `Output.Fan_Command` to **GPIO18** and `Input.Fan_Proven` to **GPIO36 (VP)** in the bench project. Use a series resistor with the LED. GPIO36 requires an external pull resistor to keep its input defined when the button is open. For active-high feedback, use an external pull-down and a button to 3.3 V. [Espressif DevKitC pinout](https://docs.espressif.com/projects/esp-dev-kits/en/latest/esp32/esp32-devkitc/user_guide.html) · [ESP32 GPIO reference](https://docs.espressif.com/projects/esp-idf/en/latest/esp32/api-reference/peripherals/gpio.html)

[Build the bench project](#build-from-the-editor-project) first. Replace the example path below with the full path to `esp32-devkitc-32.bin` printed by the build script. Use your DevKitC's USB serial port in place of `COM3` if it differs. With Espressif esptool 4.x activated, flash the merged image at offset `0x0`.

```powershell
python -m esptool --chip esp32 --port COM3 write_flash 0x0 "C:\path\to\esp32-devkitc-32.bin"
```

Open the USB serial port at **115200 baud, 8N1** and send commands followed by Enter.

1. Send `status` to check that the board is in Stop.
2. Send `run` and then `request on`. The LED output turns on.
3. With the feedback input low, `status` shows `Fan_Proof_Alarm = 1` after the five-second proof delay. Press the feedback button and check that the alarm clears.
4. Send `request off` and then `stop` to finish.

The console also accepts `clear` to clear a Fault and `help` to list commands. The board's mapped hardware input supplies the feedback value.

## Build from the editor project

Activate [ESP-IDF 5.5.6](https://github.com/espressif/esp-idf/releases/tag/v5.5.6) and make the .NET 10 SDK available. The bundled Supply Fan sample targets an Arduino Nano. To use it on the bench, add and select an ESP32-DevKitC-32 target, configure the pin assignments above, and save a local copy. From the repository root, pass the path to your saved project with `-ProjectFile`. Use only ladder logic that the legacy VM supports.

```powershell
./firmware/Build-Firmware.ps1 -ProjectFile ./firmware/local/DevKitCBench.ladder.json
```

The script packs the selected project, cross-compiles for the original ESP32, and prints the merged image path. It stages build files in a temporary folder outside the repository so the SDK can build from an unspaced path. Use `-BuildDirectory` to choose a different build directory.

The firmware supports digital I/O, including polarity, supported pull resistors, debounce, and per-output Stop/Fault behavior. Firmware 0.6.0 added ONS, MOV, ADD, SUB, MUL, DIV, EQU, NEQ, GRT, LES, GEQ, and LEQ. Use BOOL and DINT tags, including timer members, array elements, and integer bits. Numeric instructions accept DINT tag operands and numeric literals. Legacy images truncate fractional results toward zero. Firmware 0.10.0 adds nearest-even arithmetic for newly downloaded images that request it. Results outside the DINT range and division by zero cause a controller fault when the rung is true. Firmware 0.5.0 or newer exposes read-only `System.ScanTime` in microseconds. Firmware 0.6.0 or newer can copy the last completed scan's duration to a DINT tag using MOV.

Firmware 0.11.0 adds read-only `System.FirstScan`, `System.Timers.OneSecond`, and `System.Timers.OneMinute`. Use the updated **Flash & Set Up** bundle before downloading ladder logic that uses these flags. The timers pulse for one scan at each elapsed Run interval, starting over on each transition to Run.

PID and REAL tag storage require firmware 0.15.0 and bytecode version 12. Build the firmware from the current source before deploying a PID project. Use a repeating timer pulse on the PID rung and bind REAL tags to PV, SP, and CV. The editor can read and tune the loop's values over the existing connection. VM Limited math and comparison instructions continue to use DINT tag operands.

## Connect from the legacy editor over Wi-Fi

On Windows, `Provision-WiFi.ps1` collects the Wi-Fi settings in a local masked dialog. The private provisioning folder defaults to `%LOCALAPPDATA%\LadderEditor\DevKitC32`. Supply `-Port` if you want to write a custom TCP port into the provisioning folder.

```powershell
$provision = Join-Path $env:LOCALAPPDATA 'LadderEditor/DevKitC32'
$completion = Join-Path $env:TEMP ('devkitc-wifi-' + [Guid]::NewGuid().ToString('N') + '.json')
powershell -STA -NoProfile -File ./firmware/Provision-WiFi.ps1 -ProvisionDirectory $provision -CompletionPath $completion
./firmware/Build-Firmware.ps1 -ProjectFile ./firmware/local/DevKitCBench.ladder.json -ProvisionDirectory $provision
```

After flashing, open the editor in PowerShell 7.4 or newer using the IP address from the board's USB console. The command remembers the address and uses the saved port from the provisioning folder. Use `-Address` again if DHCP changes it, or `-Port` to specify the port for this launch.

```powershell
./firmware/Open-DevKitC.ps1 -Address 192.168.1.42
```

### Supply Wi-Fi settings for a manual build

For a network-enabled build, supply `-ProvisionDirectory` pointing to a private directory outside the synced repository with these files.

| File | Contents |
| --- | --- |
| `wifi.txt` | Wi-Fi SSID on the first line and WPA2 passphrase on the second line. |
| `port.txt` | Optional decimal TCP port. The default is `47632`. |

Keep that directory and the resulting build private. A provisioned image contains the Wi-Fi credentials. The distributable USB bench image contains no credentials.

The board prints its IP address and port on the USB console. Enter the IP in the editor's **Path**, or enter `IP:port` if you want to specify the port directly.

The board supports one editor connection at a time, Run/Stop/Fault, live reads and writes, and Download in Stop. A successful Download saves the program and downloaded tag values in the controller's flash. The board restores the saved program in Stop on reset. Live changes are held in RAM. A running board continues scanning after the editor disconnects.
