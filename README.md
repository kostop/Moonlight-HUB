# Moonlight Hub 副屏中心

把平板 / 手机变成 Windows 电脑的**多块低延迟副屏**：一个 Logitech G HUB 风格的桌面上位机，
统一管理 **Parsec 虚拟显示驱动（Parsec VDD）**、**Sunshine 多实例**和 **Moonlight 客户端配对**。

![.NET 9](https://img.shields.io/badge/.NET-9.0%20Avalonia-512BD4) ![Windows 10/11](https://img.shields.io/badge/Windows-10%20%2F%2011-0078D6)

## 功能

* **虚拟副屏永不掉线**：直接通过设备接口驱动 Parsec VDD，内置 50 ms keep-alive（驱动 100 ms 内收不到 ping 就会移除虚拟屏，这正是很多"副屏几秒后消失"问题的根因）。
* **方案一键切换**：仅主屏 / 主屏 + 1~3 块副屏 / 仅副屏（低延迟）/ 复制到副屏；分辨率、刷新率、摆放位置可编辑，"显示布局"页支持拖拽摆放。
* **多台 Moonlight 同时连接**：每块副屏对应一个独立的 Sunshine 实例（不同端口），各自的 `output_name` 由 Hub 按 Sunshine/libdisplaydevice 的算法直接计算，触摸/鼠标坐标各自映射到自己的屏幕。
* **配对不再打开网页**：客户端发起配对时 Hub 自动弹出 PIN 输入框（托盘气泡提示），输入即完成；Web 凭据由 Hub 自动生成并加密保存。
* **无连接时自动关闭副屏**：虚拟屏平时"已连接但停用"，客户端连接时由 Sunshine 在抓取前自动启用，断开 3 秒后还原。
* **跟随客户端**：虚拟屏刷新率/分辨率自动匹配客户端请求（竖屏平板 1200×2000 → 主机 2000×1200 预旋转）。
  方案里的刷新率是下限，客户端帧率更高时自动提高；没有正好的模式时选它的倍数或更高一档（只注册了 120Hz 时 60/90fps 都用 120Hz）。
* **驱动模式表同步**：Parsec 驱动只在虚拟屏重新插拔时读取 `HKLM\SOFTWARE\Parsec\vdd` 的自定义模式。在"虚拟屏"页注册/删除模式后，
  Hub 自动重新插拔空闲的虚拟屏；正在串流的虚拟屏标记为"待重新插拔"，客户端断开后自动处理。"显示布局"页的刷新率下拉框会把
  已注册但驱动尚未发布的模式一并列出，选择后记入方案。
* **自包含**：安装包内含定制版 Sunshine（`sunshine\`）与 Parsec 官方签名的驱动安装程序（`drivers\parsec-vdd-setup.exe`）。
  不需要单独安装 Sunshine 或 ParsecVDisplay：检测不到驱动时 Hub 自动静默安装；Sunshine 的配置、配对信息保存在 `%LOCALAPPDATA%\MoonlightHub\sunshine\`。
* **自恢复**：Hub 以管理员权限运行（开机自启任务用最高权限启动，不弹 UAC）。显示器热插拔可能让 Parsec 驱动进程停止响应（设备管理器代码 43），
  守护通过 SetupAPI 判断设备状态后自动重启适配器并重新应用方案；开机时设备异常同样立即修复。修复失败按指数退避，不会无限重试。
* **布局记忆**：手动摆放后物理屏与虚拟屏的位置记入状态文件，每次应用方案 / 开机后恢复；显示器重新枚举期间的瞬态布局不会被误记。
* **守护**：虚拟屏丢失自动重建、实例掉线自动重启、睡眠唤醒/显示变更后复核。
* **无中断更新**：`tools/update-hub.ps1` 热替换正在运行的 Hub，虚拟屏与串流会话不断。
* **内置跨电脑键鼠共享**：Deskflow 作为 Hub 随附组件，由 Hub 统一配置、启动和守护；无需另装或维护 Deskflow。定制核心、鼠标切回与按键交接修复统一保存在本仓库，见 [构建说明](deskflow-patches/README.md)。
* **拖动时锁定当前电脑**：任意鼠标按键保持按下时暂停跨电脑切换，松开后需新的移动再穿透；同一电脑内的多屏拖动不受影响。跨屏失败或对端断开时优先恢复到离开前的本机位置。
* **命令行**：`MoonlightHub.exe --cli status|displays|apply <方案>|instances|pair <id> <PIN>|clients|unpair|adapter [restart|install]|takeover|restore|autostart on|off|shutdown …`

## 运行要求

* Windows 10 19041+ / Windows 11，x64，管理员账户
* [.NET 9 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/9.0)（安装包会检测并提示）
* 客户端：Moonlight（Android / iOS / PC）
* Sunshine 与 Parsec 驱动已随程序提供。也可以在设置里关闭"使用随附的 Sunshine"，改用自己安装的 [Sunshine](https://github.com/LizardByte/Sunshine)
  （推荐 2025.924 + `sunshine-patches/` 补丁；不打补丁退化为手动输入 PIN）。驱动来自 [parsec-vdd](https://github.com/nomi-san/parsec-vdd) 项目所用的 Parsec 官方安装包 0.45。

## 快速开始

1. 安装本程序（`MoonlightHub-Setup-*.exe`）并启动；首次运行会请求管理员权限，检测不到 Parsec 驱动时会自动安装。
2. 概览页选择方案，例如「主屏 + 1 副屏」。
3. 平板 Moonlight 添加电脑 IP（实例 2/3 用 `IP:48989` 这种带端口的形式），点击后在 Hub 弹出的窗口里输入 PIN。
4. 连接后副屏自动启用；断开后自动待机。在 Windows 显示设置或 Hub 的"显示布局"页拖动一次位置，之后开机都会保持。

## 构建

```powershell
# 首先构建 Hub 随附的键鼠组件（Qt/OpenSSL SDK 和 DLL 目录按本机填写）
.\deskflow-patches\build.ps1 -QtRoot <Qt-MSVС-x64> -OpenSslRoot <OpenSSL-SDK> -DependencySource <OpenSSL-DLL目录> -Test
cd src
dotnet publish -c Release -f net9.0-windows -r win-x64 --self-contained false -o ..\dist
# 嵌入 Deskflow、Sunshine 与驱动安装包（来源路径可用参数指定）
..\tools\bundle-runtime.ps1 -Target ..\dist
# 安装包（需要 Inno Setup 6）
ISCC.exe ..\installer\MoonlightHub.iss
```

`tools/update-hub.ps1` 一次完成发布 + 嵌入 + 热替换。编译中间目录默认重定向到 `%LOCALAPPDATA%\MoonlightHub\build`（见 `src/Directory.Build.props`）。

显示目标安全回归：`dotnet run --project tests/DisplaySafetyTests.csproj -c Release`。测试模拟副屏缺失、显示编号被内屏复用、复制共享显示源及历史配置恢复，并禁止调用系统显示接口；详见 [tests/README.md](tests/README.md)。

## 目录

| 目录 | 内容 |
| --- | --- |
| `docs/` | 架构说明（[docs/architecture.md](docs/architecture.md)）与历史版本发布说明（`docs/releases/`） |
| `src/Core/` | 分领域核心：`Platform` / `Trust`（统一密钥与 6 位牵手）/ `Display` / `VirtualDisplay`（驱动无关虚拟屏）/ `Streaming` / `Input`（内置原生加密键鼠与剪贴板，`Legacy/` 隔离旧版 Deskflow 兼容层） |
| `src/UI/` | 精简 5 栏界面：`Views/`（概览、屏幕与投屏、键鼠与剪贴板、设备与牵手、系统）、`Windows/`、`Controls/` |
| `tests/` | 与 Core 分层对应的零原生调用单元测试（`Trust/` / `Input/` / `Display/` / `VirtualDisplay/` / `Streaming/`） |
| `installer/` | Inno Setup 脚本 |
| `tools/` | `update-hub.ps1` 热更新、`bundle-runtime.ps1` 嵌入运行时、`organize-folder.ps1` 工作区整理 |
| `sunshine-patches/` | 随附 Sunshine 定制补丁与说明 |
| `deskflow-patches/` | 兼容键鼠核心的固定版本、完整补丁、构建和回归入口 |
| `native/` | 原生 C/C++ 辅助组件（`vdd-keepalive/`、`deskflow-touch/`） |

## 原理简述

* Parsec VDD 协议：`\\?\root#display#0000#{00b41627-04c4-429e-a26e-0265cf50c8fa}` 设备接口，IOCTL `ADD 0x0022e004 / REMOVE 0x0022a008 / UPDATE 0x0022a00c / VERSION 0x0022e010`；UPDATE 必须持续发送。
* Sunshine 设备 ID：`UUIDv5(nil, EDID + 实例ID稳定部分 + UTF-16 NUL)`，与 libdisplaydevice 一致，因此可在启动实例前就确定 `output_name`。
* 待机：实例配置 `dd_configuration_option = ensure_active`（仅副屏方案用 `ensure_only_display`）+ `dd_config_revert_on_disconnect = enabled`。
* 分辨率保护：布局项绑定设备路径，写入前重新核对目标；虚拟屏缺失、未就绪、显示编号变化或与物理屏共享显示源时拒绝写入。切回仅主屏会清除副屏的自动分辨率配置，复制模式不跟随客户端修改分辨率。
* 驱动健康：Parsec VDD 是 UMDF（用户态）驱动，显示器热插拔时其宿主进程可能崩溃，设备进入 `CM_PROB_FAILED_POST_START`(43)，设备接口消失；
  Hub 用 `SetupDiGetClassDevs` + `CM_Get_DevNode_Status` 按硬件 ID `Root\Parsec\VDA` 找到设备并判断状态，用 `pnputil /restart-device` 恢复。
  显示设置变化后的 12 秒内不向驱动发 ADD/REMOVE，避免在它处理热插拔时把它打挂。

## 许可

本仓库暂未指定开源许可证（All rights reserved），如需开源请自行添加 LICENSE。
第三方 Deskflow、Qt、OpenSSL 等组件保留各自的许可证；本项目自身的声明不替代第三方许可。
