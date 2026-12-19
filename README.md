# Rungbrandt

Rungbrandt is a Windows desktop environment for programming, testing, and monitoring PLCs with ladder logic. Write routines, define global and private tags, and test programs in a local simulator. Build and flash the same project for supported Arduino AVR and ESP32 boards, then monitor and write live tag values from the editor.

> [!WARNING]
> **Beta software. Use Rungbrandt at your own risk.**
>
> Rungbrandt can control physical equipment. Test your program in the simulator first. Do not rely on Rungbrandt for safety functions.
>
> Rungbrandt is provided as is, without warranty. To the extent permitted by law, the authors and contributors accept no liability for injury, damage, or loss resulting from its use. See the [MIT license](LICENSE).

[Windows releases](https://github.com/nobyess/Rungbrandt/releases) · [Quick Start](docs/quick-start.md) · [Example projects](samples/)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/supply-fan-dark.png">
  <img alt="Supply Fan running in the simulator. The fan command is on and the five-second timer has triggered Fan_Proof_Alarm." src="docs/screenshots/supply-fan-light.png" width="100%">
</picture>

*The Supply Fan example raises an alarm if the fan doesn't report back within five seconds of the start command.*

## Install or update on Windows x64

Both packages include the .NET runtime. Save projects outside the application folder.

- **Installer** — Run `Rungbrandt-<version>-win-x64-Setup.exe` to install for your Windows account. To update, close Rungbrandt and run the newer installer. The installer is unsigned and updates are manual.
- **Portable ZIP** — Extract the entire ZIP to an empty folder and open `Rungbrandt.exe` there.

To try unreleased changes, sign in to GitHub and open a successful push under [Development builds](https://github.com/nobyess/Rungbrandt/actions/workflows/ci.yml?query=branch%3Amain+event%3Apush). Download the Windows x64 ZIP from the run summary. These builds expire after 30 days.

## Run from source

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) on Windows. From the repository root, run the editor in PowerShell.

```powershell
dotnet run --project src/LadderEditor
```

## Try the simulator

1. The editor starts with a blank project. Press **F1** for the [Quick Start guide](docs/quick-start.md) or choose **Help → Examples → Traffic Light Sequencer**.
2. Open **Build and Connect → Simulator** and choose **Build & Download**. Choose **Download** and confirm replacing the simulator’s program and tag values.
3. When the download finishes, choose **OK** to start the simulator. Open **Main** to watch green, amber and red repeat every ten seconds.
4. Try **Room Controls**, **Lead Lag Pumps**, **Car Wash Sequencer**, **Batch Counter**, or **Supply Fan** from **Help → Examples**. Choose **File → Save As** to keep an editable copy.

<details>
<summary>Room Controls — why cooling can be on or off at 74</summary>

Run **Room Controls** and change `RoomB` from 76 to 74. Cooling stays on. Lower it to 72, then raise it to 74 again. This time cooling stays off. The `HYS` instruction switches cooling on at 75 and off at 72.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/room-controls-dark.png">
  <img alt="Room Controls with Room A at 70 and Room B at 74. HYS shows cooling on, and CLAMP limits the requested fan speed of 90 to 80." src="docs/screenshots/room-controls-light.png" width="100%">
</picture>

</details>

<details>
<summary>Lead Lag Pumps — watch a standby pump take over</summary>

Run **Lead Lag Pumps** and set `Group.Demand` to 2 on the `LLC` block. Once pumps 0 and 1 are running, switch off `Proof_0`. After two seconds without feedback, the controller starts pump 2 to replace pump 0.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/lead-lag-pumps-dark.png">
  <img alt="Lead Lag Pumps with Proof_0 off. Pumps 1 and 2 are running to meet the demand for two pumps." src="docs/screenshots/lead-lag-pumps-light.png" width="100%">
</picture>

</details>

### Explore live tags with RBP Explorer

In a source build, go online with the Traffic Light Sequencer and choose **Simulator → RBP sharing → Start sharing**. Run [RBP Explorer](docs/rbp-preview.md) from the repository root. Select **Simulator → Connect** to see the lights and timer, inspect tag keys and track response times.

```powershell
dotnet run --project tools/Rbp.Explorer
```

Sharing is off by default. It lets other processes on this computer read the simulator’s global tags. **Stop sharing** closes the listener without changing the simulator’s mode. The editor, Explorer and console client use the standalone [Rbp.Client library](src/Rbp.Client/).

### Monitor hardware with RBP

In a [source build](#run-from-source), every new [hardware target](#targets) starts with [RBP over USB](docs/rbp-preview.md#try-it-over-usb). In **Program & Deploy**, select the **USB port** and choose **Build & Download**. After a successful download, choose **OK** to connect over USB. The editor verifies the running build and published tags before showing live values.

Downloading replaces the program and any stored project. Keep a local copy before [upgrading older firmware](docs/rbp-preview.md#upgrading-older-firmware).

- **USB on AVR and ESP32** — Monitor global, private and System values, change writable tags, operate buttons and switch between Run and Stop. Edit ladder logic and bindings offline. The classic Nano, Uno R3 and 5 V, 16 MHz Pro Mini use RBP Lite with the same controls and up to eight values per read.
- **[Secure TCP](docs/rbp-preview.md#secure-tcp-on-esp32) on ESP32** — Select **Enable Wi-Fi (Secure TCP)** and enter the network settings before downloading. The USB download pairs this Windows account. To use the same controls over mutual TLS, disconnect and connect to the verified IP address.
- **[Standard TCP](docs/rbp-preview.md#standard-tcp-on-esp32) for one external reader** — On a trusted, isolated network, you can also enable **Standard TCP (read only)** for Explorer or an HMI. Anyone on the subnet can then read all global tags without authentication or encryption. The editor always uses Secure TCP for network controls.

Every supported AVR and ESP32 board can [store an editable copy](docs/rbp-preview.md#recover-a-stored-project) alongside the program if both fit in flash. Check **Store Project In Download** before downloading to enable it. The option is off by default. Use **Upload** to recover the copy over USB or, on ESP32, from the paired editor over Secure TCP.

Keep the [USB control port](docs/rbp-preview.md#usb-controls-in-the-editor) physically secure. Anyone with access can operate the controller, retrieve a stored project and replace a Secure TCP pairing.

The separate [ESP32 Wi-Fi bench](docs/rbp-esp32-bench.md) runs two authenticated, read-only clients against the Traffic Light Sequencer on a 38-pin DevKitC. It requires a dedicated test sketch and a local console for USB pairing.

### Edit a rung

Open **Help → Examples → Batch Counter** while offline. Click a wire to choose where the next instruction goes. The blue **+** marks the spot between the part sensor and the contact that stops the count at three.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/batch-counter-dark.png">
  <img alt="Batch Counter open in the ladder editor with a wire selected, the Logic toolbar visible and the part counter preset to three." src="docs/screenshots/batch-counter-light.png" width="100%">
</picture>

### Follow a signal through a running program

Run **Supply Fan** in the simulator. Right-click `Fan_Request` and choose **Toggle**. Wait five seconds for the alarm. In **Global Tags**, toggle `Input.Fan_Proven` to simulate the fan starting. The alarm clears and bit 0 of `Fans[0].Status.StatusWord` turns on.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/live-tags-dark.png">
  <img alt="Global Tags shows fan feedback on, the alarm cleared and StatusWord under Fans[0].Status set to 1." src="docs/screenshots/live-tags-light.png" width="100%">
</picture>

<details>
<summary>See the six-routine Air Handler Simulator in action</summary>

Download the [Air Handler Simulator project](samples/Air%20Handler%20Simulator.ladder.json), open it and run it in the simulator. In **Operator**, click **Hold** on `Auto_PB`, then open **Feedback**. The virtual damper takes one second to open. Once the fan starts, its run feedback arrives 800 ms later.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/air-handler-dark.png">
  <img alt="The Air Handler Feedback routine running with damper and fan timers complete and both proof outputs on." src="docs/screenshots/air-handler-light.png" width="100%">
</picture>

</details>

## Targets

Open [Nano Supply Fan](samples/Nano%20Supply%20Fan.ladder.json) and choose **Arduino Nano → I/O Mapping → Configure**. Select D2 on the pin map to see the pull-up and debounce settings for `Input.Fan_Request`. D3 reads fan feedback and D13 carries the fan command.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/nano-pin-map-dark.png">
  <img alt="Arduino Nano pin map with Fan_Request selected on D2, Fan_Proven on D3 and Fan_Command on D13." src="docs/screenshots/nano-pin-map-light.png" width="100%">
</picture>

| Target | Environment | Connection |
| --- | --- | --- |
| Local Simulator | Built-in | Loopback TCP |
| Arduino Uno R3 (ATmega328P) | Arduino | USB serial |
| Classic Arduino Nano V3 (ATmega328P) | Arduino | USB serial |
| Arduino Mega 2560 Rev3 | Arduino | USB serial |
| Mega 2560 Pro Embed (Keyestudio KS0502, RobotDyn) | Arduino | USB serial |
| Arduino Pro Mini (ATmega328P, 5 V, 16 MHz) | Arduino | USB-to-serial adapter |
| ESP32 DevKitC (38 Pin, including matching NodeMCU-32S boards) | Arduino | USB serial or optional Wi-Fi |
| ESP32 DevKit V1 (30 Pin) | Arduino | USB serial or optional Wi-Fi |
| ESP32 D1 Mini (including MH-ET LIVE MiniKit) | Arduino | USB serial or optional Wi-Fi |
| ESP32 D1 R32 (ESPduino-32) | Arduino | USB serial or optional Wi-Fi |
| ESP32 LOLIN32 Lite | Arduino | USB serial or optional Wi-Fi |
| ESP32-C3-DevKitM-1 | Arduino | USB-to-UART or optional Wi-Fi |
| ESP32-C3 SuperMini (16 pins, 4 MB) | Arduino | Native USB or optional Wi-Fi |
| Seeed Studio XIAO ESP32C3 | Arduino | Native USB or optional Wi-Fi |
| ESP32-S3-DevKitC-1 (N16R8) | Arduino | USB-to-UART or optional Wi-Fi |
| ESP32-S3 SuperMini (18 pins, FH4R2) | Arduino | Native USB or optional Wi-Fi |
| Seeed Studio XIAO ESP32S3 | Arduino | Native USB or optional Wi-Fi |
| Waveshare ESP32-S3-Zero and Zero-M | Arduino | Native USB or optional Wi-Fi |

The simulator runs without Arduino software. Hardware builds automatically use the Arduino CLI bundled with Arduino IDE 2 or a standalone Arduino CLI. Install **Arduino AVR Boards** for the Nano, Uno R3, Mega 2560 and Pro Mini or **esp32 by Espressif Systems** for the listed ESP32, ESP32-C3 and ESP32-S3 designs. Open **Edit → Arduino Setup…** to check the installation and installed platforms. Search boards under **Build and Connect → + Target**. Native hardware uses digital I/O.

Choose **Build** to compile a hardware project without a USB connection. Discovery and compilation also work on Linux from source with .NET 10 and Arduino CLI. The packaged desktop release, USB downloads, the editor’s serial monitor and Wi-Fi provisioning currently require Windows. See the [Arduino setup guide](docs/editor-guide.md#arduino-setup).

## Build and test

```powershell
dotnet build Rungbrandt.slnx
dotnet run --project tests/LadderEditor.RegressionTests
dotnet run --project tests/LadderEditor.ToolchainTests
dotnet run --project tests/LadderEditor.RbpTests
dotnet run --project tests/Rbp.ClientTests
dotnet run --project tests/LadderEditor.MegaRbpTests
dotnet run --project tests/LadderEditor.Esp32RbpTests
```

- [Rungbrandt manual](docs/manual.html) includes illustrated ladder basics and an instruction index. In a source build, choose **Help → Manual**. To read it from a checkout, open the HTML file in a browser.
- [Editor guide](docs/editor-guide.md) covers the ladder, tags, diagnostics, simulator, and hardware deployment.
- [Example projects](samples/) include the built-in simulator examples and Nano bench project.
- [Regression checks](tests/README.md) describes optional host-built firmware tests.
- [Controller protocol](docs/controller-protocol.md) covers the simulator, Native Code monitoring and ESP32 USB setup.
- [Rungbrandt Protocol 1.0 draft](docs/rbp-v1.md) proposes a common interface for HMIs, the editor and PLC-to-PLC messaging.
- [Release packaging](docs/releasing.md) explains how to build the Windows installer and portable ZIP.
- [Roadmap](docs/roadmap.md) tracks ideas for future versions.

## License

Rungbrandt is available under the [MIT License](LICENSE). Third-party components retain their own licenses. Both Windows packages include their notices in `ThirdParty/`.
