# 传书plus

**传书plus** 是一款跨平台（Windows / Linux）局域网多协议即时通讯与文件/文件夹传输工具，基于 .NET 10 与 Avalonia 构建，提供图形桌面端 `chuanshu` 与终端工具 `chuanshu.cli`（含交互式 TUI 与命令行模式）。

同时兼容以下局域网协议，并支持通过协议接口轻松扩展更多协议：

| 协议标识 | 显示名称 | 兼容客户端 | 默认端口 | 说明 |
| --- | --- | --- | --- | --- |
| `v2` | 传书 v2 | 麒麟传书 1.1.25 / 1.3.x（openKylin） | UDP 39900 / TCP 39901 | 默认首选协议，支持文本、文件、目录 |
| `v1` | 传书 v1 | 麒麟传书 1.1.22 ~ 1.1.24 | UDP 9695 / TCP 9696 | 兼容早期传书客户端 |
| `iptux` | iptux | iptux（信使） | UDP 2425 / TCP 2425 | 支持局域网发现、可靠文本回执、文件与目录传输 |
| `feiq` | 飞秋 | 飞秋（FeiQ / IPMSG） | UDP 2425 / TCP 2425 | 与 iptux 共用 2425 端口自动复用监听，无冲突 |

---

## 一、快速开始

### 1. 启动方式

- **Windows（x64）**：解压 `chuanshu-win-x64.zip` 后，双击 `chuanshu.exe` 启动桌面版；或在终端运行 `.\chuanshu.cli.exe tui` 启动 TUI。
- **Linux（x64 / ARM64）**：解压对应 `.tar.gz` 后，执行 `./chuanshu` 启动桌面版（需 X11/XWayland）；或执行 `./chuanshu.cli tui` 启动终端界面（SSH 可直接运行）。

### 2. 数据文件位置

桌面端与终端共享同一套配置、接收目录与 SQLite 历史记录。默认存放在程序所在目录：

- `config.json`：配置文件（支持 `//`、`/* */` 注释与尾随逗号）
- `ReceivedFiles/`：默认文件接收目录
- `history.db`：本地 SQLite 聊天与文件传输记录
- `contacts.json`：联系人备注、置顶与隐藏状态
- `state.json`：自动生成的本机 MAC / UUID 身份
- `chuanshu.log`：运行日志

---

## 二、多协议会话与默认协议

- **同机多客户端区分显示**：如果同一台电脑上同时运行了不同客户端（例如同时开了官方传书和飞秋/iptux），传书plus 会将它们拆分为**独立会话**，并在联系人列表和会话标题栏标注所属协议（如 `[传书v2]`、`[iptux]`、`[飞秋]`）。
- **多个传书plus 之间连通**：两个传书plus 客户端之间会自动识别为同一软件实例并合并为单一会话，通信时优先使用设置中指定的**默认协议**（`network.default_protocol`，可选 `v2` / `v1` / `iptux` / `feiq`）。
- **设备归并**：优先按实例标识合并多协议和多网卡端点。若 v1 地址能唯一匹配同一设备的“全协议”会话，则联系人和历史一起归并，即使该设备还有其他地址。不同地址的同名联系人不会因此合并，无需清空旧数据库。
- **直连 IP**：输入 IPv4 或 `IP:端口` 直连时，同样按默认协议优先尝试，失败时自动回退到其他已启用协议。

---

## 三、桌面端（GUI）用法

1. **联系人与直连**：
   - 左侧列表显示在线与历史联系人，每个联系人右侧带有协议标签。
   - 顶部搜索框支持按名称、备注、IP 或协议关键字筛选；输入 IPv4 或 `IP:端口` 后按 `Enter` 或点击“直连”可直接发起会话。
   - 右键联系人可置顶、设置本地备注昵称、查看详细资料、查看该会话历史记录或删除联系人。
2. **发送消息与附件**：
   - `Enter` 发送，`Shift+Enter`（或 `Ctrl+Enter`）换行。
   - 点击“文件”/“文件夹”选择附件，或直接拖拽文件/文件夹到窗口，附件会显示在输入区并可逐项移除。
   - 点击“截图”可调用系统截图工具或发送剪贴板图片（快捷键 `Alt+T`）。
   - 右键消息气泡可复制、打开文件/所在目录、另存为、重新发送或删除记录。
3. **设置与系统托盘**：
   - 点击“设置”可修改本机昵称、**默认协议**、**关闭主窗口行为**、接收目录、历史记录及日志路径。
   - **关闭主窗口选项**（Windows 与 Linux 均支持）：
     - `直接关闭窗口并退出`：点击窗口关闭按钮时退出程序。
     - `最小化到托盘（任务栏不再显示）`：点击关闭按钮时隐藏窗口并从任务栏移除，仅保留系统托盘图标；点击托盘图标或托盘菜单中的“打开传书plus”可恢复窗口，点击托盘菜单中的“退出”可彻底退出。
   - 协议专属参数分别收纳在可折叠/展开区域中：**传书协议设置**、**iptux 协议设置**、**飞秋协议设置**。保存时会保留 `config.json` 原有注释。

---

## 四、终端（CLI / TUI）用法

### 1. 常用命令

```bash
# 查看本机身份、默认协议、各协议端口与路径
chuanshu.cli info

# 查看软件版本（当前提交号与编译日期）
chuanshu.cli version

# 打开交互式终端界面（TUI）
chuanshu.cli tui

# 扫描局域网在线好友（可加 --json 输出 JSON）
chuanshu.cli discover
chuanshu.cli discover --json

# 发送文本消息（可用 --proto 指定协议：auto / v1 / v2 / iptux / feiq）
chuanshu.cli send -t 192.168.1.20 "你好"
chuanshu.cli send --proto feiq -t 192.168.1.20 "来自传书plus 的飞秋消息"
chuanshu.cli send --proto iptux -t 张三 "你好 iptux"

# 发送文件与文件夹
chuanshu.cli sendfile -t 192.168.1.20 ./报告.pdf ./资料目录

# 常驻后台接收模式
chuanshu.cli serve -d ~/ReceivedFiles

# 行式聊天模式（支持 /peers /to /msg /file /dir /proto /recv /quit）
chuanshu.cli chat

# 查看本地聊天与文件记录
chuanshu.cli history -n 50 --peer 张三

# 运行本机多协议收发与会话分组自检（不占用标准端口）
chuanshu.cli selftest
```

常用全局参数：
- `-c, --config <路径>`：指定配置文件路径
- `--proto <auto|v1|v2|iptux|feiq>`：强制指定发送协议（默认 `auto`，遵循 `network.default_protocol`）
- `--peer <IP[:端口]>`：额外指定单播发现地址，可重复使用（跨网段时很有用）

### 2. TUI 快捷键

| 按键 | 功能 |
| --- | --- |
| `↑` / `↓` 或 `Tab` / `Shift+Tab` | 切换联系人会话（显示协议标签） |
| 输入文字 + `Enter` | 发送文本消息 |
| `@路径` + `Enter` 或直接拖入文件 | 发送文件或文件夹（支持多文件与含空格路径） |
| `Ctrl+F`（或 `F2`） | 打开终端内置文件选择器（`Space` 标记，`Ctrl+S` / `F9` 发送，`Esc` 返回） |
| `Ctrl+R`（或 `F5`） | 立即重新广播上线 |
| `PgUp` / `PgDn` 或 `Ctrl+P` / `Ctrl+N` / 鼠标滚轮 | 翻阅历史聊天记录 |
| `Esc` | 清空当前输入 |
| `Ctrl+X`（或 `Ctrl+Q` / `F10`） | 退出 TUI |

---

## 五、配置文件（`config.json`）说明

| 配置项 | 默认值 | 说明 |
| --- | --- | --- |
| `identity.name` / `host` / `platform` | 自动 | 本机昵称、主机名、平台名 |
| `network.default_protocol` | `"v2"` | 传书plus 之间连通及直连 IP 时的默认协议（`v2`/`v1`/`iptux`/`feiq`） |
| `network.v1_enabled` / `v2_enabled` | `true` | 是否启用传书 v1 / v2 协议 |
| `network.v1_udp_port` / `v1_tcp_port` | `9695` / `9696` | 传书 v1 端口 |
| `network.v2_udp_port` / `v2_tcp_port` | `39900` / `39901` | 传书 v2 端口 |
| `network.bind_address` | `"0.0.0.0"` | 监听 IPv4 地址 |
| `network.broadcast_addresses` | `[]` | 额外广播地址（跨网段时填写） |
| `iptux.enabled` / `port` / `group` / `encoding` | `true` / `2425` / `""` / `"utf-8"` | iptux 协议开关、端口、分组与编码 |
| `iptux.retry_interval_ms` / `retry_count` | `1000` / `4` | iptux 消息回执重试间隔与次数 |
| `feiq.enabled` / `port` / `group` / `encoding` | `true` / `2425` / `""` / `"gbk"` | 飞秋协议开关、端口、分组与编码 |
| `feiq.retry_interval_ms` / `retry_count` | `1000` / `4` | 飞秋消息回执重试间隔与次数 |
| `receive.dir` / `overwrite` / `max_file_mb` | `ReceivedFiles` / `false` / `0` | 接收目录、同名覆盖开关、单文件大小上限 |
| `history.enabled` / `db` / `max_rows` | `true` / `history.db` / `50000` | 历史记录开关、数据库路径、最大条数 |
| `ui.theme` | `"system"` | 主题：`system` / `light` / `dark` |
| `ui.close_action` | `"exit"` | 关闭主窗口行为：`exit`（退出）或 `tray`（最小化到托盘并隐藏任务栏） |
| `ui.mouse_wheel` | `true` | TUI 是否启用鼠标滚轮滚动 |

> **防火墙提示**：局域网互通时，请确保防火墙放行对应已启用协议的入站端口（传书 v1：`9695/UDP`、`9696/TCP`；传书 v2：`39900/UDP`、`39901/TCP`；iptux / 飞秋：`2425/UDP`、`2425/TCP`）。若本机同时运行了官方传书、iptux 或飞秋，标准端口会被先启动的程序占用，可在配置中关闭冲突协议或改用不同端口。

---

## 六、协议扩展架构（开发者）

核心项目 `src/Chuanshu.Core` 采用接口 + 基类继承设计：

- `IProtocol` / `ProtocolBase`（`src/Chuanshu.Core/Protocol.cs`）：定义协议生命周期（`Start`、`Announce`、`SendAsync`、`Dispose`）与通用安全文件工具。
- `ChuanshuProtocolBase` → `ChuanshuV1Protocol`、`ChuanshuV2Protocol`（`src/Chuanshu.Core/ChuanshuProtocol.cs`）
- `IpmsgProtocolBase` + `IpmsgPortHub`（`src/Chuanshu.Core/IpmsgProtocol.cs`）→ `IptuxProtocol`、`FeiqProtocol`（同端口自动复用，按版本特征路由）

新增协议只需实现 `IProtocol`（推荐继承 `ProtocolBase`），并在 `Node.CreateDefaultProtocols` 中注册即可。

---

## 七、构建与发布

需要 .NET 10 SDK（Windows Native AOT 需在 Windows 上安装“使用 C++ 的桌面开发”工作负载）：

```bash
# 运行开发版
dotnet run --project src/Chuanshu
dotnet run --project src/Chuanshu.Cli -- --help
dotnet run --project src/Chuanshu.Cli -- selftest

# 发布 Windows x64（Native AOT）
dotnet publish src/Chuanshu/Chuanshu.csproj -c Release -r win-x64 -p:PublishProfile=win-x64 -p:PublishAot=true
dotnet publish src/Chuanshu.Cli/Chuanshu.Cli.csproj -c Release -r win-x64 -p:PublishAot=true -o artifacts/win-x64

# 发布 Linux x64（自包含，公共运行时收进 lib/）
dotnet publish src/Chuanshu/Chuanshu.csproj -c Release -r linux-x64 -p:PublishProfile=linux-x64
dotnet publish src/Chuanshu.Cli/Chuanshu.Cli.csproj -c Release -r linux-x64 -p:PublishProfile=linux-x64

# 发布 Linux ARM64（自包含，公共运行时收进 lib/）
dotnet publish src/Chuanshu/Chuanshu.csproj -c Release -r linux-arm64 -p:PublishProfile=linux-arm64
dotnet publish src/Chuanshu.Cli/Chuanshu.Cli.csproj -c Release -r linux-arm64 -p:PublishProfile=linux-arm64
```

发布产物输出在 `artifacts/<平台>/` 目录。
