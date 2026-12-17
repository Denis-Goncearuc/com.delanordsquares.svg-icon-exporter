# SVG Icon Exporter

`com.delanordsquares.svg-icon-exporter` by Delanord Squares. Editor only. Needs network access.

Browses the [Iconify](https://iconify.design) catalog (200k+ open icons in about 270 sets, through the public
`api.iconify.design` API) and exports icons as PNG sprites.

- **Tools > SVG Icon Exporter**. Left: icon sets (plus **Favorites** and **Recently exported**), a search box and a
  paged thumbnail grid. Click selects an icon; **Ctrl-click** and **Shift-click** select several for a batch export.
- **Icon Style** assets (`Create > Delanord Squares > SVG Icon Style`) hold the look and the output: fill colour or
  gradient, stroke, padding, background tile, size and folder. The window edits the selected style in place, so
  settings survive reloads, and several styles (UI icons, script icons...) can sit side by side. When the package is
  imported into a project with no style, it creates `SvgIconStyle.asset` in `Assets/Data/Settings/` (or
  `Assets/Settings/` when there is no `Assets/Data/` folder).
- **Choose…** next to the folder browses, or picks one of the **Icon Assigner**'s icon library folders when that
  package is installed.
- **Re-export**: each PNG remembers its icon, SVG and style (in its importer's userData). **Re-export icons of this
  style** redoes every PNG made with a style, in place, after you change it. No network needed.
- Exports warn before replacing files (batch: replace, skip or cancel). The icon-set list is cached in
  `Library/DelanordSquares/SvgIconExporter` for a week; **↻** downloads it again.
- Each export logs the set's author and license. Check the license before shipping an icon.
- With **Sasquatch Inspector** installed, the style is drawn by the layout in `Sasquatch/`; without it, by Unity's
  default Inspector.

**Requires** (installed automatically by the Package Releaser): `com.unity.vectorgraphics` 3.0.0-preview.7,
`com.unity.nuget.newtonsoft-json` 3.2.2.
