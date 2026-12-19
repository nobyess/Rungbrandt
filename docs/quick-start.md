# Rungbrandt Quick Start

Rungbrandt opens a blank project with one empty rung in **Main**. Choose **Help → Quick Start** to keep the guide beside the editor. The simulator runs locally without a board or any Arduino software.

Select one ladder instruction and press **F1** to open its manual page. Otherwise, **F1** opens Quick Start.

## Run your first example

1. Choose **Help → Examples → Traffic Light Sequencer**. Each example opens as an editable copy. Use **File → Save As** to keep your changes.
2. In the sidebar, open **Build and Connect → Simulator**. Leave **Port/Address** set to `localhost`.
3. Choose **Build & Download**, then **Download** when the build finishes. If you need the simulator’s previous program, cancel and use **Connect → Upload** to retrieve it before continuing.
4. Confirm **Download** to replace the simulator’s program and tag values. When the download succeeds, choose **OK**. The simulator starts running and the editor shows live values.
5. Open **Routines → Main**. Watch `Cycle.ACC` count milliseconds. Green lasts four seconds, amber lasts two, and red lasts four. The cycle then repeats.

Use **Stop** on the Simulator page to pause execution and **Run** to resume. Choose **Disconnect** before changing the ladder. To run your edited program, repeat the download and choose **OK**.

## Try the other examples

Open another project from **Help → Examples**, then follow the same simulator steps.

| Example | What to try in Main | What to watch |
| --- | --- | --- |
| Car Wash Sequencer | Press **Next** twice for Foam. Try **Back**. Turn **Enable** off, then press **Next** and **Reset**. | The green dot on `SEQ` tracks the stage. Pausing holds the current stage. Reset always returns to Ready. |
| Lead Lag Pumps | Double-click the **Demand** value on `LLC`. Try **1 → 2 → 1 → 2 → 1**, allowing a second between starts. | Each drop to 1 stops the pump that started first. Watch `LeadIndex` move from 0 to 1 to 2. |
| Room Controls | Double-click the value under `RoomB` and try **74 → 72 → 74**. Then set `Request` to **10 → 60 → 95**. | `MIN` and `MAX` show the cooler and warmer rooms. `Cooling` stays on at the first 74 and off at the second. `CLAMP` limits `FanSpeed` to 20–80. |
| Batch Counter | Switch `Part_Sensor` on and off three times. Then press and hold `Reset_Batch` briefly. | `Parts.ACC` counts each rising edge. `Batch_Complete` turns on at three. Reset clears both. |
| Supply Fan | Right-click `Fan_Request` and choose **Toggle**. Wait five seconds, then toggle `Input.Fan_Proven`. | `Output.Fan_Command` turns on. Missing feedback raises `Fan_Proof_Alarm`. Feedback clears it. |

## Write a switch and lamp rung

1. Choose **File → New Project**. In **Main**, click the wire on the empty rung.
2. On the **Logic** tab, choose **SW**. Double-click **Select operand**, type `Enable` and choose **Create Global**. This creates a Boolean tag for the switch.
3. Click the wire to the right of the switch. Choose **Logic → OTE** and create another global Boolean tag named `Lamp` for the coil.
4. In **Project**, name the project and choose **Apply**. Press **Ctrl+S** to save a `.ladder.json` file.
5. Run the project using the simulator steps above. In **Main**, click the switch. The lamp should follow it on and off.

## Set up a hardware build

You can do this later. Rungbrandt uses tools already installed on your computer.

1. Install [Arduino IDE 2](https://www.arduino.cc/en/software/) or the [standalone Arduino CLI](https://docs.arduino.cc/arduino-cli/installation/). For Linux, put `arduino-cli` on PATH or browse to it in Rungbrandt.
2. Install the package for your board. In the IDE, use [Boards Manager](https://support.arduino.cc/hc/en-us/articles/360016119519-Add-boards-to-Arduino-IDE) for **Arduino AVR Boards** (classic Nano, Uno R3, Mega 2560 and Pro Mini). For the supported ESP32, ESP32-C3 and ESP32-S3 boards, follow [Espressif’s setup guide](https://docs.espressif.com/projects/arduino-esp32/en/latest/installing.html) for **esp32 by Espressif Systems**.
3. Rungbrandt detects Arduino IDE 2 at startup. If you installed it later, choose **Edit → Arduino Setup → Recheck** or build directly. Use **Advanced Configuration** only if you need to specify a different Arduino CLI.
4. While offline, open **Build and Connect → + Target**. Search by brand, model or board ID. Check the header layout in the preview, then choose **Add**. For example, `KS0502` finds **Mega 2560 Pro Embed** and `NodeMCU-32S` finds **ESP32 DevKitC (38 Pin)**. For ESP32 boards, match the chip, memory size and header order. On the ESP32-S3-DevKitC-1 N16R8, use the UART connector. Rungbrandt selects the build environment automatically. Open the target and configure the physical pins in **I/O Mapping**. Use matching global `Input.*` and `Output.*` tags.
5. Choose **Build** to compile without connecting to hardware. For a USB download on Windows, select the board's COM port in **Program & Deploy → USB port**. Check the options below before downloading.
6. Save your project. Choose **Build & Download** and confirm that you want to replace the board's program. After a successful USB download, choose **OK** to go online. Open **Main** to see live values.

### RBP options in a source build

- **USB** — Every new hardware target uses USB. The editor verifies the running program and shows live values after you choose **OK**.
- **ESP32 Wi-Fi** — Select [Enable Wi-Fi (Secure TCP)](rbp-preview.md#secure-tcp-on-esp32) and enter network settings before the USB download. The download pairs this Windows account. To switch to Wi-Fi, disconnect from USB and connect to the verified IP address. Leave **Standard TCP (read only)** off unless you want to share all global values without a password or encryption on a trusted, isolated subnet.
- **Project recovery** — Check **Store Project In Download** to [include an editable copy](rbp-preview.md#recover-a-stored-project) on any supported board, including the classic Nano, Uno R3 and Pro Mini. This is off by default. Anyone with USB access can retrieve a stored copy using **Upload**. If the build exceeds the available flash, clear the checkbox and build again. Keep a local backup either way.

**Before replacing older firmware**, make sure you have the editable project on your PC. See [upgrading older firmware](rbp-preview.md#upgrading-older-firmware).
