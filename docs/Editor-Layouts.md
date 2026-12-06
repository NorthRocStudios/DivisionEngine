# Editor Layouts

The Division Engine editor is a dockable workspace. Every tab group can be split
left/right/above/below, tabs can be dragged between groups, and any tab can be
floated into its own window. Main Menu -> **Layouts** switches the whole workspace
between built-in arrangements or a layout you saved yourself.

## Built-in layouts

| Layout | What it is for |
| --- | --- |
| **Default** | The classic four-panel editor: World on the left, the viewport in the centre, Properties and Settings on the right, and Assets/Console/Developer tabbed along the bottom. |
| **Focus Editor** | Keeps the asset browser and console beside a large viewport while editing. |
| **Focus Assets** | Gives the asset browser the tallest centre area, with the viewport above it. |
| **Wide Viewport** | Collapses everything except World, the viewport and Properties. |
| **Minimal** | A single full-window viewport. |
| **Debug** | Large Systems, Console/Developer and Assets areas for debugging. |

Applying a layout replaces the current tab groups and floating windows. Windows
that are not part of the new layout are closed (they can be reopened from the
**View** menu); windows in the new layout are recreated. A layout saved with
floating windows reopens those windows at their saved positions, clamped to the
current screens so a layout saved on a disconnected monitor still appears.

## Custom tab groups and floating windows

- Each tab strip has its own **+** and **maximize** buttons at the right edge.
  Maximize fills the whole dock area with that tab group; the button turns into a
  **minimize** button that restores the previous split arrangement. Applying a
  layout or opening a window in a hidden group also restores the normal tree.
- A floating window already contains a single tab group, so it only shows the
  **+** button.
- The selected tab is a flat, flush rectangle that shares the content surface's
  colour, so it flows into the window below it. The tab strip behind it is
  deliberately darker, and a thin cyan light seam makes the active tab easy to
  find without any hover flicker.
- Selecting a tab cross-fades the tab surface, label and content; closing a tab
  collapses and fades its header while the remaining tabs slide into place.
- An empty tab group leaves its own header behind; use its **×** button to remove
  it. The last remaining group in the editor is kept so there is always somewhere
  to open a window.
- **Move to New Group** on a tab's context menu (left/right/above/below) creates
  another split.
- **Float Tab** moves a tab into its own window. New floating windows are
  cascaded so they do not open exactly on top of each other.
- Drag tabs between groups or onto the five-zone drop compass to rearrange them.
- **Dock Tab** on a floating window's tab context menu puts it back into the main
  window.

The arrangement - including custom splits and every floating window's position
and size - is saved with the project.

## Saving a custom layout

1. Arrange the tab groups and floating windows the way you want them.
2. Open **Layouts -> Save Current Layout...**.
3. Name the layout and confirm.

Saved layouts appear under **Layouts -> Custom Layouts** and can be applied in
any project. Saving with an existing name replaces that layout, and **Layouts ->
Delete Custom Layout** removes one. Layout names are trimmed, limited to 48
characters, unique case-insensitively, and cannot reuse a built-in layout name.

Custom layouts are user-level settings, not project data. They are stored in
`%APPDATA%\DivisionEngine\EditorLayouts.json` and are shared by every project.

## Testing layouts

```powershell
DivisionEngine.Editor.exe --cli windowtest
```

The headless windowing suite validates the built-in presets (complete, valid
dock trees with every window resolvable), applying a preset over custom groups
and multiple floating windows, name validation and overwrite rules, deep-copy
independence, and saving/reloading custom layouts through the settings JSON.