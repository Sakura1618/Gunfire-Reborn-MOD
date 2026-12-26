# 安装、构建与回滚

GRAssist **v0.52.3** 适配 Windows x64 上的《枪火重生》Steam build **27663057**。

**English** · [Installation and language settings](usage.en.md)

## 1. 解压安装

**从 [Releases](https://github.com/Sakura1618/Gunfire-Reborn-MOD/releases) 选择与游戏构建匹配的 Windows 整合包，核对版本后再下载。** 一体包已包含加载器、.NET 运行时、Unity 2018.4.36 引用库、界面组件和字体。无需另装 SDK 或下载源码。保留 `BepInEx/unity-libs/2018.4.36.zip` 的压缩状态，加载器会自动读取。

1. 退出游戏。Steam 库中右键《枪火重生》，选择「管理」→「浏览本地文件」。
2. 把安装包内的**全部内容**解压到这个目录。`winhttp.dll`、`doorstop_config.ini`、`BepInEx`、`dotnet` 应与 `Gunfire Reborn.exe` 同级。升级时先备份同名文件，再合并文件夹并覆盖同名文件。
3. 从 Steam 启动游戏，等到主菜单后按 **Home** 打开面板（默认备用键 **F7**）。点击面板顶部的 **English** 切换英文，点击 **中文** 切回。

**首次启动慢是正常现象。** 首次安装或游戏更新后，BepInEx 需要读取当前游戏文件，生成模组与游戏交互所需的程序集并写入缓存。本机更新后第一次到主菜单约 60 秒，其中生成程序集约 34 秒。不同电脑耗时会有差异，请等待完成，避免反复启动。后续启动通常会复用缓存。

## 2. 从源码构建

准备对应版本的游戏、BepInEx 6 IL2CPP 及其生成的 `BepInEx/interop/` 程序集。使用支持 `net6.0` 的 .NET SDK，在源码根目录运行以下命令构建托管插件。

```powershell
$env:GUNFIRE_REBORN_DIR = Read-Host '输入 Steam 游戏安装目录'
dotnet build .\src\GRAssist\GRAssist.csproj -c Release
```

`GRAssist.dll` 和 `ImGui.NET.dll` 位于 `src/GRAssist/bin/Release/`。构建引用 Steam 游戏目录中的程序集，ImGui.NET 版本为 1.91.6.1。

原生界面需要将 [graassist_imgui.cpp](../../src/GRAssist/native/graassist_imgui.cpp) 与 cimgui 1.91.6dock、Dear ImGui 1.91.6-docking 一起编译为 x64 `cimgui.dll`。使用 LLVM-MinGW UCRT，启用 C++17 和 `-fms-extensions`。将对应 Dear ImGui 源码置于 cimgui 源码目录的 `imgui/` 下，并加入 Win32 和 D3D11 后端。编译时定义 `IMGUI_IMPL_WIN32_DISABLE_GAMEPAD`、`UNICODE` 和 `_UNICODE`，链接 `d3d11`、`dxgi`、`d3dcompiler_47`、`dxguid`、`gdi32`、`dwmapi`、`user32` 和 `ole32`。

## 3. 手动部署插件

退出游戏并备份现有模组文件。将同一版本的 `GRAssist.dll`、`ImGui.NET.dll` 和 `cimgui.dll` 放入游戏目录下的 `BepInEx/plugins/GRAssist/`。

配置位于 `BepInEx/config/gra.assist.cfg`，独立安装的模组日志位于 `BepInEx/cache/GRAssist/`。如缺少中文字体，可将自己有权使用的字体放在 `BepInEx/plugins/GRAssist/fonts/`。进入游戏后按 **Home** 打开面板。

## 4. 回滚与停用

退出游戏后，将 `GRAssist.dll` 重命名为 `GRAssist.dll.off` 可临时停用模组。回滚时从同一版本的备份恢复三个 DLL。卸载时移除 `BepInEx/plugins/GRAssist/`，配置文件可按需备份。

## 5. 游戏更新

**游戏更新后，如果游戏构建指纹与旧版模组不匹配，GRAssist 会自动熔断。** GRAssist 在加载面板和安装补丁前检查 `GameAssembly.dll` 的构建指纹。指纹不匹配或无法读取时，模组会停用本次会话的面板和辅助功能，按 Home 或备用键都不会打开菜单。这样可以避免旧版补丁作用于错误的游戏地址。

从旧版本升级时保留 `BepInEx/config/gra.assist.cfg`。已有总开关和快捷键会继续使用。安装后进入单人关卡，按 **Home → 战斗** 检查总开关。「子弹瞬击」和「杂项 → 飞行」初始都关闭。飞行每次启动会解除，速度、穿墙偏好和按键会保留。查看日志中的 `FLIGHT_PATCH`、`TRACK_PATCH` 和 `INSTANT_TRACE_PATCH`，绑定成功时三行都应显示 `1/1`。

打开 `BepInEx/cache/GRAssist/plugin-heartbeat.log`，在当前会话中查找 `HOOK_BUILD`。看到 `MISMATCH` 时，请等待或安装与当前 Steam build 匹配的版本。重新解压同一旧版无法解除熔断。看到 `ok` 时，请检查按键设置和解压目录。若没有模组日志，先在 `BepInEx/LogOutput.log` 中查找 `Loading [GRAssist 0.52.3]`。

当前适配状态见 [BuildInfo.cs](../../src/GRAssist/Core/BuildInfo.cs)。
