# GRAssist for Gunfire Reborn

**v0.49.0 · Windows x64 · Steam build 27492174 · Single-player only**

Press **Home** to open the panel. Select **English** at the top, next to the menu key. The four tabs now read **Combat**, **Visuals**, **Skills** and **Misc**. Click **中文** in the same place to switch back. The panel remembers your choice and keeps the current tab open.

## Getting started

1. With the game closed, extract the package for your Steam build into the folder containing `Gunfire Reborn.exe`. Back up any existing mod files you want to keep. For a source build, see the [build instructions](install.md).
2. Start the game through Steam. Allow time for the loader to generate its cache on the first launch after a game update.
3. Open the panel in the main menu or during a solo run. **F7** is the default backup key. An existing configuration may use another key.
4. Hover over a setting for details. Under **Misc**, use **Rebind** to change the menu key. Press Esc to cancel a binding.

## Settings by tab

| Tab | What you can change |
| --- | --- |
| Combat | **Enable mod** is the master switch. **Auto combat** takes over the grayed-out controls while active. Turning it off restores your own choices. Camera pull has its own key. |
| Visuals | **Enable ESP** shows selected object categories. Expand **Drop groups**, **Display style** and **Colors** to customize the overlay. **Show item names** uses names from the game. |
| Skills | **Auto skills** controls the supported primary and pendant skills. A combat radius of zero counts any living enemy in the level. |
| Misc | Movement, pickup, recycling, scroll hints, cutscenes, HUD and key bindings. With **Damage analysis** on, expand **Damage breakdown** or **Build details**. |

**Quick recycle** and **Auto-discard scrolls** can remove drops. Review the filters first. Under **Scrolls on the ground**, the Discard and Keep buttons save rules for future drops of the same scroll. **Remove rule** clears the saved choice.

## Language and troubleshooting

You can also edit `BepInEx/config/gra.assist.cfg`. Set the following entry in the existing `[GUI]` section.

```ini
[GUI]
Language = en
```

- `zh` is the default. `en` selects English. If the Chinese font is unavailable, the panel uses English until a compatible font loads. Your saved preference stays intact.
- The language setting covers the panel, tooltips, units, HUD, overlay categories and mod-generated hints. Names and descriptions supplied by the game follow the game's language. Diagnostic reports and configuration comments may contain Chinese.
- English damage values use decimal units. For example, **1.5M** means 1,500,000 and **2.5B** means 2,500,000,000.
- If the panel is missing, check the loader log for `Loading [GRAssist 0.49.0]` and the mod log for `HOOK_BUILD ok`. A build mismatch disables the mod until a compatible version is installed.

[Configuration reference](config-reference.md) · [中文使用手册](usage.md)
