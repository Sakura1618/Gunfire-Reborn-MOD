# 安装、构建与回滚

GRAssist **v0.49.0** 适配 Windows x64 上的《枪火重生》Steam build **27492174**，用于单人模式。

**English** · [Installation and language settings](usage.en.md)

## 1. 解压安装

1. 退出游戏，从 [Releases](https://github.com/Sakura1618/Gunfire-Reborn-MOD/releases) 下载适配当前游戏构建的 Windows x64 安装包。
2. Steam 库中右键游戏，选择「管理」→「浏览本地文件」。把 ZIP 的内容解压到该目录，让 `winhttp.dll`、`BepInEx/` 和 `dotnet/` 与 `Gunfire Reborn.exe` 位于同一级。已有模组时，可在解压前备份同名文件。
3. 通过 Steam 启动游戏。首次使用请保持联网，BepInEx 会自动下载 Unity 引用库并生成当前版本的缓存。进游戏后按 **Home** 打开面板，点击顶部 **English** 可切换英文。

安装包包含 BepInEx、.NET 运行时和中文字体。GRAssist 的配置与日志在首次使用时生成。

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

配置位于 `BepInEx/config/gra.assist.cfg`，独立安装的模组日志位于 `BepInEx/cache/GRAssist/`。如缺少中文字体，可将自己有权使用的字体放在 `BepInEx/plugins/GRAssist/fonts/`。进入单人游戏后按 **Home** 打开面板。

## 4. 回滚与停用

退出游戏后，将 `GRAssist.dll` 重命名为 `GRAssist.dll.off` 可临时停用模组。回滚时从同一版本的备份恢复三个 DLL。卸载时移除 `BepInEx/plugins/GRAssist/`，配置文件可按需备份。

## 5. 游戏更新

游戏更新后，使用与 Steam build 对应的模组版本。当前适配状态见 [BuildInfo.cs](../../src/GRAssist/Core/BuildInfo.cs)。
