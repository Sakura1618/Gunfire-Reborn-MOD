# GRAssist for Gunfire Reborn

**v0.49.0 · Windows x64 · Steam build 27492174 · Single-player only**

Press **Home** to open the panel. Select **English** at the top, next to the menu key. The four tabs now read **Combat**, **Visuals**, **Skills** and **Misc**. Click **中文** in the same place to switch back. The panel remembers your choice and keeps the current tab open.

## Getting started

1. Close the game and download the Windows package [GRAssist-v0.49.0-win-x64.zip](https://github.com/Sakura1618/Gunfire-Reborn-MOD/releases/download/v0.49.0/GRAssist-v0.49.0-win-x64.zip). It includes BepInEx, the .NET runtime, the Unity 2018.4.36 libraries, ImGui and a font. The source archives are for developers.
2. In Steam, right-click Gunfire Reborn and select **Manage → Browse local files**. Back up any existing mod files, then extract everything next to `Gunfire Reborn.exe`. Keep `BepInEx/unity-libs/2018.4.36.zip` intact.
3. Launch through Steam. At the main menu, press **Home**, then **English**. The default backup key is **F7**. Existing settings can override both keys.
4. Hover over a setting for details. Under **Misc**, use **Rebind** to change the menu key. Press Esc to cancel a binding.

The first launch after installation or a game update can take longer. BepInEx builds and caches interop assemblies for the installed game. Our first launch after the update took about one minute, including 34 seconds to build those assemblies. Please wait for the main menu. Later launches normally reuse the cache.

If the game updates before the mod, GRAssist automatically disables its menu and features when it cannot verify the fingerprint of `GameAssembly.dll`. If you see `HOOK_BUILD MISMATCH` in `BepInEx/cache/GRAssist/plugin-heartbeat.log`, wait for or install a mod release matching your Steam build. Reinstalling the same old version will not help.

For a source build, see the [build instructions](install.md).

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
- If the panel is missing, check `BepInEx/LogOutput.log` for `Loading [GRAssist 0.49.0]`. If the mod log shows `HOOK_BUILD ok`, check `MenuKey` and `MenuKeyFallback` in the config file.

[Configuration reference](config-reference.md) · [中文使用手册](usage.md)
