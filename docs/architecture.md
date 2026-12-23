# Moonlight Hub 一体化架构说明（v2.1）

Moonlight Hub 将 **屏幕与虚拟副屏**、**多实例串流**、**原生键鼠与剪贴板互通** 以及 **统一单密钥牵手** 整合为一套规整、低耦合的桌面中心。

## 1. 目录结构

```text
MoonlightHub/
├── README.md                    # 项目简介、构建与运行说明
├── AGENTS.md                    # 仓库维护约束
├── docs/
│   ├── architecture.md          # 本架构文档
│   └── releases/                # 历史版本发布说明归档
├── src/
│   ├── Program.cs / App.axaml*  # 启动入口与深色主题样式
│   ├── Core/
│   │   ├── Hub.cs               # 组合根
│   │   ├── Settings.cs          # 配置与状态持久化
│   │   ├── Cli.cs               # 命令行入口（含 trust / handshake）
│   │   ├── Platform/            # 日志、进程、提权、Win32 原语、DPAPI、计划任务
│   │   ├── Trust/               # 统一密钥库、6 位牵手协议、PeerLink 联动接口
│   │   ├── Display/             # 物理/虚拟显示器枚举、DPI、重连保护、共享布局、指针速度
│   │   ├── VirtualDisplay/      # 驱动无关虚拟屏抽象（开源 IddCx / 兼容 Parsec / 物理直出）
│   │   ├── Streaming/           # Sunshine 多通道托管、方案引擎、配对监听、守护
│   │   └── Input/               # 原生加密 KVM 引擎、路由器、剪贴板、文件快传
│   │       └── Legacy/          # 隔离的旧版 Deskflow 兼容层与核心防误关保护
│   └── UI/
│       ├── MainWindow.axaml*    # 精简 5 栏导航框架与去重提示系统
│       ├── Controls/            # 桌面画布、通用对话框、托盘图标、辅助组件
│       ├── Windows/             # 6 位牵手窗、4 位 PIN 配对窗、方案编辑窗、待机询问窗
│       └── Views/               # 5 个核心页面（概览 / 屏幕与投屏 / 键鼠与剪贴板 / 设备与牵手 / 系统）
├── tests/                       # 与 Core 一一对应的零原生调用单元测试
├── native/                      # 原生 C/C++ 组件（vdd-keepalive、deskflow-touch）
├── deskflow-patches/            # 兼容键鼠核心补丁
├── sunshine-patches/            # 随附 Sunshine 定制补丁
├── tools/                       # 打包与无中断更新脚本
└── installer/                   # Inno Setup 安装包脚本
```

## 2. 一套密钥的统一牵手体系（`Core/Trust/`）

- **单一主密钥**：每台 Hub 在 `%LOCALAPPDATA%\MoonlightHub\trust.json` 维护唯一一份 256 位随机主密钥（Windows 下经 DPAPI 保护），并显示 8 位短指纹（如 `A3F8-19C2`）。
- **域分离派生（HKDF-SHA256）**：由同一份主密钥派生全部子能力凭据：
  - `PeerLink` 跨机联动接口（TCP `24990`）
  - 原生键鼠共享双向认证 MAC（TCP `24992`）
  - 原生键鼠与剪贴板会话加密根密钥（AES-256-GCM）
  - 内置 Sunshine 串流通道托管管理凭据
- **6 位一次性牵手码**：主机端生成 5 分钟有效、最多 5 次尝试的 6 位数字码及单行口令 `mhub://<IP>:<6位码>`；两端经 `PBKDF2-SHA256 + HMAC-SHA256 + AES-256-GCM` 完成双向证明与集群主密钥同步，牵手码与主密钥全程不明文落网。
- **移动端投屏统一视图**：保留 Moonlight 标准 4 位 PIN 配对协议，并在「设备与牵手」页聚合展示所有已配对平板/手机，支持一键将 `named_devices` 信任证书同步至所有串流通道。

## 3. 原生内置键鼠与剪贴板引擎（`Core/Input/`）

- **零外部核心**：原生模式不再依赖外部 `deskflow-core.exe`、31 个 Qt6/OpenSSL 组件或 3 个 Python 剪贴板进程。
- **单端口认证加密**：TCP `24992` 完成 HMAC-SHA256 双向握手后，以双向独立密钥的 AES-256-GCM 多路复用鼠标移动/按键/滚轮、键盘事件与文本/无损原图剪贴板。
- **内置成熟体验保障**：
  - 直接消费 `SharedDisplayLayout` 逻辑拓扑，画布拖屏立即更新穿屏边界；
  - 按住任意鼠标按键锁定当前电脑，松开后须新移动才穿屏；
  - 离开时停留在边界不回中，断连安全裁剪归位到有效物理显示器；
  - 离屏释放 Alt/Win 前自动插入 `0xE8` 菜单掩码，避免卡键或误弹窗口菜单；
  - 直接读取 `Local\MoonlightTouchInjection.Route` 共享内存与 `MI_WP_SIGNATURE` 实现原生触摸隔离；
  - 兼容旧版 Deskflow 核心被完整隔离在 `Core/Input/Legacy/` 中，仅在折叠区按需切换。

## 4. 驱动无关的虚拟屏层（`Core/VirtualDisplay/`）

- 不再强绑定闭源 Parsec 驱动；`VirtualDisplayManager` 按「开源免保活 IddCx 虚拟屏（Virtual-Display-Driver / SudoVDA / IddSampleDriver）→ Parsec 兼容后端 → 物理屏直出模式」自动择优。
- 即使系统未安装或删除/禁用了 Parsec，Hub 启动与日常运行也不会报错瘫痪，而是自动以物理主屏直出继续提供投屏、原生键鼠共享与剪贴板同步，界面给出温和的状态横幅与一键操作。

## 5. 精简 5 栏界面（`UI/Views/`）

1. **概览**：4 张核心状态卡片 + 共享桌面布局画布 + 最近动态。
2. **屏幕与投屏**：分段集成「桌面布局」「虚拟屏」「投屏方案」。
3. **键鼠与剪贴板**：引擎选择、主控/受控/暂停切换、互通开关与折叠兼容选项。
4. **设备与牵手**：本机统一密钥身份、6 位牵手、已牵手电脑与统一投屏客户端管理。
5. **系统**：分段集成「常规设置」「实用工具」「运行日志」。
