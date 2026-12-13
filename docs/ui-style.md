# Rungbrandt UI style

`ShellStyle` owns the editor palette and shared control styles. The compact Avalonia Fluent theme supplies the system font, focus indicators, and native selection. Match the same surface roles and control hierarchy in mockups. [ShellStyle.cs](../src/LadderEditor/ShellStyle.cs)

## Layout and typography

- Use the shared title band for page titles and the sidebar surface for project navigation. Keep title, workspace, and status bands consistent from page to page.
- Use compact spacing. Start with 10–12 DIP at page edges, 8–10 DIP between sections, and 4–8 DIP between related controls. Use single-pixel separators and 4 DIP corners on controls and bounded panels.
- Use the system sans-serif font for labels, prose, and controls. Set headings in semibold. Use monospace for ladder operands and instruction names, and align comparable numeric values so they are easy to scan.
- Keep frequent actions and current status visible. Put optional setup and capability lists behind labeled disclosures. Use dialogs for edits that need their own fields and an explicit Apply or Cancel.
- Use `ShellStyle.EditBar` for contextual editing. Keep fields and related actions together on the left. Place `ShellStyle.DeleteButton` at the right edge with a label that makes its scope clear. Let the controls wrap independently of any scrollable table. Keep passive hints on a neutral band. See the [edit bar mockup](../mockups/edit-bars.html).

## Surfaces, actions, and status

- Use the band color for chrome and framed sections, the workspace color for page content, and the section color for dialog surfaces. Use shared border, field, hover, and pressed styles.
- Reserve the primary blue action for the main command in each group, such as Build & Download in Program & Deploy or Apply in a dialog. Use neutral buttons for related actions. Keep the native keyboard focus indicator visible.
- Keep semantic colors and text consistent. Input tags use teal and Output tags use amber. Controller status text uses green for Run, amber for Stop, and red for Fault. The sidebar controller header uses green, light gray, and red fills for those modes. Pair color with a readable status or namespace label.
- Review the same page state in the mockup and app. Compare the title and project tree, surfaces, field and button sizes, primary action, and status colors in both themes. Check the narrowest supported width and keyboard focus in any new dialog or inline editor.
