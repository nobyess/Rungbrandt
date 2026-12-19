# Editor guide

Choose **Help → Manual** to open the [offline manual](manual.html) in your browser. Select one ladder instruction and press **F1** to go straight to its page. Otherwise, **F1** opens the [Quick Start guide](quick-start.md), also available under **Help → Quick Start**.

Choose **Auto**, **Light** or **Dark** at the right end of the menu bar. **Auto** follows your system theme. The editor remembers the choice on this computer across projects.

## Edit the ladder

The editor opens a blank project unless you supply a project file at launch. **Help → Examples** opens an editable copy of Traffic Light Sequencer, Car Wash Sequencer, Lead Lag Pumps, Room Controls, Batch Counter, or Supply Fan with Simulator selected. Use **File → New Project** to start fresh or **File → Save As** to save a copy. **File → Exit** prompts you to save if the project has changes. Project files use the `.ladder.json` extension.

Use **Back** in the upper left of the page header to return to the previous page. Hover over it to see where it will take you. For example, after opening a rung from Cross Reference, use **Back** to return to the results. Opening a project starts a new page history.

Open **Project** in the sidebar to edit the project name, description, and arithmetic version while offline. Choose **Apply** to update the fields together or **Revert** to discard pending edits. Use **File → Save** to write applied changes to disk.

The zoom controls are at the upper left of the routine header. **Fit to Width** (the default) uses the widest rung in the routine to set the zoom between 75% and 100%. Scroll horizontally if the rung still needs more room. For manual zoom from 50% to 200%, choose a percentage, hold **Ctrl** and scroll over the ladder, or press **Ctrl+Plus** or **Ctrl+Minus**. **Ctrl+0** returns to 100%. Rungbrandt remembers your choice across routines and restarts.

- The project sidebar keeps every section open. Click a page or select it and press **Enter** to show it in the workspace. The current routine name appears centered above the instruction ribbon. **Routines** lets you change the saved execution order.
- Click a wire and pick an instruction from the ribbon. Right-click any ribbon command to add it to **Favorites** or remove it. Favorites are saved in editor preferences, shared across projects, and grouped by ribbon category. The other tabs group rung and branch actions, Boolean logic, data movement, comparisons, math, timers, and interface instructions such as SRO. Double-click the tag label or **Select operand** to open the tag picker. Search, browse into a structure or array, or type a full reference and press **Enter**. Type a new tag name and choose **Create Global** or **Create Private** to create and bind a tag of the instruction’s expected type.
- On a selected wire, press **Insert** or choose **Insert…** to open the instruction picker at the cursor. Type a mnemonic or description, use the arrow keys to choose a match, and press **Enter** to insert it. **Escape** closes the picker.
- Use **Ctrl+C** or **Ctrl+X** to copy or cut the ladder selection. Instructions, branches, paths, and rungs share one clipboard format. Right-click a wire for **Paste Here**, or select it and press **Ctrl+V** to insert the copied logic.
- **Toggle** in the Boolean instruction menu flips a tag value, including timer status bits such as `ProofTimer.DN` and bits in integer tags. It writes the live value when connected to the matching controller project and the initial value when disconnected. Green follows the tag value independently of rung continuity. `XIC` and Boolean coils light when their tag is true. `XIO` lights when its tag is false.
- `OTL` sets a Boolean when its rung is true. `OTU` clears it when its rung is true. A false rung leaves the value alone. When both execute on the same tag, the last write in scan order determines the value.
- `TOG` flips its BOOL once when the rung becomes true. A rung that starts true when the controller enters Run flips its BOOL once on the first scan.
- `BTN` adds a momentary pushbutton to the ladder. Bind it to a dedicated Private or Global BOOL, connect to the matching project in Run, and press and hold the button. The block passes incoming rung power while its tag is true. An `OTU` can clear the tag during the press. Release, Stop, Fault, or a 750 ms lapse in the hold signal also clears it. On legacy ESP32 VM firmware, rung gating requires version 0.8.0 or later.
- `SW` adds a maintained ON/OFF switch under **Logic**. Choose an unmapped Private or Global tag. Bind the switch to a BOOL or a fixed bit of an integer, such as `Controls.0`. A second switch on `Controls.1` operates independently. The simulator supports all signed and unsigned integer widths. Native Code supports bits 0 through 31 of DINT and UDINT tags. Clicking changes the initial value offline or the live value on a matching connected project. Like `XIC`, the switch passes incoming rung power while its bit is on.
- `ONS` passes continuity for one scan on a false-to-true transition. Give each one-shot a dedicated writable BOOL storage bit. Entering Run initializes its storage so an already true input waits for a fresh rising edge.
- Under **Logic**, `OSF` pulses its **Output** for one scan when the incoming rung changes from true to false. Assign two distinct writable bits to **Storage** and **Output**. Storage tracks the incoming rung state. Both bits start cleared on entering Run. The rung continues with its incoming state, so use an `XIC` on the Output bit in a following rung to act on the pulse. For example, use it to count button releases. See [Rockwell’s OSF reference](https://www.rockwellautomation.com/en-us/docs/factorytalk-design-studio/current/contents-ditamap/instructions/instruction-set/bit-instructions/one-shot-falling--osf-.html).
- Under **Math**, `MOD` writes the remainder after dividing Source A by Source B. The sign follows Source A, so `-17 MOD 5` gives `-2`. `ABS` writes the magnitude of its source, so `ABS(-17)` gives `17`.
- **Math → SCP** scales a value directly, with no instance tag. Enter **Input**, **Input Min**, **Input Max**, **Scaled Min**, **Scaled Max**, and **Destination** in that order. The first five fields accept numeric tags or constants. The destination must be a writable numeric tag. For example, `SCP(Signal, 4, 20, 0, 100, Percent)` maps 12 to 50. Reversing either range reverses the scaling direction. Values beyond the input limits continue along the same line, so 24 gives 125 in this example. See the [SLC 500 instruction reference](https://literature.rockwellautomation.com/idc/groups/literature/documents/rm/1747-rm001_-en-p.pdf#page=617).
- **Math → MIN** and **MAX** select the smaller or larger of two numbers. **CLAMP** limits a value to a range. For example, `CLAMP(Request, 20, 80, FanSpeed)` writes 20 for a request of 10, 60 for 60 and 80 for 95. Equal limits give a fixed result. Use **Compare → LIM** to test whether a value is in range.
- Math instructions write only on a true rung. A zero divisor, equal SCP input limits, reversed CLAMP limits, or an out-of-range result faults the instruction and leaves the destination unchanged. SCP applies the project rounding mode to the final integer result.
- **Process → HYS** switches a BOOL at two thresholds. With `HYS(Warmest, 75, 72, Cooling)`, cooling starts at 75 and stops at 72. Check **Reverse** for heating, which starts at 72 and stops at 75. Between the thresholds the output bit holds its value, so give it a dedicated tag. A false rung clears it in either mode. High must exceed Low. Use **Edit Rung → Verify → Apply** for online changes to Reverse or the operands on supported targets. Values of bound tags can still be adjusted through normal live writes.
- `MOD`, `ABS`, `SCP`, `MIN`, `MAX`, `CLAMP`, `HYS` and `OSF` run on the simulator and Native Code targets. The legacy ESP32 VM lacks these instructions. Native floating-point calculations use the board’s precision, which can affect rounding near a boundary.
- Search **Insert…** for `MOV`, `CLR`, `ADD`, `SUB`, `MUL`, `DIV`, `EQU`, `NEQ`, `GRT`, `LES`, `GEQ`, `LEQ`, or `LIM`. Double-click each operand to bind a numeric tag or enter a numeric constant for a source. `MOV` copies its source into the destination when the rung is true. `CLR` writes zero to its numeric destination while the rung is true. Comparisons pass continuity when their condition is true. `LIM` includes both bounds. If Low Limit exceeds High Limit, it passes values at or above Low Limit or at or below High Limit. Division by zero and results outside the destination range fault at the instruction.
- The **Data** ribbon includes `POPCNT`, `SHL`, `SHR`, `AND`, `OR`, `XOR`, and `NOT`. These instructions write only when the rung is true. Source operands accept integer tags or signed DINT literals. `POPCNT` counts set bits. Shifts fill with zeros and yield zero at or beyond the source width. A negative shift count faults. `AND`, `OR`, and `XOR` combine the raw source bits, and `NOT` complements the source-width bits.
- On the **Project** page, choose the **Version** under **Arithmetic** while offline. It applies to every build target. New projects use **Nearest even**. It evaluates decimal literals such as `0.1` as exact fractions for integer-destination math and rounds fractional results to the nearest integer, choosing the even integer on a tie. Integer division such as `7 ÷ 2` still stores `3` in a DINT. A decimal operand such as `2.0` makes `7 ÷ 2.0` store `4`. The reduced decimal numerator must fit a DINT and the denominator must be from 1 to 2,147,483,647. Existing projects use **Legacy (truncate)** until you change the setting offline. For **Nearest even** numeric instructions on a legacy ESP32 VM target, use firmware 0.10.0 or later.
- For blocks with operand rows, hover over the instruction name in the bottom bar to see the full list. To change a binding or a constant, double-click its row on the block or select the block and press **F2** to choose an operand.
- Math and comparison blocks show each referenced tag's value just below its name. Double-click the value to edit it inline with **Enter** or cancel with **Escape**. Online reads and writes use the displayed tag reference. Offline, the inline editor updates the tag's initial value.
- Selecting a rung number, rung comment, left-rail insertion cursor, branch gap, or path junction opens the **Rung** tab. Selecting a wire or instruction keeps the current tab.
- Select a rung cursor on the left rail and press **Enter** or choose **Add Rung**. You can also double-click the cursor. Paste at that cursor with **Ctrl+V** or right-click it for **Paste Here**. Select a rung number for **Delete Rung**, or right-click it for **Cut**, **Copy**, or **Remove**.
- On the left rail, **↑** and **↓** alternate between rung numbers and rung insertion cursors. Press **→** from a rung number to start at its first wire.
- On a wire or instruction, **↑** and **↓** move between rungs or adjacent parallel paths at the closest position. At the top or bottom of a branch, the next arrow moves to the adjacent rung. Use **Shift+↑** or **Shift+↓** to reach insertion cursors, then press **Enter** to add there.
- Use **←** and **→** to move between wire cursors and instructions. Entering a branch goes straight to its top path. Moving past the first or last wire cursor of any parallel path returns to the wire outside the branch on that side.
- `TON`, `TOFF`, and `RTO` show PRE and ACC in milliseconds. Double-click either value to edit it on the block. Press **Enter** to commit a valid value from 0 to 2147483647 milliseconds. A connected editor writes that live member before the next scan. A disconnected editor updates the member's initial value. **Escape** cancels the edit. `RTO` holds ACC and DN when the rung goes false and resumes timing when it becomes true.
- `CTU` and `CTD` can share a `COUNTER` tag. Each counts once on a false-to-true transition of its own rung. An already true rung on the first scan in Run waits for a fresh transition. PRE and ACC are signed DINT values with the same inline editor as timers. DN indicates that ACC has reached PRE. The count wraps at the DINT limits and latches OV or UN until reset.
- `RES` clears the accumulated value and status of a `TIMER` or `COUNTER` while its rung is true, preserving PRE. A counter retains its most recent count-up and count-down rung states through reset so a held input waits for a fresh edge.
- Click a wire and choose **Add Branch** to insert a branch, including inside an existing path. Shift-click instructions on the same path to wrap a range.
- Leave a parallel path empty to make a wire bypass. It carries power from the split to the join whenever the incoming wire is energized. The other paths still execute, and conditions before and after the branch still apply. Each rung needs at least one instruction.
- Click a gap on either branch rail, then press **Enter** or choose **Insert Path** or **Extend Path** on the **Rung** tab. Double-click the gap to add the path directly. Click any path junction to select its row for **Delete Path**. Paths below a removed row move up. If one path remains, its contents fold back into the rung. **Escape** clears the preview.
- Right-click a path junction for **Cut**, **Copy**, or **Remove Path**. The top junction also offers **Cut Branch** and **Copy Branch** for the entire parallel block. **Paste Here** inserts logic at the clicked end of a path or creates a new parallel path in a rail gap.
- Drag either top corner of a branch toward a blue dot on the wire. The rung stays still while a dashed vertical line marks the new split or join. When you widen a branch, dashed lines extend the lower wires to that point. Highlighted instructions will move into the top path or become shared by all paths. Release with the line visible to apply, or press **Escape** to cancel.
- Expand tags to inspect arrays, structures, and integer bits. In an operand, use a reference such as `Fans[FanIndex].Status.StatusWord.0`. If a global and private tag share a name, qualify it as `Global.Name` or `Private.Name`. Right-click an operand and choose **Show In List** to reveal its tag, member, array element, or bit. Choose **Cross Reference** to find uses from the ladder or tag pages.
- Use the read-only `System` tags as ladder operands on the Simulator, Arduino AVR Native Code, and ESP32 Native Code targets. `System.FirstScan` is true for the first scan after entering Run. `System.Timers.OneSecond` and `System.Timers.OneMinute` pulse for one scan as elapsed Run time crosses each boundary. `System.ScanTime` is a DINT in microseconds that reports the last completed Run scan and retains that value in Stop or Fault.
- `System.OnTime` is a read-only UDINT in milliseconds since the controller or simulator started. All rungs see the same value during a scan. The clock keeps counting in Stop and Fault. It wraps from 4,294,967,295 to zero about every 49.7 days and starts over on reboot. Allow for rollover when comparing timestamps.
- For live System values on native boards, use [RBP over USB](#rbp-monitoring-and-usb-controls) on supported boards or [Secure TCP](rbp-preview.md#secure-tcp-on-esp32) on a paired ESP32.
- Click the message at the bottom left to open **Status history**. It keeps timestamped messages across projects until you exit Rungbrandt. Consecutive repeats show a count. Use **Copy All** to copy the log, or press **Esc** to close it.
- Open **Project Diagnostics** from the warning and error counts in the status bar. Warnings appear above errors. Each hardware target lists a separate warning for each I/O tag without a pin assignment. Choose a warning to open that target, or choose a rung error to jump to the ladder. You can save a draft project and return to incomplete rungs later.

`LadderEditor.Core` holds the versioned project format, typed references, instruction definitions, routine ordering, logical I/O mappings, and the simulator's bytecode compiler and scan runtime.

`ProjectFile.PrepareFullDownload` prepares the complete project with all global and private tag data. Omitted scalar values in sparse arrays and structures resolve to `false` for `BOOL` and `0` for numeric types.

## Initial and live tag values

When connected, **Global Tags** and **Private Tags** show **Initial Value** and **Live Value** side by side. The controller loads the project's initial values at startup after download, even when [Store Project In Download](#store-and-upload-an-rbp-project) is off. That checkbox adds an editable copy for recovery. Values saved in older files appear under **Initial Value**.

- **Offline**, double-click an **Initial Value** to edit a scalar, member or array element. For a scalar tag, you can also use **Edit Tag…**. Hardware inputs get their values from the board. System tags and fields initialized by instructions have no editable initial value.
- **Online**, double-click a writable **Live Value** and press **Enter** to write it. BOOL values display as `1` or `0`, accept either numeric or `true`/`false` entry and offer **Toggle**. Live edits leave initial values unchanged.
- **To keep a live setting**, right-click an eligible row and choose **Copy Live Value to Initial Value**. This changes only the open project. Save the file to keep the change and download again to apply it at startup. Reconnecting to a Native Code target before that download may show **Project Mismatch**.

While offline, use **+ Tag** to create a tag. Select a top-level tag to show **Edit Tag…**, **Move Up**, **Move Down**, and **Delete Tag**. Double-click the tag name to open its properties. The project saves tag order within each namespace. Global tags appear in **Input**, **Output**, then **Internal** order.

## Step sequencer

Choose **Process → SEQ** and bind a dedicated global or private `SEQUENCER` tag. Double-click **Length** to set 1–32 steps and click **Loop** to allow wrapping in both directions. The defaults are six steps with Loop off. These settings belong to the rung. The instruction runs on the Simulator and Native Code targets. The legacy ESP32 VM does not support SEQ.

Open **Help → Examples → Car Wash Sequencer** to try it. In **Main**, the first three rungs drive the commands. Rung 4 runs the sequence. The remaining rungs use individual bits to show the active stage.

| Member of `Wash` | Type | Behavior |
| --- | --- | --- |
| `Step`, `Back` | BOOL | A rising edge advances or retreats one step. Simultaneous rising edges cancel. |
| `Reset` | BOOL | Holds position 1 while true, even with the rung disabled. Takes priority over both commands. |
| `POS`, `Output` | DINT | Read-only position and output word. Position 1 sets only `Wash.Output.0`. Position 32 sets bit 31, which makes the signed value negative. |
| `EN`, `Home`, `DN` | BOOL | Read-only indications for a powered rung, the first step and the last step, respectively. |

Entering Run starts at position 1. A false rung pauses movement and retains the active bit. A command already held at startup, during Reset, or while paused needs a fresh rising edge to move. With Loop off, motion stops at either end until you reverse direction or reset. With Loop on, stepping beyond either end wraps to the opposite end.

## Lead-lag controller

Open **Help → Examples → Lead Lag Pumps** and run it on the Simulator. Pump 0 starts with **Demand** at 1. Double-click the value below `Group.Demand` on the `LLC` block and try **1 → 2 → 1 → 2 → 1**, allowing a second between starts. The first time demand drops, pump 0 stops and pump 1 takes the lead. The next time, pump 1 stops and pump 2 takes the lead. Watch `LeadIndex` move from 0 to 1 to 2.

To try failover, switch off **Proof_2** while pump 2 runs. After two seconds pump 0 takes over. Restore **Proof_2** and press **Reset_Failures** to make pump 2 available again.

To build your own group, choose **Process → LLC**. Assign a dedicated `LEADLAG` tag (for example, `Group`) and a dedicated array of 1–32 `LEADLAG_UNIT` elements (`Pumps`). You can create both from the operand picker. Use the array name without an index. Leave **Demand** empty to use `Group.Demand` or enter a DINT tag or whole number. Negative demand counts as zero.

| Member | How to use it |
| --- | --- |
| `Pumps[0].Ready` | Set true when unit 0 is available to run. Losing Ready drops its command immediately. |
| `Pumps[0].Feedback` | Supply the unit’s running indication. Runtime counts seconds with feedback. |
| `Pumps[0].Command` | Read the run request in your output logic. The example simulates feedback on separate rungs. |
| `Pumps[0].Failed` | Missing feedback for the proof time latches a failure. Pulse `Group.Reset` to clear failures and restart proof timing. Runtime is unchanged. |
| `Group.LeadIndex` | Zero-based index of the unit with `Lead` set. If no unit is eligible, it reads −1. |
| `Group.Available`, `Group.Running` | Available counts ready units without failures. Running counts all units reporting feedback. |
| `Group.Insufficient`, `Group.Satisfied` | Insufficient means demand exceeds availability. Satisfied means commands and feedback agree and match demand. |

On the `LLC` block, click **Rotation** to choose a mode. Double-click **Start delay**, **Stop delay** or **Proof time** to enter milliseconds. Press **Enter** to save or **Escape** to cancel.

- **Cyclic** starts the next eligible unit after the last one commanded on, wrapping around the array. It remembers that place even when demand falls to zero. Units stop in the order they were commanded on. When the lead stops, `LeadIndex` moves to the unit that has been commanded on longest.
- **Fixed** favors the lowest available index.
- **Runtime** starts the available unit with the fewest running seconds and stops the commanded unit with the most, even if it is the lead.
- **Manual** keeps the lead until a rising edge on `Group.Rotate` or loss of availability.

Press **Advance** in the example to pulse `Group.Rotate`. In Cyclic, this can promote another running unit without changing the stop order. With only one unit running, rotating may stop it before its replacement starts.

Start and stop delays space successive changes as demand rises and falls. The first start and first stop are immediate. A false rung drops all commands together. The defaults are 5000 ms between starts, 0 ms between stops and 10000 ms for proof. A proof time of 0 disables failure detection. Missing feedback can trigger a replacement even after a successful start.

LLC runs on the Simulator and Native Code targets. Use **Edit Rung → Verify → Apply** for online binding and setting changes on supported targets. Live tag values such as `Group.Demand` remain separate. Map physical signals through global `Input.*` and `Output.*` tags in your own logic. Pin assignments require an offline edit and a download in Stop.

## Build and Connect

Open **Build and Connect** in the sidebar to add or remove targets. Select a target under it to open the target's page. Rungbrandt automatically chooses the build environment for each board. Each target keeps its own I/O mappings and controller settings. Open **Target Details…** to edit the target name and multiline description, then choose **Apply**. The **Virtual Machine** build system is available exclusively for the local Simulator. Hardware targets use **Native Code**, which supports the classic Nano, Uno R3, Pro Mini (5 V, 16 MHz), Mega 2560 and the ESP32, ESP32-C3 and ESP32-S3 boards listed below.

In **Connect & Monitor**, enter the controller's **Port/Address** and choose **Connect**. **Controller Status** shows the current mode and available diagnostics. Choose **Run** beside **Stopped** to start scanning or **Stop** beside **Running** to stop scanning. The button is hidden while disconnected or monitoring over read-only RBP. If the simulator reports a fault, **Show Fault Location** and **Clear Fault** appear in the same panel.

While connected, click the mode or chevron at the top of the sidebar to show **Stop** or **Run** and **Disconnect** without leaving the current page. Click again to fold the controls away. Opening and closing the panel leaves the controller mode unchanged. Read-only connections offer **Disconnect** only.

Other targets appear gray in the sidebar and the **Build and Connect** list while connected. Hover over a gray target to see which connection is active. To switch targets, choose **Disconnect** in the sidebar or on the connected target's page.

For a native target, **Build** in **Program & Deploy** compiles the program offline and reports compiler messages, flash use and static RAM. You can do this without a port, controller or Wi-Fi credentials. **OK** closes the log.

**Build & Download** opens the build log and can reuse a current native build. Choose **Download** in that window to open the controller confirmation, then confirm to start the transfer. If the confirmation reports warnings, choose **here** to open Project Diagnostics. Choose **OK** after a successful direct hardware download to verify the running build and monitor it over the same USB port. Close the result with **X** to stay offline. If **Connect & Monitor** was blank, it keeps the download port. A different saved monitor address returns when you disconnect. Save the project to keep each target's connection address, USB download port and latest build report. See the [editor UI style guide](ui-style.md).

### RBP monitoring and USB controls

In a [source build](../README.md#run-from-source), all supported Native Code boards use RBP. New targets start with USB only. Keep a local project copy before [upgrading older firmware](rbp-preview.md#upgrading-older-firmware). Opening the USB port can restart the controller in Run.

1. Disconnect and select the board's COM port under **Program & Deploy → USB port**. For ESP32, optionally select **Enable Wi-Fi (Secure TCP)** and enter the network settings.
2. Choose **Build & Download** and confirm the target and port. Downloading replaces the current program and starts the new one in Run. If Wi-Fi is enabled, the USB download also pairs this Windows account.
3. Choose **OK** to verify the build and connect over USB. To use paired Wi-Fi instead, choose **Disconnect**, enter the verified IP address under **Connect & Monitor → Port/Address** and choose **Connect**.

With [Secure TCP](rbp-preview.md#secure-tcp-on-esp32), each controller accepts one editor identity, paired over USB and stored under the current Windows account. To replace or revoke that pairing without downloading ladder logic, disconnect, select the board’s download COM port and choose **Pairing → Manage…**. Keep the matching project and protect the USB connection.

**Anyone with access to an RBP USB control port can operate the controller.** USB and the paired Secure TCP editor show global, private and System values. Use **Toggle**, `SW` or a live value field to change writable tags, including timer `PRE` and `ACC`. System values and hardware inputs remain read-only. Use **Run** and **Stop** in **Connect & Monitor**. In Run, hold `BTN` to operate a momentary button. If contact is lost, its hold expires 750 ms after the last refresh.

After a tag write, the ladder and tag browser keep the last confirmed reading visible while the editor checks the new value. For example, toggling `Controls.0` keeps the other switches on `Controls` visible. A dash means the reading is unavailable or has expired. **Copy to Initial Value** requires a fresh reading after the write.

If the editor reports read-only USB or Secure TCP access, check the [restart counter storage](rbp-preview.md#if-usb-controls-are-unavailable). Choose **Disconnect** before opening Explorer on the same port. Explorer always reads just the global tags.

**Use Standard TCP only on a trusted, isolated network.** Before downloading an ESP32 build with Wi-Fi, you can enable **Standard TCP (read only)** for one separate client such as Explorer. Anyone on the board's subnet can then read all global values without authentication or encryption. The editor always uses Secure TCP for IP connections to Native Code firmware.

To reconnect, enter the COM port or paired network address and choose **Connect**. The editor verifies the exact build and published tags before showing values. A different rung can cause a mismatch even when the tags match. Check the board, connection settings and project version. Open the matching project or use **Upload** when a copy is stored. Use **Build & Download** only to replace the firmware. Automatic recovery retries the same address and verifies the build again. Choose **Disconnect** to cancel.

**If a command's outcome is unknown, check the controller before reconnecting.** Opening USB can reset the board into Run. The editor waits for a manual reconnect after an unconfirmed command or a lost USB connection in Stop or Fault. It never repeats an unconfirmed write, mode change or button command. Check the current value and controller mode before acting again.

Live writes change current tag values only. RBP has no online rung edits. Change logic and bindings offline and download the revised program. For physical I/O changes, edit the mapping offline and download in Stop.

### Store and upload an RBP project

Every download installs the executable program in flash. To include a compressed, editable copy on any supported AVR or ESP32 board, check **Program & Deploy → Store Project In Download** before downloading. The option is off by default.

Use **Build** to check the combined size without connecting a board. If the program and editable copy exceed the available flash, the build stops before flashing. Reduce the project size or clear the checkbox and build again. A successful download replaces any previously stored copy, even if the checkbox is now clear. Keep a local backup.

Anyone with USB access can retrieve the stored project. On ESP32, the paired PC can also retrieve it over Secure TCP. Standard TCP readers and Explorer have no access. Select **Upload** while online or in **Project Mismatch**. Save any unsaved work when prompted. The editor checks the archive and running build before opening the recovered project. Save it with **Save As**. Its tag values come from the download. Online monitoring shows current values.

On a replacement PC, start a blank project, add the exact board and connect to its COM port. Choose **Upload** before any new download. The archive carries the active target's identity, connection type, ports and I/O mapping. It excludes other targets, local paths, pairing keys and Wi-Fi settings. See [step-by-step recovery and pairing](rbp-preview.md#recover-a-stored-project).

### Upgrade an older controller

Older Native Code projects using the **Rungbrandt** monitor, standalone **Standard TCP** or **USB + Standard TCP** open with USB only. Existing RBP USB and Secure TCP targets keep their settings. Opening a file leaves the running firmware and its network services unchanged.

Before upgrading, make sure you have the editable project saved locally. Check the board, bootloader and I/O mapping. Select Wi-Fi and project storage again if needed. **Build & Download** replaces the program and any stored copy. See [migration details](rbp-preview.md#upgrading-older-firmware).

### Arduino Setup

The simulator requires no Arduino installation. At startup, Rungbrandt looks for Arduino CLI and installed board packages in the background. Native target pages show the last detected package or the latest check for that board. Switching targets or bootloaders uses this information without running the CLI again. You can choose **Build** while discovery is running or if the last check found no tools.

Open **Edit → Arduino Setup…** or choose **Setup…** beside **Arduino** on a hardware target. The dialog shows the detected installation, CLI version, location and installed platforms. Choose **Recheck** to refresh this information.

- Rungbrandt prefers the CLI bundled with Arduino IDE 2 and uses the IDE’s configuration when available. If that installation cannot resolve the requested board and options, it tries a standalone CLI on PATH or in common installation folders. On Linux, a standalone [Arduino CLI](https://docs.arduino.cc/arduino-cli/installation/) on PATH works even if the IDE is packaged as an AppImage.
- To use one specific installation, expand **Advanced Configuration**, select **Use a custom Arduino CLI**, then browse to a trusted executable and an optional configuration file. **Apply** checks the installation and saves the setting for all projects on this computer. A failed check leaves the previous setting in effect. Clear the checkbox and choose **Apply** to return to automatic detection.
- If a board package is missing, install **Arduino AVR Boards** for Nano, Uno R3, Mega 2560 and Pro Mini or **esp32 by Espressif Systems** for supported ESP32 boards in Boards Manager. You can retry **Build** immediately after installation. Rungbrandt leaves package installation and upgrades to you.

Under **Build and Connect → + Target**, search by brand, model, processor or board ID. Compatible models share a single entry. The matching model appears below the list. Compare the header arrangement and USB position with the preview. If the window is narrow, widen it to show the preview. Select a board and expand **Board details** to inspect processor, memory and options when available. Choose **Add** to use the board's default environment. The default list contains the simulator and 17 board designs. Select **Include other boards** to browse planned targets and other boards detected by Arduino.

- **Supported** identifies a Rungbrandt hardware profile with its package present.
- **Setup required** means the tools or board package need attention. You can still add the target offline.
- **Planned** profiles are available for planning. They cannot build or download yet.
- **Discovered** boards come from the installed Arduino packages. You can inspect them, but they need a Rungbrandt hardware profile before you can add them. Package catalogs may include entries hidden in Arduino's board picker.

Each build checks the selected tools and the exact board options before compiling or reusing firmware. Changing the CLI, configuration or board package can require a fresh build. USB download, monitoring over serial and USB Wi-Fi setup are currently Windows-only.

The build and download logs each offer **Cancel** while work is in progress. Choose **Stop after this step** to let the current step finish, skip the remaining steps, and close the window. A canceled download can leave completed changes on the controller.

Existing VM Limited hardware targets open as legacy targets with their saved configuration. For targets that support Native Code, choose **Switch to Native Code** on the target’s page. The target keeps its settings and I/O mappings. Review the mappings, then choose **Build & Download** to deploy the converted program. Native Code currently supports digital I/O.

### Choosing an Arduino AVR board

Search **Build and Connect → + Target** for the model number or board name. The [full-size Mega 2560 Rev3](https://docs.arduino.cc/hardware/mega-2560/), [Keyestudio Mega 2560 Pro (KS0502)](https://docs.keyestudio.com/projects/KS0502/en/latest/docs/KS0502.html) and [RobotDyn Mega 2560 Pro Embed](https://robotdyn.com/mega-2560-pro-embed-ch340g-atmega2560-16au) use the same Arduino build settings. Choose **Arduino Mega 2560 R3** for a full-size board or **Mega 2560 Pro Embed** for either compact model. Projects saved with the original Keyestudio and RobotDyn IDs keep their existing mappings and firmware identities. The full-size board has a double header across the end. The compact boards have paired rows along the sides.

For compatible clones, search for `ELEGOO`, `Keyestudio` or `CH340`. Check the processor, clock, header layout and bootloader against the selected profile. A USB chip name alone cannot identify the board. The [Pro Mini](https://github.com/sparkfun/Arduino_Pro_Mini_328) profile is for the 5 V, 16 MHz ATmega328P with a USB-to-serial adapter. The classic Nano offers a separate **Old Bootloader** option.

On these AVR boards, D0 and D1 carry serial communications. The Mega supports digital I/O on D2–D53 and A0–A15. The ATmega328P boards support D2–D13 and A0–A5. A6 and A7 on the Nano and Pro Mini are analog-only and unavailable for digital assignments. Multiple contacts for one signal share a single assignment.

[RBP](#rbp-monitoring-and-usb-controls) provides USB editor controls on every AVR board listed here. The classic Nano, Uno R3 and 5 V, 16 MHz Pro Mini use RBP Lite. These ATmega328P boards store tag names in flash and poll up to eight visible values per request without watch groups. They use the same [project storage and upload](#store-and-upload-an-rbp-project) workflow as the Mega.

RBP reserves the last 128 bytes of AVR EEPROM for a restart counter. If it finds unrelated data there, it leaves the data intact and limits the connection to read-only monitoring.

### Arduino Nano Native Code

Open [Nano Supply Fan](../samples/Nano%20Supply%20Fan.ladder.json) for a bench project with both Nano and Simulator targets. The Nano mappings are D2 for fan request, D3 for fan feedback, and D13 for the onboard command LED. The two inputs use active-low pull-ups. The Nano target uses Arduino CLI with the **Arduino AVR Boards** package. Install Arduino IDE 2 or put `arduino-cli` on PATH.

Choose the Nano's **Bootloader** and enter its download COM port under **Program & Deploy → USB port**, or use the chevron to list detected COM ports. RBP Lite works with both **Standard** and **Old Bootloader**. Choose **Build & Download** to flash the firmware. Flashing resets the Nano and replaces its program. Choose **OK** to monitor the Nano on that COM port and read or write live values from the ladder and tag pages. In the bench project, right-click **Manual_Request** and choose **Toggle** to drive the D13 LED with the D2 switch open. Double-click the timer's **PRE** or **ACC** value and press **Enter** to write it. Hardware inputs follow their pins. Disconnect to change the program and download the updated build. [Arduino Nano bootloader options](https://support.arduino.cc/hc/en-us/articles/4401874304274-Select-the-right-processor-for-Arduino-Nano)

Native Code targets support all current instruction mnemonics. User tags use BOOL, DINT, UDINT and REAL, including nested structures and arrays. The bitwise instructions accept DINT and UDINT tags. An operand can use one variable DINT or UDINT index, such as `Fans[FanIndex].Running`. An instruction that accesses an out-of-range element faults the controller. Online readouts follow the selected element. Operator writes to array values require a fixed index. Physical I/O is digital.

DINT and UDINT each occupy four bytes. UDINT holds 0 through 4,294,967,295. Native `ADD`, `SUB`, `MUL` and `DIV` accept DINT and UDINT tags. Comparisons use the numeric value, so a DINT of −1 compares less than a UDINT of 0. Setting bit 31 on a zero UDINT gives 2,147,483,648. Use a UDINT to store `System.OnTime`. The clock wraps, but subtracting a larger value from a smaller one into a UDINT faults.

**Nearest even** mode supports exact decimal literals in mixed tag arithmetic. **Legacy (truncate)** mode supports whole numbers and small exact binary fractions such as `0.5` or `1.25`. Division by zero and arithmetic results outside the destination range fault. Keep large integers in integer tags. REAL can lose precision above 16,777,216. `BTN` clears on release, fault, or after 750 ms without a hold refresh. `SRO` uses mapped digital outputs, shifts the configured pattern when it changes, and follows the block's startup and fault settings. The generated sketch includes the `BTN` and `SRO` drivers only when the program uses them.

### ESP32 Native Code

Match the chip, memory, header order and pin count. The five classic ESP32 designs use 4 MB flash. Some vendors sell several layouts with similar names.

| Choose this design | What to look for |
| --- | --- |
| [ESP32 DevKitC (38 Pin)](https://docs.espressif.com/projects/esp-dev-kits/en/latest/esp32/esp32-devkitc/user_guide.html) | Two rows of 19, including matching Ai-Thinker NodeMCU-32S boards |
| [ESP32 DevKit V1 (30 Pin)](https://deepbluembedded.com/esp32-pinout-devkit-v1-datasheet-schematic/) | DOIT layout with two rows of 15 and no GPIO0 header pin |
| [ESP32 D1 Mini](https://guides.riot-os.org/boards/esp32-mh-et-live-minikit/) | WEMOS D1 Mini ESP32 or MH-ET LIVE MiniKit with four rows of ten |
| [ESP32 D1 R32](https://guides.riot-os.org/boards/esp32-wemos-d1-r32/) | ESPduino-32 with Uno-style headers and ESP32 GPIO numbering |
| [ESP32 LOLIN32 Lite](https://olerast.com/en/tools/pinout/lolin32-lite) | Two rows of 13, GPIO22 connected to the active-low LED |
| [ESP32-C3-DevKitM-1](https://docs.espressif.com/projects/esp-dev-kits/en/latest/esp32c3/esp32-c3-devkitm-1/user_guide.html) | Two rows of 15, 4 MB flash, onboard USB-to-UART bridge |
| [ESP32-C3 SuperMini](https://lab-allen.fr/files/2025/09/ESP32-C3-Super-Mini-top-pinout.jpg) | Two rows of 8, 4 MB flash. With USB-C at the top, 5V is at the upper right. Check the labels on MakerGO and NoLogo variants. |
| [Seeed Studio XIAO ESP32C3](https://wiki.seeedstudio.com/XIAO_ESP32C3_Getting_Started/) | Two rows of 7, 4 MB flash, D0 on GPIO2 |
| [ESP32-S3-DevKitC-1 (N16R8)](https://docs.espressif.com/projects/esp-dev-kits/en/latest/esp32s3/esp32-s3-devkitc-1/user_guide_v1.1.html) | Two rows of 22, 16 MB flash and 8 MB octal PSRAM. Use the **UART** connector for download and monitoring. |
| [ESP32-S3 SuperMini (FH4R2)](https://deepbluembedded.com/esp32-s3-super-mini-pinout-datasheet-schematic/) | Two rows of 9, 4 MB flash and 2 MB PSRAM. With USB-C at the top, TX is at the upper left and 5V is at the upper right. |
| [Seeed Studio XIAO ESP32S3](https://wiki.seeedstudio.com/xiao_esp32s3_getting_started/) | Two rows of 7, 8 MB flash and 8 MB PSRAM, D0 on GPIO1 |
| [Waveshare ESP32-S3-Zero](https://docs.waveshare.com/ESP32-S3-Zero) | Two rows of 9, 4 MB flash and 2 MB PSRAM. Includes Zero-M. With USB-C at the top, 5V is at the upper left and TX is at the upper right. |

Both SuperMinis, both XIAOs and the Zero use native USB-C for download and monitoring. The maps cover the main headers only. Rungbrandt selects the serial mode and memory settings automatically. On the XIAO boards, **I/O Mapping** shows the D label alongside the underlying GPIO number. Reserved contacts stay visible on the board diagram. The two DevKits use USB-to-UART.

Choose the matching ESP32 design in **Build and Connect → + Target**. Install the **esp32 by Espressif Systems** board package in the Arduino toolchain. Assign digital pins in **I/O Mapping**, select the board’s COM port under **Program & Deploy → USB port**, and choose **Build & Download**. The bootloader is set to **ESP32 default**. Flashing installs the compiled sketch in place of any VM firmware on that board.

Choose **OK** after a direct download to monitor the ESP32 over USB. To connect separately, enter a COM port in **Connect & Monitor → Port/Address** or use the chevron to refresh detected ports. The controller boots in Run and stays in its selected mode when the editor disconnects. Stop pauses ladder execution and applies the target’s configured Stop behavior to outputs while preserving live tag access.

All 12 ESP32 profiles support [paired Secure TCP](rbp-preview.md#secure-tcp-on-esp32) alongside USB. In **Program & Deploy**, select **Enable Wi-Fi (Secure TCP)** and enter the 2.4 GHz network settings. Choose **DHCP (automatic)** or **Manual IPv4**. Manual IPv4 requires an IP address and subnet mask. Gateway and DNS are optional. **File → Save** validates Wi-Fi edits. Windows encrypts the saved password for the current account.

**Build & Download** applies network settings and pairing over USB, then verifies the secure address. To return to USB-only firmware, clear **Enable Wi-Fi (Secure TCP)** and download again. To replace or revoke a pairing while keeping the current program, use [Pairing → Manage…](rbp-preview.md#replace-or-revoke-a-pairing).

**Controller Status** shows available diagnostics including uptime, peak scan time, longest monitor service gap, scans that exceeded 20 ms and partial frame timeouts. These counters start over at boot.

## Run the simulator

1. Select **Simulator** under **Build and Connect**. The first **Connect** or **Build & Download** starts the local simulator and restores its last program and tag values in **Stop**. A new simulator starts empty.
2. Leave **Port/Address** set to `localhost`. Choose **Build & Download**, then **Download** when the build finishes. Confirm **Download** to replace the simulator’s program and tag values. After a successful download, choose **OK** to start scanning and monitor the running project. To inspect the new program before its first scan, close the results window with **X** and choose **Run** when ready.
3. With the Supply Fan project loaded and running, right-click `Fan_Request` in **Main** and choose **Toggle**. `Output.Fan_Command` turns on. If `Input.Fan_Proven` stays false, `Fan_Proof_Alarm` turns on after the five-second proof timer. Toggle `Input.Fan_Proven` to clear the alarm. Use **Global Tags** or the routine’s **Private Tags** to inspect and edit other live values. Writes while running apply before the next scan.
4. To try a runtime fault in the sample, write `4` to `FanIndex` while running. The sidebar controller header shows **Fault** and **Show Fault Location** opens the instruction that encountered it. Correct `FanIndex` to `0`, choose **Clear Fault**, then **Run**.

**Connect** lets you inspect the loaded project without changing the simulator’s mode. If the ladder logic and tag definitions match, the editor goes online even if tag values differ. Otherwise, **Project Mismatch** offers **Download** to install the open project, **Upload** to open the simulator’s ladder, comments and live tag values, or **Cancel** to stay offline.

**Disconnect** closes the editor connection. The simulator stops when its last client disconnects, including after a lost connection. Reconnecting lets you inspect values and choose **Run** again. **Stop** stops scans and leaves the connection open. The simulator remains available across target switches. Closing the editor saves controller state and releases the port. The simulator stores this state separately from the editor project under `%LOCALAPPDATA%\LadderEditor\Simulator`.

**Upload** is available while the simulator is running or stopped. The editor prompts about unsaved changes before opening the uploaded project. Use **Save** or **Save As** to keep a project file.

## Connect to a controller by IP

For a paired ESP32, open the target under **Build and Connect**, enter its verified IP address in **Connect & Monitor → Port/Address** and choose **Connect**. An IP by itself uses the target's configured [Secure TCP](rbp-preview.md#secure-tcp-on-esp32) port, initially `49444`. Enter `IP:port` for an explicit port. The optional [Standard TCP](rbp-preview.md#standard-tcp-on-esp32) port, initially `49443`, is for read-only external clients. Saving the project remembers the address. The sidebar header shows **Offline** or the connected target and mode. Click the target name to return to its page, or click **Offline** to open **Build and Connect**.

Native Code uses RBP over USB or mutually authenticated TLS. The simulator and legacy ESP32 VM use [controller protocol v2](controller-protocol.md) with length-prefixed CBOR. On legacy ESP32 VM targets the controller must report the selected board profile and revision before the editor compares projects.

The [legacy ESP32-DevKitC-32 bench firmware](../firmware/README.md) can embed an ESP32 project for testing from its USB console. For deployment and live monitoring from the current editor, use the **ESP32 DevKitC (38 Pin)** Native Code target.

## Change the simulator program

Disconnect to change rungs, operands, instruction settings, or tag definitions. Reconnect and choose **Download** if **Project Mismatch** opens. You can also choose **Build & Download** in **Program & Deploy** while offline or connected to the simulator in **Stop**. Both paths ask you to confirm replacing the program and loading the project's [initial tag values](#initial-and-live-tag-values). After a successful download, choose **OK** to run the new program and monitor live values.

Live tag reads and writes remain available while connected. **Toggle**, **PRE**, and **ACC** write the displayed tag. Variable-index references such as `Timers[FanIndex]` can be read live. Live writes require a fixed index such as `Timers[2]`.

## Configure a controller and local I/O

Open **Build and Connect** and use **+ Target** to choose a board. Each target has its own pin assignments. The [listed ESP32, C3 and S3 designs](#esp32-native-code) support Native Code deployment. [DevKitC pinout](https://docs.espressif.com/projects/esp-dev-kits/en/latest/esp32/esp32-devkitc/user_guide.html) · [DevKitM-1 pinout](https://docs.espressif.com/projects/esp-dev-kits/en/latest/esp32c3/esp32-c3-devkitm-1/user_guide.html)

ESP32 Native Code connects over USB or Wi-Fi. Use **Enable Wi-Fi (Secure TCP)** in **Program & Deploy** to show the network fields. Windows encrypts the saved password for the current account.

Choose **Configure…** in a target's **I/O Mapping** frame to set up a tag’s pin, function, and parameters. Create tags in **Global Tags** before mapping them here. The tag list marks existing pin assignments for the selected target with a check. Input functions use compatible `Input.*` tags and output functions use compatible `Output.*` tags. Digital mappings use BOOL. Analog mappings use scalar integer or real tags. Assignments are saved in the project. Reassigning a pin preserves the tag's identity in the ladder. For ESP32 wiring that uses GPIO36 for `Input.Fan_Proven` and GPIO18 for `Output.Fan_Command`, see the [legacy bench test](../firmware/README.md#supply-fan-bench-test).

On boards with a pin map, use the **USB** or **FTDI** label to orient the board. Hover over a contact to see its name, assignment and any pin notes. In **Configure…**, select a tag and click an available pin to assign it. Clicking an assigned pin selects its tag. On the Nano, the ICSP header shares D11, D12 and D13 with the side headers. Selecting a shared signal highlights both locations. **Apply** saves the mapping to your project. Download in Stop to use the changes on the controller.

- **Digital input** settings include polarity, supported pull resistors, and separate on/off debounce times.
- **Analog input** settings include two-point scaling to engineering units and a damping time.
- **Analog output** settings include engineering-to-signal scaling, limits, and an optional ramp rate.
- **Output** settings specify a value or Hold Last separately for Stop and Fault.

The simulator lets you write the input tags' engineering values directly for testing. The current Native Code targets support digital I/O. Analog pin assignments and scaling settings are saved in the project for future hardware support. Hardware builds require a valid board profile and warn about unmapped I/O.

Change SRI and SRO operands and faceplate settings offline. Edit physical I/O mappings offline and deploy the updated project to apply them.
