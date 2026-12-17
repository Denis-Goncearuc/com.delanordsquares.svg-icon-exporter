# Changelog

## 1.1.0 - 2026-12-16

- On import, creates SvgIconStyle in Assets/Data/Settings (or Assets/Settings) when the project has none
- New styles default to the settings folder
- Script icons for SvgIconStyle and the exporter window (show with Icon Assigner 1.3.0 installed)

## 1.0.0 - 2026-12-16

- First release as a package (moved out of Waiter Simulator 2's Assets/Scripts/Editor/SvgIconExporter).
- Icon Style presets: every look and output setting lives in a reusable asset, so settings survive reloads.
- Batch export (Ctrl/Shift-click), re-export of a style's icons, Favorites and Recently exported lists.
- Overwrite warning, output folder picker (with the Icon Assigner's library folders), icon-set list cached for a week.
- Fixed: exported colours no longer depend on the Editor skin (icons without their own colour export white).
- Fixed: a slow search could overwrite the results of a newer one.
- Sasquatch layout for the Icon Style.
