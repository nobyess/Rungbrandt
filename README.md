# Rungbrandt

Rungbrandt is a Windows desktop environment for programming, testing, and monitoring PLCs with ladder logic. Write routines, define global and private tags, and test programs in a local simulator. Build and flash the same project for supported Arduino AVR and ESP32 boards, then monitor and write live tag values from the editor.

## Install or update on Windows x64

Both packages include the .NET runtime. Save projects outside the application folder.

- **Installer** — Run `Rungbrandt-<version>-win-x64-Setup.exe` to install for your Windows account. To update, close Rungbrandt and run the newer installer. The installer is unsigned and updates are manual.
- **Portable ZIP** — Extract the entire ZIP to an empty folder and open `Rungbrandt.exe` there.

## Run from source

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) on Windows. From the repository root, run the editor in PowerShell.

```powershell
dotnet run --project src/LadderEditor
```

## Try the simulator

1. The editor starts with a blank project. Press **F1** for the [Quick Start guide](docs/quick-start.md) or choose **Help → Examples → Traffic Light Sequencer**.
2. Open **Build and Connect → Simulator** and choose **Build & Download**. Choose **Download** and confirm replacing the simulator’s program and tag values.
3. When the download finishes, choose **OK** to start the simulator. Open **Main** to watch green, amber and red repeat every ten seconds.
4. Try **Car Wash Sequencer**, **Batch Counter**, or **Supply Fan** from **Help → Examples**. Choose **File → Save As** to keep an editable copy.

## Targets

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

Choose **Build** to compile a hardware project without a USB connection. Discovery and compilation also work on Linux from source with .NET 10 and Arduino CLI. The packaged desktop release, USB downloads, serial monitoring and Wi-Fi provisioning currently require Windows. See the [Arduino setup guide](docs/editor-guide.md#arduino-setup).

## Build and test

```powershell
dotnet build Rungbrandt.slnx
dotnet run --project tests/LadderEditor.RegressionTests
dotnet run --project tests/LadderEditor.ToolchainTests
```

- [Editor guide](docs/editor-guide.md) covers the ladder, tags, diagnostics, simulator, and hardware deployment.
- [Example projects](samples/) include the built-in simulator examples and Nano bench project.
- [Regression checks](tests/README.md) describes optional host-built firmware tests.
- [Controller protocol](docs/controller-protocol.md) documents simulator and native monitoring messages.
- [Release packaging](docs/releasing.md) explains how to build the Windows installer and portable ZIP.
- [Roadmap](docs/roadmap.md) tracks ideas for future versions.

## License

Rungbrandt is available under the [MIT License](LICENSE). Third-party components retain their own licenses. Both Windows packages include their notices in `ThirdParty/`.
