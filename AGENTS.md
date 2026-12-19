# Ladder instruction editing

- Keep instruction definitions and tag values separate. Tag assignments, operand references, literals embedded in instructions, and faceplate settings (including checkboxes) are part of the rung definition. On targets that support online edits, change online-editable definitions through the matching **Edit Rung** draft and **Verify → Apply**. Offline changes use the normal project editor.
- Route instruction definition changes through `MainWindow.EditRung` or the existing offline project edit path. A new instruction, picker, shortcut, or faceplate control follows the same rule. Controller-side Apply must independently validate the proposed definition and active revision.
- Keep live reads and writes on the existing value APIs. Editing the current value of a bound tag, including timer PRE/ACC, and toggling a Boolean remain available through the existing permissions with or without a rung draft. Binding changes belong to the draft. Live writes apply to the displayed tag and survive canceling the draft.
- Require an offline edit and Download in Stop for changes to physical I/O configuration. Use the same rung-edit workflow for all instructions on each target. Validate operand types, compatible configured pin roles, and exclusive ownership of instruction-driven signals. SRI and SRO use ordinary live values for their DINT operands. ESP32 VM Limited currently requires stopped Download for all rung definition changes.
- Apply these rules to future feature requests and instruction designs. If a proposed feature conflicts with them, point out the conflict and keep the edit and value paths intact unless the user explicitly revises this policy.

## Numeric regression checks

- When changing calculation, comparison, conversion or bit instructions, compare the simulator with compiled native ladder code. Cover mixed DINT and UDINT operands around −1, 0, 2,147,483,647, 2,147,483,648 and 4,294,967,295. Include bit 31 and fractional rounding when relevant. Check that an out-of-range result faults without changing its destination.
- Keep integer comparisons and calculations exact across signed and unsigned inputs. Guard intermediate products before they overflow. Check both arithmetic versions and compile affected paths for AVR and ESP32. AVR floating point can lose integer precision above 2²⁴.
- For clock changes, test a Stop/Run transition and the 32-bit millisecond rollover of `System.OnTime`. The clock wraps independently of the range checks on ladder math.

## Physical I/O assignments

- Declare `Input.*` and `Output.*` only as global tags. Keep them at the top of Global Tags, with Input first and Output second. Private tags use the Internal namespace.
- Bind physical inputs only to project-wide `Input.*` tags and physical outputs only to project-wide `Output.*` tags. The tag type must match the pin function.
- Enforce this rule in the pin picker, assignment validation, and hardware builds for every board and build system. Create new pin tags directly in the matching namespace and preserve the declared namespace of existing tags.

## Desktop UI and mockups

- Follow [the desktop UI style guide](docs/ui-style.md). Use the shared ShellStyle palette and controls, and check the same page in the mockup and app in light and dark themes.

## Ladder UI standard

- For every ladder change or new instruction, follow [Ladder and instructions](docs/ui-style.md#ladder-and-instructions). Reuse the existing ribbon, faceplates, inline editors, dropdowns, checkboxes and compact selection bar. Keep settings on the block and the blue bar brief.
- **Flag exceptions before implementing them**, even when a later request appears to conflict with this standard. Remind the user of the current behavior, explain what would change and why, and offer a way to stay consistent when possible. Wait for the user's decision on the exception. Continue work that follows the standard.
- Treat an approved exception as specific to that case unless the user explicitly changes the standard.
