# Editor styles

The editor's Avalonia styling lives in `DivisionEngine/Styles/`. Nothing else should
declare a `<Style>`, and no C# file should hard-code an editor colour.

## Files

| File | Contains | When to add to it |
| --- | --- | --- |
| `Theme.axaml` | Design tokens: brushes, font sizes, corner radii | A new colour/metric the editor needs |
| `Base.axaml` | Element-level defaults for built-in controls (`GridSplitter`, `TabControl`, `TabItem`, `MenuItem`) | Every control of a type should change |
| `Components.axaml` | Opt-in looks selected with `Classes="..."` (buttons, field editors, popups) | A look that more than one panel wants |
| `NodeEditor.axaml` | Node editor / graph tool styles | Graph tools |
| `Assets.axaml` | Assets panel styles | Looks only the assets panel needs |
| `Console.axaml` | Console panel chrome, log rows and command bar | Looks only the console needs |
| `Properties.axaml` | Properties panel cards, section headers, field rows and editors | Looks only the properties panel needs |
| `EditorStyles.axaml` | Loads the sheets above, in order | A new sheet file |

`App.axaml` includes only the theme, the third-party themes, and `EditorStyles.axaml`.

Sheets are listed in load order, and **load order is the cascade**: a later sheet
refines an earlier one. Within a sheet, general rules come before the pseudo-class
rules that refine them (`:pointerover`, `:selected`, ...). Avalonia ignores the order
of class names on a control, so `Classes="a b"` and `Classes="b a"` are identical.

## Tokens

Every colour is a brush token declared in `Theme.axaml` and referenced with
`{DynamicResource Div.Something}`. Rules:

* Keys are dotted and prefixed `Div.` so they can never collide with FluentTheme keys.
* Tokens live in a `ThemeDictionaries` entry keyed `Dark`. That is the only place
  Avalonia allows variant-specific values, and **theme dictionaries are only
  reachable through `DynamicResource`** â€” a `StaticResource` reference to one throws
  at runtime.
* `StaticResource` also cannot see tokens defined in a *sibling* style include, so
  use `DynamicResource` everywhere in the sheets.

Groups: `Div.Surface.*` (filled areas, darkest to lightest), `Div.Border.*`,
`Div.Text.*`, `Div.Accent.*` (semantic non-neutral colours), `Div.Node.*` (graph
vocabulary), `Div.FontSize.*`, `Div.Radius.*`.

### Adding a light theme later

Add a second dictionary to `Theme.axaml`:

```xml
<ResourceDictionary x:Key="Light">
  <SolidColorBrush x:Key="Div.Surface.Window" Color="#F3F3F3"/>
  <!-- ... -->
</ResourceDictionary>
```

No style has to change, because every style already goes through the token. Windows
and controls pick the variant up from `RequestedThemeVariant` on `Application`.

## Adding a component look

1. Add a style keyed on a class, prefixed with the control kind:
   `<Style Selector="Button.my-tool">`.
2. Set only what differs from the built-in look; reference tokens for colour, type
   and radii.
3. Apply it with `Classes="my-tool"` in XAML, or `Classes = { "my-tool" }` in code.

If two control types share a look, list them in one selector
(`Button.node-tool, ToggleButton.node-tool`). Note that a list selector resolves
property names against the **common base type**, so a property that only exists on one
of the types (for example `VerticalContentAlignment`) has to stay in its own style.

## Code-built UI

Much of the editor builds controls in C#. Two rules keep that consistent:

* Use `EditorPalette.Brush("Div.Some.Key", "#RRGGBB")` instead of a literal colour.
  The fallback keeps the look identical when no `Application` exists yet (headless
  commands) and makes a missing token a colour that did not move rather than a crash.
* `NodeEditorTheme` is the graph's faÃ§ade: its brushes resolve the `Div.Node.*`
  tokens, so the node look is themed from the same file as everything else. Port and
  category colours stay in that file because they are per-enum values, not chrome.

Prefer `Classes` over setting `Background`/`Foreground` inline: a local value beats
every style, which is what makes inline styling impossible to retheme.

## Verifying a style change

`artifacts/styles-work/` holds a local harness (gitignored):

* `ab.ps1 -Mode baseline|after -Tag <name>` swaps between the pristine and migrated
  source, builds, and captures the editor at a fixed window rect.
* `diff_regions.py <before.png> <after.png>` compares captures region by region.

The 3D viewport, the FPS readout and fade-out scrollbars are genuinely different
frame to frame and are masked. Everything else must be pixel-identical. Captures
record the OS accent colour, because the checked-toggle accent follows the Windows
accent and a wallpaper slideshow can change it between runs â€” compare captures taken
in the same accent state.

## Known follow-ups

* ~370 colour literals remain in C# view code; route them through `EditorPalette`
  a file at a time.
* `count-badge` (console) and `tasks-foldout` (main window) classes are applied in
  code but never styled; they are candidates for `Components.axaml` / `Base.axaml`.
* `NodeEditorTheme.GetPortBrush` / `GetCategoryBrush` palettes are still literals.
