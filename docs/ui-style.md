# Rungbrandt UI style

`ShellStyle` owns the editor palette and shared control styles. The compact Avalonia Fluent theme supplies the system font, focus indicators, and native selection. Match the same surface roles and control hierarchy in mockups. [ShellStyle.cs](../src/LadderEditor/ShellStyle.cs)

## Layout and typography

- Use the shared title band for page titles and the sidebar surface for project navigation. Keep title, workspace, and status bands consistent from page to page.
- Keep **Back** at the upper left of the workspace header. Separate it from routine controls with a 1 DIP vertical rule. Keep page actions on the right and move the title to a second row when space is tight.
- Use compact spacing. Start with 10–12 DIP at page edges, 8–10 DIP between sections, and 4–8 DIP between related controls. Use single-pixel separators and 4 DIP corners on controls and bounded panels.
- Use the system sans-serif font for labels, prose, and controls. Set headings in semibold. Use monospace for ladder operands and instruction names, and align comparable numeric values so they are easy to scan.
- Keep frequent actions and current status visible. Put optional setup and capability lists behind labeled disclosures. Use dialogs for edits that need their own fields and an explicit Apply or Cancel.
- Use `ShellStyle.EditBar` for contextual editing. Keep fields and related actions together on the left. Place `ShellStyle.DeleteButton` at the right edge with a label that makes its scope clear. Let the controls wrap independently of any scrollable table. Keep passive hints on a neutral band. See the [edit bar mockup](../mockups/edit-bars.html).

## Surfaces, actions, and status

- Use the band color for chrome and framed sections, the workspace color for page content, and the section color for dialog surfaces. Use shared border, field, hover, and pressed styles.
- Reserve the primary blue action for the main command in each group, such as Build & Download in Program & Deploy or Apply in a dialog. Use neutral buttons for related actions. Keep the native keyboard focus indicator visible.
- Keep semantic colors and text consistent. Input tags use teal and Output tags use amber. Controller status text uses green for Run, amber for Stop, and red for Fault. The sidebar controller header uses green, light gray, and red fills for those modes. Pair color with a readable status or namespace label.
- Review the same page state in the mockup and app. Compare the title and project tree, surfaces, field and button sizes, primary action, and status colors in both themes. Check the narrowest supported width and keyboard focus in any new dialog or inline editor.

## Ladder and instructions

Use these patterns for new instructions and changes to existing ones. If a design needs an exception, [raise it with the user before implementation](../AGENTS.md#ladder-ui-standard).

### Ladder workspace

- Keep **Back**, a divider and the zoom controls together on the left. Center the routine title, ribbon tabs and grouped instruction tiles. Keep **Private Tags** and **Insert…** on the right. Use the existing icon above each instruction name.
- Keep the ladder steady when switching tabs or dragging a branch endpoint. Preview branch changes over the current layout until the user drops the endpoint.
- Keep rungs horizontal. **Fit to Width** uses the widest rung and stops shrinking at 75%. Allow horizontal scrolling beyond that point. Keep drawing, pointer targets and inline editors aligned at every zoom level.

### Instruction faceplates

Keep contacts and coils compact. For blocks, use the shared frame, mnemonic, header divider and operand rows. Align field names on the left and tags, values and units on the right. Show the instance tag in the header when present. Give settings and read-only status separate groups where needed.

| Field | Appearance and interaction | Reference |
| --- | --- | --- |
| Operand | Double-click the tag, literal or **Select operand** to open the picker. Show a bound value beneath its tag where supported. A literal occupies one line. | MIN, CLAMP |
| Numeric setting or writable value | Double-click to edit in place with the text selected. Show units in the readout. **Enter** validates and saves. **Escape** or leaving the editor cancels. | LLC Start delay, SEQ Length, timer and counter PRE/ACC |
| Dropdown | Show the current choice with a down chevron at the right. A single click anywhere on the row opens a menu below it with the current choice marked. | LLC Rotation |
| Checkbox | Put the label on the left and the shared checkbox on the right. A single click on the label or box toggles it. Preserve the existing grouped SRI/SRO options and the mixed Hold Last state. | HYS Reverse, SEQ Loop |
| Status | Show the reading in the block. Use a dash when the value is unavailable and keep zero distinct. Leave read-only fields out of the edit controls. | LLC Running and LeadIndex |

Keep settings on the faceplate. Bindings, literals, dropdowns and checkboxes follow the [rung editing rules](../AGENTS.md#ladder-instruction-editing). The value beneath a tag follows the existing value permissions. For example, changing a timer tag edits the rung, while changing its current PRE edits the tag value.

### Blue selection bar

- Use `ShellStyle.EditBar` for an editable selection. Start with the bold mnemonic, then at most one plain identifying tag, then a short muted hint. Prefer the instance, destination or output. Omit the tag when no single tag identifies the block.
- Keep the hint specific to available actions. For HYS use “Double-click to edit. Click Reverse to toggle.” For a timer with live value access only, use “Double-click PRE or ACC to edit the live value.”
- Keep fields, individual operand buttons and settings off the bar. For blocks with operand rows, hover over the mnemonic for the full list and use **F2** to choose an operand when editable.
- Keep **Delete** with its icon at the right edge when removal is allowed. Center the contents vertically and let long hints wrap. Use the neutral band for a selection with no available edits.

### Reference checks

Compare the app and mockup in light and dark themes at normal and narrow widths. Use [Room controls](../mockups/ladder-zoom.html?sample=rooms) for HYS and math, [Lead Lag Pumps](../mockups/lead-lag.html) for dropdowns and times, and the **Current** view in [timers and counters](../mockups/timer-counter-inspector.html) for the compact bar. Check the affected controls with both mouse and keyboard, including the difference between editing a rung and writing a live value.

Start with [LadderLayout](../src/LadderEditor/LadderLayout.cs) for sizing, [LadderSurface](../src/LadderEditor/LadderSurface.cs) for drawing and hit testing, and [LadderView](../src/LadderEditor/LadderView.cs) for the selection bar and editors.
