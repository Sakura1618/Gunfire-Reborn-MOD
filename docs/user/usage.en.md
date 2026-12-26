# GRAssist for Gunfire Reborn

**v0.53.0 · Windows x64 · Steam build 27663057**

Press **Home** to open the panel. Select **English** at the top, next to the menu key. The four tabs now read **Combat**, **Visuals**, **Skills** and **Misc**. Click **中文** in the same place to switch back. The panel remembers your choice and keeps the current tab open.

## Getting started

1. Close the game and get the Windows package for your Steam build from [Releases](https://github.com/Sakura1618/Gunfire-Reborn-MOD/releases). It includes BepInEx, the .NET runtime, the Unity 2018.4.36 libraries, ImGui and a font. The source archives are for developers.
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

In third person, world labels, boxes, bones and aiming marks use the active camera. Shops hide those markers.

## Flight and instant hit

Both features start off and require a solo run. Check **Combat → Enable mod** first. Your existing master switch and auto combat settings carry over after an upgrade.

- Press **F9** in a level to toggle flight. **WASD** moves horizontally even when looking up or down. Hold either in-game jump binding to climb or either **Ctrl** key to descend. Release the movement keys to hover.
- **Misc → Flight** lets you rebind the key and set a speed from 1 to 80 m/s, with 10 m/s as the default. **No clip** allows movement through walls. Return to open space before switching it off. If still inside geometry, the mod checks the last clear position and the entry point before trying to move you back.
- Flight suspends bunny hopping and speed adjustments. Menus, shops, cutscenes, losing focus and forced movement can temporarily return control to the game. Changing levels, dying, turning off the master switch or restarting disarms flight. Your key, speed and no-clip preference are retained.
- For solo play, open **Home → Combat → Instant hit**. It works with manual fire or auto combat and is off by default. Your character stays in place. The [weapon table](instant-hit.md) lists all 77 weapons by ID and Chinese name, including the 75 with at least one eligible attack.
- Straight and homing shots can reach an exposed weak spot on the first collision check. Split projectiles retain their stages. Physical rounds still need the final collision. Weapon 1404 finishes its built-in correction first. Its fuse stays intact, but earlier contact can change subsequent bounces. Beams keep their original damage ticks.
- **Ready** means the feature is armed. **Triggered** appears for half a second after a shot adjustment. The game decides contact, critical hits and damage. **Path blocked**, **Out of range** and **No exposed weak spot** explain common fallbacks.
- **Secondary only** applies to weapons 1312, 1601, 1602 and 1603. **No projectile** applies to the expanding ring on 1415 and the melee swings on 1606. Existing multi-target locks, recalls, follow-up explosions, chain effects and melee swings retain their own rules.
- Under **Combat → Targeting and markers**, adjust the priority, switch margin and aim cones. Manual instant hit uses the active cone when used on its own. Auto combat selects in all directions. The live point replaces the lead marker for an instant weak-spot shot.
- In **Visuals**, **Third-person pull** controls camera pull in third person. Expand **Drawing limits** to set the range and number of markers, outline width and skeleton limits.
- Check `FLIGHT_PATCH`, `TRACK_PATCH`, `INSTANT_TRACE_PATCH` and `INSTANT_PHYSICAL_PATCH` for `1/1`. Other bindings report `INSTANT_STEP_PATCH 6/6`, `INSTANT_SEGMENT_PATCH 8/8` and four `INSTANT_BEAM_PATCH 1/1` entries. `INSTANT_STATE state=ready` indicates that the feature is available. `INSTANT_HIT` logs the weapon ID, skill, node and path. `INSTANT_HIT_SKIP` reports fallbacks. The rate-limited counters track shot processing.
- If auto combat fires without steering, check the loaded version. Version 0.52.1 fixes a false pause signal that blocked both silent aim and tracking in 0.52.0. With instant hit off, look for `apply` under `SILENT_AIM` and `TRACK`. If both hooks fail to bind, `AUTOFIRE_NO_HOOKS` reports that automatic fire has stopped.

## Zhulong in Act 5

Enable **Combat → Auto combat** or use **F6** (default). In the Realm of Zhulong, the mod targets the small breakable crystals around the pillars first, then the exposed core. If no crystal is available, it resumes normal enemy selection. Pillar shafts and links are ignored. Move into range and keep a clear line of fire. No separate setting is needed.

The log records candidate counts under `ZHULONG_SCAN`. A `ZHULONG_TARGET` line with `kind=Point` identifies a crystal node and `kind=Core` identifies the core.

## Craftsman and timed recycling

Both options under **Misc → Map** are off by default and designed for solo play.

- **Repeat upgrades**. Hold **Shift** and click the chosen weapon’s **Upgrade** button once, then release Shift. The game settles each purchase, including free upgrades, extra levels and refunds. Click an empty area to cancel. The batch stops on a weapon change, loss of focus, exhausted funds or uses, or a missing confirmation. Completed purchases are final.
- **Timed recycling**. Set **Recycle interval** to 1–60 seconds (default 3). Turn **Include weapons** off if you want to inspect drops first. Scrolls and replacement goblets follow their own toggles. With **Recycle spare goblets** on, the mod attempts to open unlocked level-clear goblet chests from a distance and checks for delayed drops. It keeps goblets that grant new Ascensions. **Auto-discard scrolls** shares the interval and takes priority for automatic scroll filtering.

To open unlocked level-clear goblet chests at a distance in solo play, enable **Recycle spare goblets** and **Timed recycling**. To keep weapons for inspection, turn off **Include weapons**. With the timer off, use the manual recycle key. In the log, `RECYCLE_CUP box-result` with `confirmed=1` indicates an observed opening.

**Recycle radius** applies to weapons and scrolls, including auto-discard. Zero means the whole map. Goblets and chests use separate rules. Auto-discard waits for required link information and observes the existing 40-scroll limit per level.

**Quick recycle**, **Timed recycling** and **Auto-discard scrolls** can remove drops. Review the filters first. Under **Scrolls on the ground**, the Discard and Keep buttons save rules for future drops of the same scroll. **Remove rule** clears the saved choice.

## Remove damage caps

Open **Home → Combat → Remove damage caps**. This setting is off by default and independent of Auto combat. Enable it once to remove the shared **9,999,999.99** weapon and **30,000,000** skill hit limits automatically in solo runs and runs you host. Joining someone else's run leaves combat unchanged. The host's formula can affect the whole party, so use it in private rooms with everyone's agreement.

Damage multipliers, resistances and enemy-specific limits still apply. Values above **999,999,999,999,999** are capped only in floating text, results and the mod HUD. Combat and damage samples retain their full values. The damage analysis cap estimate is based on common hit patterns.

Look for `DAMAGE_CAPS` with `gate=solo` or `gate=host` and `logic=applied`. A pending change takes effect on the next logic update. Turning off the feature or the mod, dying or leaving the level restores the original values. An incompatible logic library or an existing cap change by another mod causes the mod to skip the change.

## Language and troubleshooting

You can also edit `BepInEx/config/gra.assist.cfg`. Set the following entry in the existing `[GUI]` section.

```ini
[GUI]
Language = en
```

- `zh` is the default. `en` selects English. If the Chinese font is unavailable, the panel uses English until a compatible font loads. Your saved preference stays intact.
- The language setting covers the panel, tooltips, units, HUD, overlay categories and mod-generated hints. Names and descriptions supplied by the game follow the game's language. Diagnostic reports and configuration comments may contain Chinese.
- English damage values use decimal units. For example, **1.5M** means 1,500,000 and **2.5B** means 2,500,000,000.
- If the panel is missing, check `BepInEx/LogOutput.log` for `Loading [GRAssist 0.53.0]`. If the mod log shows `HOOK_BUILD ok`, check `MenuKey` and `MenuKeyFallback` in the config file.

[Configuration reference](config-reference.md) · [中文使用手册](usage.md)
