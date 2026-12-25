# Desktop UI design system

GridSight's WPF desktop application uses a shared dark visual system defined in `GridSight.Desktop/App.xaml`.

## Palette

| Token | Colour | Purpose |
|---|---|---|
| Canvas | `#101820` | Application background |
| Panel | `#17232D` | Cards and workspaces |
| Panel alt | `#1D2B36` | Secondary surfaces |
| Input | `#101B23` | Editable fields and lists |
| Text | `#F1F6F9` | Primary content |
| Muted | `#B0C0CA` | Secondary content |
| Accent | `#39B6A5` | Primary actions and focus |
| Border | `#354956` | Separators and control outlines |

## Shared custom controls

The application resources provide consistent templates and visual states for:

- Buttons, primary actions and navigation buttons.
- Text fields and password fields, including focus, read-only and disabled states.
- Combo boxes and their popup items.
- Check boxes and radio buttons.
- List boxes and selected items.
- Tab controls and tab headers.
- Data-grid headers, rows and cells.
- Tooltips and progress indicators.

## Contrast requirements

- Never pair white or near-white foreground text with a white or light background.
- Use the shared `TextBrush`, `MutedBrush`, `PanelBrush`, `InputBrush` and `PopupBrush` resources rather than relying on Windows theme defaults.
- Selected and hovered items must retain readable text against their state background.
- Disabled controls must remain distinguishable without making their text unreadable.
- Semantic colours in the point-cloud legend are reserved for classification and remain on dark surfaces.

## Adding new controls

Prefer the shared implicit styles in `App.xaml`. If a control needs a custom template, define both its foreground and background, and explicitly handle hover, focus, selected and disabled states. Avoid relying on the operating system's default light control templates.
