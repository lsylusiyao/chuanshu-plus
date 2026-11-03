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
import errno
import io
import json
import logging
import os
import platform as _platform
import random
import re
import shutil
import socket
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

    try:
        for info in socket.getaddrinfo(socket.gethostname(), None, socket.AF_INET):
            add(info[4][0])
    except OSError:
        pass

    # 用一个不会真正发包的 UDP connect 找到默认出口地址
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
    path = os.path.join(base, *parts)
    base_abs = os.path.abspath(base)
    path_abs = os.path.abspath(path)
    if path_abs != base_abs and not path_abs.startswith(base_abs + os.sep):
        return ""
    return path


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
        "ack_timeout": 120,     # v1 等待 ACK 的超时（秒）
        "connect_timeout": 8,   # TCP 连接超时（秒）
        "chunk_size": DEFAULT_CHUNK,
    },
    "ui": {
        "color": True,
        "time_format": "%H:%M:%S",
        "language": "zh",
    },
    "log": {
        "level": "warning",     # debug / info / warning / error
        "file": "",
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
                 "last_seen", "mac", "uuid", "advertised_ip", "timeout")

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

    def touch(self):
        self.last_seen = time.time()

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

    def __init__(self, color=True, time_format="%H:%M:%S"):
        self.time_format = time_format
        self.color = bool(color) and self._isatty()
        self._lock = threading.Lock()
        self.quiet = False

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
        if not self.quiet:
            self.write(self.c("[i] ", "blue") + text)

    def ok(self, text):
        if not self.quiet:
            self.write(self.c("[+] ", "green") + text)

    def warn(self, text):
        self.write(self.c("[!] ", "yellow") + text)

    def error(self, text):
        self.write(self.c("[x] ", "red") + text)

    def raw(self, text):
        self.write(text)

    def event(self, ev: dict):
        """打印一个来自网络的事件。"""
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


def setup_logging(level: str = "warning", logfile: str = ""):
    lvl = getattr(logging, (level or "warning").upper(), logging.WARNING)
    root = logging.getLogger()
    for h in list(root.handlers):
        root.removeHandler(h)
    fmt = logging.Formatter("%(asctime)s %(levelname)s %(message)s", "%H:%M:%S")
    if logfile:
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

    # ---------------- 基础 ----------------

    async def _read9(self) -> int:
        raw = await self.reader.readexactly(9)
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

    def _signature_complete(self, buf: bytes) -> bool:
        parts = buf.split(b" ")
        if len(parts) < 5:
            return False
        if len(parts) > 5:
            return True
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
        text = decode_utf8(buf).strip()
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
        t = await asyncio.wait_for(self.reader.readexactly(4), self.node.cfg_connect_timeout)
        if t != V1_READY:
            raise ProtErr("对方未按传书协议应答 (收到 %r)" % t)
        sig = await self._read_signature()
        self._peer_from_signature(sig)
        self.handshaken = True

    async def handshake_in(self):
        t = await asyncio.wait_for(self.reader.readexactly(4), self.node.cfg_connect_timeout)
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
            t = await self.reader.readexactly(4)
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
        body = await self.reader.readexactly(n) if n else b""
        text = decode_utf8(body)
        LOG.debug("v1 收到文本 %d 字节", n)
        self.node._on_text(self.peer, text)

    async def _recv_file(self):
        total = await self._read9()
        size = await self._read9()
        nlen = await self._read9()
        name = decode_utf8(await self.reader.readexactly(nlen))
        path = self.node.alloc_receive_path(self._map_name(name), self.peer)
        if not path:
            # 路径非法时仍然把数据读掉，保持流同步
            remaining = size
            while remaining > 0:
                chunk = await self.reader.readexactly(min(remaining, DEFAULT_CHUNK))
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
                chunk = await self.reader.readexactly(min(remaining, DEFAULT_CHUNK))
                remaining -= len(chunk)
            await self._write(V1_END_ONEFILE)
            self.node.console.error("文件超过大小限制，已丢弃: %s (%s)" % (name, human_size(size)))
            return

        try:
            with open(path, "wb") as f:
                remaining = size
                while remaining > 0:
                    chunk = await self.reader.readexactly(min(remaining, DEFAULT_CHUNK))
                    f.write(chunk)
                    remaining -= len(chunk)
        except OSError as e:
            self.node.console.event({"type": "file_error", "name": name, "error": str(e)})
            await self._write(V1_END_ONEFILE)
            return

        self._rx_files.append(path)
        self.node.console.event({"type": "file_end", "peer": self.peer,
                                 "name": os.path.basename(path), "path": path})
        LOG.debug("v1 文件接收完成 total=%d name=%s", total, path)
        await self._write(V1_END_ONEFILE)

    def _map_name(self, name: str) -> str:
        """把根目录改成实际创建的目录名（重名时会被改名）。"""
        if self._rx_root and self._rx_root_actual and name.startswith(self._rx_root + "/"):
            return self._rx_root_actual + name[len(self._rx_root):]
        return name

    async def _recv_dir(self):
        nlen = await self._read9()
        name = decode_utf8(await self.reader.readexactly(nlen))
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
            self.node.console.event({"type": "file_end", "peer": self.peer,
                                     "name": self._rx_root_actual or self._rx_root,
                                     "path": os.path.join(self.node.receive_dir,
                                                          self._rx_root_actual or self._rx_root)})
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
        async with self.send_lock:
            await self._write(v1_text_frame(data))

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
            text = decode_utf8(body)
            LOG.debug("v2 收到文本 %d 字节", len(body))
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
                                 "name": os.path.basename(final), "path": final})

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
                                     "name": os.path.basename(p), "path": p})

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
        data = text.encode("utf-8")
        if len(data) > V2_MAX_BODY:
            raise ProtErr("文本太长（v2 单包上限 %d 字节）" % V2_MAX_BODY)
        async with self.send_lock:
            h = self._headers(V2_MSG_TEXT)
            h[b"body_size"] = str(len(data)).encode("ascii")
            await self._send_packet(h, data)
            await self._pace()

    async def _pace(self):
        delay = self.node.cfg_packet_delay
        if delay > 0:
            await asyncio.sleep(delay)

    async def send_file(self, path: str, arcname: str = ""):
        path = os.path.abspath(os.path.expanduser(path))
        if not os.path.isfile(path):
            raise ProtErr("文件不存在: %s" % path)
        size = os.path.getsize(path)
        name = arcname or os.path.basename(path)
        await self._send_stream(path, name, size, V2_MSG_FILE, "file")
        self.node.console.event({"type": "sent_file", "peer": self.peer,
                                 "desc": "%s (%s)" % (name, human_size(size))})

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
                                     "desc": "目录 %s (%s)" % (base, human_size(size))})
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
        self._sessions = {}
        self._peer_locks = {}
        self._udp = {}
        self._servers = []
        self._tasks = set()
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

        self.cfg_connect_timeout = float(tr.get("connect_timeout", 8))
        self.cfg_ack_timeout = float(tr.get("ack_timeout", 120))
        self.cfg_packet_delay = max(0.0, float(tr.get("packet_delay_ms", 50)) / 1000.0)
        self.cfg_tail_flush = bool(tr.get("tail_flush", True))
        self.chunk_size = int(tr.get("chunk_size", DEFAULT_CHUNK))

        recv = rc.get("dir") or os.path.join(os.path.expanduser("~"), "ReceivedFiles")
        self.receive_dir = os.path.abspath(os.path.expanduser(recv))
        self.cfg_receive_overwrite = bool(rc.get("overwrite", False))
        mb = float(rc.get("max_file_mb") or 0)
        self.max_file_bytes = int(mb * 1024 * 1024) if mb > 0 else 0

        self.advertise_ip = (local_ipv4s() or ["127.0.0.1"])[0]
        self._bcast_targets = broadcast_targets(self.broadcast_extra)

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
                self.loop.run_until_complete(self.loop.shutdown_asyncgens())
            except Exception:
                pass

    async def _amain(self):
        self._stop_event = asyncio.Event()
        try:
            await self._start_servers()
        finally:
            self._ready.set()
        await self._stop_event.wait()

    async def _start_servers(self):
        if self.v1_enabled:
            try:
                srv = await asyncio.start_server(self._handle_v1_client, self.bind_address, self.v1_tcp_port)
                self._servers.append(srv)
                LOG.info("v1 TCP 监听 %s:%d", self.bind_address, self.v1_tcp_port)
            except OSError as e:
                self.console.warn("v1 TCP 端口 %d 无法监听: %s" % (self.v1_tcp_port, e))
        if self.v2_enabled:
            try:
                srv = await asyncio.start_server(self._handle_v2_client, self.bind_address, self.v2_tcp_port)
                self._servers.append(srv)
                LOG.info("v2 TCP 监听 %s:%d", self.bind_address, self.v2_tcp_port)
            except OSError as e:
                self.console.warn("v2 TCP 端口 %d 无法监听: %s" % (self.v2_tcp_port, e))

        for proto, port in (("v1", self.v1_udp_port), ("v2", self.v2_udp_port)):
            if proto == "v1" and not self.v1_enabled:
                continue
            if proto == "v2" and not self.v2_enabled:
                continue
            try:
                sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
                sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
                sock.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
                if hasattr(socket, "SO_REUSEPORT"):
                    try:
                        sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEPORT, 1)
                    except OSError:
                        pass
                sock.bind((self.bind_address, port))
                sock.setblocking(False)
                transport, _ = await self.loop.create_datagram_endpoint(
                    lambda p=proto: _UdpProtocol(self, p), sock=sock)
                self._udp[proto] = transport
                LOG.info("%s UDP 监听 %s:%d", proto, self.bind_address, port)
            except OSError as e:
                self.console.warn("%s UDP 端口 %d 无法监听: %s" % (proto, port, e))

        self._tasks.add(asyncio.ensure_future(self._hello_loop()))

    def stop(self, timeout=5.0):
        if self.loop and self._stop_event and not self.loop.is_closed():
            try:
                self.loop.call_soon_threadsafe(self._send_goodbye)
                self.loop.call_soon_threadsafe(self._stop_event.set)
            except RuntimeError:
                pass
        if self.thread:
            self.thread.join(timeout)

    # ---------------- 发现 ----------------

    def _on_udp(self, proto, data, addr):
        if not data:
            return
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
            peer = self._register_v1_peer(name, host, mac, plat, ip)
            if mtype == V1_UDP_HELLO and self.unicast_hello:
                payload = bytes([V1_UDP_UNICAST]) + text.encode("utf-8")
                self._udp_send("v1", payload, addr[0])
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

    def _udp_send(self, proto, payload, ip):
        transport = self._udp.get(proto)
        if not transport:
            return False
        port = self.v1_udp_port if proto == "v1" else self.v2_udp_port
        try:
            transport.sendto(payload, (ip, port))
            return True
        except OSError as e:
            LOG.debug("UDP 发送失败 %s:%d %s", ip, port, e)
            return False

    def send_hello(self):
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
        if not self.unicast_hello:
            return
        if peer.proto == "v1":
            self._udp_send("v1", bytes([V1_UDP_UNICAST]) +
                           self.identity.signature_v1().encode("utf-8"), peer.ip)
        else:
            self._udp_send("v2", bytes([V2_UDP_HELLO]) +
                           self.identity.hello_v2(self.advertise_ip, self.v2_tcp_port).encode("utf-8"),
                           peer.ip)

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
            for key, p in list(self._peers.items()):
                if now - p.last_seen > self.peer_timeout:
                    self._peers.pop(key, None)
                    self.console.event({"type": "peer_bye", "peer": p})

    # ---------------- 好友表 ----------------

    def _register_v1_peer(self, name, host, mac, platform, ip) -> Peer:
        key = ("v1", mac)
        is_new = False
        with self._peer_lock:
            p = self._peers.get(key)
            if p is None:
                p = Peer("v1", mac, name, host, platform, ip, self.v1_tcp_port, mac=mac)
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
                if ip:
                    p.ip = ip
                p.touch()
        if is_new and self.console:
            self.console.event({"type": "peer_new", "peer": p})
        return p

    def _register_v2_peer(self, uuid_str, ip, name="", platform="", port=None) -> Peer:
        if not uuid_str:
            uuid_str = "ip:" + (ip or "?")
        key = ("v2", uuid_str)
        is_new = False
        with self._peer_lock:
            p = self._peers.get(key)
            if p is None:
                p = Peer("v2", uuid_str, name or ("未知设备 %s" % (uuid_str[:8])),
                         "", platform, ip, port or self.v2_tcp_port, uuid_str=uuid_str)
                p.timeout = self.peer_timeout
                self._peers[key] = p
                is_new = True
            else:
                if name:
                    p.name = name
                if platform:
                    p.platform = platform
                if ip:
                    p.ip = ip
                if port:
                    p.port = port
                p.touch()
        if is_new and self.console:
            self.console.event({"type": "peer_new", "peer": p})
        return p

    def _remove_peer(self, proto, key):
        with self._peer_lock:
            p = self._peers.pop((proto, key), None)
        if p and self.console:
            self.console.event({"type": "peer_bye", "peer": p})

    def peers(self) -> list:
        with self._peer_lock:
            items = list(self._peers.values())
        items.sort(key=lambda p: (not p.online, p.name.lower(), p.ip))
        return items

    def resolve(self, target: str, proto: str = "auto") -> Peer:
        """按 IP / 昵称 / key / 序号 找到好友；找不到 IP 时返回临时 Peer。"""
        target = (target or "").strip()
        if not target:
            raise ProtErr("请用 --to 指定好友")
        peers = self.peers()
        chosen = None
        if re.match(r"^\d+$", target) and 1 <= int(target) <= len(peers):
            chosen = peers[int(target) - 1]
        elif _valid_ipv4(target):
            matches = [p for p in peers if p.ip == target]
            if matches:
                matches.sort(key=lambda p: p.last_seen, reverse=True)
                chosen = matches[0]
            else:
                chosen = Peer("auto", "ip:" + target, name=target, ip=target, port=0)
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
        if proto in ("v1", "v2"):
            if chosen.proto != proto:
                chosen = Peer(proto, chosen.key, chosen.name, chosen.host, chosen.platform,
                              chosen.ip, chosen.port, chosen.mac, chosen.uuid)
                chosen.port = self.v1_tcp_port if proto == "v1" else self.v2_tcp_port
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
        # 先试 v1（握手可明确判定）
        try:
            reader, writer = await asyncio.wait_for(
                asyncio.open_connection(peer.ip, self.v1_tcp_port), min(4.0, self.cfg_connect_timeout))
            probe = V1Session(self, reader, writer, peer, initiator=True)
            await probe.handshake_out()
            peer.proto = "v1"
            peer.port = self.v1_tcp_port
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
                asyncio.open_connection(peer.ip, self.v2_tcp_port), min(4.0, self.cfg_connect_timeout))
            writer.close()
            peer.proto = "v2"
            peer.port = self.v2_tcp_port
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

    def send_text(self, target, text, proto="auto", timeout=120):
        return self._run(self._send_text(target, text, proto), timeout)

    async def _send_text(self, target, text, proto):
        peer = self.resolve(target, proto)
        sess = await self._ensure_session(peer)
        await sess.send_text(text)
        self.console.event({"type": "sent", "peer": peer, "text": text})
        return peer

    def send_paths(self, target, paths, proto="auto", timeout=None):
        timeout = timeout or self._estimate_timeout(paths)
        return self._run(self._send_paths(target, paths, proto), timeout)

    async def _send_paths(self, target, paths, proto):
        peer = self.resolve(target, proto)
        sess = await self._ensure_session(peer)
        if sess.proto != peer.proto:
            raise ProtErr("协议不一致")
        await sess.send_paths_or_files(paths)
        return peer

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


# === APPEND HERE ===
