#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""chuanshu.py —— 麒麟传书（kylin-ipmsg）兼容的命令行客户端

支持与麒麟系统上安装的「传书 / kylin-ipmsg」互相收发消息、文件、文件夹，
并支持局域网内好友自动发现。纯标准库实现，Windows / Linux (x64, ARM64) 通用。

兼容的协议（详见 README.md）：

  * v1 —— 传书 1.1.x（麒麟 V10 SP1 系列，Dukto 派生协议）
        UDP 9695  广播发现，包 = 1 字节类型 + "kylin-ipmsg 用户名 主机名 MAC 平台"
        TCP 9696  握手 "A0B1"+签名 / "B0B1"+签名
                  文本: "A0A1" + 9位十六进制长度 + UTF-8 正文 + "A0A9"
                  文件: "A0A2" + 9位总长 + 9位本文件长 + 9位文件名长 + 文件名 + 数据
                        接收方每收完一个文件回 "A0A7"
                  目录: "A0A3" + 9位目录名长 + 相对目录名，接收方回 "A0A8"

  * v2 —— 传书 1.3.x（openKylin 2.0 / 麒麟 V10 后续版本）
        UDP 39900 广播发现，包 = 1 字节类型 + "kylin-ipmsg UUID IP 端口 昵称 平台"
        TCP 39901 每个包固定 102400 字节：HTTP 风格头 + 空行 + 正文 + 0 填充
                  头部键: uuid / type / body_size / file_stat / file_type /
                          file_name / file_total_size
                  type=0 文本，type=1 文件，type=2 目录（以 .tar.gz 传输）

用法示例：
    python3 chuanshu.py discover
    python3 chuanshu.py send --to 192.168.1.20 "你好"
    python3 chuanshu.py sendfile --to 张三 ./报告.pdf ./照片目录
    python3 chuanshu.py serve -d ~/Downloads/传书
    python3 chuanshu.py chat
    python3 chuanshu.py selftest
"""

from __future__ import annotations

import argparse
import asyncio
import base64
import errno
import io
import json
import logging
import logging.handlers
import os
import platform as _platform
import queue
import random
import re
import shutil
import socket
import sqlite3
import sys
import tarfile
import tempfile
import threading
import time
import traceback
import uuid as _uuid

__version__ = "1.0.0"

LOG = logging.getLogger("chuanshu")

# ============================================================================
# 0. 常量
# ============================================================================

APP_NAME = "kylin-ipmsg"

# ---- v1 (传书 1.1.x) ----
V1_UDP_PORT = 9695
V1_TCP_PORT = 9696

V1_WHOAMI = b"A0B1"          # 自报身份
V1_READY = b"B0B1"           # 对方就绪
V1_TEXT = b"A0A1"            # 文本头
V1_FILE = b"A0A2"            # 文件头
V1_DIR = b"A0A3"             # 目录头
V1_END_ONEFILE = b"A0A7"     # 单个文件接收完成（接收方 -> 发送方）
V1_END_ONEDIR = b"A0A8"      # 单个目录创建完成（接收方 -> 发送方）
V1_END = b"A0A9"             # 本次传输结束
V1_CANCEL = b"A0FF"          # 取消

V1_UDP_HELLO = 0x01          # 广播上线
V1_UDP_UNICAST = 0x02        # 单播应答
V1_UDP_BYE = 0x03            # 下线

# ---- v2 (传书 1.3.x) ----
V2_UDP_PORT = 39900
V2_TCP_PORT = 39901
V2_PACKET_SIZE = 100 * 1024          # 102400，固定包长
V2_MAX_BODY = V2_PACKET_SIZE - 1024  # 101376，与官方 READ_SIZE 一致

V2_UDP_HELLO = 0x01
V2_UDP_UNICAST = 0x02
V2_UDP_MULTICAST = 0x03
V2_UDP_BYE = 0x04

V2_MSG_TEXT = 0
V2_MSG_FILE = 1
V2_MSG_DIR = 2

# 传书会把这些平台名当作签名最后一个字段，用于判断握手签名是否收全
KNOWN_PLATFORMS = ("Linux", "Windows", "Macintosh", "Unknown", "Symbian", "Android", "Kylin")

IS_WINDOWS = os.name == "nt"
DEFAULT_CHUNK = 64 * 1024

# ============================================================================
# 1. 基础工具
# ============================================================================


def human_size(n: int) -> str:
    """把字节数格式化成人类可读的形式。"""
    try:
        n = float(n)
    except (TypeError, ValueError):
        return "-"
    if n < 1000:
        return "%d B" % int(n)
    for unit in ("KB", "MB", "GB", "TB"):
        n /= 1024.0
        if n < 1024 or unit == "TB":
            return "%.1f %s" % (n, unit)
    return "%d B" % n


def local_ipv4s() -> list:
    """尽力获取本机所有非回环 IPv4 地址（不依赖第三方库）。"""
    ips = []

    def add(ip):
        if ip and ip not in ips and not ip.startswith("127.") and ip != "0.0.0.0":
            ips.append(ip)

    # 用一个不会真正发包的 UDP connect 找到默认出口地址（优先级最高）
    for probe in ("223.5.5.5", "8.8.8.8", "114.114.114.114"):
        try:
            s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            try:
                s.connect((probe, 80))
                add(s.getsockname()[0])
            finally:
                s.close()
        except OSError:
            pass

    try:
        for info in socket.getaddrinfo(socket.gethostname(), None, socket.AF_INET):
            add(info[4][0])
    except OSError:
        pass
    return ips


def broadcast_targets(extra=None) -> list:
    """计算要发送广播的地址列表。"""
    targets = ["255.255.255.255"]
    for ip in local_ipv4s():
        parts = ip.split(".")
        if len(parts) == 4:
            targets.append(".".join(parts[:3] + ["255"]))
    for a in (extra or []):
        if a and a not in targets:
            targets.append(a)
    return targets


def mac_from_node() -> str:
    """由 uuid.getnode() 得到 MAC；若系统返回随机值，则生成一个本地管理地址。"""
    try:
        raw = _uuid.getnode()
    except Exception:
        raw = 0
    # 组播位（第 40 位）为 1 表示不是真实网卡地址
    if raw == 0 or (raw >> 40) & 0x01:
        raw = 0x020000000000 | random.getrandbits(40)
    return ":".join("%02x" % ((raw >> (8 * i)) & 0xFF) for i in range(5, -1, -1))


def platform_name() -> str:
    if IS_WINDOWS:
        return "Windows"
    if sys.platform == "darwin":
        return "Macintosh"
    return "Linux"


def default_username() -> str:
    for key in ("USERNAME", "USER", "LOGNAME"):
        v = os.environ.get(key)
        if v:
            # 与传书一致：首字母大写
            return v[:1].upper() + v[1:]
    try:
        import getpass
        v = getpass.getuser()
        if v:
            return v[:1].upper() + v[1:]
    except Exception:
        pass
    return "Unknown"


_ILLEGAL_WIN = '<>:"|?*'
_RESERVED_WIN = set(
    "CON PRN AUX NUL COM1 COM2 COM3 COM4 COM5 COM6 COM7 COM8 COM9 "
    "LPT1 LPT2 LPT3 LPT4 LPT5 LPT6 LPT7 LPT8 LPT9".split()
)


def sanitize_component(name: str, for_windows: bool = None) -> str:
    """把单个路径分量变成安全的文件名。"""
    if for_windows is None:
        for_windows = IS_WINDOWS
    name = (name or "").replace("\x00", "")
    # 单个分量里绝不允许出现路径分隔符
    name = name.replace("/", "_").replace("\\", "_")
    # 去掉控制字符
    name = "".join(ch for ch in name if ord(ch) >= 32 and ord(ch) != 0x7F)
    if for_windows:
        for ch in _ILLEGAL_WIN:
            name = name.replace(ch, "_")
        name = name.rstrip(" .")
    name = name.strip()
    if name in ("", ".", ".."):
        return "_"
    if for_windows and name.split(".")[0].upper() in _RESERVED_WIN:
        name = "_" + name
    if len(name) > 180:
        root, ext = os.path.splitext(name)
        keep = max(1, 180 - len(ext))
        name = root[:keep] + ext
    return name


def split_rel_path(rel: str):
    """把 'a/b\\c' 拆成安全的分量列表；拒绝 ..，去掉空段。"""
    parts = []
    for p in re.split(r"[\\/]+", rel or ""):
        p = p.strip()
        if not p or p == ".":
            continue
        if p == "..":
            p = "_"
        parts.append(sanitize_component(p))
    return parts


def safe_join(base: str, rel: str) -> str:
    """把远端发来的相对路径安全地拼到 base 下（防目录穿越）。"""
    parts = split_rel_path(rel)
    if not parts:
        return ""
    base_abs = os.path.abspath(base)
    path_abs = os.path.join(base_abs, *parts)
    if path_abs != base_abs and not path_abs.startswith(base_abs + os.sep):
        return ""
    return path_abs


def unique_path(path: str) -> str:
    """若路径已存在，返回 'name (2).ext' 形式的新路径。"""
    if not os.path.exists(path):
        return path
    root, ext = os.path.splitext(path)
    i = 2
    while True:
        cand = "%s (%d)%s" % (root, i, ext)
        if not os.path.exists(cand):
            return cand
        i += 1


def split_paths_arg(text: str) -> list:
    """解析「@路径」后面的内容：支持引号，也允许整段就是一个带空格的路径。"""
    text = (text or "").strip()
    if not text:
        return []
    if os.path.exists(os.path.expanduser(text)):
        return [text]
    stripped = text.strip('"').strip("'")
    if stripped != text and os.path.exists(os.path.expanduser(stripped)):
        return [stripped]
    parts = []
    buf = []
    quote = None
    for ch in text:
        if quote:
            if ch == quote:
                quote = None
            else:
                buf.append(ch)
        elif ch in "\"'":
            quote = ch
        elif ch.isspace():
            if buf:
                parts.append("".join(buf))
                buf = []
        else:
            buf.append(ch)
    if buf:
        parts.append("".join(buf))
    return parts


def split_text_paths(text: str):
    """把输入行拆成 (文本, 路径列表)，支持「你好 @a.txt @b.pdf」这种混排。"""
    text = (text or "").strip()
    if not text:
        return "", []
    if text.startswith("@"):
        head, body = "", text
    else:
        # 只认「行首或空白后面的 @」，避免把邮件地址里的 @ 当成路径
        m = re.search(r"(?:^|\s)@", text)
        if not m:
            return text, []
        head, body = text[:m.start()].strip(), text[m.start():].strip()
    # 允许每个路径各带一个 @：@a.txt @b.pdf
    body = re.sub(r"(^|\s)@", r"\1", body).strip()
    return head, split_paths_arg(body)


def quote_path_arg(path: str) -> str:
    """把路径变成可以直接放进「@路径」里的写法（含空格时加引号）。"""
    path = str(path)
    if any(ch in path for ch in " \t\"'"):
        return '"%s"' % path.replace('"', "'")
    return path


def list_drives() -> list:
    """当前可用的盘符列表，如 ["C:\\\\", "D:\\\\"]（仅 Windows 有意义）。"""
    if not IS_WINDOWS:
        return []
    try:
        fn = getattr(os, "listdrives", None)     # Python 3.12+
        if fn is not None:
            return list(fn())
    except Exception as e:
        LOG.debug("os.listdrives 失败: %s", e)
    out = []
    for code in range(ord("A"), ord("Z") + 1):
        root = "%s:\\" % chr(code)
        try:
            if os.path.exists(root):
                out.append(root)
        except OSError:
            continue
    return out


def ensure_dir(path: str) -> bool:
    try:
        if not os.path.isdir(path):
            os.makedirs(path)
        return True
    except OSError as e:
        LOG.error("创建目录失败 %s: %s", path, e)
        return False


def now_str(fmt: str = "%H:%M:%S") -> str:
    return time.strftime(fmt, time.localtime())


def decode_utf8(data: bytes) -> str:
    """优先按 UTF-8 解码，失败则用 GB18030（兼容 Windows 端传书）。"""
    try:
        return data.decode("utf-8")
    except UnicodeDecodeError:
        try:
            return data.decode("gb18030", "replace")
        except Exception:
            return data.decode("utf-8", "replace")


def safe_extract_tar(tar_path: str, dest: str, for_windows: bool = None) -> int:
    """把 tar(.gz) 安全解压到 dest，返回解压出的文件数。"""
    count = 0
    ensure_dir(dest)
    with tarfile.open(tar_path, "r:*") as tar:
        for m in tar.getmembers():
            target = safe_join(dest, m.name)
            if not target:
                continue
            if m.isdir():
                ensure_dir(target)
            elif m.isfile():
                ensure_dir(os.path.dirname(target))
                src = tar.extractfile(m)
                if src is None:
                    continue
                with open(target, "wb") as f:
                    shutil.copyfileobj(src, f, DEFAULT_CHUNK)
                count += 1
            else:
                # 符号链接/设备文件等直接跳过，避免安全问题
                LOG.debug("跳过压缩包内的特殊条目: %s", m.name)
    return count


# ============================================================================
# 2. 配置
# ============================================================================

DEFAULT_CONFIG = {
    "identity": {
        "name": "",          # 昵称，空 = 系统用户名（不能含空格）
        "host": "",          # 主机名，空 = 系统主机名
        "platform": "",      # 空 = 自动识别（Linux / Windows）
        "mac": "",           # v1 身份标识，空 = 自动获取
        "uuid": "",          # v2 身份标识，空 = 自动生成并保存在 state 文件
    },
    "network": {
        "v1_enabled": True,
        "v1_udp_port": V1_UDP_PORT,
        "v1_tcp_port": V1_TCP_PORT,
        "v2_enabled": True,
        "v2_udp_port": V2_UDP_PORT,
        "v2_tcp_port": V2_TCP_PORT,
        "bind_address": "0.0.0.0",
        "hello_interval": 5,        # 发送上线广播的间隔（秒）
        "peer_timeout": 60,         # 多久没收到广播视为离线（秒）
        "broadcast_addresses": [],  # 额外广播地址，如 ["10.0.0.255"]
        "unicast_hello": True,      # 直连某 IP 前先发一个单播上线包
    },
    "receive": {
        "dir": "",              # 接收目录，空 = ~/ReceivedFiles
        "overwrite": False,     # 同名文件是否覆盖（False 则自动改名）
        "max_file_mb": 0,       # 单文件上限（MB），0 = 不限制
    },
    "transfer": {
        "packet_delay_ms": 50,  # v2 每个 100KB 包之间的间隔，与官方实现一致
        "tail_flush": True,     # v2 传输结束后补一个空包，确保对方处理完 END
        "v2_text_base64": True, # 传书 v2 的文本正文是 Base64（1.1.25 起就是这样）
        "ack_timeout": 120,     # v1 等待 ACK 的超时（秒）
        "connect_timeout": 8,   # TCP 连接超时（秒）
        "chunk_size": DEFAULT_CHUNK,
    },
    "ui": {
        "color": True,
        "time_format": "%H:%M:%S",
        "language": "zh",
        "mouse_wheel": True,   # TUI 里用鼠标滚轮翻聊天记录
    },
    "log": {
        "level": "warning",     # debug / info / warning / error
        "file": "",
        "max_mb": 2,            # 单个日志文件上限（MB），0 = 不轮转
        "backup_count": 3,      # 保留几个历史日志（chuanshu.log.1 …）
    },
    "history": {
        "enabled": True,        # 是否把聊天/文件记录保存到本地 SQLite
        "db": "",               # 留空 = ~/.config/chuanshu/history.db
        "max_rows": 50000,      # 最多保留多少条记录，超出删除最旧的
    },
}


def _strip_json_comments(text: str) -> str:
    """去掉 JSON 里的 // 与 /* */ 注释（保持字符串内容不变）。"""
    out = []
    i, n = 0, len(text)
    in_str = False
    esc = False
    while i < n:
        c = text[i]
        if in_str:
            out.append(c)
            if esc:
                esc = False
            elif c == "\\":
                esc = True
            elif c == '"':
                in_str = False
            i += 1
            continue
        if c == '"':
            in_str = True
            out.append(c)
            i += 1
            continue
        if c == "/" and i + 1 < n:
            if text[i + 1] == "/":
                while i < n and text[i] != "\n":
                    i += 1
                continue
            if text[i + 1] == "*":
                i += 2
                while i + 1 < n and not (text[i] == "*" and text[i + 1] == "/"):
                    i += 1
                i += 2
                continue
        out.append(c)
        i += 1
    return "".join(out)


def _strip_trailing_commas(text: str) -> str:
    """去掉 ] 或 } 前多余的逗号（方便手工编辑）。"""
    out = []
    i, n = 0, len(text)
    in_str = False
    esc = False
    while i < n:
        c = text[i]
        if in_str:
            out.append(c)
            if esc:
                esc = False
            elif c == "\\":
                esc = True
            elif c == '"':
                in_str = False
            i += 1
            continue
        if c == '"':
            in_str = True
            out.append(c)
            i += 1
            continue
        if c == ",":
            j = i + 1
            while j < n and text[j] in " \t\r\n":
                j += 1
            if j < n and text[j] in "]}":
                i += 1
                continue
        out.append(c)
        i += 1
    return "".join(out)


def deep_merge(base: dict, override: dict) -> dict:
    out = dict(base)
    for k, v in (override or {}).items():
        if isinstance(v, dict) and isinstance(out.get(k), dict):
            out[k] = deep_merge(out[k], v)
        else:
            out[k] = v
    return out


def config_home() -> str:
    if IS_WINDOWS:
        base = os.environ.get("APPDATA") or os.path.expanduser("~")
    else:
        base = os.environ.get("XDG_CONFIG_HOME") or os.path.join(os.path.expanduser("~"), ".config")
    return os.path.join(base, "chuanshu")


def default_config_path() -> str:
    """优先用程序目录下的 config.json，其次用户配置目录。"""
    here = os.path.dirname(os.path.abspath(__file__))
    local = os.path.join(here, "config.json")
    if os.path.isfile(local):
        return local
    return os.path.join(config_home(), "config.json")


def load_config(path: str = "") -> dict:
    path = path or default_config_path()
    cfg = deep_merge(DEFAULT_CONFIG, {})
    if not os.path.isfile(path):
        LOG.warning("配置文件不存在，使用内置默认值：%s", path)
        return cfg
    try:
        with open(path, "r", encoding="utf-8-sig") as f:
            raw = f.read()
        raw = _strip_trailing_commas(_strip_json_comments(raw))
        data = json.loads(raw)
        if not isinstance(data, dict):
            raise ValueError("配置根节点必须是对象")
        cfg = deep_merge(DEFAULT_CONFIG, data)
    except Exception as e:
        raise SystemExit("配置文件解析失败 %s: %s" % (path, e))
    return cfg


def state_path() -> str:
    return os.path.join(config_home(), "state.json")


def load_state() -> dict:
    p = state_path()
    if os.path.isfile(p):
        try:
            with open(p, "r", encoding="utf-8") as f:
                data = json.load(f)
            if isinstance(data, dict):
                return data
        except Exception:
            LOG.warning("状态文件损坏，将重新生成：%s", p)
    return {}


def save_state(state: dict) -> None:
    p = state_path()
    ensure_dir(os.path.dirname(p))
    try:
        with open(p, "w", encoding="utf-8") as f:
            json.dump(state, f, ensure_ascii=False, indent=2)
    except OSError as e:
        LOG.warning("保存状态文件失败 %s: %s", p, e)


# ============================================================================
# 3. 身份
# ============================================================================


class Identity(object):
    """本机在传书网络中的身份。

    v1 签名: "kylin-ipmsg <用户名> <主机名> <MAC> <平台>"
    v2 签名: "kylin-ipmsg <UUID> <IP> <端口> <昵称> <平台>"
    """

    def __init__(self, name, host, platform, mac, uuid_str):
        self.name = name
        self.host = host
        self.platform = platform
        self.mac = mac
        self.uuid = uuid_str

    @classmethod
    def build(cls, cfg: dict) -> "Identity":
        ident = cfg.get("identity", {}) or {}
        state = load_state()

        def clean(value: str, default: str) -> str:
            value = (value or "").strip()
            if not value:
                value = default
            value = re.sub(r"\s+", "_", value)   # 签名以空格分隔，不能含空格
            value = value.replace(":", "_")
            return value or default

        name = clean(ident.get("name"), default_username())
        host = clean(ident.get("host"), socket.gethostname() or "localhost")
        plat = clean(ident.get("platform"), platform_name())

        mac = (ident.get("mac") or "").strip()
        if not mac or mac.lower() == "auto":
            mac = state.get("mac") or ""
            if not mac:
                mac = mac_from_node()
                state["mac"] = mac
        mac = re.sub(r"[^0-9a-fA-F:\-]", "", mac).lower() or mac_from_node()

        uuid_str = (ident.get("uuid") or "").strip()
        if not uuid_str or uuid_str.lower() == "auto":
            uuid_str = state.get("uuid") or ""
            if not uuid_str:
                uuid_str = str(_uuid.uuid4())
                state["uuid"] = uuid_str
        save_state(state)
        return cls(name, host, plat, mac, uuid_str)

    def signature_v1(self) -> str:
        return "%s %s %s %s %s" % (APP_NAME, self.name, self.host, self.mac, self.platform)

    def hello_v2(self, ip: str, port: int) -> str:
        return "%s %s %s %d %s %s" % (APP_NAME, self.uuid, ip, port, self.name, self.platform)


# ============================================================================
# 4. 好友
# ============================================================================


class Peer(object):
    """一个局域网内的传书好友。"""

    __slots__ = ("proto", "key", "name", "host", "platform", "ip", "port",
                 "last_seen", "mac", "uuid", "advertised_ip", "timeout",
                 "ips", "group")

    def __init__(self, proto, key, name="", host="", platform="", ip="", port=0,
                 mac="", uuid_str=""):
        self.proto = proto          # "v1" / "v2"
        self.key = key              # v1: MAC, v2: UUID
        self.name = name
        self.host = host
        self.platform = platform
        self.ip = ip
        self.port = port or (V1_TCP_PORT if proto == "v1" else V2_TCP_PORT)
        self.last_seen = time.time()
        self.mac = mac
        self.uuid = uuid_str
        self.advertised_ip = ip
        self.timeout = 60.0
        # 同一台机器可能有多块网卡（有线 / 无线 / 虚拟网卡 / VPN），
        # 广播会从不同网卡发出来，源 IP 各不相同。这里记住它出现过的
        # 全部地址（ip -> 最后出现时间），对外仍然只显示一个最可能
        # 连得通的那个，不会因为换个网卡就多出一个会话。
        self.ips = {ip: self.last_seen} if ip else {}
        # 会话归并键，由 assign_groups() 统一计算（None = 还没算过）
        self.group = None

    def touch(self):
        self.last_seen = time.time()

    def ip_list(self) -> list:
        """出现过的全部 IPv4 地址（最近的在前）。"""
        if isinstance(self.ips, dict):
            items = sorted(self.ips.items(), key=lambda kv: -kv[1])
            return [ip for ip, _ in items if ip]
        return [ip for ip in (self.ips or []) if ip]

    @property
    def online(self) -> bool:
        return (time.time() - self.last_seen) < self.timeout

    def age(self) -> float:
        return time.time() - self.last_seen

    def label(self) -> str:
        return self.name or (self.key[:8] if self.key else self.ip)

    def describe(self) -> str:
        return "%s@%s" % (self.label(), self.ip)

    def __repr__(self):
        return "<Peer %s %s %s:%s>" % (self.proto, self.label(), self.ip, self.port)


# ---------------------------------------------------------------------------
# 好友身份归并
#
# 同一个人可能被我们看成好几条记录，原因有：
#   * 同一台机器同时开着两代协议（v1 的 9695/9696 与 v2 的 39900/39901）；
#   * 同一台机器有多块网卡（有线 / 无线 / 虚拟网卡 / VPN），广播从不同
#     网卡发出来，源 IP 不一样，甚至两代协议各从一个网卡发。
# 这些记录在好友列表里会变成「多个会话 + 多个 IP」，但实际只是一个人，
# 而且通常只有一个地址能连得通。
#
# 这里用并查集把它们归并成一个人，依据从强到弱：
#   1. 同一代协议里 key 相同（v1 的 MAC / v2 的 UUID）—— 必然是同一台机器；
#   2. 出现过相同的 IP 地址 —— 同一个网络出口；
#   3. 两代协议昵称相同、平台不冲突，且这个昵称在两代里都唯一。
#
# 归并后的会话标识取「组里最早出现的那条记录」，所以后到的 v2 不会把
# 已经存在的 v1 会话拆开，聊天记录始终落在同一个会话里。
# ---------------------------------------------------------------------------

PROTO_RANK = {"v1": 1, "v2": 2}


def proto_rank(proto) -> int:
    """协议高低：v2 比 v1 新，数字越大越优先。"""
    return PROTO_RANK.get(proto or "", 0)


class PeerGroups(object):
    """把同一个人的多条记录（多协议 / 多网卡 / 多 IP）归并成一条。"""

    def __init__(self):
        self._parent = {}
        self._born = {}
        self._seq = 0

    @staticmethod
    def stable(peer) -> tuple:
        return (peer.proto or "", peer.key or "")

    # ---- 并查集 ----

    def _ensure(self, sid):
        if sid not in self._parent:
            self._parent[sid] = sid
            self._seq += 1
            self._born[sid] = self._seq
        return sid

    def find(self, sid):
        path = []
        while self._parent.get(sid, sid) != sid:
            path.append(sid)
            sid = self._parent[sid]
        for x in path:
            self._parent[x] = sid
        return sid

    def _union(self, a, b):
        ra, rb = self.find(a), self.find(b)
        if ra == rb:
            return ra
        # 谁先出现谁当根：会话身份因此不会因为新条目而改变
        if self._born.get(ra, 0) > self._born.get(rb, 0):
            ra, rb = rb, ra
        self._parent[rb] = ra
        return ra

    def group(self, sid) -> tuple:
        return ("person", self.find(sid))

    # ---- 归并 ----

    def assign(self, peers) -> None:
        """给一批 Peer 打上 .group（同一个人的记录 group 相同）。"""
        for p in peers:
            self._ensure(self.stable(p))

        # 1) 出现过相同 IP 的，归成一个人
        by_ip = {}
        for p in peers:
            sid = self.stable(p)
            for ip in p.ip_list():
                other = by_ip.setdefault(ip, sid)
                if other != sid:
                    self._union(other, sid)

        # 2) 两代协议昵称相同、平台不冲突：同一个人换了协议
        by_name = {}
        for p in peers:
            name = (p.name or "").strip().lower()
            if name:
                by_name.setdefault(name, []).append(p)
        for name, items in by_name.items():
            groups = []
            for p in items:
                sid = self.stable(p)
                if sid not in groups:
                    groups.append(sid)
            if len(groups) != 2:
                # 同名但多于两代/两台机器：不敢猜，宁可不合并
                continue
            first = next(p for p in items if self.stable(p) == groups[0])
            second = next(p for p in items if self.stable(p) == groups[1])
            if first.proto == second.proto:
                continue
            pa = (first.platform or "").strip().lower()
            pb = (second.platform or "").strip().lower()
            if pa and pb and pa != pb:
                continue
            self._union(groups[0], groups[1])

        for p in peers:
            p.group = self.group(self.stable(p))


def peer_identity(peer) -> tuple:
    """会话身份：同一个人的多协议 / 多网卡记录返回同一个值。"""
    group = getattr(peer, "group", None)
    if group:
        return group
    proto = getattr(peer, "proto", "") or ""
    key = getattr(peer, "key", "") or ""
    if key and proto:
        return ("person", proto, key)
    name = (getattr(peer, "name", "") or "").strip().lower()
    ip = (getattr(peer, "ip", "") or "").strip()
    if name and ip:
        return ("name_ip", name, ip)
    if ip:
        return ("ip", ip)
    if name:
        return ("name", name)
    return ("key", proto, key)


def prefer_peer_key(peer) -> tuple:
    """好友排序偏好：在线优先、高协议优先、新看到的优先。"""
    return (not peer.online, -proto_rank(peer.proto), -peer.last_seen)


def proto_label(node, peer) -> str:
    """协议列：同一个人两代协议都支持时显示成 "v2+v1"（按优先级排）。"""
    protos = []
    if node is not None:
        try:
            protos = [m.proto for m in node.group_members(peer)]
        except Exception:
            protos = []
    if not protos:
        protos = [peer.proto]
    out = []
    for x in protos:
        if x and x not in out:
            out.append(x)
    out.sort(key=lambda x: -proto_rank(x))
    return "+".join(out)


# ============================================================================
# 5. 控制台输出
# ============================================================================


class Console(object):
    """统一的中文输出与事件打印。"""

    COLORS = {
        "reset": "\033[0m",
        "dim": "\033[2m",
        "bold": "\033[1m",
        "red": "\033[31m",
        "green": "\033[32m",
        "yellow": "\033[33m",
        "blue": "\033[34m",
        "magenta": "\033[35m",
        "cyan": "\033[36m",
        "grey": "\033[90m",
    }

    def __init__(self, color=True, time_format="%H:%M:%S", sink=None):
        self.time_format = time_format
        self.color = bool(color) and self._isatty()
        self._lock = threading.Lock()
        self.quiet = False
        self.sink = sink   # TUI 模式下把所有输出转成事件
        self.recorder = None   # 聊天记录落库回调（可选）
        self.peer_map = None   # 事件里的好友 → 合并后的好友（两代协议归并用）

    def _to_sink(self, ev):
        if not self.sink:
            return False
        try:
            self.sink(ev)
        except Exception:
            pass
        return True

    @staticmethod
    def _isatty() -> bool:
        try:
            return sys.stdout.isatty()
        except Exception:
            return False

    def c(self, text, color):
        if not self.color or not color:
            return text
        return self.COLORS.get(color, "") + text + self.COLORS["reset"]

    def write(self, text):
        with self._lock:
            try:
                sys.stdout.write(text + "\n")
                sys.stdout.flush()
            except (OSError, ValueError):
                pass

    def info(self, text):
        if self._to_sink({"type": "log", "level": "info", "text": text}):
            return
        if not self.quiet:
            self.write(self.c("[i] ", "blue") + text)

    def ok(self, text):
        if self._to_sink({"type": "log", "level": "ok", "text": text}):
            return
        if not self.quiet:
            self.write(self.c("[+] ", "green") + text)

    def warn(self, text):
        if self._to_sink({"type": "warn", "text": text}):
            return
        self.write(self.c("[!] ", "yellow") + text)

    def error(self, text):
        if self._to_sink({"type": "error", "text": text}):
            return
        self.write(self.c("[x] ", "red") + text)

    def raw(self, text):
        if self._to_sink({"type": "log", "level": "info", "text": text}):
            return
        self.write(text)

    def event(self, ev: dict):
        """打印一个来自网络的事件（同时写入本地聊天记录）。"""
        mapper = self.peer_map
        if mapper is not None and ev.get("peer") is not None:
            try:
                merged = mapper(ev["peer"])
                if merged is not None and merged is not ev["peer"]:
                    ev = dict(ev)
                    ev["peer"] = merged
            except Exception as e:
                LOG.debug("合并好友失败: %s", e)
        if self.recorder is not None:
            try:
                self.recorder(ev)
            except Exception as e:
                LOG.debug("记录事件失败: %s", e)
        if self._to_sink(ev):
            return
        t = ev.get("type")
        ts = self.c(now_str(self.time_format), "grey")
        if t == "msg":
            peer = ev.get("peer")
            text = ev.get("text", "")
            head = "%s %s %s %s" % (ts, self.c("←", "green"),
                                    self.c(peer.label(), "cyan"),
                                    self.c("(%s)" % peer.ip, "grey"))
            self.write(head + ": " + text)
        elif t == "file_start":
            peer = ev.get("peer")
            self.write("%s %s %s 正在接收 %s %s" % (
                ts, self.c("↓↓", "green"), self.c(peer.label(), "cyan"),
                ev.get("name", ""), self.c("(%s)" % human_size(ev.get("size", 0)), "grey")))
        elif t == "file_end":
            peer = ev.get("peer")
            self.write("%s %s %s %s %s → %s" % (
                ts, self.c("✓", "green"), self.c(peer.label(), "cyan"),
                "已接收", ev.get("name", ""), ev.get("path", "")))
        elif t == "file_error":
            self.write("%s %s 接收 %s 失败: %s" % (
                ts, self.c("✗", "red"), ev.get("name", ""), ev.get("error", "")))
        elif t == "sent":
            peer = ev.get("peer")
            self.write("%s %s %s %s" % (ts, self.c("→", "yellow"),
                                        self.c(peer.label(), "cyan"), ev.get("text", "")))
        elif t == "sent_file":
            peer = ev.get("peer")
            self.write("%s %s %s %s %s" % (
                ts, self.c("↑", "yellow"), self.c(peer.label(), "cyan"),
                "已发送", ev.get("desc", "")))
        elif t == "peer_new":
            peer = ev.get("peer")
            self.write("%s %s %s %s" % (ts, self.c("●", "green"),
                                        self.c(peer.label(), "cyan"),
                                        "上线  %s:%d  [%s]" % (peer.ip, peer.port, peer.proto)))
        elif t == "peer_bye":
            peer = ev.get("peer")
            self.write("%s %s %s %s" % (ts, self.c("○", "grey"),
                                        self.c(peer.label(), "grey"), "下线"))
        elif t == "warn":
            self.warn(ev.get("text", ""))
        else:
            self.write(ts + " " + str(ev))


class HistoryDB(object):
    """本地聊天 / 文件记录（SQLite）。

    表结构：
        messages(id, proto, peer_key, peer_name, direction, kind,
                 content, file_name, file_path, file_size, ts)
        peers(proto, peer_key, name, host, platform, ip, port, last_ts)

    direction: in / out；kind: text / file / error
    """

    SCHEMA = """
    CREATE TABLE IF NOT EXISTS messages (
        id        INTEGER PRIMARY KEY AUTOINCREMENT,
        proto     TEXT NOT NULL,
        peer_key  TEXT NOT NULL,
        peer_name TEXT,
        direction TEXT NOT NULL,
        kind      TEXT NOT NULL,
        content   TEXT,
        file_name TEXT,
        file_path TEXT,
        file_size INTEGER DEFAULT 0,
        ts        REAL NOT NULL
    );
    CREATE INDEX IF NOT EXISTS idx_msg_peer ON messages(proto, peer_key, id);
    CREATE TABLE IF NOT EXISTS peers (
        proto     TEXT NOT NULL,
        peer_key  TEXT NOT NULL,
        name      TEXT,
        host      TEXT,
        platform  TEXT,
        ip        TEXT,
        port      INTEGER,
        last_ts   REAL,
        PRIMARY KEY (proto, peer_key)
    );
    """

    def __init__(self, path, max_rows=50000):
        self.path = os.path.abspath(path)
        self.max_rows = max(0, int(max_rows or 0))
        self._lock = threading.RLock()
        self._since_prune = 0
        ensure_dir(os.path.dirname(self.path))
        self.conn = sqlite3.connect(self.path, check_same_thread=False, timeout=5)
        self.conn.row_factory = sqlite3.Row
        with self._lock:
            self.conn.executescript(self.SCHEMA)
            self.conn.commit()
        self.prune()

    # ---------------- 写入 ----------------

    def add(self, peer, direction, kind, content=None, file_name=None,
            file_path=None, file_size=0):
        if peer is None:
            return
        try:
            key = peer.key or ("ip:" + peer.ip)
            ts = time.time()
            with self._lock:
                self.conn.execute(
                    "INSERT INTO messages(proto, peer_key, peer_name, direction, kind,"
                    " content, file_name, file_path, file_size, ts)"
                    " VALUES(?,?,?,?,?,?,?,?,?,?)",
                    (peer.proto, key, peer.label(), direction, kind,
                     content, file_name, file_path, int(file_size or 0), ts))
                self.conn.execute(
                    "INSERT OR REPLACE INTO peers(proto, peer_key, name, host, platform,"
                    " ip, port, last_ts) VALUES(?,?,?,?,?,?,?,?)",
                    (peer.proto, key, peer.label(), peer.host or "", peer.platform or "",
                     peer.ip or "", int(peer.port or 0), ts))
                self.conn.commit()
                self._since_prune += 1
                if self._since_prune >= 200:
                    self._prune_locked()
        except sqlite3.Error as e:
            LOG.warning("写聊天记录失败: %s", e)

    def record_event(self, ev):
        """把 Console.event 的事件落库（由 Node 挂到 Console.recorder 上）。"""
        t = ev.get("type")
        peer = ev.get("peer")
        if peer is None:
            return
        if t == "msg":
            self.add(peer, "in", "text", content=ev.get("text", ""))
        elif t == "sent":
            self.add(peer, "out", "text", content=ev.get("text", ""))
        elif t == "file_end":
            self.add(peer, "in", "file",
                     file_name=ev.get("name", ""), file_path=ev.get("path", ""),
                     file_size=ev.get("size", 0))
        elif t == "sent_file":
            self.add(peer, "out", "file",
                     file_name=ev.get("name") or ev.get("desc", ""),
                     file_path=ev.get("path", ""),
                     file_size=ev.get("size", 0))
        elif t == "file_error":
            self.add(peer, "in", "error", content=ev.get("error", ""))

    def _prune_locked(self):
        self._since_prune = 0
        if not self.max_rows:
            return
        try:
            self.conn.execute(
                "DELETE FROM messages WHERE id <= ("
                " SELECT id FROM messages ORDER BY id DESC LIMIT 1 OFFSET ?)",
                (self.max_rows,))
            self.conn.commit()
        except sqlite3.Error as e:
            LOG.warning("清理聊天记录失败: %s", e)

    def prune(self):
        with self._lock:
            self._prune_locked()

    # ---------------- 读取 ----------------

    def latest_id(self) -> int:
        with self._lock:
            row = self.conn.execute("SELECT COALESCE(MAX(id), 0) AS m FROM messages").fetchone()
        return int(row["m"] or 0)

    def recent(self, proto, key, limit=200, max_id=None):
        sql = ("SELECT * FROM (SELECT * FROM messages WHERE proto=? AND peer_key=?"
               + (" AND id<=?" if max_id else "")
               + " ORDER BY id DESC LIMIT ?) ORDER BY id ASC")
        args = [proto, key]
        if max_id:
            args.append(int(max_id))
        args.append(int(limit))
        with self._lock:
            rows = self.conn.execute(sql, args).fetchall()
        return [dict(r) for r in rows]

    def peers(self):
        with self._lock:
            rows = self.conn.execute(
                "SELECT * FROM peers ORDER BY last_ts DESC").fetchall()
        return [dict(r) for r in rows]

    def recent_multi(self, keys, limit=200, max_id=None):
        """按多个 (proto, peer_key) 一起取最近记录。

        同一个人可能先走 v1、后来走 v2，聊天记录因此分散在两套 key 下，
        合并显示时要一起读出来。
        """
        keys = [k for k in keys if k and k[0] and k[1]]
        if not keys:
            return []
        cond = " OR ".join(["(proto=? AND peer_key=?)"] * len(keys))
        sql = ("SELECT * FROM (SELECT * FROM messages WHERE (" + cond + ")"
               + (" AND id<=?" if max_id else "")
               + " ORDER BY id DESC LIMIT ?) ORDER BY id ASC")
        args = []
        for proto, key in keys:
            args.extend([proto, key])
        if max_id:
            args.append(int(max_id))
        args.append(int(limit))
        with self._lock:
            rows = self.conn.execute(sql, args).fetchall()
        return [dict(r) for r in rows]

    def recent_all(self, limit=50, needle=""):
        sql = "SELECT * FROM messages"
        args = []
        if needle:
            sql += (" WHERE peer_name LIKE ? OR peer_key LIKE ?"
                    " OR content LIKE ? OR file_name LIKE ?")
            like = "%" + needle + "%"
            args = [like, like, like, like]
        sql += " ORDER BY id DESC LIMIT ?"
        args.append(int(limit))
        with self._lock:
            rows = self.conn.execute(sql, args).fetchall()
        return [dict(r) for r in rows]

    def count(self) -> int:
        with self._lock:
            row = self.conn.execute("SELECT COUNT(*) AS c FROM messages").fetchone()
        return int(row["c"] or 0)

    def close(self):
        with self._lock:
            try:
                self.conn.close()
            except sqlite3.Error:
                pass


def setup_logging(level: str = "warning", logfile: str = "",
                  max_mb: float = 2, backup_count: int = 3):
    """初始化日志。

    logfile 非空时写入文件，并按大小轮转（chuanshu.log / .1 / .2 …），
    避免长时间运行把磁盘写满；max_mb <= 0 表示不轮转。
    """
    lvl = getattr(logging, (level or "warning").upper(), logging.WARNING)
    root = logging.getLogger()
    for h in list(root.handlers):
        try:
            h.close()
        except Exception:
            pass
        root.removeHandler(h)
    fmt = logging.Formatter("%(asctime)s %(levelname)s %(message)s", "%H:%M:%S")
    if logfile:
        ensure_dir(os.path.dirname(os.path.abspath(logfile)))
        if max_mb and max_mb > 0:
            handler = logging.handlers.RotatingFileHandler(
                logfile, maxBytes=int(max_mb * 1024 * 1024),
                backupCount=max(1, int(backup_count)), encoding="utf-8")
        else:
            handler = logging.FileHandler(logfile, encoding="utf-8")
    else:
        handler = logging.StreamHandler(sys.stderr)
    handler.setFormatter(fmt)
    root.addHandler(handler)
    root.setLevel(lvl)


# ============================================================================
# 6. 协议 v1 —— 传书 1.1.x
# ============================================================================


class ProtErr(Exception):
    """协议错误 / 连接异常。"""


def v1_hex9(n: int) -> bytes:
    return ("%09x" % int(n)).encode("ascii")


def v1_text_frame(text: bytes) -> bytes:
    return V1_TEXT + v1_hex9(len(text)) + text + V1_END


def v1_file_header(total: int, size: int, name: bytes) -> bytes:
    return (V1_FILE + v1_hex9(total) + v1_hex9(size) +
            v1_hex9(len(name)) + name)


def v1_dir_header(name: bytes) -> bytes:
    return V1_DIR + v1_hex9(len(name)) + name


def v1_build_items(paths):
    """把文件/目录列表展开为 v1 传输项。

    返回 (items, total_size)，item 为：
        ("dir", 相对目录名)
        ("file", 相对文件名, 绝对路径, 大小)
    相对路径均相对于「选中项的父目录」，与传书一致。
    """
    items = []
    total = 0
    for p in paths:
        p = os.path.abspath(os.path.expanduser(p))
        if os.path.isdir(p):
            p = p.rstrip("/\\") or p
            base = os.path.dirname(p)
            for dirpath, dirnames, filenames in os.walk(p, followlinks=False):
                dirnames.sort()
                rel = os.path.relpath(dirpath, base).replace(os.sep, "/")
                items.append(("dir", rel))
                for fn in sorted(filenames):
                    full = os.path.join(dirpath, fn)
                    if os.path.islink(full):
                        LOG.info("跳过符号链接: %s", full)
                        continue
                    try:
                        size = os.path.getsize(full)
                    except OSError as e:
                        LOG.warning("无法读取 %s: %s", full, e)
                        continue
                    relf = os.path.relpath(full, base).replace(os.sep, "/")
                    items.append(("file", relf, full, size))
                    total += size
        elif os.path.isfile(p):
            if os.path.islink(p):
                LOG.info("跳过符号链接: %s", p)
                continue
            items.append(("file", os.path.basename(p), p, os.path.getsize(p)))
            total += os.path.getsize(p)
        else:
            raise ProtErr("路径不存在: %s" % p)
    return items, total


class V1Session(object):
    """传书 1.1.x 的一条 TCP 连接。

    收发共用一条连接；一个连接可以反复发送消息和文件，直到对端或本端关闭。
    """

    proto = "v1"

    def __init__(self, node, reader, writer, peer=None, initiator=False):
        self.node = node
        self.reader = reader
        self.writer = writer
        self.peer = peer
        self.initiator = initiator
        self.ip = writer.get_extra_info("peername")[0] if writer.get_extra_info("peername") else ""
        self.closed = False
        self.send_lock = asyncio.Lock()
        self._ack_event = asyncio.Event()
        self._ack_kind = None
        self._rx_root = ""          # 对方发来的根目录名
        self._rx_root_actual = ""   # 本机实际创建的根目录名
        self._rx_files = []         # 本次已接收文件
        self._rx_active = False
        self.handshaken = False
        self.ready_ok = False
        self.ready_event = asyncio.Event()
        self._pushback = b""

    # ---------------- 基础 ----------------

    async def _read_exact(self, n: int) -> bytes:
        """优先从握手残留的缓冲里取，再读 socket（防止吞掉第一帧）。"""
        if self._pushback:
            take = self._pushback[:n]
            self._pushback = self._pushback[len(take):]
            if len(take) == n:
                return take
            rest = await self.reader.readexactly(n - len(take))
            return take + rest
        return await self.reader.readexactly(n)

    async def _read9(self) -> int:
        raw = await self._read_exact(9)
        try:
            return int(raw.decode("ascii", "replace").strip() or "0", 16)
        except ValueError:
            raise ProtErr("长度字段非法: %r" % raw)

    async def _write(self, data: bytes):
        if self.closed:
            raise ProtErr("连接已关闭")
        self.writer.write(data)
        await self.writer.drain()

    def close(self):
        if self.closed:
            return
        self.closed = True
        try:
            self.writer.close()
        except Exception:
            pass
        self.node._session_closed(self)

    # ---------------- 握手 ----------------

    def _split_signature(self, buf: bytes):
        """切出 5 段签名，返回 (签名, 剩余字节)。

        平台的最后一个字段没有分隔符，如果对方把签名和第一帧写进了同一个
        TCP 段，必须按平台名的边界切开，否则会把第一帧吃进签名里。
        """
        parts = buf.split(b" ", 4)
        if len(parts) < 5:
            return None, b""
        head_len = len(buf) - len(parts[4])
        rest = parts[4]
        for plat in KNOWN_PLATFORMS:
            pb = plat.encode("ascii")
            if rest == pb:
                return buf, b""
            if rest.startswith(pb):
                cut = head_len + len(pb)
                return buf[:cut], buf[cut:]
        # 未知平台名：以第一个非可打印 ASCII 字节为界
        for i, ch in enumerate(rest):
            if ch < 0x20 or ch > 0x7E:
                cut = head_len + i
                return buf[:cut], buf[cut:]
        return buf, b""

    def _signature_complete(self, buf: bytes) -> bool:
        sig, leftover = self._split_signature(buf)
        if sig is None:
            return False
        if leftover:
            return True
        parts = sig.split(b" ")
        if len(parts) < 5:
            return False
        last = parts[4].decode("utf-8", "replace")
        if last in KNOWN_PLATFORMS:
            return True
        if any(p.startswith(last) for p in KNOWN_PLATFORMS):
            return False   # 平台名还没收全
        return True

    async def _read_signature(self) -> str:
        buf = b""
        while True:
            try:
                chunk = await asyncio.wait_for(self.reader.read(2048), 0.5)
            except asyncio.TimeoutError:
                if buf:
                    break
                raise ProtErr("等待对方身份签名超时")
            if not chunk:
                if buf:
                    break
                raise ProtErr("连接被对方关闭")
            buf += chunk
            if self._signature_complete(buf):
                break
        sig, leftover = self._split_signature(buf)
        if sig is None:
            sig, leftover = buf, b""
        if leftover:
            self._pushback += leftover
            LOG.debug("v1 握手后紧跟 %d 字节数据，已留待帧解析", len(leftover))
        text = decode_utf8(sig).strip()
        LOG.debug("v1 收到签名: %s", text)
        return text

    def _peer_from_signature(self, sig: str) -> Peer:
        parts = sig.split(" ")
        if len(parts) < 5 or parts[0] != APP_NAME:
            raise ProtErr("对方身份签名格式不正确: %r" % sig[:80])
        peer = self.node._register_v1_peer(parts[1], parts[2], parts[3], parts[4], self.ip)
        self.peer = peer
        return peer

    async def handshake_out(self):
        my_sig = self.node.identity.signature_v1().encode("utf-8")
        # 握手包必须一次性写入，传书用 readAll() 读取签名
        await self._write(V1_WHOAMI + my_sig)
        t = await asyncio.wait_for(self._read_exact(4), self.node.cfg_connect_timeout)
        if t != V1_READY:
            raise ProtErr("对方未按传书协议应答 (收到 %r)" % t)
        sig = await self._read_signature()
        self._peer_from_signature(sig)
        self.handshaken = True

    async def handshake_in(self):
        t = await asyncio.wait_for(self._read_exact(4), self.node.cfg_connect_timeout)
        if t != V1_WHOAMI:
            raise ProtErr("非传书 v1 握手包 (收到 %r)" % t)
        sig = await self._read_signature()
        self._peer_from_signature(sig)
        await self._write(V1_READY + self.node.identity.signature_v1().encode("utf-8"))
        self.handshaken = True

    async def run(self):
        try:
            if not self.handshaken:
                if self.initiator:
                    await self.handshake_out()
                else:
                    await self.handshake_in()
            self.node._session_ready(self)
            self.ready_ok = True
            self.ready_event.set()
            await self._loop()
        except asyncio.CancelledError:
            raise
        except (ProtErr, asyncio.IncompleteReadError, ConnectionError, asyncio.TimeoutError) as e:
            LOG.debug("v1 会话结束: %s", e)
        except Exception as e:
            LOG.warning("v1 会话异常: %s", e)
            LOG.debug("%s", traceback.format_exc())
        finally:
            if not self.ready_event.is_set():
                self.ready_event.set()
            self.close()

    # ---------------- 接收 ----------------

    async def _loop(self):
        while True:
            t = await self._read_exact(4)
            if t == V1_TEXT:
                await self._recv_text()
            elif t == V1_FILE:
                await self._recv_file()
            elif t == V1_DIR:
                await self._recv_dir()
            elif t == V1_END:
                self._finish_rx()
            elif t == V1_END_ONEFILE:
                self._ack_kind = "file"
                self._ack_event.set()
            elif t == V1_END_ONEDIR:
                self._ack_kind = "dir"
                self._ack_event.set()
            elif t == V1_CANCEL:
                LOG.info("对方取消传输")
                self._abort_rx("对方取消")
            elif t in (V1_READY, V1_WHOAMI):
                await self._read_signature()
            else:
                raise ProtErr("未知的 v1 消息类型: %r" % t)

    async def _recv_text(self):
        n = await self._read9()
        body = await self._read_exact(n) if n else b""
        text = decode_utf8(body)
        LOG.debug("v1 收到文本 %d 字节: %r", n, text[:120])
        self.node._on_text(self.peer, text)

    async def _recv_file(self):
        total = await self._read9()
        size = await self._read9()
        nlen = await self._read9()
        name = decode_utf8(await self._read_exact(nlen))
        path = self.node.alloc_receive_path(self._map_name(name), self.peer)
        if not path:
            # 路径非法时仍然把数据读掉，保持流同步
            remaining = size
            while remaining > 0:
                chunk = await self._read_exact(min(remaining, DEFAULT_CHUNK))
                remaining -= len(chunk)
            await self._write(V1_END_ONEFILE)
            self.node.console.warn("收到非法文件路径，已丢弃: %r" % name)
            return

        self._rx_active = True
        self.node.console.event({"type": "file_start", "peer": self.peer,
                                 "name": os.path.basename(path), "size": size})
        max_bytes = self.node.max_file_bytes
        if max_bytes and size > max_bytes:
            remaining = size
            while remaining > 0:
                chunk = await self._read_exact(min(remaining, DEFAULT_CHUNK))
                remaining -= len(chunk)
            await self._write(V1_END_ONEFILE)
            self.node.console.error("文件超过大小限制，已丢弃: %s (%s)" % (name, human_size(size)))
            return

        try:
            with open(path, "wb") as f:
                remaining = size
                while remaining > 0:
                    chunk = await self._read_exact(min(remaining, DEFAULT_CHUNK))
                    f.write(chunk)
                    remaining -= len(chunk)
        except OSError as e:
            self.node.console.event({"type": "file_error", "name": name, "error": str(e)})
            await self._write(V1_END_ONEFILE)
            return

        self._rx_files.append(path)
        self.node.console.event({"type": "file_end", "peer": self.peer,
                                 "name": os.path.basename(path), "path": path,
                                 "size": size})
        LOG.info("v1 收到文件 %s（%d 字节）-> %s", os.path.basename(path), size, path)
        LOG.debug("v1 文件接收完成 total=%d name=%s", total, path)
        await self._write(V1_END_ONEFILE)

    def _map_name(self, name: str) -> str:
        """把根目录改成实际创建的目录名（重名时会被改名）。"""
        if self._rx_root and self._rx_root_actual and name.startswith(self._rx_root + "/"):
            return self._rx_root_actual + name[len(self._rx_root):]
        return name

    async def _recv_dir(self):
        nlen = await self._read9()
        name = decode_utf8(await self._read_exact(nlen))
        if "/" not in name:
            target = safe_join(self.node.receive_dir, name)
            if not target:
                await self._write(V1_END_ONEDIR)
                return
            if not self.node.cfg_receive_overwrite:
                target = unique_path(target)
            ensure_dir(target)
            self._rx_root = name
            self._rx_root_actual = os.path.relpath(target, self.node.receive_dir).replace(os.sep, "/")
            self._rx_files = []
            LOG.debug("v1 创建根目录 %s -> %s", name, target)
        else:
            target = safe_join(self.node.receive_dir, self._map_name(name))
            if target:
                ensure_dir(target)
        await self._write(V1_END_ONEDIR)

    def _finish_rx(self):
        if self._rx_root:
            target = os.path.join(self.node.receive_dir,
                                  self._rx_root_actual or self._rx_root)
            self.node.console.event({"type": "file_end", "peer": self.peer,
                                     "name": self._rx_root_actual or self._rx_root,
                                     "path": target, "size": 0})
            LOG.info("v1 收到目录 %s -> %s", self._rx_root_actual or self._rx_root, target)
        self._rx_root = ""
        self._rx_root_actual = ""
        self._rx_files = []
        self._rx_active = False

    def _abort_rx(self, reason: str):
        self._rx_root = ""
        self._rx_root_actual = ""
        self._rx_files = []
        self._rx_active = False

    # ---------------- 发送 ----------------

    async def send_text(self, text: str):
        data = text.encode("utf-8")
        if len(data) > 0xFFFFFFFFF:
            raise ProtErr("文本太长")
        frame = v1_text_frame(data)
        LOG.debug("v1 发送文本 %d 字节 %r，帧(hex)=%s", len(data), text[:120], frame[:80].hex())
        async with self.send_lock:
            await self._write(frame)

    async def send_paths(self, paths):
        items, total = v1_build_items(paths)
        if not items:
            raise ProtErr("没有可发送的文件")
        async with self.send_lock:
            for it in items:
                if it[0] == "dir":
                    self._ack_event.clear()
                    self._ack_kind = None
                    name = it[1].encode("utf-8")
                    await self._write(v1_dir_header(name))
                    await self._wait_ack("dir")
                    if "/" not in it[1]:
                        self.node.console.event({"type": "sent_file", "peer": self.peer,
                                                 "name": it[1], "size": 0, "path": ""})
                else:
                    _, rel, full, size = it
                    self._ack_event.clear()
                    self._ack_kind = None
                    await self._write(v1_file_header(total, size, rel.encode("utf-8")))
                    try:
                        with open(full, "rb") as f:
                            sent = 0
                            while sent < size:
                                chunk = f.read(min(DEFAULT_CHUNK, size - sent))
                                if not chunk:
                                    break
                                self.writer.write(chunk)
                                sent += len(chunk)
                                await self.writer.drain()
                    except OSError as e:
                        raise ProtErr("读取文件失败 %s: %s" % (full, e))
                    await self._wait_ack("file")
                    self.node.console.event({"type": "sent_file", "peer": self.peer,
                                             "name": rel, "size": size, "path": full})
            await self._write(V1_END)

    async def send_paths_or_files(self, paths):
        return await self.send_paths(paths)

    async def _wait_ack(self, kind: str):
        try:
            await asyncio.wait_for(self._ack_event.wait(), self.node.cfg_ack_timeout)
        except asyncio.TimeoutError:
            raise ProtErr("等待对方确认超时（%s）" % kind)
        if self._ack_kind != kind:
            raise ProtErr("确认类型不匹配: 期望 %s 实际 %s" % (kind, self._ack_kind))
        self._ack_event.clear()

    async def send_cancel(self):
        try:
            await self._write(V1_CANCEL)
        except Exception:
            pass


# ============================================================================
# 7. 协议 v2 —— 传书 1.3.x
# ============================================================================


def v2_pack(headers: dict, body: bytes = b"") -> bytes:
    """按传书 1.3.x 的格式打包：头部 + 空行 + 正文 + 0 填充到 102400 字节。"""
    lines = []
    for k in sorted(headers.keys()):
        key = k if isinstance(k, bytes) else str(k).encode("utf-8")
        val = headers[k]
        if isinstance(val, str):
            val = val.encode("utf-8")
        elif isinstance(val, int):
            val = str(val).encode("ascii")
        lines.append(key + b":" + val + b"\r\n")
    head = b"".join(lines) + b"\r\n"
    pkt = head + (body or b"")
    if len(pkt) > V2_PACKET_SIZE:
        raise ProtErr("v2 数据包超过 %d 字节: %d" % (V2_PACKET_SIZE, len(pkt)))
    return pkt + b"\x00" * (V2_PACKET_SIZE - len(pkt))


def v2_parse(pkt: bytes):
    """解析一个 v2 数据包，返回 (headers: dict, body: bytes)；失败返回 (None, b"")。"""
    idx = pkt.find(b"\r\n\r\n", 0, 4096)
    if idx < 0:
        return None, b""
    headers = {}
    for line in pkt[:idx].split(b"\r\n"):
        if not line:
            continue
        key, sep, val = line.partition(b":")
        if sep:
            headers[key.strip()] = val
    try:
        size = int(headers.get(b"body_size", b"0") or b"0")
    except ValueError:
        size = 0
    if size < 0 or size > V2_PACKET_SIZE:
        return None, b""
    return headers, pkt[idx + 4: idx + 4 + size]


def v2_encode_text(text: str) -> bytes:
    """传书 v2 的文本正文是 Base64（QString → toLocal8Bit → toBase64）。"""
    return base64.b64encode(text.encode("utf-8"))


def v2_decode_text(body: bytes) -> str:
    """解码传书 v2 的正文。

    正常情况是 Base64(UTF-8)；如果对方发的是原始 UTF-8（老版本/其它工具），
    解码结果不是合法 UTF-8 时按原文处理，两种都能兼容。
    """
    if not body:
        return ""
    cleaned = re.sub(rb"[^A-Za-z0-9+/=]", b"", body.strip())
    if cleaned:
        cleaned += b"=" * ((-len(cleaned)) % 4)   # Qt 的 fromBase64 会自动补 padding
        try:
            raw = base64.b64decode(cleaned, validate=False)
        except Exception:
            raw = b""
        if raw:
            try:
                return raw.decode("utf-8")
            except UnicodeDecodeError:
                pass
    return decode_utf8(body)


class V2Session(object):
    """传书 1.3.x 的一条 TCP 连接：固定 100KB 包，无握手、无 ACK。"""

    proto = "v2"

    def __init__(self, node, reader, writer, peer=None, initiator=False):
        self.node = node
        self.reader = reader
        self.writer = writer
        self.peer = peer
        self.initiator = initiator
        peername = writer.get_extra_info("peername")
        self.ip = peername[0] if peername else ""
        self.closed = False
        self.send_lock = asyncio.Lock()
        self._rx = None          # 当前接收中的文件
        self._rx_buffer = b""
        self.transfer_lock = asyncio.Lock()

    # ---------------- 基础 ----------------

    def close(self):
        if self.closed:
            return
        self.closed = True
        try:
            self.writer.close()
        except Exception:
            pass
        self.node._session_closed(self)

    async def run(self):
        try:
            if self.initiator:
                self.node._session_ready(self)
            await self._loop()
        except asyncio.CancelledError:
            raise
        except (asyncio.IncompleteReadError, ConnectionError, asyncio.TimeoutError) as e:
            LOG.debug("v2 会话结束: %s", e)
        except Exception as e:
            LOG.warning("v2 会话异常: %s", e)
            LOG.debug("%s", traceback.format_exc())
        finally:
            self._abort_rx()
            self.close()

    async def _loop(self):
        while True:
            pkt = await self.reader.readexactly(V2_PACKET_SIZE)
            headers, body = v2_parse(pkt)
            if headers is None:
                LOG.warning("v2 数据包解析失败，丢弃")
                continue
            self._handle(headers, body)

    def _handle(self, headers, body):
        uuid_b = headers.get(b"uuid", b"")
        uuid_str = decode_utf8(uuid_b)
        if self.peer is None:
            self.peer = self.node._register_v2_peer(uuid_str, self.ip)
            LOG.debug("v2 首包 uuid=%s ip=%s", uuid_str, self.ip)
        elif uuid_str and self.peer.key and uuid_str != self.peer.key:
            # 同一个连接出现不同 uuid，忽略并记录
            LOG.debug("v2 uuid 不一致: %s != %s", uuid_str, self.peer.key)

        try:
            mtype = int(headers.get(b"type", b"0") or b"0")
        except ValueError:
            mtype = 0

        if mtype == V2_MSG_TEXT:
            text = v2_decode_text(body) if self.node.cfg_v2_text_base64 else decode_utf8(body)
            LOG.debug("v2 收到文本 正文 %d 字节 -> %r", len(body), text[:120])
            self.node._on_text(self.peer, text)
            return

        stat = headers.get(b"file_stat", b"")
        if stat == b"info":
            self._rx_info(headers)
        elif stat == b"data":
            self._rx_data(headers, body)
        elif stat == b"end":
            self._rx_end(headers)
        else:
            LOG.debug("v2 忽略数据包 file_stat=%r", stat)

    # ---------------- 接收文件 ----------------

    def _rx_info(self, headers):
        self._abort_rx()
        name = decode_utf8(headers.get(b"file_name", b"") or b"")
        ftype = headers.get(b"file_type", b"file")
        try:
            total = int(headers.get(b"file_total_size", b"0") or b"0")
        except ValueError:
            total = 0
        max_bytes = self.node.max_file_bytes
        if max_bytes and total > max_bytes:
            self.node.console.error("文件超过大小限制，已拒绝: %s (%s)" % (name, human_size(total)))
            self._rx = {"skip": True, "name": name}
            return
        base = os.path.basename(name.replace("\\", "/"))
        final = safe_join(self.node.receive_dir, base)
        if not final:
            self._rx = {"skip": True, "name": name}
            return
        tmp_fd, tmp_path = tempfile.mkstemp(prefix=".cs_", suffix=".part", dir=self.node.receive_dir)
        os.close(tmp_fd)
        self._rx = {
            "skip": False,
            "name": base,
            "final": final,
            "tmp": tmp_path,
            "type": "dir" if ftype == b"dir" else "file",
            "total": total,
            "written": 0,
            "fh": open(tmp_path, "wb"),
        }
        self.node.console.event({"type": "file_start", "peer": self.peer,
                                 "name": base, "size": total})

    def _rx_data(self, headers, body):
        rx = self._rx
        if not rx or rx.get("skip"):
            return
        fh = rx.get("fh")
        if not fh:
            return
        try:
            fh.write(body)
        except OSError as e:
            self.node.console.event({"type": "file_error", "name": rx.get("name", ""), "error": str(e)})
            self._abort_rx()
            return
        rx["written"] = rx.get("written", 0) + len(body)

    def _rx_end(self, headers):
        rx = self._rx
        if not rx:
            return
        self._rx = None
        if rx.get("skip"):
            return
        fh = rx.get("fh")
        try:
            if fh:
                fh.close()
        except OSError:
            pass
        tmp = rx.get("tmp")
        name = rx.get("name", "")
        if rx.get("type") == "dir":
            try:
                self._finalize_dir(tmp, name)
            except Exception as e:
                LOG.warning("解压目录失败 %s: %s", name, e)
                self.node.console.event({"type": "file_error", "name": name, "error": str(e)})
                try:
                    os.remove(tmp)
                except OSError:
                    pass
            return
        final = rx.get("final") or os.path.join(self.node.receive_dir, name)
        if os.path.exists(final) and not self.node.cfg_receive_overwrite:
            final = unique_path(final)
        try:
            os.replace(tmp, final)
        except OSError as e:
            self.node.console.event({"type": "file_error", "name": name, "error": str(e)})
            return
        self.node.console.event({"type": "file_end", "peer": self.peer,
                                 "name": os.path.basename(final), "path": final,
                                 "size": rx.get("written", 0)})
        LOG.info("v2 收到文件 %s（%d 字节）-> %s", os.path.basename(final),
                 rx.get("written", 0), final)

    def _finalize_dir(self, tar_path: str, name: str):
        recv = self.node.receive_dir
        tmpdir = tempfile.mkdtemp(prefix=".cs_dir_", dir=recv)
        try:
            safe_extract_tar(tar_path, tmpdir)
            moved = []
            for entry in os.listdir(tmpdir):
                src = os.path.join(tmpdir, entry)
                dst = os.path.join(recv, entry)
                if os.path.exists(dst) and not self.node.cfg_receive_overwrite:
                    dst = unique_path(dst)
                shutil.move(src, dst)
                moved.append(dst)
        finally:
            shutil.rmtree(tmpdir, ignore_errors=True)
            try:
                os.remove(tar_path)
            except OSError:
                pass
        for p in moved:
            self.node.console.event({"type": "file_end", "peer": self.peer,
                                     "name": os.path.basename(p), "path": p, "size": 0})
            LOG.info("v2 收到目录 %s -> %s", os.path.basename(p), p)

    def _abort_rx(self):
        rx = self._rx
        self._rx = None
        if not rx or rx.get("skip"):
            return
        try:
            if rx.get("fh"):
                rx["fh"].close()
        except OSError:
            pass
        try:
            if rx.get("tmp"):
                os.remove(rx["tmp"])
        except OSError:
            pass

    # ---------------- 发送 ----------------

    async def _send_packet(self, headers: dict, body: bytes = b""):
        if self.closed:
            raise ProtErr("连接已关闭")
        self.writer.write(v2_pack(headers, body))
        await self.writer.drain()

    def _headers(self, mtype: int, **kw) -> dict:
        h = {
            b"uuid": self.node.identity.uuid.encode("utf-8"),
            b"type": str(mtype).encode("ascii"),
            b"body_size": b"0",
        }
        for k, v in kw.items():
            h[k.encode("ascii")] = v
        return h

    async def send_text(self, text: str):
        raw = text.encode("utf-8")
        body = v2_encode_text(text) if self.node.cfg_v2_text_base64 else raw
        if len(body) > V2_MAX_BODY:
            raise ProtErr("文本太长（v2 单包正文上限 %d 字节，Base64 后约 %d 个字符）"
                          % (V2_MAX_BODY, V2_MAX_BODY * 3 // 4))
        LOG.debug("v2 发送文本 %d 字节（正文 %d 字节）%r", len(raw), len(body), text[:120])
        async with self.send_lock:
            h = self._headers(V2_MSG_TEXT)
            h[b"body_size"] = str(len(body)).encode("ascii")
            await self._send_packet(h, body)
            await self._pace()

    async def _pace(self):
        delay = self.node.cfg_packet_delay
        if delay > 0:
            await asyncio.sleep(delay)

    async def send_paths_or_files(self, paths):
        async with self.transfer_lock:
            for p in paths:
                p = os.path.abspath(os.path.expanduser(p))
                if os.path.isdir(p):
                    await self.send_dir(p)
                elif os.path.isfile(p):
                    await self.send_file(p)
                else:
                    raise ProtErr("路径不存在: %s" % p)

    async def send_file(self, path: str, arcname: str = ""):
        path = os.path.abspath(os.path.expanduser(path))
        if not os.path.isfile(path):
            raise ProtErr("文件不存在: %s" % path)
        size = os.path.getsize(path)
        name = arcname or os.path.basename(path)
        await self._send_stream(path, name, size, V2_MSG_FILE, "file")
        self.node.console.event({"type": "sent_file", "peer": self.peer,
                                 "desc": "%s (%s)" % (name, human_size(size)),
                                 "name": name, "size": size, "path": path})

    async def send_dir(self, path: str):
        path = os.path.abspath(os.path.expanduser(path)).rstrip("/\\")
        if not os.path.isdir(path):
            raise ProtErr("目录不存在: %s" % path)
        base = os.path.basename(path) or "dir"
        tmpdir = tempfile.mkdtemp(prefix="cs_tar_")
        tar_path = os.path.join(tmpdir, base + ".tar.gz")
        try:
            def _filter(ti):
                if ti.issym() or ti.islnk() or ti.isdev():
                    return None
                return ti
            with tarfile.open(tar_path, "w:gz") as tar:
                tar.add(path, arcname=base, filter=_filter)
            size = os.path.getsize(tar_path)
            await self._send_stream(tar_path, base + ".tar.gz", size, V2_MSG_DIR, "dir")
            self.node.console.event({"type": "sent_file", "peer": self.peer,
                                     "desc": "目录 %s (%s)" % (base, human_size(size)),
                                     "name": base, "size": size, "path": path})
        finally:
            shutil.rmtree(tmpdir, ignore_errors=True)

    async def _send_stream(self, path: str, name: str, size: int,
                           mtype: int, ftype: str):
        total = 0
        async with self.send_lock:
            h = self._headers(mtype)
            h[b"file_stat"] = b"info"
            h[b"file_type"] = ftype.encode("ascii")
            h[b"file_name"] = name.encode("utf-8")
            h[b"file_total_size"] = str(size).encode("ascii")
            await self._send_packet(h)
            await self._pace()

            with open(path, "rb") as f:
                while True:
                    chunk = f.read(V2_MAX_BODY)
                    if not chunk:
                        break
                    total += len(chunk)
                    h = self._headers(mtype)
                    h[b"file_stat"] = b"data"
                    h[b"body_size"] = str(len(chunk)).encode("ascii")
                    await self._send_packet(h, chunk)
                    await self._pace()

            h = self._headers(mtype)
            h[b"file_stat"] = b"end"
            await self._send_packet(h)
            await self._pace()

            if self.node.cfg_tail_flush:
                # 传书 1.3 每次 readyRead 只处理一个包，末尾补一个无害包，
                # 保证上一个包（END）一定会被处理到。
                h = self._headers(mtype)
                h[b"file_stat"] = b"idle"
                await self._send_packet(h)
        if total != size:
            LOG.warning("发送大小与预期不一致: %s %d/%d", path, total, size)


# ============================================================================
# 8. 好友发现（UDP 广播）
# ============================================================================


class _UdpProtocol(asyncio.DatagramProtocol):
    def __init__(self, node, proto):
        self.node = node
        self.proto = proto
        self.transport = None

    def connection_made(self, transport):
        self.transport = transport

    def datagram_received(self, data, addr):
        try:
            self.node._on_udp(self.proto, data, addr)
        except Exception as e:
            LOG.warning("处理 UDP 包异常: %s", e)

    def error_received(self, exc):
        LOG.debug("UDP 错误 %s: %s", self.proto, exc)


def _valid_ipv4(ip: str) -> bool:
    if not ip or ip.count(".") != 3:
        return False
    try:
        socket.inet_aton(ip)
    except OSError:
        return False
    return True


# ============================================================================
# 9. Node —— 网络引擎
# ============================================================================


class Node(object):
    """传书网络的运行环境：发现、监听、收发。

    内部跑一个独立的 asyncio 事件循环线程，主线程通过线程安全的方法调用。
    """

    def __init__(self, cfg: dict, console: Console = None):
        self.cfg = cfg or deep_merge(DEFAULT_CONFIG, {})
        self.console = console or Console()
        self.identity = Identity.build(self.cfg)
        self.loop = None
        self.thread = None
        self._ready = threading.Event()
        self._stop_event = None
        self._peers = {}
        self._peer_lock = threading.RLock()
        # 同一个人的多条记录（多协议 / 多网卡 / 多 IP）归并成同一条会话
        self.groups = PeerGroups()
        # 只出现在聊天记录里的历史好友（离线也显示，并参与归并）
        self._known_peers = []
        self._sessions = {}
        self._peer_locks = {}
        self._udp = {}
        self._servers = []
        self._tasks = set()
        self.unavailable = []      # 启动时监听失败的端口
        self.on_event = None

        net = self.cfg.get("network", {})
        tr = self.cfg.get("transfer", {})
        rc = self.cfg.get("receive", {})
        self.v1_enabled = bool(net.get("v1_enabled", True))
        self.v2_enabled = bool(net.get("v2_enabled", True))
        self.v1_udp_port = int(net.get("v1_udp_port", V1_UDP_PORT))
        self.v1_tcp_port = int(net.get("v1_tcp_port", V1_TCP_PORT))
        self.v2_udp_port = int(net.get("v2_udp_port", V2_UDP_PORT))
        self.v2_tcp_port = int(net.get("v2_tcp_port", V2_TCP_PORT))
        self.bind_address = net.get("bind_address") or "0.0.0.0"
        self.hello_interval = max(1.0, float(net.get("hello_interval", 5)))
        self.peer_timeout = max(5.0, float(net.get("peer_timeout", 60)))
        self.broadcast_extra = list(net.get("broadcast_addresses") or [])
        self.unicast_hello = bool(net.get("unicast_hello", True))
        self.announce_enabled = bool(net.get("announce", True))
        self.announce_peers = list(net.get("announce_peers") or [])
        self.discovery_wait = max(0.5, float(net.get("discovery_wait", 5)))

        self.cfg_connect_timeout = float(tr.get("connect_timeout", 8))
        self.cfg_ack_timeout = float(tr.get("ack_timeout", 120))
        self.cfg_packet_delay = max(0.0, float(tr.get("packet_delay_ms", 50)) / 1000.0)
        self.cfg_tail_flush = bool(tr.get("tail_flush", True))
        self.cfg_v2_text_base64 = bool(tr.get("v2_text_base64", True))
        self.chunk_size = int(tr.get("chunk_size", DEFAULT_CHUNK))

        recv = rc.get("dir") or os.path.join(os.path.expanduser("~"), "ReceivedFiles")
        self.receive_dir = os.path.abspath(os.path.expanduser(recv))
        self.cfg_receive_overwrite = bool(rc.get("overwrite", False))
        mb = float(rc.get("max_file_mb") or 0)
        self.max_file_bytes = int(mb * 1024 * 1024) if mb > 0 else 0

        self.advertise_ip = (local_ipv4s() or ["127.0.0.1"])[0]
        self._bcast_targets = broadcast_targets(self.broadcast_extra)

        # 事件里的好友统一映射成「合并后」的好友，两代协议只留一条会话
        self.console.peer_map = self.canonical_peer

        # 本地聊天记录（SQLite）
        self.history = None
        hist = self.cfg.get("history", {}) or {}
        if hist.get("enabled", True):
            try:
                db_path = hist.get("db") or os.path.join(config_home(), "history.db")
                self.history = HistoryDB(db_path, int(hist.get("max_rows", 50000) or 0))
                self.console.recorder = self.history.record_event
                LOG.info("聊天记录: %s", db_path)
            except Exception as e:
                LOG.warning("聊天记录初始化失败（不影响收发）: %s", e)
                self.history = None

    # ---------------- 生命周期 ----------------

    def start(self):
        ensure_dir(self.receive_dir)
        self.loop = asyncio.new_event_loop()
        self.thread = threading.Thread(target=self._thread_main, name="chuanshu-net", daemon=True)
        self.thread.start()
        if not self._ready.wait(15):
            raise RuntimeError("网络引擎启动超时")

    def _thread_main(self):
        try:
            asyncio.set_event_loop(self.loop)
            self.loop.run_until_complete(self._amain())
        except RuntimeError as e:
            LOG.debug("事件循环结束: %s", e)
        except Exception as e:
            LOG.error("网络线程异常: %s", e)
            LOG.debug("%s", traceback.format_exc())
            self._ready.set()
        finally:
            try:
                self.loop.run_until_complete(self._aclose())
            except Exception:
                pass
            try:
                self.loop.run_until_complete(self.loop.shutdown_asyncgens())
            except Exception:
                pass
            try:
                self.loop.close()
            except Exception:
                pass

    async def _aclose(self):
        """取消所有任务、关闭监听与 UDP，避免线程退出时报 pending 任务。"""
        for srv in self._servers:
            try:
                srv.close()
            except Exception:
                pass
        for tr in self._udp.values():
            try:
                tr.close()
            except Exception:
                pass
        tasks = [t for t in asyncio.all_tasks(self.loop) if t is not asyncio.current_task(self.loop)]
        for t in tasks:
            t.cancel()
        if tasks:
            await asyncio.gather(*tasks, return_exceptions=True)

    async def _amain(self):
        self._stop_event = asyncio.Event()
        try:
            await self._start_servers()
        finally:
            self._ready.set()
        await self._stop_event.wait()

    async def _start_servers(self):
        self.unavailable = []
        if self.v1_enabled:
            try:
                srv = await asyncio.start_server(self._handle_v1_client, self.bind_address, self.v1_tcp_port)
                self._servers.append(srv)
                LOG.info("v1 TCP 监听 %s:%d", self.bind_address, self.v1_tcp_port)
            except OSError as e:
                self._report_port_error("v1", "TCP", self.v1_tcp_port, e)
        if self.v2_enabled:
            try:
                srv = await asyncio.start_server(self._handle_v2_client, self.bind_address, self.v2_tcp_port)
                self._servers.append(srv)
                LOG.info("v2 TCP 监听 %s:%d", self.bind_address, self.v2_tcp_port)
            except OSError as e:
                self._report_port_error("v2", "TCP", self.v2_tcp_port, e)

        for proto, port in (("v1", self.v1_udp_port), ("v2", self.v2_udp_port)):
            if proto == "v1" and not self.v1_enabled:
                continue
            if proto == "v2" and not self.v2_enabled:
                continue
            sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            sock.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
            # 刻意不设 SO_REUSEADDR / SO_REUSEPORT：
            # 若本机已有传书占着这个端口，应该让它继续独占，
            # 而不是两个进程绑同一端口（Windows 下后绑的会抢走单播包，
            # 反而把正在运行的传书搞成“发现不到好友”）。
            try:
                sock.bind((self.bind_address, port))
            except OSError as e:
                try:
                    sock.close()
                except OSError:
                    pass
                self._report_port_error(proto, "UDP", port, e)
                continue
            try:
                sock.setblocking(False)
                transport, _ = await self.loop.create_datagram_endpoint(
                    lambda p=proto: _UdpProtocol(self, p), sock=sock)
                self._udp[proto] = transport
                LOG.info("%s UDP 监听 %s:%d", proto, self.bind_address, port)
            except OSError as e:
                try:
                    sock.close()
                except OSError:
                    pass
                self._report_port_error(proto, "UDP", port, e)

        self._tasks.add(asyncio.ensure_future(self._hello_loop()))

    def _report_port_error(self, proto, kind, port, err):
        """端口被占用时给出可操作的提示，而不是静默失败。"""
        self.unavailable.append("%s %s %d" % (proto.upper(), kind, port))
        text = str(err)
        in_use = any(k in text.lower() for k in ("in use", "被占用", "address already"))
        try:
            in_use = in_use or getattr(err, "errno", None) in (98, 10048)
        except Exception:
            pass
        hint = ""
        if in_use:
            hint = ("（该端口通常归传书所有：本机正在运行传书时请先退出它，"
                    "或修改 config.json 里的端口后重试）")
        self.console.warn("%s %s 端口 %d 监听失败：%s%s" % (proto.upper(), kind, port, err, hint))

    def stop(self, timeout=5.0):
        if self.loop and self._stop_event and not self.loop.is_closed():
            try:
                self.loop.call_soon_threadsafe(self._send_goodbye)
                self.loop.call_soon_threadsafe(self._stop_event.set)
            except RuntimeError:
                pass
        if self.thread:
            self.thread.join(timeout)
        if self.history is not None:
            try:
                self.history.close()
            except Exception:
                pass
            self.history = None

    # ---------------- 发现 ----------------

    def _on_udp(self, proto, data, addr):
        if not data:
            return
        LOG.debug("UDP %s 收到 type=%d len=%d from %s", proto, data[0], len(data), addr)
        mtype = data[0]
        try:
            text = decode_utf8(data[1:])
        except Exception:
            return
        if proto == "v1":
            self._on_udp_v1(mtype, text, addr)
        else:
            self._on_udp_v2(mtype, text, addr)

    def _on_udp_v1(self, mtype, text, addr):
        parts = text.split(" ")
        if mtype in (V1_UDP_HELLO, V1_UDP_UNICAST):
            if len(parts) < 5 or parts[0] != APP_NAME:
                return
            name, host, mac, plat = parts[1], parts[2], parts[3], parts[4]
            if mac == self.identity.mac:
                return
            ip = addr[0] if _valid_ipv4(addr[0]) else ""
            self._register_v1_peer(name, host, mac, plat, ip)
            if mtype == V1_UDP_HELLO and self.unicast_hello:
                # 应答的是「本机」签名（与传书 sayHello(sender) 的行为一致）
                payload = (bytes([V1_UDP_UNICAST]) +
                           self.identity.signature_v1().encode("utf-8"))
                # 正常情况对方也监听 9695；回包直接发回来源端口，便于同一台机器上测试
                self._udp_send("v1", payload, addr[0], addr[1])
            return
        if mtype == V1_UDP_BYE:
            if len(parts) >= 4:
                self._remove_peer("v1", parts[3])

    def _on_udp_v2(self, mtype, text, addr):
        parts = text.split(" ")
        if mtype == V2_UDP_HELLO:
            if len(parts) < 6 or parts[0] != APP_NAME:
                return
            uuid_str, adv_ip, adv_port, name, plat = parts[1], parts[2], parts[3], parts[4], parts[5]
            if uuid_str == self.identity.uuid:
                return
            ip = adv_ip if _valid_ipv4(adv_ip) and not adv_ip.startswith("127.") else addr[0]
            try:
                port = int(adv_port)
            except ValueError:
                port = self.v2_tcp_port
            self._register_v2_peer(uuid_str, ip, name=name, platform=plat, port=port)
            return
        if mtype == V2_UDP_BYE:
            if len(parts) >= 2:
                self._remove_peer("v2", parts[1])

    def _udp_send(self, proto, payload, ip, port=0):
        transport = self._udp.get(proto)
        if not transport:
            return False
        if not port:
            port = self.v1_udp_port if proto == "v1" else self.v2_udp_port
        LOG.debug("UDP %s 发送 %d 字节 -> %s:%d", proto, len(payload), ip, port)
        try:
            transport.sendto(payload, (ip, port))
            return True
        except OSError as e:
            LOG.debug("UDP 发送失败 %s:%d %s", ip, port, e)
            return False

    def announce(self, ip: str, proto: str = "", port: int = 0):
        """向指定地址发送单播上线包（用于测试或跨网段手动通告）。"""
        if proto in ("", "v1"):
            self._udp_send("v1", bytes([V1_UDP_HELLO]) +
                           self.identity.signature_v1().encode("utf-8"),
                           ip, port or self.v1_udp_port)
        if proto in ("", "v2"):
            self._udp_send("v2", bytes([V2_UDP_HELLO]) +
                           self.identity.hello_v2(self.advertise_ip, self.v2_tcp_port).encode("utf-8"),
                           ip, port or self.v2_udp_port)

    def announce_to(self, spec: str):
        """向 "IP" 或 "IP:端口" 发送上线包（跨网段/同机测试用）。"""
        spec = (spec or "").strip()
        if not spec:
            return
        ip, _, port = spec.partition(":")
        try:
            port_num = int(port) if port else 0
        except ValueError:
            port_num = 0
        if not _valid_ipv4(ip):
            LOG.warning("忽略无效的 --peer 地址: %s", spec)
            return
        # 不指定端口时用协议标准端口（传书固定监听 9695 / 39900）
        self.announce(ip, "v1", port_num or V1_UDP_PORT)
        self.announce(ip, "v2", port_num or V2_UDP_PORT)

    def send_hello(self):
        for spec in self.announce_peers:
            try:
                self.announce_to(spec)
            except Exception as e:
                LOG.debug("向 %s 发送上线包失败: %s", spec, e)
        if not self.announce_enabled:
            return
        if self.v1_enabled and "v1" in self._udp:
            payload = bytes([V1_UDP_HELLO]) + self.identity.signature_v1().encode("utf-8")
            for t in self._bcast_targets:
                self._udp_send("v1", payload, t)
        if self.v2_enabled and "v2" in self._udp:
            payload = (bytes([V2_UDP_HELLO]) +
                       self.identity.hello_v2(self.advertise_ip, self.v2_tcp_port).encode("utf-8"))
            for t in self._bcast_targets:
                self._udp_send("v2", payload, t)

    def _send_goodbye(self):
        if "v1" in self._udp:
            payload = bytes([V1_UDP_BYE]) + self.identity.signature_v1().encode("utf-8")
            for t in self._bcast_targets:
                self._udp_send("v1", payload, t)
        if "v2" in self._udp:
            payload = bytes([V2_UDP_BYE]) + ("%s %s" % (APP_NAME, self.identity.uuid)).encode("utf-8")
            for t in self._bcast_targets:
                self._udp_send("v2", payload, t)

    def _unicast_hello(self, peer):
        """直连前先告诉对方“我在”，传书需要好友在列表里才能建会话。"""
        if not self.unicast_hello:
            return
        if peer.proto == "v1":
            self._udp_send("v1", bytes([V1_UDP_UNICAST]) +
                           self.identity.signature_v1().encode("utf-8"),
                           peer.ip, V1_UDP_PORT)
        else:
            self._udp_send("v2", bytes([V2_UDP_HELLO]) +
                           self.identity.hello_v2(self.advertise_ip, self.v2_tcp_port).encode("utf-8"),
                           peer.ip, V2_UDP_PORT)

    async def _hello_loop(self):
        while not self._stop_event.is_set():
            try:
                self.send_hello()
            except Exception as e:
                LOG.debug("发送广播失败: %s", e)
            try:
                await asyncio.wait_for(self._stop_event.wait(), self.hello_interval)
            except asyncio.TimeoutError:
                pass
            self._expire_peers()

    def _expire_peers(self):
        now = time.time()
        with self._peer_lock:
            gone = []
            for key, p in list(self._peers.items()):
                if now - p.last_seen > self.peer_timeout:
                    self._peers.pop(key, None)
                    gone.append(p)
            self._rebuild_groups_locked()
            alive = set(peer_identity(q) for q in self._peers.values())
        for p in gone:
            if peer_identity(p) in alive:
                # 同一好友的另一代协议 / 另一块网卡还在广播，不算下线
                continue
            if self.console:
                self.console.event({"type": "peer_bye", "peer": p})

    # ---------------- 好友表 ----------------

    def _register_v1_peer(self, name, host, mac, platform, ip) -> Peer:
        key = ("v1", mac)
        is_new = False
        with self._peer_lock:
            # v1 的签名里一定有昵称：顺手把同一台机器上的占位昵称改成真名，
            # 否则 v1/v2 两条记录的名字对不上，就归并不了。
            self._adopt_real_name_locked(ip, name)
            p = self._peers.get(key)
            if p is None:
                # v1 协议不携带端口，固定用 9696 连接对方
                p = Peer("v1", mac, name, host, platform, ip, V1_TCP_PORT, mac=mac)
                p.timeout = self.peer_timeout
                self._peers[key] = p
                is_new = True
            else:
                if name:
                    p.name = name
                if host:
                    p.host = host
                if platform:
                    p.platform = platform
                self._remember_ip_locked(p, ip)
                p.touch()
            self._rebuild_groups_locked()
        if is_new and self.console:
            # 同一个人可能先被 v1 发现，这里只提示合并后的那一条
            self._emit_peer_new(p)
        return p

    def _register_v2_peer(self, uuid_str, ip, name="", platform="", port=None) -> Peer:
        if not uuid_str:
            uuid_str = "ip:" + (ip or "?")
        key = ("v2", uuid_str)
        is_new = False
        with self._peer_lock:
            p = self._peers.get(key)
            if p is None:
                if name:
                    self._adopt_real_name_locked(ip, name)
                else:
                    # v2 的对端连接首包里没有昵称，借用同一 IP 上已知的名字
                    name = self._guess_name_locked(ip)
                p = Peer("v2", uuid_str, name or ("未知设备 %s" % (uuid_str[:8])),
                         "", platform, ip, port or V2_TCP_PORT, uuid_str=uuid_str)
                p.timeout = self.peer_timeout
                self._peers[key] = p
                is_new = True
            else:
                if name:
                    p.name = name
                    self._adopt_real_name_locked(ip, name)
                if platform:
                    p.platform = platform
                if port:
                    p.port = port
                self._remember_ip_locked(p, ip)
                p.touch()
            self._rebuild_groups_locked()
        if is_new and self.console:
            self._emit_peer_new(p)
        return p

    def _emit_peer_new(self, p):
        """只在「这个人第一次上线」时提示；换个协议/换块网卡再来不算新好友。"""
        with self._peer_lock:
            dup = any(q is not p and peer_identity(q) == peer_identity(p)
                      for q in self._peers.values())
        if dup:
            return
        self.console.event({"type": "peer_new", "peer": self.canonical_peer(p)})

    def _remove_peer(self, proto, key):
        with self._peer_lock:
            p = self._peers.pop((proto, key), None)
            self._rebuild_groups_locked()
            still = bool(p) and any(peer_identity(q) == peer_identity(p)
                                    for q in self._peers.values())
        if p and not still and self.console:
            self.console.event({"type": "peer_bye", "peer": p})

    # ---------------- 两代协议归并 ----------------

    _PLACEHOLDER_PREFIX = "未知设备 "

    def _known_locked(self) -> list:
        """实时好友 + 只出现在聊天记录里的历史好友（用于归并与会话）。"""
        return list(self._peers.values()) + list(self._known_peers)

    def _peer_has_ip_locked(self, p, ip) -> bool:
        """这个地址是不是这台机器的（含它报过的所有网卡地址）。"""
        if not ip:
            return False
        if p.ip == ip:
            return True
        return ip in p.ip_list()

    def _remember_ip_locked(self, p, ip):
        """记下这台机器出现过的地址，并挑一个最可能连得通的当主地址。"""
        if not ip:
            return
        now = time.time()
        if not isinstance(p.ips, dict):
            p.ips = {}
        p.ips[ip] = now
        if len(p.ips) > 16:                     # 防止长期运行后无限增长
            keep = sorted(p.ips.items(), key=lambda kv: -kv[1])[:16]
            p.ips = dict(keep)
        p.advertised_ip = ip
        p.ip = self._pick_ip_locked(p)

    @staticmethod
    def _same_subnet(ip, local) -> bool:
        a, b = ip.split("."), local.split(".")
        return len(a) == 4 and len(b) == 4 and a[:3] == b[:3]

    def _pick_ip_locked(self, p) -> str:
        """多块网卡的机器会报好几个 IP，但通常只有一个连得通。

        排序依据：和我同网段的最可能通（广播本来也只在同网段传），
        其次是最近一次出现的；主地址变了也不要紧 —— 连不上时
        `_candidates()` 会按顺序再试别的地址。
        """
        ips = p.ip_list()
        if not ips:
            return p.ip
        local = local_ipv4s()
        seen = p.ips if isinstance(p.ips, dict) else {}
        order = {ip: i for i, ip in enumerate(ips)}   # 0 = 最近出现

        def score(ip):
            same = any(self._same_subnet(ip, l) for l in local)
            return (0 if same else 1, order.get(ip, 99), -seen.get(ip, 0.0))

        try:
            return min(ips, key=score)
        except Exception:
            return ips[0]

    def _rebuild_groups_locked(self):
        """重新计算「人」的归并关系（多协议 / 多网卡 / 多 IP → 同一个会话）。"""
        self.groups.assign(self._known_locked())

    def register_known_peers(self, peers) -> None:
        """登记只存在于聊天记录里的历史好友，让它们和实时好友归并到一起。"""
        with self._peer_lock:
            known = []
            for p in peers or []:
                if not any((q.proto, q.key) == (p.proto, p.key) for q in known):
                    known.append(p)
            self._known_peers = known
            self._rebuild_groups_locked()

    def _guess_name_locked(self, ip) -> str:
        """同一台机器上已经知道的昵称（v2 的对端连接首包里没有昵称）。"""
        if not ip:
            return ""
        for q in self._known_locked():
            if ip in q.ip_list() and q.name and \
                    not q.name.startswith(self._PLACEHOLDER_PREFIX):
                return q.name
        return ""

    def _adopt_real_name_locked(self, ip, name):
        """把同一台机器上的占位昵称换成真名，让两条记录能归并成一条。"""
        if not ip or not name:
            return
        for q in self._known_locked():
            if ip in q.ip_list() and (not q.name or
                                      q.name.startswith(self._PLACEHOLDER_PREFIX)):
                q.name = name

    def _group_locked(self, peer) -> list:
        """同一个人的全部条目（多协议 / 多网卡）：在线优先 → 高协议优先 → 最新优先。"""
        ident = peer_identity(peer)
        members = [q for q in self._known_locked() if peer_identity(q) == ident]
        if not any((q.proto, q.key) == (peer.proto, peer.key) for q in members):
            members.append(peer)
        members.sort(key=prefer_peer_key)
        return members

    def group_members(self, peer) -> list:
        """返回同一好友的全部协议条目（已按优先级排序）。"""
        if peer is None:
            return []
        with self._peer_lock:
            return self._group_locked(peer)

    def canonical_peer(self, peer):
        """把任一条目映射成合并后的好友对象。

        事件（收到消息/文件）里带的是各自的协议条目，统一映射到这一条，
        这样同一个人的各协议、各网卡消息都落进同一个会话、同一条聊天记录。
        """
        if peer is None:
            return None
        with self._peer_lock:
            group = self._group_locked(peer)
        for q in group:
            if q.online:
                return q
        return group[0] if group else peer

    def peers(self) -> list:
        """好友列表：同一个人只出现一次（在线优先，其次高协议）。"""
        with self._peer_lock:
            self._rebuild_groups_locked()
            items = []
            seen = set()
            for p in sorted(self._peers.values(), key=prefer_peer_key):
                ident = peer_identity(p)
                if ident in seen:
                    continue
                seen.add(ident)
                if not p.online:
                    # 同一台机器的另一块网卡 / 另一代协议还在广播时，
                    # 这一条虽然过期了，但这个人其实是上线的
                    live = [q for q in self._peers.values()
                            if q is not p and peer_identity(q) == ident and q.online]
                    if live:
                        continue
                items.append(p)
        items.sort(key=lambda p: (not p.online, p.name.lower(), p.ip))
        return items

    def all_peers(self) -> list:
        """不归并的原始好友表（按协议分开），供 --proto 显式指定时使用。"""
        with self._peer_lock:
            items = list(self._peers.values())
        items.sort(key=lambda p: (not p.online, p.name.lower(), p.ip))
        return items

    def resolve(self, target: str, proto: str = "auto") -> Peer:
        """按 IP[:端口] / 昵称 / key / 序号 找到好友；找不到时返回临时 Peer。"""
        target = (target or "").strip()
        if not target:
            raise ProtErr("请用 --to 指定好友（IP、昵称或序号）")
        # 显式指定协议时要能选中低协议的那一条，所以用不归并的原始表
        peers = [p for p in self.all_peers() if p.proto == proto] \
            if proto in ("v1", "v2") else self.peers()
        chosen = None
        explicit_port = 0

        m = re.match(r"^(\d{1,3}(?:\.\d{1,3}){3})(?::(\d+))?$", target)
        if m:
            ip = m.group(1)
            explicit_port = int(m.group(2) or 0)
            # 同一台机器可能报过多个地址（多网卡），其中任意一个都算找到它；
            # 归并成一条之后，显示的 IP 不一定是用户输入的那个。
            pool = [p for p in self.all_peers()
                    if proto not in ("v1", "v2") or p.proto == proto]
            matches = [p for p in pool if self._peer_has_ip_locked(p, ip)]
            if matches:
                # 已经发现过这个 IP 就复用同一个好友对象，
                # 否则事件的 key 会变成 "ip:x.x.x.x"，聊天记录就记不到好友名下。
                matches.sort(key=lambda p: p.last_seen, reverse=True)
                # 显式指定协议时不能跳去归并后的首选条目，否则 v1 会被换成 v2
                base = matches[0] if proto in ("v1", "v2") else \
                    self.canonical_peer(matches[0])
                if (explicit_port and explicit_port != base.port) or ip != base.ip:
                    chosen = Peer(base.proto, base.key, base.name, base.host,
                                  base.platform, ip, explicit_port or base.port,
                                  base.mac, base.uuid)
                    chosen.ips = dict(base.ips) if isinstance(base.ips, dict) else {}
                    chosen.group = base.group
                else:
                    chosen = base
            else:
                chosen = Peer(proto if proto in ("v1", "v2") else "auto", "ip:" + ip,
                              name=target, ip=ip, port=explicit_port)
        elif re.match(r"^\d+$", target) and 1 <= int(target) <= len(peers):
            chosen = peers[int(target) - 1]
        else:
            low = target.lower()
            cands = [p for p in peers if low in p.name.lower() or low == p.key.lower()
                     or p.key.lower().startswith(low)]
            if not cands:
                raise ProtErr("未找到好友 %r（可用 discover 查看在线好友）" % target)
            if len(cands) > 1:
                same = [p for p in cands if p.name.lower() == low]
                if len(same) == 1:
                    cands = same
                else:
                    names = "、".join(p.describe() for p in cands[:5])
                    raise ProtErr("好友 %r 不唯一：%s" % (target, names))
            chosen = cands[0]

        if proto in ("v1", "v2") and chosen.proto != proto:
            # 对方端口用协议标准端口（本机配置的端口只影响自己监听）
            default_port = V1_TCP_PORT if proto == "v1" else V2_TCP_PORT
            alt = Peer(proto, chosen.key, chosen.name, chosen.host, chosen.platform,
                       chosen.ip, explicit_port or default_port, chosen.mac, chosen.uuid)
            alt.ips = dict(chosen.ips) if isinstance(chosen.ips, dict) else {}
            alt.group = chosen.group
            chosen = alt
        return chosen

    # ---------------- 连接与会话 ----------------

    async def _handle_v1_client(self, reader, writer):
        sess = V1Session(self, reader, writer, None, initiator=False)
        self._inbound_add(sess)
        await sess.run()

    async def _handle_v2_client(self, reader, writer):
        sess = V2Session(self, reader, writer, None, initiator=False)
        self._inbound_add(sess)
        await sess.run()

    def _inbound_add(self, sess):
        self._tasks.add(asyncio.ensure_future(asyncio.sleep(0)))

    def _session_ready(self, sess):
        if not sess.peer:
            return
        key = (sess.proto, sess.peer.key)
        old = self._sessions.get(key)
        if old is None or old.closed:
            self._sessions[key] = sess
            LOG.debug("注册会话 %s %s", key[0], sess.peer.label())

    def _session_closed(self, sess):
        if not sess.peer:
            return
        key = (sess.proto, sess.peer.key)
        if self._sessions.get(key) is sess:
            self._sessions.pop(key, None)
        pending = self._tasks
        cur = None
        try:
            cur = asyncio.current_task()
        except RuntimeError:
            pass
        if cur in pending and cur is not None:
            pending.discard(cur)

    def _peer_lock_for(self, key):
        lock = self._peer_locks.get(key)
        if lock is None:
            lock = asyncio.Lock()
            self._peer_locks[key] = lock
        return lock

    async def _ensure_session(self, peer: Peer):
        if peer.proto == "auto":
            peer = await self._detect_proto(peer)
        last_err = None
        for cand in self._candidates(peer):
            try:
                return await self._open_session(cand)
            except ProtErr as e:
                if last_err is not None:
                    LOG.info("%s 也不可用: %s", cand.proto, e)
                last_err = e
        raise last_err or ProtErr("无法连接 %s" % peer.label())

    def _candidates(self, peer) -> list:
        """按「指定条目 → 它的其它网卡地址 → 同一人的其它协议条目」列候选。

        同一台机器常有多块网卡，我们只能从其中一个地址连上；广播里报的
        主地址不一定通，所以这里把同一会话出现过的其他地址也排进候选，
        连不上就换下一个，用户无感知。

        `peer` 本身永远排第一，这样 `--proto v1` 这类显式指定的协议
        不会被自动优化成 v2（只有它连不上时才会去试别的）。
        """
        out = []
        rest = []
        for m in self.group_members(peer):
            if (m.proto, m.key) == (peer.proto, peer.key):
                continue
            if not m.online:
                continue
            rest.append(m)
        rest.sort(key=lambda p: (-proto_rank(p.proto), -p.last_seen))
        for p in [peer] + rest:
            ips = p.ip_list() or [p.ip]
            for ip in ips:
                if not ip:
                    continue
                cand = p
                if ip != p.ip:
                    cand = Peer(p.proto, p.key, p.name, p.host, p.platform, ip, p.port,
                                p.mac, p.uuid)
                    cand.ips = dict(p.ips) if isinstance(p.ips, dict) else {}
                    cand.group = p.group
                if not any((c.proto, c.key, c.ip) == (cand.proto, cand.key, cand.ip)
                           for c in out):
                    out.append(cand)
        return out

    async def _open_session(self, peer: Peer):
        key = (peer.proto, peer.key)
        sess = self._sessions.get(key)
        if sess is not None and not sess.closed:
            return sess
        lock = self._peer_lock_for(key)
        async with lock:
            sess = self._sessions.get(key)
            if sess is not None and not sess.closed:
                return sess
            self._unicast_hello(peer)
            if not _valid_ipv4(peer.ip):
                raise ProtErr("好友 %s 没有有效 IP" % peer.label())
            if not peer.port:
                raise ProtErr("好友 %s 当前不在线（只有历史记录），无法发送" % peer.label())
            LOG.info("连接 %s %s:%d", peer.proto, peer.ip, peer.port)
            try:
                reader, writer = await asyncio.wait_for(
                    asyncio.open_connection(peer.ip, peer.port), self.cfg_connect_timeout)
            except (OSError, asyncio.TimeoutError) as e:
                raise ProtErr("连接 %s:%d 失败: %s" % (peer.ip, peer.port, e))
            try:
                writer_sock = writer.get_extra_info("socket")
                if writer_sock is not None:
                    writer_sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            except OSError:
                pass
            if peer.proto == "v1":
                sess = V1Session(self, reader, writer, peer, initiator=True)
                task = asyncio.ensure_future(sess.run())
                self._tasks.add(task)
                task.add_done_callback(self._tasks.discard)
                await sess.ready_event.wait()
                if not sess.ready_ok:
                    raise ProtErr("与 %s 握手失败" % peer.label())
            else:
                sess = V2Session(self, reader, writer, peer, initiator=True)
                task = asyncio.ensure_future(sess.run())
                self._tasks.add(task)
                task.add_done_callback(self._tasks.discard)
                self._sessions[key] = sess
                await asyncio.sleep(0.05)
            return sess

    async def _detect_proto(self, peer: Peer) -> Peer:
        """对一个只有 IP 的好友探测它是 v1 还是 v2。"""
        if not _valid_ipv4(peer.ip):
            raise ProtErr("无效 IP: %s" % peer.ip)
        LOG.info("探测 %s 的协议版本", peer.ip)
        v1_port = peer.port or V1_TCP_PORT
        v2_port = peer.port or V2_TCP_PORT
        # 先试 v1（握手可明确判定）
        try:
            reader, writer = await asyncio.wait_for(
                asyncio.open_connection(peer.ip, v1_port), min(4.0, self.cfg_connect_timeout))
            probe = V1Session(self, reader, writer, peer, initiator=True)
            await probe.handshake_out()
            peer.proto = "v1"
            peer.port = v1_port
            peer.key = probe.peer.key if probe.peer else ("ip:" + peer.ip)
            peer.mac = peer.key
            peer.name = probe.peer.name if probe.peer else peer.name
            peer.platform = probe.peer.platform if probe.peer else peer.platform
            self._sessions[("v1", peer.key)] = probe
            task = asyncio.ensure_future(probe.run())
            self._tasks.add(task)
            task.add_done_callback(self._tasks.discard)
            self.console.ok("检测到 %s 使用传书 v1 协议" % peer.ip)
            return peer
        except Exception as e:
            LOG.debug("v1 探测失败 %s: %s", peer.ip, e)
        # 再试 v2
        try:
            reader, writer = await asyncio.wait_for(
                asyncio.open_connection(peer.ip, v2_port), min(4.0, self.cfg_connect_timeout))
            writer.close()
            peer.proto = "v2"
            peer.port = v2_port
            peer.key = "ip:" + peer.ip
            self.console.ok("检测到 %s 使用传书 v2 协议" % peer.ip)
            return peer
        except Exception as e:
            LOG.debug("v2 探测失败 %s: %s", peer.ip, e)
        raise ProtErr("无法识别 %s 的传书协议（端口 %d/%d 均不可用）" %
                      (peer.ip, self.v1_tcp_port, self.v2_tcp_port))

    # ---------------- 事件 ----------------

    def _on_text(self, peer, text):
        if self.console:
            self.console.event({"type": "msg", "peer": peer, "text": text})
        if self.on_event:
            try:
                self.on_event({"type": "msg", "peer": peer, "text": text})
            except Exception:
                pass

    def alloc_receive_path(self, rel: str, peer=None) -> str:
        path = safe_join(self.receive_dir, rel)
        if not path:
            return ""
        parent = os.path.dirname(path)
        if parent:
            ensure_dir(parent)
        if os.path.exists(path) and not self.cfg_receive_overwrite:
            path = unique_path(path)
        return path

    # ---------------- 供 CLI 使用的阻塞接口 ----------------

    def _run(self, coro, timeout=600):
        fut = asyncio.run_coroutine_threadsafe(coro, self.loop)
        return fut.result(timeout)

    async def _resolve_wait(self, target, proto):
        """按昵称/序号发送时，先等一会儿好友列表（广播是异步的）。"""
        ip_part = (target or "").split(":")[0]
        if _valid_ipv4(ip_part):
            return self.resolve(target, proto)
        deadline = self.loop.time() + self.discovery_wait
        while True:
            try:
                return self.resolve(target, proto)
            except ProtErr:
                if self.loop.time() >= deadline:
                    raise
                await asyncio.sleep(0.15)

    def send_text(self, target, text, proto="auto", timeout=120):
        return self._run(self._send_text(target, text, proto), timeout)

    async def _send_text(self, target, text, proto):
        peer = await self._resolve_wait(target, proto)
        sess = await self._ensure_session(peer)
        await sess.send_text(text)
        self.console.event({"type": "sent", "peer": sess.peer or peer, "text": text})
        return sess.peer or peer

    def send_paths(self, target, paths, proto="auto", timeout=None):
        timeout = timeout or self._estimate_timeout(paths)
        return self._run(self._send_paths(target, paths, proto), timeout)

    async def _send_paths(self, target, paths, proto):
        peer = await self._resolve_wait(target, proto)
        sess = await self._ensure_session(peer)
        # 高协议连不上时会自动退回另一代协议，所以不再比对 sess.proto
        await sess.send_paths_or_files(paths)
        return sess.peer or peer

    def _estimate_timeout(self, paths):
        total = 0
        for p in paths:
            p = os.path.expanduser(p)
            if os.path.isdir(p):
                for root, _, files in os.walk(p):
                    for f in files:
                        try:
                            total += os.path.getsize(os.path.join(root, f))
                        except OSError:
                            pass
            elif os.path.isfile(p):
                try:
                    total += os.path.getsize(p)
                except OSError:
                    pass
        # 传书 v2 每 100KB 包至少 50ms，按 1.5MB/s 保守估算
        return max(120, int(total / (1024 * 1024)) + 120)


# ============================================================================
# 10. 终端显示工具
# ============================================================================


def char_width(ch: str) -> int:
    import unicodedata
    if unicodedata.combining(ch):
        return 0
    if unicodedata.east_asian_width(ch) in ("W", "F"):
        return 2
    return 1


def disp_width(text: str) -> int:
    return sum(char_width(c) for c in text)


def truncate_display(text: str, width: int) -> str:
    out = []
    used = 0
    for ch in text:
        w = char_width(ch)
        if used + w > width:
            break
        out.append(ch)
        used += w
    return "".join(out)


def pad_display(text: str, width: int) -> str:
    text = truncate_display(text, width)
    return text + " " * max(0, width - disp_width(text))


def wrap_display(text: str, width: int) -> list:
    """按显示宽度折行（保留原有换行）。"""
    width = max(1, width)
    lines = []
    for raw in text.replace("\r\n", "\n").replace("\r", "\n").split("\n"):
        if raw == "":
            lines.append("")
            continue
        cur = []
        used = 0
        for ch in raw:
            w = char_width(ch)
            if used + w > width and cur:
                lines.append("".join(cur))
                cur, used = [], 0
            cur.append(ch)
            used += w
        lines.append("".join(cur))
    return lines


def ensure_vt_windows() -> bool:
    """Windows 控制台开启 VT 转义序列，并关掉「写到行尾自动换行」。

    自动换行是 cmd 窗口里界面错乱的另一个来源：某一行写满整宽后，
    控制台会在行尾自动折到下一行，整个画面于是整体下移、顶部被推出
    可视区。TUI 每行都自己截断到窗口宽度，不需要控制台再帮忙换行。
    """
    if not IS_WINDOWS:
        return True
    try:
        import ctypes
        kernel32 = ctypes.windll.kernel32
        handle = kernel32.GetStdHandle(-11)
        mode = ctypes.c_uint32()
        if kernel32.GetConsoleMode(handle, ctypes.byref(mode)):
            kernel32.SetConsoleMode(handle, (mode.value | 0x0004) & ~0x0002)
        return True
    except Exception:
        return False


def _windows_window_size():
    """Windows 控制台「可见窗口」的列数/行数。

    `shutil.get_terminal_size()` 在 Windows 上返回的是**缓冲区**大小，
    cmd.exe 默认缓冲区高 9001 行，于是按它铺满整屏会超出可见窗口：
    conhost 一滚动，最上面的标题栏和好友列表就被顶掉了 —— 这正是
    「在 cmd 里界面显示不全（上部分没有显示）」的原因。
    这里直接读窗口矩形（srWindow），拿真正看得见的那几行几列。
    """
    try:
        import ctypes
        from ctypes import wintypes

        class COORD(ctypes.Structure):
            _fields_ = [("X", ctypes.c_short), ("Y", ctypes.c_short)]

        class SMALL_RECT(ctypes.Structure):
            _fields_ = [("Left", ctypes.c_short), ("Top", ctypes.c_short),
                        ("Right", ctypes.c_short), ("Bottom", ctypes.c_short)]

        class CONSOLE_SCREEN_BUFFER_INFO(ctypes.Structure):
            _fields_ = [("dwSize", COORD), ("dwCursorPosition", COORD),
                        ("wAttributes", wintypes.WORD), ("srWindow", SMALL_RECT),
                        ("dwMaximumWindowSize", COORD)]

        k32 = ctypes.windll.kernel32
        handle = k32.GetStdHandle(-11)
        info = CONSOLE_SCREEN_BUFFER_INFO()
        if not k32.GetConsoleScreenBufferInfo(handle, ctypes.byref(info)):
            return None
        cols = info.srWindow.Right - info.srWindow.Left + 1
        rows = info.srWindow.Bottom - info.srWindow.Top + 1
        if cols <= 0 or rows <= 0:
            return None
        return int(cols), int(rows)
    except Exception:
        return None


def _reset_console_viewport():
    """把 Windows 控制台的光标和视窗拉回缓冲区左上角。

    cmd.exe 的默认缓冲区高 9001 行，跑过命令之后光标往往停在底部；
    此时如果直接清屏写界面，视窗还停在缓冲区靠下的位置，最上面几行
    就落在可见窗口之外 —— 用户看到的就是「界面显示不全、上部分没有」。
    先 SetConsoleCursorPosition 到 (0,0) 再 SetConsoleWindowInfo 对齐，
    保证界面从可见区的第一行开始画。
    """
    if not IS_WINDOWS:
        return False
    try:
        import ctypes
        from ctypes import wintypes

        class COORD(ctypes.Structure):
            _fields_ = [("X", ctypes.c_short), ("Y", ctypes.c_short)]

        class SMALL_RECT(ctypes.Structure):
            _fields_ = [("Left", ctypes.c_short), ("Top", ctypes.c_short),
                        ("Right", ctypes.c_short), ("Bottom", ctypes.c_short)]

        class CONSOLE_SCREEN_BUFFER_INFO(ctypes.Structure):
            _fields_ = [("dwSize", COORD), ("dwCursorPosition", COORD),
                        ("wAttributes", wintypes.WORD), ("srWindow", SMALL_RECT),
                        ("dwMaximumWindowSize", COORD)]

        k32 = ctypes.windll.kernel32
        k32.SetConsoleCursorPosition.argtypes = [wintypes.HANDLE, COORD]
        k32.SetConsoleCursorPosition.restype = wintypes.BOOL
        k32.SetConsoleWindowInfo.argtypes = [wintypes.HANDLE, wintypes.BOOL,
                                             ctypes.POINTER(SMALL_RECT)]
        k32.SetConsoleWindowInfo.restype = wintypes.BOOL
        handle = k32.GetStdHandle(-11)
        info = CONSOLE_SCREEN_BUFFER_INFO()
        if not k32.GetConsoleScreenBufferInfo(handle, ctypes.byref(info)):
            return False
        if info.dwSize.Y <= 0:
            return False
        # 1) 光标归位（顺便把视窗滚回顶部）
        k32.SetConsoleCursorPosition(handle, COORD(0, 0))
        # 2) 显式把可见窗口对齐到缓冲区顶部
        rect = SMALL_RECT(0, 0, max(0, info.srWindow.Right),
                           max(0, info.srWindow.Bottom - info.srWindow.Top))
        k32.SetConsoleWindowInfo(handle, True, ctypes.byref(rect))
        return True
    except Exception:
        return False


def console_size(default=(80, 24)):
    """终端可见区域的 (列, 行)。Windows 上取窗口而不是缓冲区。"""
    if IS_WINDOWS:
        got = _windows_window_size()
        if got:
            return got
    try:
        size = shutil.get_terminal_size(default)
        return int(size.columns), int(size.lines)
    except Exception:
        return default


def tui_geometry(default=(80, 24)):
    """TUI 的布局尺寸：宽、高都夹在合理范围内。

    `shutil.get_terminal_size()` 在 Windows 上返回的是控制台**缓冲区**
    （cmd.exe 默认 9001 行）。按缓冲区铺满整屏会让内容滚出可见窗口，
    标题栏和好友列表就被顶掉、看不见了；这里改用窗口尺寸并做上下限保护。
    """
    cols, rows = console_size(default)
    return max(40, min(int(cols), 400)), max(12, min(int(rows), 200))


def print_peer_table(console, peers, node=None):
    if not peers:
        console.warn("没有发现好友：请确认对方已打开传书、双方在同一网段，且防火墙放行 UDP 9695/39900。")
        return
    header = ["序号", "昵称", "IP 地址", "端口", "协议", "平台", "主机"]
    rows = []
    for i, p in enumerate(peers, 1):
        proto = proto_label(node, p) if node is not None else p.proto
        rows.append(["%d" % i, p.label(), p.ip, str(p.port), proto,
                     p.platform or "-", p.host or "-"])
    widths = [disp_width(h) for h in header]
    for r in rows:
        for i, c in enumerate(r):
            widths[i] = max(widths[i], disp_width(c))
    line = "  ".join(pad_display(h, widths[i]) for i, h in enumerate(header))
    console.raw(console.c(line, "bold"))
    console.raw("  ".join("-" * w for w in widths))
    for r in rows:
        console.raw("  ".join(pad_display(c, widths[i]) for i, c in enumerate(r)))
    console.raw("")
    console.info("共 %d 位好友。用 -t/--to 加 IP、昵称或序号即可发送。" % len(peers))


# ============================================================================
# 11. 命令行
# ============================================================================


def make_console(cfg, no_color=False, sink=None):
    return Console(color=(cfg.get("ui", {}).get("color", True) and not no_color),
                   time_format=cfg.get("ui", {}).get("time_format", "%H:%M:%S"),
                   sink=sink)


def cmd_discover(cfg, args):
    cfg.setdefault("history", {})["enabled"] = False   # 扫描不需要写记录
    console = make_console(cfg, args.no_color)
    node = Node(cfg, console)
    node.start()
    try:
        if node.unavailable:
            console.warn("以下端口被占用，相关功能受限：%s" % "、".join(node.unavailable))
            console.warn("如果本机正在运行传书，请先退出传书；或修改 config.json 里的端口。")
        console.info("正在扫描局域网内的传书好友，等待 %.1f 秒 ..." % args.wait)
        end = time.time() + max(0.5, args.wait)
        while time.time() < end:
            time.sleep(0.1)
        peers = node.peers()
        if args.json:
            data = [{"name": p.name, "ip": p.ip, "port": p.port, "proto": p.proto,
                     "protos": [m.proto for m in node.group_members(p)],
                     "platform": p.platform, "host": p.host, "key": p.key,
                     "online": p.online} for p in peers]
            sys.stdout.write(json.dumps(data, ensure_ascii=False, indent=2) + "\n")
        else:
            print_peer_table(console, peers, node)
    finally:
        node.stop()


def _collect_text(args):
    if getattr(args, "text", None):
        return " ".join(args.text)
    if getattr(args, "file", None):
        with open(args.file, "r", encoding="utf-8") as f:
            return f.read()
    if not sys.stdin.isatty():
        return sys.stdin.read()
    return ""


def cmd_send(cfg, args):
    console = make_console(cfg, args.no_color)
    text = _collect_text(args)
    if not text:
        console.error("消息内容为空。用法：chuanshu send --to 192.168.1.20 \"你好\"")
        return 2
    node = Node(cfg, console)
    node.start()
    try:
        peer = node.send_text(args.to, text, proto=args.proto, timeout=args.timeout)
        if not console.color:
            console.ok("已发送给 %s（%s）" % (peer.label(), peer.proto))
        return 0
    except Exception as e:
        console.error("发送失败：%s" % e)
        return 1
    finally:
        node.stop()


def cmd_sendfile(cfg, args):
    console = make_console(cfg, args.no_color)
    paths = []
    for p in args.paths:
        p = os.path.abspath(os.path.expanduser(p))
        if not os.path.exists(p):
            console.error("路径不存在：%s" % p)
            return 2
        paths.append(p)
    node = Node(cfg, console)
    node.start()
    try:
        peer = node.send_paths(args.to, paths, proto=args.proto,
                               timeout=args.timeout if args.timeout > 0 else None)
        console.ok("传输完成：%s → %s（%s）" %
                   ("、".join(os.path.basename(p) for p in paths), peer.label(), peer.proto))
        return 0
    except Exception as e:
        console.error("传输失败：%s" % e)
        return 1
    finally:
        node.stop()


def cmd_serve(cfg, args):
    console = make_console(cfg, args.no_color)
    node = Node(cfg, console)
    node.start()
    if node.unavailable:
        console.warn("以下端口被占用，相关功能受限：%s" % "、".join(node.unavailable))
        console.warn("本机正在运行传书时请先退出它；或修改 config.json 里的端口。")
    console.info("接收目录：%s" % node.receive_dir)
    console.info("正在监听 UDP %d/%d、TCP %d/%d，按 Ctrl+C 退出 ..." %
                 (node.v1_udp_port, node.v2_udp_port, node.v1_tcp_port, node.v2_tcp_port))
    deadline = time.time() + args.duration if args.duration > 0 else 0
    try:
        while True:
            time.sleep(0.5)
            if deadline and time.time() > deadline:
                break
    except KeyboardInterrupt:
        console.info("正在退出 ...")
    finally:
        node.stop()
    return 0


def cmd_info(cfg, args):
    console = make_console(cfg, args.no_color)
    ident = Identity.build(cfg)
    info = {
        "程序版本": __version__,
        "昵称": ident.name,
        "主机名": ident.host,
        "平台": ident.platform,
        "v1 签名": ident.signature_v1(),
        "v2 标识(UUID)": ident.uuid,
        "本机 IPv4": ", ".join(local_ipv4s()) or "未检测到",
        "广播地址": ", ".join(broadcast_targets(cfg.get("network", {}).get("broadcast_addresses"))),
        "v1 端口": "UDP %d / TCP %d" % (cfg["network"]["v1_udp_port"], cfg["network"]["v1_tcp_port"]),
        "v2 端口": "UDP %d / TCP %d" % (cfg["network"]["v2_udp_port"], cfg["network"]["v2_tcp_port"]),
        "接收目录": os.path.abspath(os.path.expanduser(
            cfg["receive"].get("dir") or os.path.join(os.path.expanduser("~"), "ReceivedFiles"))),
        "配置文件": args.config or default_config_path(),
        "状态文件": state_path(),
    }
    if args.json:
        sys.stdout.write(json.dumps(info, ensure_ascii=False, indent=2) + "\n")
        return 0
    for k, v in info.items():
        console.raw("%s%s%s %s" % (console.c(pad_display(k, 16), "grey"), "", "", v))
    return 0


def cmd_history(cfg, args):
    console = make_console(cfg, args.no_color)
    hist_cfg = cfg.get("history", {}) or {}
    db_path = hist_cfg.get("db") or os.path.join(config_home(), "history.db")
    if not os.path.isfile(db_path):
        console.warn("还没有聊天记录：%s" % db_path)
        return 0
    db = HistoryDB(db_path, int(hist_cfg.get("max_rows", 50000) or 0))
    try:
        rows = db.recent_all(limit=args.number, needle=args.peer or "")
        if args.json:
            sys.stdout.write(json.dumps(rows, ensure_ascii=False, indent=2) + "\n")
            return 0
        if not rows:
            console.info("没有匹配的记录")
            return 0
        for r in reversed(rows):
            ts = time.strftime("%m-%d %H:%M", time.localtime(r.get("ts") or 0))
            who = "我" if r["direction"] == "out" else (r["peer_name"] or r["peer_key"])
            if r["kind"] == "text":
                body = r["content"] or ""
            elif r["kind"] == "file":
                body = ("已发送 " if r["direction"] == "out" else "已接收 ") + (r["file_name"] or "")
                if r["file_path"]:
                    body += " → " + r["file_path"]
            else:
                body = "错误：" + (r["content"] or "")
            console.raw("%s  %s  %s" % (ts, pad_display(who, 14), body))
        console.raw("")
        console.info("共 %d 条，数据库：%s" % (len(rows), db_path))
    finally:
        db.close()
    return 0


CHAT_HELP = """\
可用命令：
  /peers              列出在线好友
  /to <序号|昵称|IP>   选择当前好友
  /msg <文本>          发送文本（直接输入文本也可以）
  /file <路径...>      发送文件
  /dir <路径...>       发送文件夹
  /proto v1|v2|auto   切换协议（默认自动）
  /recv               显示接收目录
  /help               显示本帮助
  /quit               退出
"""


def cmd_chat(cfg, args):
    console = make_console(cfg, args.no_color)
    node = Node(cfg, console)
    node.start()
    current = None
    proto = args.proto
    console.info("接收目录：%s" % node.receive_dir)
    console.info("输入 /help 查看命令；Ctrl+C 退出。")
    try:
        while True:
            peers = node.peers()
            label = current.label() if current else "未选择好友"
            try:
                line = input(console.c("[%s] > " % label, "cyan") if console.color else "[%s] > " % label)
            except EOFError:
                break
            line = line.strip()
            if not line:
                continue
            if line in ("/quit", "/exit", "/q"):
                break
            if line in ("/help", "/h"):
                console.raw(CHAT_HELP)
            elif line in ("/peers", "/ls"):
                print_peer_table(console, peers, node)
            elif line.startswith("/to "):
                target = line[4:].strip()
                try:
                    current = node.resolve(target, proto)
                    console.ok("当前好友：%s（%s）" % (current.describe(), current.proto))
                except ProtErr as e:
                    console.error(str(e))
            elif line.startswith("/proto "):
                value = line[7:].strip()
                if value in ("v1", "v2", "auto"):
                    proto = value
                    console.ok("协议设置为 %s" % value)
                else:
                    console.warn("只能是 v1 / v2 / auto")
            elif line.startswith("/recv"):
                console.info("接收目录：%s" % node.receive_dir)
            elif line.startswith("/msg "):
                if not current:
                    console.warn("请先用 /to 选择好友")
                    continue
                try:
                    node.send_text(current.ip, line[5:], proto=current.proto)
                except Exception as e:
                    console.error("发送失败：%s" % e)
            elif line.startswith("/file ") or line.startswith("/dir "):
                if not current:
                    console.warn("请先用 /to 选择好友")
                    continue
                try:
                    paths = [os.path.expanduser(p) for p in split_paths_arg(line[6:])]
                    node.send_paths(current.ip, paths, proto=current.proto)
                except Exception as e:
                    console.error("传输失败：%s" % e)
            elif line.startswith("/"):
                console.warn("未知命令：%s（/help 查看帮助）" % line)
            else:
                if not current:
                    console.warn("请先用 /to 选择好友，或 /peers 查看列表")
                    continue
                try:
                    node.send_text(current.ip, line, proto=current.proto)
                except Exception as e:
                    console.error("发送失败：%s" % e)
    except KeyboardInterrupt:
        pass
    finally:
        console.info("再见。")
        node.stop()
    return 0


# ============================================================================
# 12. 终端 UI（TUI）
# ============================================================================

import codecs


class _WinConsoleInput(object):
    """Windows 控制台按键读取（ReadConsoleInputW）。

    相比 msvcrt.getwch()：
      * 特殊键是独立的虚拟键码，不会丢前缀把 '<' / 'H' 打进输入框；
      * 字符是 UTF-16，中文输入法上屏的文字原样拿到，不经过代码页转换；
      * 不存在 kbhit() 的竞态，不会漏键。
    """

    KEY_EVENT = 0x0001
    MOUSE_EVENT = 0x0002
    WINDOW_BUFFER_SIZE_EVENT = 0x0004

    ENABLE_PROCESSED_INPUT = 0x0001
    ENABLE_LINE_INPUT = 0x0002
    ENABLE_ECHO_INPUT = 0x0004
    ENABLE_WINDOW_INPUT = 0x0008
    ENABLE_MOUSE_INPUT = 0x0010
    ENABLE_QUICK_EDIT_MODE = 0x0040
    ENABLE_EXTENDED_FLAGS = 0x0080

    MOUSE_WHEELED = 0x0004

    LEFT_CTRL_PRESSED = 0x0008
    RIGHT_CTRL_PRESSED = 0x0004
    SHIFT_PRESSED = 0x0010

    VK_NAMES = {
        0x26: "UP", 0x28: "DOWN", 0x25: "LEFT", 0x27: "RIGHT",
        0x24: "HOME", 0x23: "END", 0x21: "PGUP", 0x22: "PGDN",
        0x2D: "INSERT", 0x2E: "DELETE",
        0x70: "F1", 0x71: "F2", 0x72: "F3", 0x73: "F4", 0x74: "F5",
        0x75: "F6", 0x76: "F7", 0x77: "F8", 0x78: "F9", 0x79: "F10",
        0x7A: "F11", 0x7B: "F12",
    }

    def __init__(self):
        import ctypes
        from ctypes import wintypes

        self.ctypes = ctypes
        self.wintypes = wintypes
        self.k32 = ctypes.windll.kernel32

        class COORD(ctypes.Structure):
            _fields_ = [("X", ctypes.c_short), ("Y", ctypes.c_short)]

        class KEY_EVENT_RECORD(ctypes.Structure):
            _fields_ = [
                ("bKeyDown", wintypes.BOOL),
                ("wRepeatCount", wintypes.WORD),
                ("wVirtualKeyCode", wintypes.WORD),
                ("wVirtualScanCode", wintypes.WORD),
                ("uChar", wintypes.WCHAR),
                ("dwControlKeyState", wintypes.DWORD),
            ]

        class MOUSE_EVENT_RECORD(ctypes.Structure):
            _fields_ = [
                ("dwMousePosition", COORD),
                ("dwButtonState", wintypes.DWORD),
                ("dwControlKeyState", wintypes.DWORD),
                ("dwEventFlags", wintypes.DWORD),
            ]

        class _Event(ctypes.Union):
            _fields_ = [("KeyEvent", KEY_EVENT_RECORD),
                        ("MouseEvent", MOUSE_EVENT_RECORD),
                        ("_pad", ctypes.c_byte * 16)]

        class INPUT_RECORD(ctypes.Structure):
            _fields_ = [("EventType", wintypes.WORD), ("Event", _Event)]

        self.KEY_EVENT_RECORD = KEY_EVENT_RECORD
        self.MOUSE_EVENT_RECORD = MOUSE_EVENT_RECORD
        self.INPUT_RECORD = INPUT_RECORD

        # 64 位下必须声明 argtypes/restype，否则 HANDLE 会被截断成 32 位
        self.k32.GetStdHandle.restype = wintypes.HANDLE
        self.k32.GetStdHandle.argtypes = [wintypes.DWORD]
        self.k32.GetConsoleMode.argtypes = [wintypes.HANDLE, ctypes.POINTER(wintypes.DWORD)]
        self.k32.GetConsoleMode.restype = wintypes.BOOL
        self.k32.SetConsoleMode.argtypes = [wintypes.HANDLE, wintypes.DWORD]
        self.k32.SetConsoleMode.restype = wintypes.BOOL
        self.k32.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
        self.k32.WaitForSingleObject.restype = wintypes.DWORD
        self.k32.ReadConsoleInputW.argtypes = [
            wintypes.HANDLE, ctypes.POINTER(INPUT_RECORD),
            wintypes.DWORD, ctypes.POINTER(wintypes.DWORD)]
        self.k32.ReadConsoleInputW.restype = wintypes.BOOL
        self.k32.CreateFileW.restype = wintypes.HANDLE
        self.k32.CreateFileW.argtypes = [
            wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, wintypes.LPVOID,
            wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE]

        self.old_mode = wintypes.DWORD(0)
        self.handle = self.k32.GetStdHandle(-10)   # STD_INPUT_HANDLE
        self.available = self._probe(self.handle)

        if not self.available:
            # stdin 被重定向（管道/文件）时，直接打开控制台输入设备
            conin = self._open_console_input()
            if conin is not None:
                self.handle = conin
                self.available = self._probe(self.handle)

    def _probe(self, handle):
        try:
            return bool(self.k32.GetConsoleMode(handle,
                                                self.ctypes.byref(self.old_mode)))
        except Exception:
            return False

    def _open_console_input(self):
        invalid = self.ctypes.c_void_p(-1).value
        try:
            h = self.k32.CreateFileW("CONIN$", 0x80000000 | 0x40000000, 3,
                                     None, 3, 0, None)
        except Exception:
            return None
        if not h or h == invalid:
            return None
        return h

    def enable(self, mouse=False):
        if not self.available:
            return False
        mode = self.old_mode.value
        mode &= ~(self.ENABLE_LINE_INPUT | self.ENABLE_ECHO_INPUT |
                  self.ENABLE_PROCESSED_INPUT | self.ENABLE_QUICK_EDIT_MODE)
        mode |= self.ENABLE_WINDOW_INPUT | self.ENABLE_EXTENDED_FLAGS
        if mouse:
            mode |= self.ENABLE_MOUSE_INPUT
        else:
            mode &= ~self.ENABLE_MOUSE_INPUT
        return bool(self.k32.SetConsoleMode(self.handle, mode))

    def disable(self):
        if not self.available:
            return
        try:
            self.k32.SetConsoleMode(self.handle, self.old_mode.value)
        except Exception:
            pass

    def _read_records(self):
        n = self.wintypes.DWORD(0)
        arr = (self.INPUT_RECORD * 64)()
        ok = self.k32.ReadConsoleInputW(self.handle, arr, 64,
                                        self.ctypes.byref(n))
        if not ok:
            return []
        return [arr[i] for i in range(n.value)]

    def read(self, timeout=0.05):
        keys = []
        ms = max(0, int(timeout * 1000))
        if self.k32.WaitForSingleObject(self.handle, ms) != 0:
            return keys
        for rec in self._read_records():
            if rec.EventType == self.WINDOW_BUFFER_SIZE_EVENT:
                keys.append("RESIZE")
                continue
            if rec.EventType == self.MOUSE_EVENT:
                keys.extend(self._map_mouse(rec.Event.MouseEvent))
                continue
            if rec.EventType != self.KEY_EVENT:
                continue
            ev = rec.Event.KeyEvent
            if not ev.bKeyDown:
                continue
            mapped = self._map_key(ev)
            repeat = max(1, int(ev.wRepeatCount or 1))
            if len(mapped) == 1 and len(mapped[0]) == 1 and repeat > 1:
                # 按住不放或粘贴时，同一个字符可能带重复次数
                keys.extend(mapped * repeat)
            else:
                keys.extend(mapped)
        return keys

    def _map_mouse(self, ev):
        if ev.dwEventFlags != self.MOUSE_WHEELED:
            return []
        # 滚轮增量在高 16 位，单位 120
        raw = (ev.dwButtonState >> 16) & 0xFFFF
        delta = self.ctypes.c_short(raw).value
        if delta == 0:
            return []
        notches = max(1, abs(delta) // 120)
        return ["WHEEL_UP" if delta > 0 else "WHEEL_DOWN"] * notches

    def _map_key(self, ev):
        ch = ev.uChar or ""
        if ch == "\x00":
            ch = ""          # 功能键/方向键的 uChar 是 NUL，要靠虚拟键码识别
        ctrl = bool(ev.dwControlKeyState &
                    (self.LEFT_CTRL_PRESSED | self.RIGHT_CTRL_PRESSED))
        shift = bool(ev.dwControlKeyState & self.SHIFT_PRESSED)
        vk = ev.wVirtualKeyCode
        if vk == 0x09:                       # VK_TAB：Tab / Shift+Tab
            return ["BTAB" if shift else "TAB"]
        if ch:
            code = ord(ch)
            if ch in ("\r", "\n"):
                return ["ENTER"]
            if ch == "\x08":
                return ["BACKSPACE"]
            if ch == "\t":
                return ["BTAB" if shift else "TAB"]
            if ch == "\x1b":
                return ["ESC"]
            if 0x01 <= code <= 0x1A:
                return ["CTRL_" + chr(ord("A") + code - 1)]
            if code < 0x20 or code == 0x7F:
                return []
            return [ch]          # 含中文在内的任意字符
        name = self.VK_NAMES.get(vk)
        if name:
            return [name]
        return []


class KeyReader(object):
    """把终端按键转成语义化名字：UP/DOWN/ENTER/F2/CTRL_Q/普通字符 ..."""

    def __init__(self):
        self.win = IS_WINDOWS
        self.console = None
        if self.win:
            import msvcrt
            self.msvcrt = msvcrt
            try:
                probe = _WinConsoleInput()
                if probe.available:
                    self.console = probe
            except Exception:
                self.console = None
            self.decoder = codecs.getincrementaldecoder("utf-8")("replace")
        else:
            import termios
            import tty
            self.termios = termios
            self.tty = tty
            self.fd = sys.stdin.fileno()
            self.old = termios.tcgetattr(self.fd)
            self.buf = b""
            self.decoder = codecs.getincrementaldecoder("utf-8")("replace")

    def enable(self, mouse=False):
        self.mouse = bool(mouse)
        if self.win:
            if self.console is not None:
                return self.console.enable(mouse=self.mouse)
            return
        # 不能用 tty.setcbreak：它会保留 IXON，导致 Ctrl+Q/Ctrl+S 被终端当流控吃掉
        attrs = self.termios.tcgetattr(self.fd)
        attrs[0] &= ~(self.termios.IXON | self.termios.IXOFF)     # iflag
        attrs[3] &= ~(self.termios.ICANON | self.termios.ECHO)    # lflag
        attrs[6][self.termios.VMIN] = 1
        attrs[6][self.termios.VTIME] = 0
        self.termios.tcsetattr(self.fd, self.termios.TCSADRAIN, attrs)
        if self.mouse:
            # 开启 SGR 鼠标上报：滚轮会变成 ESC[<64;x;yM / ESC[<65;x;yM
            try:
                sys.stdout.write("\x1b[?1000h\x1b[?1006h")
                sys.stdout.flush()
                self._mouse_on = True
            except Exception:
                self._mouse_on = False

    def disable(self):
        if self.win:
            if self.console is not None:
                self.console.disable()
            return
        if getattr(self, "_mouse_on", False):
            try:
                sys.stdout.write("\x1b[?1006l\x1b[?1000l")
                sys.stdout.flush()
            except Exception:
                pass
            self._mouse_on = False
        if not self.win:
            try:
                self.termios.tcsetattr(self.fd, self.termios.TCSADRAIN, self.old)
            except Exception:
                pass

    # ---- Windows ----
    _WIN_SPECIAL = {
        "H": "UP", "P": "DOWN", "K": "LEFT", "M": "RIGHT",
        "G": "HOME", "O": "END", "I": "PGUP", "Q": "PGDN",
        "S": "DELETE", "R": "INSERT",
        "<": "F2", "=": "F3", ";": "F5", "D": "F10",
    }

    def _read_win(self, timeout):
        keys = []
        end = time.time() + timeout
        while True:
            got = False
            while self.msvcrt.kbhit():
                got = True
                ch = self.msvcrt.getwch()
                if ch in ("\x00", "\xe0"):
                    # 第二个字节一定紧随其后，不能先 kbhit() 判断，
                    # 否则会丢掉前缀、把 '<' / 'H' 之类的扫描码打进输入框。
                    try:
                        code = self.msvcrt.getwch()
                    except Exception:
                        continue
                    name = self._WIN_SPECIAL.get(code, "")
                    if name:
                        keys.append(name)
                    elif code == "\x0f":
                        # msvcrt 下 Shift+Tab 是 "\x00" + "\x0f"
                        keys.append("BTAB")
                    continue
                keys.extend(self._map_char(ch))
            if got:
                break
            if time.time() >= end:
                break
            time.sleep(0.008)
        return keys

    # ---- POSIX ----
    # 单独按 Esc 时终端只发一个 0x1B，它和方向键等转义序列的前缀完全一样。
    # 不能一直等后续字节（那样 Esc 永远出不来，按下去毫无反应），
    # 也不能立刻当成 Esc（快速按方向键会把 ESC 先吃掉）。
    # 折中：先等一小会儿，没凑齐就按 Esc 处理。
    ESC_WAIT = 0.04

    def _read_posix(self, timeout):
        import select
        keys = []
        r, _, _ = select.select([self.fd], [], [], timeout)
        if not r:
            return self._finish_lone_esc(keys)
        try:
            data = os.read(self.fd, 4096)
        except OSError:
            return ["EOF"]
        if not data:
            return ["EOF"]
        self.buf += data
        keys.extend(self._parse_posix())
        if self.buf == b"\x1b":
            # 只收到一个 ESC 前缀：短等一次凑齐序列，否则当成 Esc
            r2, _, _ = select.select([self.fd], [], [], self.ESC_WAIT)
            if r2:
                try:
                    more = os.read(self.fd, 64)
                except OSError:
                    more = b""
                if more:
                    self.buf += more
                    keys.extend(self._parse_posix())
        return self._finish_lone_esc(keys)

    def _finish_lone_esc(self, keys):
        """缓冲区里只剩一个 0x1B：说明是单独按的 Esc，不是序列前缀。"""
        if self.buf == b"\x1b":
            self.buf = b""
            keys.append("ESC")
        return keys

    _SEQ = [
        (b"\x1b[A", "UP"), (b"\x1b[B", "DOWN"), (b"\x1b[C", "RIGHT"), (b"\x1b[D", "LEFT"),
        (b"\x1bOA", "UP"), (b"\x1bOB", "DOWN"), (b"\x1bOC", "RIGHT"), (b"\x1bOD", "LEFT"),
        (b"\x1b[H", "HOME"), (b"\x1b[F", "END"), (b"\x1bOH", "HOME"), (b"\x1bOF", "END"),
        (b"\x1b[1~", "HOME"), (b"\x1b[4~", "END"), (b"\x1b[3~", "DELETE"),
        (b"\x1b[5~", "PGUP"), (b"\x1b[6~", "PGDN"),
        (b"\x1bOQ", "F2"), (b"\x1b[12~", "F2"),
        (b"\x1bOR", "F3"), (b"\x1b[13~", "F3"),
        (b"\x1b[15~", "F5"), (b"\x1b[17~", "F6"),
        (b"\x1b[21~", "F10"),
        (b"\x1b[Z", "BTAB"),
    ]

    def _parse_posix(self):
        keys = []
        while self.buf:
            b = self.buf
            if b[0] == 0x1B:
                if len(b) == 1:
                    break
                if b.startswith(b"\x1b[<"):
                    # SGR 鼠标：ESC [ < Cb ; Cx ; Cy (M|m)
                    end = -1
                    for i in range(3, len(b)):
                        if b[i] in (0x4D, 0x6D):
                            end = i
                            break
                    if end < 0:
                        break
                    keys.extend(self._parse_mouse(b[:end + 1]))
                    self.buf = b[end + 1:]
                    continue
                matched = False
                for seq, name in self._SEQ:
                    if b.startswith(seq):
                        keys.append(name)
                        self.buf = b[len(seq):]
                        matched = True
                        break
                if matched:
                    continue
                if any(seq.startswith(b) for seq, _ in self._SEQ):
                    break   # 可能是更长序列的前半段
                if b[1:2] in (b"[", b"O"):
                    # 未知 CSI/SS3 序列：跳到终止字节
                    i = 2
                    while i < len(b) and not (0x40 <= b[i] <= 0x7E):
                        i += 1
                    if i >= len(b):
                        break
                    keys.append("IGNORE")
                    self.buf = b[i + 1:]
                    continue
                keys.append("ESC")
                self.buf = b[1:]
                continue
            if b[0] < 0x20 or b[0] == 0x7F:
                keys.extend(self._map_control(b[0]))
                self.buf = b[1:]
                continue
            # 普通字符：取到下一个控制字节为止
            i = 1
            while i < len(b) and b[i] >= 0x20 and b[i] != 0x7F:
                i += 1
            chunk = b[:i]
            self.buf = b[i:]
            text = self.decoder.decode(chunk, final=False)
            keys.extend(list(text))
        return [k for k in keys if k != "IGNORE"]

    @staticmethod
    def _parse_mouse(seq: bytes):
        """解析 SGR 鼠标序列，只关心滚轮。"""
        try:
            body = seq[3:-1].decode("ascii", "replace")
            cb = int(body.split(";")[0])
        except (ValueError, IndexError):
            return []
        if cb & 64:                    # 64/65 = 滚轮上/下
            return ["WHEEL_UP" if (cb & 1) == 0 else "WHEEL_DOWN"]
        return []                      # 点击等忽略

    def _map_control(self, code):
        if code == 0x0D:
            return ["ENTER"]
        if code in (0x0A,):
            return ["ENTER"]
        if code in (0x08, 0x7F):
            return ["BACKSPACE"]
        if code == 0x09:
            return ["TAB"]
        if code == 0x1B:
            return ["ESC"]
        if 0x01 <= code <= 0x1A:
            return ["CTRL_" + chr(ord("A") + code - 1)]
        return []

    def _map_char(self, ch):
        if ch == "\r" or ch == "\n":
            return ["ENTER"]
        if ch in ("\x08", "\x7f"):
            return ["BACKSPACE"]
        if ch == "\t":
            return ["TAB"]
        if ch == "\x1b":
            return ["ESC"]
        if len(ch) == 1 and 0x01 <= ord(ch) <= 0x1A:
            return ["CTRL_" + chr(ord("A") + ord(ch) - 1)]
        return [ch]

    def read(self, timeout=0.05):
        if self.win:
            if self.console is not None:
                return self.console.read(timeout)
            return self._read_win(timeout)
        return self._read_posix(timeout)


class FilePicker(object):
    """终端内置的文件选择器：不依赖任何 GUI，SSH 里也能用。

        ↑↓/PgUp/PgDn   移动
        Enter          进入目录 / 发送当前文件
        Space          标记（可标记多个文件，也可以直接标记整个文件夹）
        F9             发送已标记的项
        Backspace      上一级（Windows 盘符根目录再按一次 = 回到「此电脑」选盘）
        Esc            取消

    Windows 上多了一个「此电脑」层级：在 `D:\\` 这种盘符根目录时，
    列表第一项是 `..  此电脑`，进去就是盘符列表，可以换到别的磁盘。
    """

    DRIVES = "::drives"      # 特殊 path：显示盘符列表（此电脑）

    def __init__(self, start_dir):
        start = os.path.abspath(os.path.expanduser(start_dir or os.getcwd()))
        if not os.path.isdir(start):
            start = os.path.expanduser("~")
        self.path = start
        self.drives_mode = False
        self.sel = 0
        self.scroll = 0
        self.marked = []
        self.entries = []
        self.error = ""
        self.reload()

    def reload(self, keep_name=""):
        items = []
        if self.drives_mode:
            self.error = ""
            for root in list_drives():
                items.append((root, root, "drive"))
            if not items:
                self.error = "没有找到可用的磁盘"
            self.entries = items
            self.sel = 0
            self.scroll = 0
            return
        parent = os.path.dirname(self.path)
        if parent and parent != self.path:
            items.append(("..", parent, "up"))
        elif IS_WINDOWS:
            # 盘符根目录：再上一级就是「此电脑」，可以换盘
            items.append(("..  此电脑", self.DRIVES, "up"))
        dirs, files = [], []
        try:
            names = os.listdir(self.path)
        except OSError as e:
            names = []
            self.error = str(e)
        else:
            self.error = ""
        for n in names:
            if n.startswith("."):
                continue
            full = os.path.join(self.path, n)
            try:
                isdir = os.path.isdir(full)
            except OSError:
                continue
            dirs.append((n + "/", full, "dir")) if isdir else \
                files.append((n, full, "file"))
        dirs.sort(key=lambda x: x[0].lower())
        files.sort(key=lambda x: x[0].lower())
        items.extend(dirs)
        items.extend(files)
        self.entries = items
        self.sel = 0
        if keep_name:
            for i, it in enumerate(items):
                if it[0] == keep_name:
                    self.sel = i
                    break
        self.sel = max(0, min(self.sel, max(0, len(items) - 1)))
        self.scroll = 0

    def current(self):
        if 0 <= self.sel < len(self.entries):
            return self.entries[self.sel]
        return None

    def title(self) -> str:
        return "此电脑（选择磁盘）" if self.drives_mode else self.path

    def _enter_dir(self, path):
        if path == self.DRIVES:
            self.drives_mode = True
            self.reload()
            return
        self.drives_mode = False
        self.path = path
        self.reload()

    def _go_up(self):
        if self.drives_mode:
            return
        parent = os.path.dirname(self.path)
        if parent and parent != self.path:
            child = os.path.basename(self.path) + "/"
            anchor = ".." if child == "/" else child
            self.path = parent
            self.reload(keep_name=anchor)
        elif IS_WINDOWS:
            self._enter_dir(self.DRIVES)

    def handle(self, key):
        entries = self.entries
        if key == "UP":
            self.sel = max(0, self.sel - 1)
        elif key == "DOWN":
            self.sel = min(max(0, len(entries) - 1), self.sel + 1)
        elif key == "PGUP":
            self.sel = max(0, self.sel - 10)
        elif key == "PGDN":
            self.sel = min(max(0, len(entries) - 1), self.sel + 10)
        elif key == "BACKSPACE":
            self._go_up()
        elif key == "ENTER":
            cur = self.current()
            if not cur:
                return None
            name, full, kind = cur
            if kind in ("up", "dir", "drive"):
                self._enter_dir(full)
                return None
            targets = [full]
            for p in self.marked:
                if p not in targets:
                    targets.append(p)
            return ("send", targets)
        elif key == " ":
            cur = self.current()
            if cur and cur[2] in ("file", "dir"):
                if cur[1] in self.marked:
                    self.marked.remove(cur[1])
                else:
                    self.marked.append(cur[1])
        elif key == "F9":
            if self.marked:
                return ("send", list(self.marked))
            cur = self.current()
            if cur and cur[2] == "file":
                return ("send", [cur[1]])
        elif key == "ESC":
            return ("close", None)
        return None


class Tui(object):
    """交互式终端界面：左侧好友列表，右侧聊天窗口。"""

    def __init__(self, cfg, args):
        self.cfg = cfg
        self.events = queue.Queue()
        self.console = make_console(cfg, args.no_color, sink=self.events.put)
        self.node = Node(cfg, self.console)
        self.keys = KeyReader()
        self.peers = []
        self.sel = 0
        self.msgs = {}
        self.unread = {}
        self.input = []
        self.cursor = 0
        self.picker = None
        self._last_picker_dir = os.getcwd()
        self.scroll = 0
        self._max_scroll = 0
        self.mouse = bool((cfg.get("ui", {}) or {}).get("mouse_wheel", True))
        self.busy = ""
        self.status = ""
        self.quit = False
        self.dirty = True
        self._last_size = (0, 0)
        self._last_draw = 0.0
        # 本地聊天记录
        self.history = getattr(self.node, "history", None)
        self._db_peers = []
        self._db_keys = {}          # 会话身份 -> 该会话出现过的 [(proto, key)]
        self._loaded = set()
        self._history_max_id = self.history.latest_id() if self.history else 0
        # 拖拽/粘贴进来的一段字符：先攒一下，确认是磁盘上的路径再自动加 @
        self._drop_chars = []
        self._drop_deadline = 0.0

    # ---------------- 数据 ----------------

    def load_history_peers(self):
        """把数据库里出现过的联系人补进列表（离线也能翻记录）。

        同一个人可能先走 v1、后来走 v2，也可能换过网卡；数据库里是几行，
        这里交给 Node 的归并逻辑合成一条。
        """
        if not self.history:
            return
        try:
            rows = self.history.peers()
        except Exception as e:
            LOG.debug("读取历史联系人失败: %s", e)
            return
        allp = []
        for row in rows:
            p = Peer(row["proto"], row["peer_key"],
                     row["name"] or "",
                     row["host"] or "", row["platform"] or "",
                     row["ip"] or "", int(row["port"] or 0))
            p.last_seen = 0.0     # 历史联系人按离线处理
            p.timeout = 60
            if row["ip"]:
                p.ips = {row["ip"]: 0.0}
            allp.append(p)
        try:
            # 历史好友也参与归并，才能和在线时是同一条会话
            self.node.register_known_peers(allp)
        except Exception as e:
            LOG.debug("登记历史好友失败: %s", e)
        groups = {}
        for p in allp:
            groups.setdefault(peer_identity(p), []).append(p)
        peers = []
        keys = {}
        for ident, items in groups.items():
            items.sort(key=lambda p: (-proto_rank(p.proto), p.proto))
            rep = items[0]
            rep.last_seen = 0.0
            rep.timeout = 60
            peers.append(rep)
            keys[ident] = [(p.proto, p.key) for p in items]
        self._db_peers = peers
        self._db_keys = keys
        self.dirty = True

    def history_keys(self, peer) -> list:
        """一个会话可能对应的全部 (proto, key)：两代协议的记录都算同一个人。"""
        if peer is None:
            return []
        keys = []
        for m in self.node.group_members(peer):
            keys.append((m.proto, m.key))
        for kv in self._db_keys.get(peer_identity(peer), []):
            keys.append(tuple(kv))
        keys.append((peer.proto, peer.key))
        out = []
        for kv in keys:
            if kv and kv[0] and kv[1] and kv not in out:
                out.append(kv)
        return out

    def ensure_loaded(self, peer):
        """第一次切到某个好友时，从数据库把最近记录读进内存。"""
        if not self.history or peer is None:
            return
        key = self.key_of(peer)
        if key in self._loaded:
            return
        self._loaded.add(key)
        try:
            rows = self.history.recent_multi(self.history_keys(peer), limit=200,
                                             max_id=self._history_max_id)
        except Exception as e:
            LOG.debug("读取聊天记录失败: %s", e)
            return
        if not rows:
            return
        items = []
        for r in rows:
            ts = float(r.get("ts") or 0)
            lt = time.localtime(ts)
            if r["kind"] == "text":
                who = "我" if r["direction"] == "out" else (r["peer_name"] or peer.label())
                info = {"who": who, "text": r["content"] or "", "kind": "msg"}
            elif r["kind"] == "file":
                if r["direction"] == "out":
                    text = "已发送 %s" % (r["file_name"] or "")
                else:
                    text = "已接收 %s → %s" % (r["file_name"] or "", r["file_path"] or "")
                info = {"who": "", "text": text, "kind": "sys"}
            else:
                info = {"who": "", "text": r["content"] or "", "kind": "err"}
            item = {"t": time.strftime(self.console.time_format, lt),
                    "date": time.strftime("%Y-%m-%d", lt), "ts": ts}
            item.update(info)
            items.append(item)
        self.msgs[key] = items + self.msgs.get(key, [])
        # 刚切换到这个会话时消息是后补的：必须重画，否则会先看到「还没有聊天记录」
        self.dirty = True

    def refresh_peers(self):
        old = [self.key_of(p) for p in self.peers]
        merged = {}
        for p in self.node.peers():          # Node 已经按身份归并，优先 v2
            merged[self.key_of(p)] = p
        for p in self._db_peers:
            k = self.key_of(p)
            if k not in merged:
                merged[k] = p
        peers = list(merged.values())
        peers.sort(key=lambda p: (not p.online, p.name.lower(), p.ip))
        self.peers = peers
        if old != [self.key_of(p) for p in peers]:
            self.dirty = True
        if self.sel >= len(self.peers):
            self.sel = max(0, len(self.peers) - 1)

    def current(self):
        if 0 <= self.sel < len(self.peers):
            return self.peers[self.sel]
        return None

    @staticmethod
    def key_of(peer):
        """会话标识：同一个人在两代协议下共用同一个会话。"""
        if peer is None:
            return None
        return peer_identity(peer)

    def append(self, key, who, text, kind="msg"):
        ts = time.time()
        lt = time.localtime(ts)
        item = {"t": time.strftime(self.console.time_format, lt),
                "date": time.strftime("%Y-%m-%d", lt),
                "ts": ts, "who": who, "text": text, "kind": kind}
        self.msgs.setdefault(key, []).append(item)
        if len(self.msgs[key]) > 2000:
            del self.msgs[key][:1000]
        self.dirty = True

    # ---------------- 事件 ----------------

    def drain_events(self):
        changed = False
        while True:
            try:
                ev = self.events.get_nowait()
            except queue.Empty:
                break
            changed = True
            t = ev.get("type")
            if t in ("peer_new", "peer_bye"):
                self.refresh_peers()
            elif t == "msg":
                p = ev["peer"]
                self.append(self.key_of(p), p.label(), ev["text"])
                cur = self.current()
                if not cur or self.key_of(cur) != self.key_of(p):
                    self.unread[self.key_of(p)] = self.unread.get(self.key_of(p), 0) + 1
                else:
                    self.scroll = 0
            elif t == "sent":
                p = ev["peer"]
                self.append(self.key_of(p), "我", ev["text"])
                self.scroll = 0
            elif t in ("file_start", "file_end", "file_error", "sent_file"):
                p = ev.get("peer")
                key = self.key_of(p) if p is not None else None
                if t == "file_start":
                    text = "开始接收 %s（%s）" % (ev.get("name", ""),
                                                 human_size(ev.get("size", 0)))
                    kind = "sys"
                elif t == "file_end":
                    text = "已接收 %s → %s" % (ev.get("name", ""), ev.get("path", ""))
                    kind = "sys"
                elif t == "file_error":
                    text = "接收失败：%s" % ev.get("error", "")
                    kind = "err"
                else:
                    text = "已发送 %s" % ev.get("desc", "")
                    kind = "sys"
                if key is not None:
                    self.append(key, "", text, kind)
                    cur = self.current()
                    if t != "sent_file" and (not cur or self.key_of(cur) != key):
                        # 文件不是来自当前会话：打未读标记 + 底部提示
                        self.unread[key] = self.unread.get(key, 0) + 1
                        self.status = "%s：%s" % (p.label(), text)
                else:
                    self.status = text
            elif t in ("log", "warn", "error"):
                self.status = ev.get("text", "")
            elif t == "ui_error":
                msg = ev.get("text", "")
                cur = self.current()
                if cur:
                    self.append(self.key_of(cur), "", "发送失败：%s" % msg, "err")
                self.status = "错误：" + msg
        return changed

    # ---------------- 绘制 ----------------

    @staticmethod
    def _day_label(date_str: str) -> str:
        """日期分割线的文案：今天 / 昨天 / 2026年11月4日 星期三。"""
        try:
            d = time.strptime(date_str, "%Y-%m-%d")
        except (ValueError, TypeError):
            return date_str
        today = time.localtime()
        week = "一二三四五六日"[d.tm_wday]
        head = "%d年%02d月%02d日 星期%s" % (d.tm_year, d.tm_mon, d.tm_mday, week)
        if (d.tm_year, d.tm_yday) == (today.tm_year, today.tm_yday):
            return "今天  " + head
        yday = time.localtime(time.time() - 86400)
        if (d.tm_year, d.tm_yday) == (yday.tm_year, yday.tm_yday):
            return "昨天  " + head
        return head

    def _chat_lines(self, cur, width):
        """聊天区内容：按「日期」分组，跨天时插一条带日期的分割线。"""
        lines = []
        if not cur:
            lines.append((" 还没有选择好友。按 ↑↓ / Tab 选择，或等待对方上线。", "grey"))
            lines.append(("", ""))
            return lines
        head = " 与 %s (%s)  %s/%s" % (cur.label(), cur.ip,
                                      proto_label(self.node, cur),
                                      cur.platform or "?")
        lines.append((truncate_display(head, width), "bold"))
        last_date = None
        for m in self.msgs.get(self.key_of(cur), []):
            date = m.get("date") or ""
            if date and date != last_date:
                # 跨天了（或者是第一次显示）：加一条分割线写明是哪一天，
                # 否则只有时分秒，跨天会话会把不同天混在一起。
                text = " %s " % self._day_label(date)
                if disp_width(text) + 4 > width:
                    # 窗口太窄：退成 11-04 这样的短日期
                    try:
                        text = " %s " % time.strftime("%m-%d", time.strptime(date, "%Y-%m-%d"))
                    except (ValueError, TypeError):
                        text = " %s " % date
                if disp_width(text) + 2 > width:
                    text = ""
                side = max(0, (width - disp_width(text)) // 2)
                left_rule = "─" * side
                right_rule = "─" * max(0, width - side - disp_width(text))
                lines.append((truncate_display(left_rule + text + right_rule, width),
                              "grey"))
                last_date = date
            if m["kind"] == "msg":
                prefix = "[%s] %s: " % (m["t"], m["who"])
            else:
                prefix = "[%s] * " % m["t"]
            color = "grey" if m["kind"] == "sys" else ("red" if m["kind"] == "err" else "")
            # 行首补一个空格，所以正文按 width-1 折行，保证整行不超宽
            for ln in wrap_display(prefix + m["text"], max(4, width - 1)):
                lines.append((" " + ln, color))
        if len(lines) == 1:
            lines.append((" 还没有聊天记录。", "grey"))
        return lines

    def draw(self):
        cols, rows = tui_geometry((80, 24))
        # 每行都留出最后一格不写：终端在「写到最后一列」时进入延迟换行状态，
        # 再输出 \x1b[K 或换行就会真的折行，整屏上滚、顶部标题被顶掉。
        edge = max(20, cols - 1)
        left_w = max(20, min(34, edge // 3 + 8))
        right_w = max(20, edge - left_w - 1)
        body_h = max(4, rows - 3)
        cur = self.current()

        out = []

        # 顶栏
        title = " 传书 chuanshu %s" % __version__
        online = sum(1 for p in self.peers if p.online)
        right = "我: %s   在线 %d " % (self.node.identity.name, online)
        gap = max(1, edge - disp_width(title) - disp_width(right))
        out.append(self.console.c(title, "bold") + " " * gap + self.console.c(right, "grey"))

        # 左栏
        left = [(" 好友 (%d)" % len(self.peers), "bold")]
        for i, p in enumerate(self.peers):
            mark = ">" if i == self.sel else " "
            line = " %s %s  %s" % (mark, p.label(), p.ip)
            if self.unread.get(self.key_of(p)):
                line = truncate_display(line, left_w - 2) + " *"
            color = "cyan" if i == self.sel else ("grey" if not p.online else "")
            left.append((truncate_display(line, left_w), color))

        # 右栏
        if self.picker is not None:
            chat = self._picker_lines(right_w - 2, body_h)
        else:
            chat = self._chat_lines(cur, right_w - 2)

            visible = body_h
            total = len(chat)
            self._max_scroll = max(0, total - visible)
            self.scroll = max(0, min(self.scroll, self._max_scroll))
            if self.scroll and chat:
                # 标题行尾部提示已上翻多少行（纯文本，避免影响宽度计算）
                head, head_color = chat[0]
                chat[0] = (head + "   ↑%d 行" % self.scroll, head_color)
            if self._max_scroll:
                end = total - self.scroll
                start = max(0, end - visible)
                chat = chat[start:end]
                if not chat:
                    chat = [("", "")]

        for r in range(body_h):
            cell_left, color_l = left[r] if r < len(left) else ("", "")
            cell_right, color_r = chat[r] if r < len(chat) else ("", "")
            left_txt = pad_display(cell_left, left_w)
            if color_l:
                left_txt = self.console.c(left_txt, color_l)
            right_txt = pad_display(cell_right, right_w)
            if color_r:
                right_txt = self.console.c(right_txt, color_r)
            out.append(left_txt + self.console.c("│", "grey") + right_txt)

        # 输入行
        line_text = "".join(self.input)
        fs_mode = line_text.lstrip().startswith("@") or " @" in line_text
        prompt = " 发送文件: " if fs_mode else " 输入: "
        avail = max(10, edge - disp_width(prompt) - 1)
        start = 0
        while start < self.cursor and disp_width("".join(self.input[start:self.cursor])) > avail - 1:
            start += 1
        shown = truncate_display("".join(self.input[start:]), avail)
        out.append(self.console.c(prompt, "yellow") + shown)
        cursor_col = 1 + disp_width(prompt) + disp_width("".join(self.input[start:self.cursor]))
        cursor_col = max(1, min(cols, cursor_col))

        # 底栏
        if self.picker is not None:
            hints = [" ↑↓选择 Enter进入/发送 Space标记 F9发送标记 Esc取消 ",
                     " ↑↓ Enter Space F9 Esc取消 ",
                     " ↑↓ Enter Space Esc "]
        else:
            hints = [" ↑↓选人  Tab/Shift+Tab切换  Enter发送  @路径/拖入文件  F2选文件  F5刷新  Ctrl+X退出 ",
                     " ↑↓选人 Tab切换 Enter发送 @路径 F2选文件 Ctrl+X退出 ",
                     " ↑↓ Tab Enter @路径 Ctrl+X "]
        hint = hints[0]
        if self.busy:
            hint = " %s " % self.busy
        elif self.status:
            hint = " %s " % self.status
        else:
            for cand in hints:
                hint = cand
                if disp_width(cand) <= cols - 1:
                    break
        # 最后一行不要写满整宽：写满最后一格可能触发终端自动换行，
        # 整屏再往下滚一行，顶部标题就看不见了。
        out.append(self.console.c(truncate_display(hint, max(1, cols - 1)), "grey"))

        buf = "\x1b[?25l\x1b[H"
        for i, line in enumerate(out):
            buf += line + "\x1b[K"
            if i != len(out) - 1:
                buf += "\r\n"
        buf += "\x1b[%d;%dH\x1b[?25h" % (rows - 1, max(1, min(cols, cursor_col)))
        sys.stdout.write(buf)
        sys.stdout.flush()
        self._last_size = (cols, rows)
        self._last_draw = time.time()
        self.dirty = False

    # ---------------- 文件选择器 ----------------

    def open_picker(self):
        self.picker = FilePicker(self._last_picker_dir)
        self.dirty = True

    def _picker_key(self, key):
        res = self.picker.handle(key)
        self.dirty = True
        if not self.picker.drives_mode:
            self._last_picker_dir = self.picker.path   # 下次 F2 从这儿开始
        if res is None:
            return
        action, payload = res
        self._last_picker_dir = self.picker.path
        if action == "close":
            self.picker = None
            return
        if action == "send":
            self.picker = None
            cur = self.current()
            if not cur:
                self.status = "请先选择好友"
                return
            target = "%s:%d" % (cur.ip, cur.port)
            self._bg("传输中 ...", self.node.send_paths, target, list(payload), cur.proto)

    def _picker_lines(self, width, height):
        p = self.picker
        lines = [(" 选择要发送的文件/文件夹   已标记 %d" % len(p.marked), "bold"),
                 (" " + p.title(), "grey")]
        if p.error:
            lines.append((" 无法读取: " + p.error, "red"))
        body = height - len(lines)
        if body > 0:
            if p.sel < p.scroll:
                p.scroll = p.sel
            elif p.sel >= p.scroll + body:
                p.scroll = p.sel - body + 1
            p.scroll = max(0, p.scroll)
            for i in range(p.scroll, min(len(p.entries), p.scroll + body)):
                name, full, kind = p.entries[i]
                mark = "*" if full in p.marked else " "
                pointer = ">" if i == p.sel else " "
                if kind in ("up", "dir", "drive"):
                    label = name
                else:
                    try:
                        label = pad_display(name, max(8, width - 18)) + human_size(os.path.getsize(full))
                    except OSError:
                        label = name
                color = "cyan" if i == p.sel else ("yellow" if full in p.marked else "")
                lines.append((truncate_display(" %s %s %s" % (pointer, mark, label), width), color))
        while len(lines) < height:
            lines.append(("", ""))
        return lines[:height]

    # ---------------- 操作 ----------------

    def _bg(self, label, fn, *a):
        def worker():
            self.busy = label
            self.dirty = True
            try:
                fn(*a)
            except Exception as e:
                self.events.put({"type": "ui_error", "text": str(e)})
            finally:
                self.busy = ""
                self.dirty = True
        threading.Thread(target=worker, daemon=True).start()

    def send_current_text(self):
        cur = self.current()
        text = "".join(self.input).strip()
        self.input = []
        self.cursor = 0
        if not cur:
            self.status = "请先选择好友"
            return
        if not text:
            return
        # 支持「你好 @a.txt @b.pdf」：文字和多个文件/文件夹一起发
        head, items = split_text_paths(text)
        target = "%s:%d" % (cur.ip, cur.port)
        if not items:
            self._bg("发送中 ...", self.node.send_text, target, head or text, cur.proto)
            return
        paths, bad = self.resolve_paths(items)
        if paths is None:
            # 含空格的路径没加引号时，再按「相邻几段拼起来正好存在」试一次
            paths = self._existing_paths(" ".join(items))
        if paths is None:
            self.status = "路径不存在：%s" % bad
            return
        if not paths:
            self.status = "没有识别到路径"
            return
        if head:
            self._bg("发送中 ...", self._send_text_and_paths, head, target, paths, cur.proto)
        else:
            self._bg("传输中 ...", self.node.send_paths, target, paths, cur.proto)

    def _send_text_and_paths(self, text, target, paths, proto):
        """文字和多文件一起发：先发文字，再把所有文件/文件夹一次性发过去。"""
        self.node.send_text(target, text, proto)
        self.node.send_paths(target, paths, proto)

    @staticmethod
    def resolve_paths(items):
        """把路径字符串转成绝对路径；返回 (列表, 不存在的那个)；不存在时列表为 None。"""
        paths = []
        for item in items:
            p = os.path.abspath(os.path.expanduser(item))
            if not os.path.exists(p):
                return None, p
            if p not in paths:
                paths.append(p)
        return paths, ""

    def send_paths_arg(self, raw, cur):
        if not raw:
            self.status = "用法：@文件或文件夹路径（多个用空格分隔，含空格请加引号）"
            return
        paths, bad = self.resolve_paths(split_paths_arg(raw))
        if paths is None:
            self.status = "路径不存在：%s" % bad
            return
        if not paths:
            self.status = "没有识别到路径"
            return
        target = "%s:%d" % (cur.ip, cur.port)
        self._bg("传输中 ...", self.node.send_paths, target, paths, cur.proto)

    # ---------------- 拖拽 / 粘贴进来的文件路径 ----------------

    _DROP_MIN_CHARS = 6      # 一次读到这么多字符才像“拖/粘进来一段路径”

    def feed_keys(self, keys):
        """把一次读到的按键喂给界面，顺便识别拖进来的文件路径。

        终端里把文件拖进来，其实就是往里“粘贴”了一段路径文本
        （含空格时通常带引号）。这里先攒一小会儿，确认整段确实是磁盘上
        存在的路径，就自动在前面补上 @，多个文件自动变成多路径。

        注意：只有「可打印字符」才会被攒起来。Esc / 回车之类的控制键
        必须立刻生效，否则用户按 Esc 会感觉「没反应」。
        """
        if self.quit or not keys:
            return
        # 先处理非打印键（含 Esc），再处理字符攒批，避免控制键被延迟
        printable = all(len(k) == 1 and k.isprintable() for k in keys)
        if not printable and self._drop_chars:
            self._flush_drop()
        if not printable:
            for k in keys:
                self.handle_key(k)
            return
        if self.picker is None and (self._drop_chars
                                    or len(keys) >= self._DROP_MIN_CHARS):
            # 长路径可能被拆成几批，先攒着，等这一阵字符停下来再判断
            self._drop_chars.extend(keys)
            self._drop_deadline = time.time() + 0.3
            return
        if self._drop_chars:
            self._flush_drop()
        for k in keys:
            self.handle_key(k)

    def tick_drop(self):
        """攒了一段时间没有后续字符：把攒下的内容落地。"""
        if self._drop_chars and time.time() >= self._drop_deadline:
            self._flush_drop()

    def _flush_drop(self):
        chars = self._drop_chars
        self._drop_chars = []
        self._drop_deadline = 0.0
        if not chars:
            return
        paths = self._existing_paths("".join(chars))
        if paths:
            self.insert_paths(paths)
            return
        for ch in chars:          # 只是普通粘贴：原样插到光标处
            self.input.insert(self.cursor, ch)
            self.cursor += 1
        self.dirty = True

    @staticmethod
    def _existing_paths(text):
        """整段是不是「一个或多个真实存在的路径」；是则返回绝对路径列表。

        拖拽时有的终端给带空格的路径加引号，有的不加，所以这里允许
        「把相邻几段拼起来正好是磁盘上的路径」（从长到短依次尝试）。
        """
        text = (text or "").strip()
        if not text:
            return None
        whole = os.path.abspath(os.path.expanduser(text.strip('"').strip("'")))
        if os.path.exists(whole):
            return [whole]
        tokens = split_paths_arg(text)
        if not tokens:
            return None
        paths = []
        i = 0
        while i < len(tokens):
            hit = None
            for j in range(len(tokens), i, -1):
                cand = os.path.abspath(os.path.expanduser(" ".join(tokens[i:j])))
                if os.path.exists(cand):
                    hit = (cand, j)
                    break
            if hit is None:
                return None
            if hit[0] not in paths:
                paths.append(hit[0])
            i = hit[1]
        return paths

    def insert_paths(self, paths):
        """把识别到的路径插进输入行，并自动补上 @（多个文件一起发）。"""
        blob = " ".join(quote_path_arg(p) for p in paths)
        cur = "".join(self.input)
        if not cur.strip():
            self.input = list("@" + blob)
        else:
            sep = "" if cur.endswith((" ", "\t")) else " "
            if cur.rstrip().startswith("@") or cur.rstrip().endswith("@"):
                self.input = list(cur + sep + blob)
            else:
                self.input = list(cur + sep + "@" + blob)
        self.cursor = len(self.input)
        self.status = "已加入 %d 个路径，Enter 发送" % len(paths)
        self.dirty = True

    def handle_key(self, key):
        cur = self.current()
        if key in ("CTRL_Q", "CTRL_X", "CTRL_C", "EOF", "F10"):
            self.quit = True
            return
        if key == "RESIZE":
            self.dirty = True
            return
        if key == "CTRL_L":
            sys.stdout.write("\x1b[2J")
            self.dirty = True
            return
        if self.picker is not None:
            self._picker_key(key)
            return
        if key == "F5":
            self.node.send_hello()
            self.status = "已重新广播上线包"
            self.dirty = True
            return
        if key in ("F2", "F3"):
            self.open_picker()
            return
        if key == "ESC":
            self.input = []
            self.cursor = 0
            self._drop_chars = []
            self._drop_deadline = 0.0
            self.scroll = 0
            self.status = ""
            self.dirty = True
            return
        if key in ("UP", "DOWN"):
            if self.peers:
                self.sel = (self.sel + (1 if key == "DOWN" else -1)) % len(self.peers)
                self.scroll = 0
                self.dirty = True
            return
        if key in ("TAB", "BTAB"):
            if self.peers:
                step = -1 if key == "BTAB" else 1
                self.sel = (self.sel + step) % len(self.peers)
                self.scroll = 0
                self.dirty = True
            return
        if key in ("PGUP", "PGDN", "WHEEL_UP", "WHEEL_DOWN"):
            cols, rows = tui_geometry((80, 24))
            if key in ("PGUP", "PGDN"):
                step = max(3, rows - 6)          # 整页
            else:
                step = 3                          # 滚轮一格 3 行
            if key in ("PGUP", "WHEEL_UP"):
                self.scroll = min(self.scroll + step, self._max_scroll)
            else:
                self.scroll = max(0, self.scroll - step)
            self.dirty = True
            return
        if key == "ENTER":
            self.send_current_text()
            self.scroll = 0
            self.dirty = True
            return
        if key == "BACKSPACE":
            if self.cursor > 0:
                del self.input[self.cursor - 1]
                self.cursor -= 1
            self.dirty = True
            return
        if key == "DELETE":
            if self.cursor < len(self.input):
                del self.input[self.cursor]
            self.dirty = True
            return
        if key == "LEFT":
            self.cursor = max(0, self.cursor - 1)
            self.dirty = True
            return
        if key == "RIGHT":
            self.cursor = min(len(self.input), self.cursor + 1)
            self.dirty = True
            return
        if key == "HOME":
            self.cursor = 0
            self.dirty = True
            return
        if key == "END":
            self.cursor = len(self.input)
            self.dirty = True
            return
        if key == "CTRL_U":
            self.input = []
            self.cursor = 0
            self.dirty = True
            return
        if key == "CTRL_W":
            while self.cursor > 0 and self.input[self.cursor - 1] == " ":
                del self.input[self.cursor - 1]
                self.cursor -= 1
            while self.cursor > 0 and self.input[self.cursor - 1] != " ":
                del self.input[self.cursor - 1]
                self.cursor -= 1
            self.dirty = True
            return
        if len(key) == 1 and key.isprintable():
            self.input.insert(self.cursor, key)
            self.cursor += 1
            self.dirty = True

    # ---------------- 主循环 ----------------

    def run(self):
        self.console.sink = self.events.put
        self.node.start()
        self.load_history_peers()
        self.refresh_peers()
        if self.node.unavailable:
            self.status = "端口被占用：%s（本机传书在运行？）" % "、".join(self.node.unavailable)
        self.node.send_hello()
        self.keys.enable(mouse=self.mouse)
        # 先把视窗和光标拉回左上角，再进备用缓冲区并清屏：
        # 否则 cmd 里光标停在缓冲区底部，第一屏会从底部开始画，顶部被顶掉。
        _reset_console_viewport()
        sys.stdout.write("\x1b[?1049h\x1b[2J")
        try:
            while not self.quit:
                if self.drain_events():
                    pass
                self.refresh_peers()
                self.ensure_loaded(self.current())
                self.feed_keys(self.keys.read(0.05))
                self.tick_drop()
                # 按键里可能刚切换了会话：先把新会话的聊天记录补上再画，
                # 否则会闪一帧「还没有聊天记录」。
                self.ensure_loaded(self.current())
                size = tui_geometry((80, 24))
                if size != self._last_size:
                    sys.stdout.write("\x1b[2J")
                    self.dirty = True
                if self.dirty or (time.time() - self._last_draw) > 1.0:
                    self.draw()
        except KeyboardInterrupt:
            pass
        finally:
            sys.stdout.write("\x1b[?25h\x1b[?1049l")
            sys.stdout.flush()
            self.keys.disable()
            self.node.stop()
        return 0


def cmd_tui(cfg, args):
    if not sys.stdin.isatty() or not sys.stdout.isatty():
        console = make_console(cfg, args.no_color)
        console.error("TUI 需要交互式终端；请直接在终端里运行，或改用 serve / chat。")
        return 2
    if not ensure_vt_windows():
        console = make_console(cfg, args.no_color)
        console.error("当前 Windows 控制台不支持 ANSI/VT，请改用 Windows Terminal 或 chat 模式。")
        return 2
    # TUI 会占用整个屏幕，日志必须写文件，否则会打乱界面
    log_cfg = cfg.setdefault("log", {})
    level = log_cfg.get("level", "warning")
    if level not in ("debug", "info"):
        level = "info"
    log_cfg["level"] = level
    log_cfg["file"] = log_cfg.get("file") or os.path.join(config_home(), "chuanshu.log")
    setup_logging(level, log_cfg["file"],
                  float(log_cfg.get("max_mb", 2) or 0),
                  int(log_cfg.get("backup_count", 3) or 3))
    LOG.info("TUI 启动，日志: %s（单文件上限 %.1f MB，保留 %d 个）",
             log_cfg["file"], float(log_cfg.get("max_mb", 2) or 0),
             int(log_cfg.get("backup_count", 3) or 3))
    return Tui(cfg, args).run()


# ============================================================================
# 13. 自检
# ============================================================================


def _wait_until(cond, timeout=5.0, interval=0.05):
    end = time.time() + timeout
    while time.time() < end:
        try:
            if cond():
                return True
        except Exception:
            pass
        time.sleep(interval)
    return False


def _read_file(path):
    with open(path, "rb") as f:
        return f.read()


def _pick_free_ports(count, kind=socket.SOCK_STREAM):
    """挑选若干当前空闲的端口（自检用，避免和正在运行的传书冲突）。"""
    holders = []
    ports = []
    try:
        for _ in range(count):
            s = socket.socket(socket.AF_INET, kind)
            s.bind(("127.0.0.1", 0))
            ports.append(s.getsockname()[1])
            holders.append(s)
    finally:
        for s in holders:
            s.close()
    return ports


def cmd_selftest(cfg, args):
    console = make_console(cfg, args.no_color)
    silent = make_console(cfg, True, sink=lambda ev: None)
    failed = []

    def check(name, fn):
        try:
            fn()
            console.ok(name)
        except Exception as e:
            failed.append(name)
            console.error("%s -> %s" % (name, e))

    # ---------------- 单元检查 ----------------
    def t_v1_frame():
        frame = v1_text_frame("你好".encode("utf-8"))
        assert frame.startswith(b"A0A1"), frame[:8]
        assert frame.endswith(b"A0A9"), frame[-8:]
        n = int(frame[4:13], 16)
        assert n == len("你好".encode("utf-8")), n
        assert frame[13:13 + n] == "你好".encode("utf-8")

    def t_v1_header():
        h = v1_file_header(1000, 20, "a.txt".encode("utf-8"))
        assert h[:4] == b"A0A2"
        assert int(h[4:13], 16) == 1000
        assert int(h[13:22], 16) == 20
        assert int(h[22:31], 16) == 5
        assert h[31:] == b"a.txt"

    def t_v2_packet():
        body = b"x" * 100
        pkt = v2_pack({b"uuid": "abc", b"type": "0", b"body_size": "100"}, body)
        assert len(pkt) == V2_PACKET_SIZE, len(pkt)
        h, b = v2_parse(pkt)
        assert h[b"uuid"] == b"abc"
        assert h[b"body_size"] == b"100"
        assert b == body

    def t_v2_big():
        body = b"y" * V2_MAX_BODY
        pkt = v2_pack({b"body_size": str(len(body))}, body)
        assert len(pkt) == V2_PACKET_SIZE
        h, b = v2_parse(pkt)
        assert b == body
        try:
            v2_pack({b"body_size": "1"}, b"z" * V2_PACKET_SIZE)
            raise AssertionError("超长包应当报错")
        except ProtErr:
            pass

    def t_sanitize():
        assert sanitize_component("a/b\\c") == "a_b_c"
        assert sanitize_component("") == "_"
        assert sanitize_component("a:b*c?d") in ("a_b_c_d", "a:b*c?d")
        parts = split_rel_path("../../x/y")
        assert parts == ["_", "_", "x", "y"], parts
        base = os.path.join(os.sep, "tmp", "base")
        p = safe_join(base, "../../etc/passwd")
        expect = os.path.join(os.path.abspath(base), "_", "_", "etc", "passwd")
        assert os.path.normcase(p) == os.path.normcase(expect), (p, expect)
        assert safe_join(base, "") == ""

    def t_display():
        assert disp_width("中文a") == 5
        assert truncate_display("中文abc", 5) == "中文a"
        assert wrap_display("abcdef", 3) == ["abc", "def"]
        assert pad_display("中文", 6) == "中文  "

    def t_identity():
        ident = Identity.build(deep_merge(DEFAULT_CONFIG, {
            "identity": {"name": "测试", "host": "h1", "mac": "02:00:00:00:00:01",
                         "uuid": "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"}}))
        sig = ident.signature_v1()
        parts = sig.split(" ")
        assert len(parts) == 5 and parts[0] == APP_NAME, sig
        hello = ident.hello_v2("192.168.1.2", 39901)
        assert len(hello.split(" ")) == 6, hello

    def t_merge():
        node = Node(deep_merge(DEFAULT_CONFIG, {"history": {"enabled": False}}), silent)
        try:
            v1 = node._register_v1_peer("合并测试", "h1", "02:00:00:00:00:aa",
                                        "Linux", "10.0.0.7")
            v2 = node._register_v2_peer("uuid-merge", "10.0.0.7", name="合并测试",
                                        platform="Linux", port=39901)
            peers = node.peers()
            assert len(peers) == 1, [str(p) for p in peers]
            assert peers[0].proto == "v2", peers[0].proto
            assert node.canonical_peer(v1) is v2
            assert len(node.group_members(v1)) == 2
            assert [m.proto for m in node._candidates(v2)] == ["v2", "v1"]
            # 显式指定 v1 时不能被优化成 v2：v1 必须排在候选最前
            assert node._candidates(v1)[0].proto == "v1"
            assert node.resolve("合并测试").proto == "v2"
            assert node.resolve("合并测试", "v1").proto == "v1"
            assert len(node.all_peers()) == 2, "原始表应保留两条"
            node._remove_peer("v1", "02:00:00:00:00:aa")
            assert [p.label() for p in node.peers()] == ["合并测试"]
            for p in node.all_peers():
                p.last_seen = 0.0
            node._expire_peers()
            assert node.peers() == [], "过期后应清空"
        finally:
            node.stop()

    def t_multi_ip():
        """一个人多块网卡：只留一个会话、只显示一个 IP，别的地址当备用。"""
        node = Node(deep_merge(DEFAULT_CONFIG, {"history": {"enabled": False}}), silent)
        try:
            v1 = node._register_v1_peer("多网卡", "h1", "02:00:00:00:00:ab",
                                        "Linux", "10.0.0.7")
            v2 = node._register_v2_peer("uuid-multi", "192.168.1.9", name="多网卡",
                                         platform="Linux", port=39901)
            # 同一个 v1 又换了一块网卡广播：不能多出记录，也不能多出会话
            again = node._register_v1_peer("多网卡", "h1", "02:00:00:00:00:ab",
                                           "Linux", "172.16.0.4")
            assert again is v1
            view = node.peers()
            assert len(view) == 1, [str(p) for p in view]
            assert len(node.all_peers()) == 2, [str(p) for p in node.all_peers()]
            assert sorted(again.ip_list()) == ["10.0.0.7", "172.16.0.4"], again.ip_list()
            # 主地址只有一个，而且一定是它报过的地址之一
            assert view[0].ip in view[0].ip_list(), (view[0].ip, view[0].ip_list())
            # 连接候选覆盖所有网卡地址：主地址不通时自动换另一个
            cands = [(c.proto, c.ip) for c in node._candidates(v2)]
            assert ("v2", "192.168.1.9") in cands, cands
            assert ("v1", "10.0.0.7") in cands and ("v1", "172.16.0.4") in cands, cands
            # 用备用地址找人也落回同一个会话
            assert node.resolve("172.16.0.4").group == node.resolve("多网卡").group
            # 同协议两台机器：不合并
            node._register_v1_peer("多网卡", "h2", "02:00:00:00:00:ac", "Linux", "10.0.0.8")
            assert len(node.peers()) == 2, [str(p) for p in node.peers()]
        finally:
            node.stop()

    def t_day_divider():
        """跨天会话要加日期分割线；同一天只加一条。"""
        ui = object.__new__(Tui)
        ui.msgs = {}
        peer = Peer("v1", "02:00:00:00:00:0b", "日期测试", "", "Linux", "10.0.0.9")
        node = Node(deep_merge(DEFAULT_CONFIG, {"history": {"enabled": False}}), silent)
        try:
            ui.node = node
            ui.console = silent
            key = Tui.key_of(peer)
            ui.msgs[key] = [
                {"t": "23:59:59", "date": "2026-11-03", "who": "我", "text": "a", "kind": "msg"},
                {"t": "00:00:05", "date": "2026-11-04", "who": "对方", "text": "b", "kind": "msg"},
                {"t": "00:01:00", "date": "2026-11-04", "who": "我", "text": "c", "kind": "msg"},
            ]
            lines = ui._chat_lines(peer, 60)
            rules = [ln for ln, _ in lines if "──" in ln]
            assert len(rules) == 2, rules
            assert "2026年11月03日" in rules[0], rules[0]
            assert "2026年11月04日" in rules[1], rules[1]
            assert "星期" in rules[1], rules[1]
            # 文案：今天/昨天
            today = time.strftime("%Y-%m-%d")
            assert ui._day_label(today).startswith("今天"), ui._day_label(today)
            yday = time.strftime("%Y-%m-%d", time.localtime(time.time() - 86400))
            assert ui._day_label(yday).startswith("昨天"), ui._day_label(yday)
        finally:
            node.stop()

    def t_keys():
        """Esc 回到主菜单（清空输入和临时状态）；Shift+Tab 反向切会话。"""
        ui = object.__new__(Tui)
        ui.node = Node(deep_merge(DEFAULT_CONFIG, {"history": {"enabled": False}}), silent)
        try:
            ui.console = silent
            ui.peers = [Peer("v1", "a", "A"), Peer("v1", "b", "B"), Peer("v1", "c", "C")]
            ui.sel, ui.msgs, ui.unread = 0, {}, {}
            ui.input, ui.cursor = list("@D:\\临时\\某个文件.txt"), 3
            ui.picker, ui.scroll, ui.status, ui.busy = None, 5, "正在做什么", ""
            ui.dirty, ui.quit = False, False
            ui._drop_chars, ui._drop_deadline = list("abc"), 1.0
            ui.handle_key("ESC")
            assert ui.input == [] and ui.cursor == 0
            assert ui._drop_chars == [] and ui.status == "" and ui.scroll == 0
            # 攒着路径时按 Esc：也要立刻生效，不能被拖拽缓冲延迟
            ui._drop_chars, ui._drop_deadline = list("C:\\a.txt"), 1e18
            ui.input, ui.cursor = [], 0
            ui.feed_keys(["ESC"])
            assert ui._drop_chars == [] and ui.input == [], ui._drop_chars
            ui.handle_key("TAB")
            assert ui.sel == 1, ui.sel
            ui.handle_key("BTAB")
            assert ui.sel == 0, ui.sel
            ui.handle_key("BTAB")
            assert ui.sel == 2, "Shift+Tab 要能反向绕回去"
            ui.input, ui.cursor = list("hello"), 5
            ui.handle_key("ESC")
            assert ui.input == [] and ui.dirty
        finally:
            ui.node.stop()

    def t_layout():
        """小窗口下也不能顶掉第一行：每一屏的行数、行宽都要卡在窗口内。"""

        class _Out(object):
            def __init__(self):
                self.text = ""

            def write(self, t):
                self.text += t

            def flush(self):
                pass

        ui = object.__new__(Tui)
        ui.console = silent
        ui.node = Node(deep_merge(DEFAULT_CONFIG, {"history": {"enabled": False}}), silent)
        try:
            peer = Peer("v2", "uuid-layout", "布局测试", "", "Linux/UOS", "10.0.0.9", 39901)
            ui.peers = [peer]
            ui.sel, ui.unread, ui.picker = 0, {}, None
            ui.input, ui.cursor = [], 0
            ui.busy, ui.status, ui.scroll = "", "", 0
            ui._max_scroll = 0
            ui.msgs = {Tui.key_of(peer): [
                {"t": "23:59:59", "date": "2026-11-03", "who": "我",
                 "text": "跨天前的最后一句", "kind": "msg"},
                {"t": "00:00:05", "date": "2026-11-04", "who": "布局测试",
                 "text": "新的一天" * 20, "kind": "msg"},
            ]}
            old_geo, old_out = globals()["tui_geometry"], sys.stdout
            try:
                for cols, rows in ((80, 24), (100, 12), (46, 12), (200, 60)):
                    globals()["tui_geometry"] = (
                        lambda d=(80, 24), c=cols, r=rows: (c, r))
                    out = _Out()
                    sys.stdout = out
                    try:
                        ui.draw()
                    finally:
                        sys.stdout = old_out
                    plain = re.sub(r"\x1b\[[0-9;?]*[A-Za-z]",
                                   "", out.text.replace("\x1b[H", ""))
                    lines = plain.split("\r\n")
                    assert len(lines) == rows, (cols, rows, len(lines))
                    assert lines[0].startswith(" 传书 chuanshu"), lines[0]
                    assert max(disp_width(x) for x in lines) <= cols, (cols, rows)
                    # 最后一行必须是底栏提示，输入行在它上面
                    assert "Ctrl+X" in lines[-1], lines[-1]
                # 内容很长时会被滚动切成尾部，所以日期分割线单独看完整内容
                for w in (20, 26, 63, 160):
                    chat = ui._chat_lines(peer, w)
                    assert any("──" in ln for ln, _ in chat), (w, chat)
                    assert max(disp_width(ln) for ln, _ in chat) <= w, w
            finally:
                globals()["tui_geometry"] = old_geo
                sys.stdout = old_out
        finally:
            ui.node.stop()

    def t_escape_parse():
        """单独按 Esc 必须真的变成 ESC，不能卡在「等转义序列后续字节」上。"""
        if IS_WINDOWS:
            # Windows 走 ReadConsoleInputW，Esc 是独立按键事件，不涉及前缀歧义
            return
        r, w = os.pipe()
        try:
            kr = object.__new__(KeyReader)
            kr.fd, kr.buf = r, b""
            os.write(w, b"\x1b")
            keys = kr._read_posix(0.2)
            assert keys == ["ESC"], keys
            # 方向键是完整序列：不能被误判成 Esc
            os.write(w, b"\x1b[B")
            keys = kr._read_posix(0.2)
            assert keys == ["DOWN"], keys
            # 带修饰的方向键（Shift+Tab 之外的情况）也不能漏
            os.write(w, b"\x1b[Z")
            keys = kr._read_posix(0.2)
            assert keys == ["BTAB"], keys
        finally:
            os.close(r)
            os.close(w)

    def t_input_paths():
        d = tempfile.mkdtemp(prefix="chuanshu_paths_")
        try:
            f1 = os.path.join(d, "报告.txt")
            f2 = os.path.join(d, "my file.pdf")
            for p in (f1, f2):
                with open(p, "w") as f:
                    f.write("x")
            head, items = split_text_paths("@" + f1)
            assert head == "" and items == [f1], (head, items)
            head, items = split_text_paths("你好 @" + f1 + ' @"' + f2 + '"')
            assert head == "你好" and items == [f1, f2], (head, items)
            head, items = split_text_paths("mail me@x.com")
            assert head == "mail me@x.com" and items == [], (head, items)
            # 拖拽进来的路径（含空格且没加引号）也要能拼出来
            assert Tui._existing_paths(f1 + " " + f2) == [f1, f2]
            assert Tui._existing_paths("这不是路径") is None
            ui = object.__new__(Tui)
            ui.input, ui.cursor, ui.status, ui.dirty = [], 0, "", False
            ui.insert_paths([f1, f2])
            line = "".join(ui.input)
            assert line.startswith("@"), line
            head, items = split_text_paths(line)
            assert head == "" and items == [f1, f2], (line, items)
        finally:
            shutil.rmtree(d, ignore_errors=True)

    def t_picker_drives():
        d = tempfile.mkdtemp(prefix="chuanshu_pick_")
        try:
            deep = os.path.join(d, "a", "b")
            os.makedirs(deep)
            p = FilePicker(deep)
            for _ in range(30):
                if p.drives_mode:
                    break
                p.handle("BACKSPACE")
            if IS_WINDOWS:
                assert p.drives_mode, "盘符根目录应能回到「此电脑」"
                assert p.entries and p.entries[0][2] == "drive", p.entries
                assert list_drives(), "应能列出盘符"
                p.handle(" ")
                assert p.marked == [], "盘符不应被标记"
                drv = os.path.splitdrive(deep)[0] + "\\"
                idx = [i for i, e in enumerate(p.entries)
                       if e[1].upper() == drv.upper()][0]
                p.sel = idx
                p.handle("ENTER")
                assert not p.drives_mode and p.path.upper() == drv.upper(), p.path
                assert p.entries[0][1] == FilePicker.DRIVES, p.entries[0]
            else:
                assert not p.drives_mode and p.path == os.sep, p.path
        finally:
            shutil.rmtree(d, ignore_errors=True)

    check("v1 文本帧编码", t_v1_frame)
    check("v1 文件头编码", t_v1_header)
    check("v2 数据包编解码", t_v2_packet)
    check("v2 最大包/超长保护", t_v2_big)
    check("文件名与路径清洗", t_sanitize)
    check("中文宽度/折行", t_display)
    check("身份签名格式", t_identity)
    check("两代协议好友合并（v2 优先）", t_merge)
    check("多网卡多 IP 只算一个人", t_multi_ip)
    check("跨天会话日期分割线", t_day_divider)
    check("Esc 回菜单 / Shift+Tab 反向切换", t_keys)
    check("小窗口布局不丢顶部", t_layout)
    check("Esc 单独按键解析", t_escape_parse)
    check("拖入路径自动加 @（多文件）", t_input_paths)
    check("文件选择器：盘符根 → 此电脑 → 换盘", t_picker_drives)

    # ---------------- 端到端 ----------------
    tmp = tempfile.mkdtemp(prefix="chuanshu_selftest_")
    a_tcp = _pick_free_ports(2)
    b_tcp = _pick_free_ports(2)
    a_udp = _pick_free_ports(2, socket.SOCK_DGRAM)
    b_udp = _pick_free_ports(2, socket.SOCK_DGRAM)
    pa = Node(deep_merge(DEFAULT_CONFIG, {
        "identity": {"name": "自检发送端", "host": "selftest-a", "platform": "Linux",
                     "mac": "02:00:00:00:00:0a", "uuid": "aaaaaaaa-0000-0000-0000-00000000000a"},
        "network": {"v1_udp_port": a_udp[0], "v1_tcp_port": a_tcp[0],
                    "v2_udp_port": a_udp[1], "v2_tcp_port": a_tcp[1],
                    "bind_address": "127.0.0.1", "hello_interval": 60,
                    "peer_timeout": 600, "announce": False, "broadcast_addresses": []},
        "receive": {"dir": os.path.join(tmp, "a")},
        "transfer": {"packet_delay_ms": 0, "ack_timeout": 20, "connect_timeout": 5},
        "history": {"enabled": False},
    }), silent)
    pb = Node(deep_merge(DEFAULT_CONFIG, {
        "identity": {"name": "自检接收端", "host": "selftest-b", "platform": "Linux",
                     "mac": "02:00:00:00:00:0b", "uuid": "bbbbbbbb-0000-0000-0000-00000000000b"},
        "network": {"v1_udp_port": b_udp[0], "v1_tcp_port": b_tcp[0],
                    "v2_udp_port": b_udp[1], "v2_tcp_port": b_tcp[1],
                    "bind_address": "127.0.0.1", "hello_interval": 60,
                    "peer_timeout": 600, "announce": False, "broadcast_addresses": []},
        "receive": {"dir": os.path.join(tmp, "b")},
        "transfer": {"packet_delay_ms": 0, "ack_timeout": 20, "connect_timeout": 5},
        "history": {"enabled": False},
    }), silent)
    got_msgs = []
    pb.on_event = lambda ev: got_msgs.append(ev) if ev.get("type") == "msg" else None

    try:
        pa.start()
        pb.start()
        pa.announce("127.0.0.1", "v1", pb.v1_udp_port)
        pb.announce("127.0.0.1", "v2", pa.v2_udp_port)

        def t_discover():
            # 原始表里两代协议各有一条
            ok = _wait_until(lambda: any(p.proto == "v1" and p.ip == "127.0.0.1"
                                         for p in pa.all_peers()), 5)
            assert ok, "发送端未发现 v1 好友"
            ok = _wait_until(lambda: any(p.proto == "v2" for p in pa.all_peers()), 5)
            assert ok, "发送端未发现 v2 好友"
            # 归并后只算一个人：同一个人不因为两代协议 / 多网卡变成两个会话
            view = pa.peers()
            assert len(view) == 1, [str(p) for p in view]
            assert view[0].name == "自检接收端", view[0].name
            assert len(pa.group_members(view[0])) == 2

        check("UDP 好友发现（v1/v2）", t_discover)

        v1_text = "你好，这是 v1 文本测试"
        v2_text = "你好，这是 v2 文本测试"

        def t_v1_text():
            pa.send_text("127.0.0.1:%d" % pb.v1_tcp_port, v1_text, proto="v1", timeout=20)
            assert _wait_until(lambda: any(m.get("text") == v1_text for m in got_msgs), 5), \
                "接收端没收到 v1 文本"

        def t_v1_file():
            src = os.path.join(tmp, "v1.txt")
            with open(src, "w", encoding="utf-8") as f:
                f.write("v1 文件内容\n" * 100)
            pa.send_paths("127.0.0.1:%d" % pb.v1_tcp_port, [src], proto="v1", timeout=30)
            dst = os.path.join(pb.receive_dir, "v1.txt")
            assert _wait_until(lambda: os.path.exists(dst), 5), "v1 文件未收到"
            assert _read_file(dst) == _read_file(src), "v1 文件内容不一致"

        def t_v1_dir():
            root = os.path.join(tmp, "v1dir")
            os.makedirs(os.path.join(root, "sub"))
            with open(os.path.join(root, "a.txt"), "w", encoding="utf-8") as f:
                f.write("A")
            with open(os.path.join(root, "sub", "b.txt"), "w", encoding="utf-8") as f:
                f.write("B" * 5000)
            pa.send_paths("127.0.0.1:%d" % pb.v1_tcp_port, [root], proto="v1", timeout=30)
            a2 = os.path.join(pb.receive_dir, "v1dir", "a.txt")
            b2 = os.path.join(pb.receive_dir, "v1dir", "sub", "b.txt")
            assert _wait_until(lambda: os.path.exists(a2) and os.path.exists(b2), 5), \
                "v1 目录未收到"
            assert _read_file(b2) == b"B" * 5000

        def t_v2_text():
            pa.send_text("127.0.0.1:%d" % pb.v2_tcp_port, v2_text, proto="v2", timeout=20)
            assert _wait_until(lambda: any(m.get("text") == v2_text for m in got_msgs), 5), \
                "接收端没收到 v2 文本"

        def t_v2_file():
            src = os.path.join(tmp, "v2.bin")
            data = bytes(range(256)) * 800   # 约 200KB，跨多个包
            with open(src, "wb") as f:
                f.write(data)
            pa.send_paths("127.0.0.1:%d" % pb.v2_tcp_port, [src], proto="v2", timeout=30)
            dst = os.path.join(pb.receive_dir, "v2.bin")
            assert _wait_until(lambda: os.path.exists(dst), 8), "v2 文件未收到"
            assert _read_file(dst) == data, "v2 文件内容不一致"

        def t_v2_dir():
            root = os.path.join(tmp, "v2dir")
            os.makedirs(os.path.join(root, "sub"))
            with open(os.path.join(root, "x.txt"), "w", encoding="utf-8") as f:
                f.write("X" * 3000)
            with open(os.path.join(root, "sub", "y.txt"), "w", encoding="utf-8") as f:
                f.write("Y" * 3000)
            pa.send_paths("127.0.0.1:%d" % pb.v2_tcp_port, [root], proto="v2", timeout=40)
            out = os.path.join(pb.receive_dir, "v2dir")
            assert _wait_until(lambda: os.path.exists(os.path.join(out, "sub", "y.txt")), 10), \
                "v2 目录未收到"
            assert _read_file(os.path.join(out, "sub", "y.txt")) == b"Y" * 3000

        check("v1 文本收发", t_v1_text)
        check("v1 文件收发", t_v1_file)
        check("v1 目录收发", t_v1_dir)
        check("v2 文本收发", t_v2_text)
        check("v2 文件收发", t_v2_file)
        check("v2 目录收发", t_v2_dir)

        def t_ip_fallback():
            """主地址连不通时自动换同一台机器的另一个网卡地址。"""
            # 对方报过两个地址：第一个不可达，第二个是回环（真实可达）
            peer = pa._register_v1_peer("自检接收端", "selftest-b",
                                        "02:00:00:00:00:0b", "Linux", "192.0.2.99")
            peer.port = pb.v1_tcp_port
            pa._remember_ip_locked(peer, "127.0.0.1")
            peer.ip = "192.0.2.99"      # 故意让主地址连不通
            cands = [(c.proto, c.ip) for c in pa._candidates(peer)]
            assert ("v1", "192.0.2.99") in cands, cands
            assert ("v1", "127.0.0.1") in cands, "备用地址没进候选"
            text = "备用地址回退测试"
            pa.send_text("192.0.2.99:%d" % pb.v1_tcp_port, text, proto="v1", timeout=40)
            assert _wait_until(lambda: any(m.get("text") == text for m in got_msgs), 6), \
                "主地址不通时没有回退到备用地址"

        check("多网卡地址自动回退", t_ip_fallback)
    finally:
        try:
            pa.stop()
            pb.stop()
        except Exception:
            pass
        shutil.rmtree(tmp, ignore_errors=True)

    console.raw("")
    if failed:
        console.error("自检失败 %d 项：%s" % (len(failed), "、".join(failed)))
        return 1
    console.ok("全部自检通过。")
    return 0


# ============================================================================
# 14. 入口
# ============================================================================


def ensure_console_encoding():
    try:
        if not sys.stdout.isatty():
            sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass
    try:
        if not sys.stderr.isatty():
            sys.stderr.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass


def ensure_event_loop_policy():
    if IS_WINDOWS:
        try:
            asyncio.set_event_loop_policy(asyncio.WindowsSelectorEventLoopPolicy())
        except Exception:
            pass


def build_parser():
    desc = ("麒麟传书（kylin-ipmsg）命令行客户端：与麒麟系统上的「传书」互相收发消息、文件、"
            "文件夹，并支持局域网好友发现。")
    p = argparse.ArgumentParser(prog="chuanshu", description=desc,
                                formatter_class=argparse.RawDescriptionHelpFormatter,
                                epilog="""示例:
  chuanshu tui                       打开终端界面（推荐）
  chuanshu discover                  扫描局域网内的好友
  chuanshu send -t 192.168.1.20 你好   发送文本
  chuanshu sendfile -t 张三 ./报告.pdf  发送文件或文件夹
  chuanshu serve -d ~/Downloads/传书    常驻接收
  chuanshu selftest                  运行自检
""")
    p.add_argument("-c", "--config", default="", help="配置文件路径（默认 ./config.json）")
    p.add_argument("--proto", choices=["auto", "v1", "v2"], default="auto",
                   help="强制协议版本（v1=传书 1.1.22~1.1.24，v2=1.1.25 及以后）")
    p.add_argument("--no-color", action="store_true", help="关闭彩色输出")
    p.add_argument("--peer", action="append", default=[], metavar="IP[:PORT]",
                   help="手动指定好友地址并发送上线包（可重复，跨网段时有用）")
    p.add_argument("-v", "--verbose", action="store_true", help="输出更多日志")
    p.add_argument("--debug", action="store_true", help="输出调试日志")
    p.add_argument("--version", action="version", version="chuanshu %s" % __version__)

    sub = p.add_subparsers(dest="cmd")

    d = sub.add_parser("discover", help="扫描局域网内的传书好友")
    d.add_argument("-w", "--wait", type=float, default=3.0, help="扫描时长（秒）")
    d.add_argument("--json", action="store_true", help="以 JSON 输出")

    s = sub.add_parser("send", help="发送文本消息")
    s.add_argument("-t", "--to", required=True, help="好友：IP、昵称或 discover 里的序号")
    s.add_argument("text", nargs="*", help="消息内容（省略则从标准输入读取）")
    s.add_argument("-f", "--file", help="从文件读取消息内容")
    s.add_argument("--timeout", type=float, default=60)

    sf = sub.add_parser("sendfile", help="发送文件或文件夹")
    sf.add_argument("-t", "--to", required=True, help="好友：IP、昵称或序号")
    sf.add_argument("paths", nargs="+", help="本地文件/文件夹路径")
    sf.add_argument("--timeout", type=float, default=0, help="超时（秒），0=自动估算")

    sv = sub.add_parser("serve", help="常驻接收模式（无界面）")
    sv.add_argument("-d", "--dir", help="接收目录")
    sv.add_argument("--duration", type=float, default=0, help="运行时长（秒），0=一直运行")

    t = sub.add_parser("tui", help="终端界面（推荐）")
    t.add_argument("-d", "--dir", help="接收目录")

    c = sub.add_parser("chat", help="行式交互模式")
    c.add_argument("-d", "--dir", help="接收目录")

    i = sub.add_parser("info", help="显示本机身份、端口与目录")
    i.add_argument("--json", action="store_true")

    h = sub.add_parser("history", help="查看本地聊天/文件记录")
    h.add_argument("-n", "--number", type=int, default=30, help="显示条数")
    h.add_argument("--peer", default="", help="按好友名/内容过滤")
    h.add_argument("--json", action="store_true")

    sub.add_parser("selftest", help="运行内置自检")
    return p


def main(argv=None):
    parser = build_parser()
    args = parser.parse_args(argv)
    if not getattr(args, "cmd", None):
        args.cmd = "tui" if sys.stdout.isatty() else "discover"
        for attr, default in (("wait", 3.0), ("json", False), ("duration", 0),
                              ("dir", None), ("to", None), ("paths", []),
                              ("text", []), ("file", None), ("timeout", 0)):
            if not hasattr(args, attr):
                setattr(args, attr, default)

    ensure_console_encoding()
    cfg = load_config(args.config)
    if args.verbose:
        cfg["log"]["level"] = "info"
    if args.debug:
        cfg["log"]["level"] = "debug"
    if getattr(args, "dir", None):
        cfg["receive"]["dir"] = args.dir
    if getattr(args, "peer", None):
        cfg["network"]["announce_peers"] = list(args.peer)
    log_cfg = cfg.get("log", {}) or {}
    setup_logging(log_cfg.get("level", "warning"),
                  log_cfg.get("file", ""),
                  float(log_cfg.get("max_mb", 2) or 0),
                  int(log_cfg.get("backup_count", 3) or 3))
    if IS_WINDOWS:
        ensure_vt_windows()
    ensure_event_loop_policy()

    handlers = {
        "discover": cmd_discover,
        "send": cmd_send,
        "sendfile": cmd_sendfile,
        "serve": cmd_serve,
        "tui": cmd_tui,
        "chat": cmd_chat,
        "info": cmd_info,
        "history": cmd_history,
        "selftest": cmd_selftest,
    }
    fn = handlers.get(args.cmd)
    if not fn:
        parser.print_help()
        return 2
    try:
        return fn(cfg, args)
    except KeyboardInterrupt:
        return 130
    except ProtErr as e:
        make_console(cfg, args.no_color).error(str(e))
        return 1


if __name__ == "__main__":
    sys.exit(main())
