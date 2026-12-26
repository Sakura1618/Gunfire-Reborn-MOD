# GRAssist

GRAssist 是《枪火重生》的 Windows x64 辅助模组。**v0.53.0** 适配 Steam build **27663057**。

**v0.53.0 为 75 把武器接入了适用的瞬击方式。** [逐武器支持表](docs/user/instant-hit.md) 列出了当前版本全部 77 把武器的主射击、副射击和限制。飞行与瞬击默认关闭。升级安装沿用原设置。

- **飞行**在单人关卡中按 **F9** 切换。WASD 等高移动，跳跃键上升，左右 Ctrl 下降。在「杂项 → 飞行」调整速度、改键或允许穿墙。请在空旷处退出，换关后重新开启。
- **子弹瞬击**在 **Home → 战斗** 单独开启。支持射线、追踪弹、物理弹、光束、分裂箭和部分武器技能。只处理射程内的可见弱点。状态栏会显示路径受阻、超出射程或仅副射击等提示。命中和伤害仍由游戏判定。

**Home → 战斗 → 自动战斗**（默认切换键 **F6**）已支持第五幕烛龙战。进入烛龙之境后，优先攻击射程内无遮挡的晶柱受击点，也就是柱子旁的小石头。核心解除保护后会自动切换，无需单独设置。

**Home → 杂项 → 地图** 可以开启「工匠连续强化」和「定时回收」。单人局在工匠页面按住 **Shift** 单击目标武器的「强化」，游戏会逐次结算，点击空白处可停止。定时回收默认每 3 秒扫描一次，启用前请核对武器、秘卷和替换金爵的选择。

**Home → 战斗 → 解除伤害上限** 默认关闭。勾选后，单人和自己主持的房间会自动解除武器及技能的共享单次上限。房主的设置可能影响全队。超大伤害只限制显示。

[English guide](docs/user/usage.en.md) · **Home** → **English**

## 下载与安装

**从 [Releases](https://github.com/Sakura1618/Gunfire-Reborn-MOD/releases) 选择与游戏构建匹配的 Windows 整合包，核对版本后再下载。** 一体包已包含加载器、.NET 运行时、Unity 2018.4.36 引用库、界面组件和字体。无需另装 SDK 或下载源码。保留 `BepInEx/unity-libs/2018.4.36.zip` 的压缩状态，加载器会自动读取。

1. 退出游戏。Steam 库中右键《枪火重生》，选择「管理」→「浏览本地文件」。
2. 把安装包内的**全部内容**解压到这个目录。`winhttp.dll`、`doorstop_config.ini`、`BepInEx`、`dotnet` 应与 `Gunfire Reborn.exe` 同级。升级时先备份同名文件，再合并文件夹并覆盖同名文件。
3. 从 Steam 启动游戏，等到主菜单后按 **Home** 打开面板（默认备用键 **F7**）。点击面板顶部的 **English** 切换英文，点击 **中文** 切回。

## 首次启动与游戏更新

**首次启动慢是正常现象。** 首次安装或游戏更新后，BepInEx 需要读取当前游戏文件，生成模组与游戏交互所需的程序集并写入缓存。本机更新后第一次到主菜单约 60 秒，其中生成程序集约 34 秒。不同电脑耗时会有差异，请等待完成，避免反复启动。后续启动通常会复用缓存。

**游戏更新后，如果游戏构建指纹与旧版模组不匹配，GRAssist 会自动熔断。** GRAssist 在加载面板和安装补丁前检查 `GameAssembly.dll` 的构建指纹。指纹不匹配或无法读取时，模组会停用本次会话的面板和辅助功能，按 Home 或备用键都不会打开菜单。这样可以避免旧版补丁作用于错误的游戏地址。

打开 `BepInEx/cache/GRAssist/plugin-heartbeat.log`，在当前会话中查找 `HOOK_BUILD`。看到 `MISMATCH` 时，请等待或安装与当前 Steam build 匹配的版本。重新解压同一旧版无法解除熔断。看到 `ok` 时，请检查按键设置和解压目录。若没有模组日志，先在 `BepInEx/LogOutput.log` 中查找 `Loading [GRAssist 0.53.0]`。

[菜单打不开的排查步骤](docs/user/usage.md#41-面板打不开) · [相关反馈 #2](https://github.com/Sakura1618/Gunfire-Reborn-MOD/issues/2)

[所有发布版本](https://github.com/Sakura1618/Gunfire-Reborn-MOD/releases) · [安装、构建与回滚](docs/user/install.md) · [使用手册](docs/user/usage.md) · [配置项](docs/user/config-reference.md) · [更新日志](CHANGELOG.md)

## 面板预览

下图展示旧版中文界面。v0.49.0 在顶部增加了语言切换按钮。

| 战斗 | 视觉 |
| :---: | :---: |
| [<img src="docs/images/combat.png" width="380" alt="战斗面板">](docs/images/combat.png) | [<img src="docs/images/visuals.png" width="380" alt="视觉面板">](docs/images/visuals.png) |

| 技能 | 杂项 |
| :---: | :---: |
| [<img src="docs/images/skills.png" width="380" alt="技能面板">](docs/images/skills.png) | [<img src="docs/images/misc.png" width="380" alt="杂项面板">](docs/images/misc.png) |

## 许可证

GRAssist 采用 **PolyForm Noncommercial 1.0.0**，按许可条款用于非商业用途。发行包附带的第三方组件遵循各自的许可证。 [许可证全文](LICENSE)
