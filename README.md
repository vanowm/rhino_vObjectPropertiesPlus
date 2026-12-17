# vObjectProperties+  ·  v26.12.14.1430

vObjectProperties+ is a Rhino 8 and Rhino 9 plug-in that adds a per-document **Properties+** panel for inspecting and editing object geometry, attributes, annotation, rendering, and display settings.

## Features

- Reports context-sensitive geometry values such as length, total length, perimeter, radius, diameter, polygon sides, and document unit precision.
- Edits common attributes across single or multiple selections, with mixed values shown as varying.
- Shows the total attribute count in the Attribute User Text header, independent of search. Sync All fills only missing keys with one unambiguous value across selected objects; a row's sync button can also resolve conflicting values by letting you choose which to keep.
- Enables, edits, detaches, reattaches, and removes allowances on selected curves in the **Seam** section, using vSeam for all operations. For a linked seam, edit **Width** and press **Enter** or leave the field to rebuild the cut geometry with Rhino Undo. Select a finished curve and enter `0` to use it as the cut edge without an allowance. **Whole part** applies the width to the adjoining allowances; otherwise only the selected seam edges change. A rejected rebuild leaves the saved width and geometry unchanged. Use **Apply** for other seam settings.
- Provides Name, Layer, Display Color, Display Mode, Linetype, Linetype Scale, Print Color, Print Width, Section Style, and Hyperlink controls.
- Adds text font, height, alignment, style, and content controls for annotation objects.
- Edits document-stored vNest settings and custom key/value fields for individual parts or multiple selected parts, with stable group/boundary identities, display-only part-name overrides, preserved grain guides and material recipes, and resizable editors. Use **Facing** and **Reinforcement** to mark parts for priority nesting. **Facing** inherits the boundary mark created by `vFacing` unless overridden. Part renaming leaves drawing labels and group names unchanged.
- Part Data requires a loaded vTools with the shared vNest part reader. Standard Rhino properties work without vTools. With the reader available, original-part edits land in the record read by vNest. An unambiguous older record remains readable until an edit saves to the current identity. Picking a material from the dropdown saves immediately with the full vNest recipe; typed names save on Enter or when leaving the field. Existing nested copies and drawing geometry are not changed by editing the original part.
- Verified vNest groups can be reused when selecting another member, combining groups or reopening a drawing. Properties+ stores up to 2,048 hashed group and boundary fingerprints in local plug-in settings on normal Rhino shutdown, never in the drawing. Changed groups, loose details and ambiguous selections still go through vNest.
- Part Data, Seam and Attribute User Text preload during idle time in this order: expanded editors in view, expanded editors offscreen, then collapsed editors. Expanding a section raises its priority without restarting it. Reads pause while scrolling, and selection changes cancel stale work. Linked seam results and unchanged plain attribute rows can be reused. Block attributes and formulas require a fresh native read.
- Builds every nesting editor from field descriptors. New scalar fields from vTools automatically get matching controls; the part list recognizes stored part identities, displays discovered part types, and shows the selected part count in its **All** entry.
- The material dropdown uses the shared vTools material recipes and PatternSmith link color when available, with catalog tooltips and support for custom names. It shows known material-color swatches in the list and beside the closed field, using a background vTools lookup or saved recipes. Mixed and unknown values have no swatch. The native popup uses prepared rows without loading material data while opening; a finished color lookup waits for an open popup to close before updating it. The selected material is applied once the dropdown closes, and the field still works without vTools loaded.
- Reports occupied yardage and nested-copy counts for selected vNest tables in a material/table tree, with totals on expandable material parents and outline previews for selected materials or individual tables. Yardage follows vTools' `vSettings` > `vNest` display options when available, otherwise it rounds up to the next tenth. Material totals add the measured lengths before rounding; label tabs and unused stock tails do not contribute.
- In **Nest Tables**, choose **Plot / Cut...** to set PatternSmith overrides for the selected rows, or for all listed tables if no row is selected. A material row includes its tables. The vTools editor saves changes to the placed tables with Rhino Undo/Redo. **Use project** is the default, and mixed values stay unchanged unless edited. Requires a vTools build that supports table plot options.
- **Nest Tables** display checkboxes stay on single lines in aligned columns. The number of columns adjusts as the Properties+ panel is resized. Changing the ruler grid mode does not shift the other checkboxes.
- In **Nest Tables**, double-click an individual table row to open that table in vNest. Select one table and choose **Rename** from the context menu or press **F2** to edit its name in the list. **Enter** saves the name and drawing label with Rhino Undo; **Esc** cancels. Rename requires a vTools build that supports it.
- Controls selected-table ruler ticks, sizes, units, grid, cursor readouts and optional **Ortho lines** supplied by vTools. vTools owns the temporary display and saved options, so rulers remain available with Properties+ closed. Existing panel ruler preferences migrate once.
- Edits picture image, brightness, contrast, saturation, sharpness, transparency, alpha, and color-mask settings from either the selected-object properties or a document-wide Background images panel, using Rhino value-in-slider controls, named hide/show for contained objects, and native-image or two-point calibrated scaling that can include contained objects.
- Exposes custom render-mesh settings, shadow controls, and surface isocurve density.
- Offers a SelSame launcher when the vTools `vSelSame` command is available; matching, part-name lookup, and checked-criteria previews are handled by vTools.
- Includes Match and Details actions and stores unit-display preferences per document.
- Wraps object edits in Rhino undo records.

## Command And Panel

| Command | Purpose |
| --- | --- |
| `vObjectPropertiesPlus` | Toggle the per-document **Properties+** panel. |

The **Properties+** and document-wide **Background images** panels are available from Rhino's Panels menu. **Properties+** also appears as a page in Object Properties.

## Requirements

- Rhino 8 and Rhino 9 for Windows
- .NET 10 SDK with the .NET 7 targeting pack to build

## Build

From the repository folder:

```powershell
.\build.ps1
```

The default Release build targets Rhino 8 / .NET 10 and never commits or pushes. Maintainers can use `.\build.ps1 -Publish` to build all three variants, sign and push the release commit when needed, and publish their GitHub release packages.

## Installation

The Release plug-ins are:

- `bin/Release/Rhino8/net7.0-windows/vObjectPropertiesPlus.dll` for Rhino 8
- `bin/Release/Rhino9/net10.0-windows/vObjectPropertiesPlus.dll` for Rhino 9 Load it with Rhino's Plug-in Manager, then open **Properties+** from the Panels menu or run `vObjectPropertiesPlus`.

Runtime diagnostics are written to `vObjectPropertiesPlus.log` beside the loaded DLL. The file is cleared at startup and begins with the Rhino and plug-in versions.

## Versioning

Build versions use `yy.m.d.hmm`, derived from the newest C# source file rather than the compile time.

## License

Released under the [MIT License](LICENSE).

## Host-Isolated Installation

The installed DLLs, settings, logs and companion files live directly in bin/Release/Rhino8/net7.0-windows, bin/Release/Rhino8/net10.0-windows and bin/Release/Rhino9/net10.0-windows. Rhino 8 variants reference the Rhino 8 SDK; Rhino 9 references Rhino 9. There is no separate deployment directory or post-build copying step. Debug outputs and compiler caches remain separate by host/runtime.

For existing installations, Register.ps1 -Register validates all three DLLs, restores the per-user startup registration request, and updates plug-in/toolbar paths silently. Use -IncludeMachine as an administrator to repair existing machine-wide entries too. Previous values are backed up under backups/registration. Run registration from ordinary Windows PowerShell or from Rhino, not a Codex Windows sandbox: its registry view can differ from Rhino, so sandbox writes are refused. Confirm discovery after a normal Rhino restart; an in-process test does not verify desktop startup. Subsequent builds update the same registered files. Existing configuration values are preserved while missing defaults are added; existing toolbars are never overwritten. Close Rhino before updating a locked Release DLL, run build.ps1 once, then reopen Rhino. Use Debug for verification while Release is in use. The global material database and Rhino-native settings remain in their existing stores.

`build.ps1` builds and validates only Rhino 8 / .NET 10, without Git operations. Local Debug builds also target only Rhino 8 / .NET 10. Use `-Publish` for all three release variants: Rhino 8 / .NET 10, Rhino 8 / .NET 7, and Rhino 9 / .NET 10. The build checks locks and versions only for the selected outputs; `-Rebuild` forces recompilation when their C#-derived versions are unchanged. Publishing current outputs runs the metadata-only targets. GitHub release packages contain the three validated DLLs and separate Rhino 8/9 ZIPs with repository defaults, help, toolbars and notices, never installed profiles or logs.

The build script highlights each completed Rhino and .NET variant in green as it finishes. Skipped variants do not show completion lines.
