# chuanshu.py —— 麒麟传书（kylin-ipmsg）命令行客户端

一个**纯 Python 标准库**实现的命令行程序，用来和麒麟系统上自带的「传书 / kylin-ipmsg」
互相收发消息、文件、文件夹，并支持局域网内的好友自动发现。

- 不需要安装任何图形界面框架（不需要 Qt / UKUI / X11），不需要 root，不需要编译。
- 只依赖 Python 3.7+ 标准库，Windows x64/ARM64、Linux x64/ARM64（麒麟、统信、Ubuntu 等）通用。
- 同时兼容两代传书协议，见下文「协议分析」。

```
chuanshu.py          # 主程序（单文件，拷过去就能跑）
config.json          # 配置文件（带注释）
README.md            # 本文档
```

---

## 一、快速上手

```bash
# 0) 看本机身份与端口
python3 chuanshu.py info

# 1) 打开终端界面（推荐）
python3 chuanshu.py tui

# 2) 扫描局域网内在线的好友
python3 chuanshu.py discover

# 3) 发消息 / 发文件
python3 chuanshu.py send     -t 192.168.1.20 "你好，文件收到了吗？"
python3 chuanshu.py sendfile -t 张三 ./报告.pdf ./照片目录

# 4) 常驻接收（适合做成开机自启的“收件箱”）
python3 chuanshu.py serve -d ~/Downloads/传书

# 5) 自检（不需要传书，本机即可跑）
python3 chuanshu.py selftest
```

Windows 上把 `python3` 换成 `python` 或 `py -3` 即可；也可以双击 `chuanshu.py tui` 用包装器启动。

### TUI 快捷键

| 按键 | 作用 |
| --- | --- |
| `↑` `↓` / `Tab` | 切换好友 |
| 输入文字 + `Enter` | 发送文本（支持中文输入法） |
| **`@路径` + `Enter`** | 直接按路径发送文件/文件夹（适合粘贴路径） |
| **`F2`** | **打开内置文件选择器**（无需记路径，也不弹 GUI 窗口） |
| `F5` | 重新广播上线 |
| `PgUp` / `PgDn` | 聊天记录翻页（整页） |
| 鼠标滚轮 | 聊天记录上下滚动（每格 3 行） |
| `Esc` | 取消输入 |
| `Ctrl+X`（或 `F10` / `Ctrl+Q`） | 退出 |

**文件选择器（`F2`）** 是终端内绘制的，SSH 里也能用：

| 按键 | 作用 |
| --- | --- |
| `↑` `↓` / `PgUp` `PgDn` | 移动光标 |
| `Enter` | 目录 → 进入；文件 → 立即发送 |
| `Space` | 标记/取消标记（可标多个，也可以整个文件夹一起标） |
| `F9` | 发送所有已标记项 |
| `Backspace` | 上一级 |
| `Esc` | 关闭选择器 |

发送文件/文件夹的另一种写法（在 TUI 输入行里直接敲）：

```
@D:\报告\季度总结.pdf
@/home/u/照片 "/home/u/我的 文档"
```

`@` 后面整段会被当成路径列表：先尝试“整段就是一个存在的路径”（所以带空格也不用加引号），
再按空格/引号拆分；路径不存在时会在底部提示，不会误发。

> **中文输入**：Windows 下程序直接读取控制台按键事件（UTF-16），不经过代码页转换，
> 所以中英文都不会乱码，功能键（F2、方向键）也不会变成 `<`、`H` 之类的字符。
> 用输入法选词时按的 `Enter` 是“上屏”，上屏后再按一次 `Enter` 才会发送。
>
> **翻页**：`PgUp`/`PgDn` 整页翻，滚轮每格 3 行；上翻时标题栏会显示 `↑N 行`，
> 翻到顶/底会自动停住，此时收到新消息会自动回到最新。
> Linux 下开启鼠标上报后，终端原本的“拖选复制”会失效，需要**按住 Shift 再拖选**；
> 不想要滚轮就把 `ui.mouse_wheel` 设为 `false`（Windows 下同样适用）。

> Windows 请用 Windows Terminal（或 Win10 1809+ 的控制台）。程序会自动开启 VT 转义支持。
> 如果终端不支持，会提示改用 `chat` 模式。
>
> Linux 下 `Ctrl+Q` 默认是终端的 XOFF 流控字符，程序已主动关闭 `IXON`，
> 所以 `Ctrl+Q` 也能退出；`Ctrl+X` 更保险。

---

## 二、协议分析

传书从发布到现在换过一次协议。**两代协议不互通**，所以本程序按好友分别使用对应协议，
用户无感知。

### 版本与协议对应关系

从 Ubuntu Kylin / openKylin 软件源实际下载 deb 包核对（`dpkg-deb -x` 后看二进制里的
字符串与反汇编常量）得到下表：

| 版本 | 发布时间 | 协议 | 发现端口 | 传输端口 |
| --- | --- | --- | --- | --- |
| 1.1.22kord3+1 | 2021-04 | v1 | UDP 9695 | TCP 9696 |
| 1.1.23 | 2021-06 | v1 | UDP 9695 | TCP 9696 |
| 1.1.24（GitHub 源码） | 2021-07 | v1 | UDP 9695 | TCP 9696 |
| **1.1.25** | 2021-11 | **v2** | UDP 39900 | TCP 39901 |
| 1.3.0~rc15 | 2022-03 | v2 | UDP 39900 | TCP 39901 |
| 1.3.0-0k2 | 2022-11 | v2 | UDP 39900 | TCP 39901 |
| 1.3.1.2-ok*（openKylin 2.0） | 2023-08 起 | v2 | UDP 39900 | TCP 39901 |

判断依据：
- 1.1.22 / 1.1.23 的二进制里能查到 `A0A1`/`A0B1`/`B0B1` 等协议字，
  反汇编里出现常量 `0x25df`/`0x25e0`（= 9695/9696）。
- 从 1.1.25 起二进制里变成 `body_size`/`file_stat`/`file_type` 等头部键，
  反汇编里出现 `0x9bdc`/`0x9bdd`（= 39900/39901），并且多了 SQLite 聊天数据库
  `kylin-ipmsg.db` 与 `~/.config/ipmsg/Config.ini`。

### v1 协议（传书 1.1.22 ~ 1.1.24）

**发现（UDP 9695）**

```
报文 = 1 字节类型 + UTF-8 文本
类型：0x01 广播上线   0x02 单播应答   0x03 下线
文本：kylin-ipmsg <用户名> <主机名> <MAC> <平台>
      例：kylin-ipmsg Zhang kylin-pc 00:11:22:33:44:55 Linux
```

- 收到 `0x01` 时，把对方加入好友列表，并回一个 `0x02`（内容是**自己的**签名）。
- 官方每 60 秒广播一次；本程序默认 5 秒（`hello_interval`），并在直连前补发一次单播。
- 用户名/主机名里不能有空格（官方用空格分隔字段）。

**传输（TCP 9696）**

一次 TCP 连接可以反复使用，消息和文件都走这条连接。所有数字都是 **9 位十六进制**。

| 用途 | 报文 |
| --- | --- |
| 自报身份 | `A0B1` + 本机签名（**无长度前缀**） |
| 对方就绪 | `B0B1` + 对方签名（**无长度前缀**） |
| 文本 | `A0A1` + 长度(9) + UTF-8 正文 + `A0A9` |
| 文件头 | `A0A2` + 总长度(9) + 本文件长度(9) + 文件名长度(9) + 文件名(UTF-8) |
| 文件数据 | 直接跟在文件头后面，长度为“本文件长度” |
| 目录头 | `A0A3` + 目录名长度(9) + 相对目录名(UTF-8) |
| 单文件收妥 | `A0A7`（接收方 → 发送方，发送方收到后才发下一个文件） |
| 单目录建好 | `A0A8`（接收方 → 发送方） |
| 本次结束 | `A0A9` |
| 取消 | `A0FF` |

要点：
- 握手是“客户端先发 `A0B1`，服务端回 `B0B1`”。签名没有长度字段，官方用 `readAll()`
  直接读，所以**必须一次性 write 整包**，否则会被拆包解析错。
- 传目录时先发根目录 `xxx`，再发 `xxx/sub`，再发文件 `xxx/sub/a.txt`，
  路径都相对于“选中目录的父目录”，用 `/` 分隔。
- 没有总大小校验，也没有断点续传。

### v2 协议（传书 1.1.25 及以后）

**发现（UDP 39900）**

```
报文 = 1 字节类型 + UTF-8 文本
类型：0x01 广播上线   0x04 下线
文本：kylin-ipmsg <UUID> <本机IP> <TCP端口> <昵称> <平台>
      例：kylin-ipmsg 3f2b...e1 192.168.1.5 39901 张三 Linux
```

- 官方每 3 秒广播一次，20 秒收不到就置为离线（本程序默认 5 秒广播、60 秒超时）。
- 对方监听地址取自广播里的 `<本机IP>:<TCP端口>`（官方只监听第一个 IPv4 地址）。

**传输（TCP 39901）**

每个数据包**固定 102400 字节**（100 KiB）：

```
uuid:xxx\r\n type:0\r\n body_size:123\r\n [file_stat:...] [file_type:...]
[file_name:...] [file_total_size:...] \r\n\r\n <正文> \0\0\0...（补齐到 102400）
```

| 字段 | 说明 |
| --- | --- |
| `uuid` | 发送方 UUID（接收方靠它识别是谁） |
| `type` | `0` 文本、`1` 文件、`2` 目录 |
| `body_size` | 正文实际字节数（文本时是 **Base64 之后**的长度） |
| `file_stat` | `info` 文件信息、`data` 数据块、`end` 结束 |
| `file_type` | `file` / `dir` |
| `file_name` | 文件名（目录是 `xxx.tar.gz`） |
| `file_total_size` | 文件总大小（目录是压缩包大小） |

要点：
- **文本正文是 Base64(UTF-8)**，不是明文。传书收到后会用 `uncryptData()`（就是 Base64 解码）
  才显示，发送时也用 `encryptData()` 先编码——从 1.1.25 起就是这样（1.1.25 / 1.3.0 的二进制里
  都能看到 `QByteArray::toBase64/fromBase64`）。发 `321` 在线上就是 `MzIx`。
  本程序按此编码发送；接收时自动识别，若对方发的是原始 UTF-8 也能正确显示。
  可用 `transfer.v2_text_base64` 关掉（只在与非传书客户端互通时需要）。
- **没有 ACK**，发送方连续发：`info` → N 个 `data` → `end`。
- 传目录时官方先用 `tar -zcf` 打包成 `<目录名>.tar.gz`，接收方再解压。
- 单个 `data` 包的正文上限是 102400 - 头部长度，官方取 101376。
- 官方收发都有“一次事件只处理一个包”的实现特点（`bytesAvailable() < PACKAGE_SIZE` 就返回），
  所以发送端每包之间要 `usleep(50000)`。本程序沿用 50ms（`packet_delay_ms`），
  并在结尾补一个无害空包，避免最后一个包卡在对方缓冲区里。

---

## 三、配置文件 `config.json`

支持 `//`、`/* */` 注释和末尾多余逗号。命令行参数优先于配置文件。
找不到 `config.json` 时会使用内置默认值（并提示）。

| 键 | 默认 | 说明 |
| --- | --- | --- |
| `identity.name` | 系统用户名 | 昵称，会显示在对方好友列表；不能含空格 |
| `identity.host` | 系统主机名 | 主机名 |
| `identity.platform` | 自动 | `Linux` / `Windows` |
| `identity.mac` | 自动 | v1 的身份标识，留空自动取网卡 MAC |
| `identity.uuid` | 自动 | v2 的身份标识，首次运行生成并保存 |
| `network.v1_enabled` / `v2_enabled` | true | 是否启用对应协议 |
| `network.v1_udp_port` / `v1_tcp_port` | 9695 / 9696 | v1 端口 |
| `network.v2_udp_port` / `v2_tcp_port` | 39900 / 39901 | v2 端口 |
| `network.bind_address` | `0.0.0.0` | 监听地址 |
| `network.hello_interval` | 5 | 上线广播间隔（秒），建议 ≤ 15 |
| `network.peer_timeout` | 60 | 多久没广播算离线（秒） |
| `network.broadcast_addresses` | `[]` | 额外广播地址，跨网段时填 |
| `network.unicast_hello` | true | 直连前先发单播上线 |
| `network.announce` | true | 是否定时广播（只想收不想被发现时关掉） |
| `receive.dir` | `~/ReceivedFiles` | 接收目录 |
| `receive.overwrite` | false | 同名是否覆盖（否=自动改名 `name (2).ext`） |
| `receive.max_file_mb` | 0 | 单文件大小上限，0=不限 |
| `transfer.packet_delay_ms` | 50 | v2 每包间隔（毫秒），局域网好可降到 10~20 |
| `transfer.tail_flush` | true | v2 结尾补空包 |
| `transfer.ack_timeout` | 120 | v1 等 ACK 超时（秒） |
| `transfer.connect_timeout` | 8 | TCP 连接超时（秒） |
| `log.level` | warning | `debug`/`info`/`warning`/`error` |
| `log.file` | 空 | 日志文件，空=输出到 stderr；TUI 模式自动写 `~/.config/chuanshu/chuanshu.log` |
| `log.max_mb` | 2 | 单个日志文件上限（MB），超过就轮转成 `.1`/`.2`…；0=不轮转 |
| `log.backup_count` | 3 | 保留几个历史日志，总占用约 `max_mb × (backup_count+1)` |
| `history.enabled` | true | 是否把聊天/文件记录存到本地 SQLite |
| `history.db` | 空 | 数据库路径，空=`~/.config/chuanshu/history.db` |
| `history.max_rows` | 50000 | 最多保留多少条记录，超出删最旧的 |

### 聊天记录

- 收发的**文本消息**和**文件/文件夹收发记录**都会写进 SQLite（`history.db`），关掉程序也不丢。
- TUI 启动时会把历史联系人补进好友列表（**离线也显示**，灰色），切过去就能看到之前的聊天和文件记录；
  最近 200 条从数据库读入，之后的新消息实时追加。
- 命令行查看：

```bash
chuanshu.py history              # 最近 30 条
chuanshu.py history -n 100       # 最近 100 条
chuanshu.py history --peer 张三   # 按好友名/内容过滤
chuanshu.py history --json       # 给脚本用
```

- 记录只保存在本机，不会上传；不想要就把 `history.enabled` 设为 `false`。

状态文件（自动生成的 MAC/UUID）在 `~/.config/chuanshu/state.json`
（Windows 为 `%APPDATA%\chuanshu\state.json`）。

---

## 四、命令一览

```
chuanshu.py [-c 配置文件] [--proto auto|v1|v2] [--peer IP[:端口]] [--no-color] [-v] <命令>

tui                     终端界面（推荐，无参数时默认）
discover  [-w 秒] [--json]          扫描在线好友
send      -t 好友 [-f 文件] [文本...]  发文本（省略文本则读标准输入）
sendfile  -t 好友 路径...            发文件/文件夹
serve     [-d 目录] [--duration 秒]   常驻接收
chat      [-d 目录]                 行式交互（脚本友好）
info      [--json]                  显示身份、端口、目录
history   [-n 条数] [--peer 关键字] [--json]   查看本地聊天/文件记录
selftest                            内置自检
```

`-t/--to` 支持三种写法：**IP**（`192.168.1.20`）、**IP:端口**（`192.168.1.20:9696`）、
**昵称/序号**（`张三` 或 `discover` 列表里的 `1`）。

`--peer 10.10.0.20` 可向指定地址发单播上线包，跨网段或同机测试时有用。

---

## 五、兼容性与注意事项

1. **端口是协议的一部分，不能动态化**。传书只往 9695/39900 广播、只在 9696/39901 上监听，
   所以本程序的监听端口必须与协议一致，否则双方都发现不了对方。
   程序里唯一使用“动态空闲端口”的地方是 `selftest`：它会临时向内核申请空闲端口、
   绑在 `127.0.0.1` 上跑两个测试节点，测完立即释放，**不会占用也不会干扰本机的传书**。
2. **和传书装在同一台机器上**：这是唯一真正的冲突点。程序刻意**不**使用
   `SO_REUSEADDR`/`SO_REUSEPORT` 去抢端口——因为两个进程绑同一 UDP 端口时
   （Windows 上尤其是后绑的那个）会把单播包抢走，反而让正在运行的传书“发现不到好友”。
   所以遇到端口被占用时，程序会：
   - 明确报错并提示“该端口通常归传书所有”；
   - 该协议降级（收不到就用不了），其它协议继续工作；
   - 主动发送（`send`/`sendfile`）仍然可用，因为它只用 TCP 出站连接。
   要同机长期共存，只能改 `config.json` 的端口（代价是双方互相发现不了，适合“我主动发给你”）。
3. **防火墙**：需要在防火墙放行 UDP 9695、39900 与 TCP 9696、39901（入站）。
   麒麟/Windows 默认规则一般允许同网段，跨网段请自查。
4. **同时收发**：v1 的 ACK 和文件数据共用一条 TCP 流，双方**同时**互发大文件时，
   官方实现本身就有解析风险，建议避免对同一好友并发双向传输。
5. **速率**：v2 受官方“一次处理一个包”的约束，默认 50ms/包 ≈ 2MB/s，
   这是官方同款速度；局域网稳定时可以调低 `packet_delay_ms`。
6. **中文文件名**：全程 UTF-8，中文/空格/括号都没问题；接收端会过滤 `..`、分隔符等危险路径。
7. **自己动手验证**：`python3 chuanshu.py selftest` 会在本机用两个临时节点
   跑完整收发（文本/文件/目录 × v1/v2），不依赖传书、不需要联网、不占用标准端口。

---

## 六、实现说明（给要改代码的人）

单文件 `chuanshu.py`，按章节组织：

| 章节 | 内容 |
| --- | --- |
| §1 | 工具函数（编码、路径清洗、中文宽度、tar 解压） |
| §2 | 配置加载（JSONC 解析、默认值合并） |
| §3 | 身份（v1 签名 / v2 UUID、MAC 生成与持久化） |
| §4 | 好友模型 `Peer` |
| §5 | 控制台输出（支持把输出重定向成事件给 TUI） |
| §6 | **v1 协议**：编解码 + `V1Session`（握手、收发、ACK） |
| §7 | **v2 协议**：`v2_pack/v2_parse` + `V2Session`（定长包、tar 目录） |
| §8-9 | UDP 发现 + `Node` 网络引擎（独立 asyncio 线程，线程安全 API） |
| §10-11 | 表格/宽度工具 + 命令行子命令 |
| §12 | TUI（自定义 ANSI 渲染 + 跨平台原始按键读取） |
| §13-14 | 自检 + 入口 |

网络引擎在主线程之外跑一个 asyncio 事件循环，主线程通过
`send_text()/send_paths()` 这类阻塞方法调用（内部用 `run_coroutine_threadsafe`），
所以 CLI/TUI 都不需要自己处理协程。

---

## 七、许可与免责

本程序为独立实现的互操作客户端，通过观察公开的软件行为与开源实现
（UbuntuKylin/kylin-ipmsg，GPL-2.0；openKylin/kylin-ipmsg，GPL-3.0）编写，
不包含其源码。请在你拥有或已获授权的网络中传输数据；跨单位网络使用前请确认符合
本单位的网络安全规定。