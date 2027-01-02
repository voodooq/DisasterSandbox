#!/usr/bin/env python3
"""
YouTube Live Chat 弹幕桥接器 + 内置手机端房主 Web 遥控面板（纯 Python 标准库实现 YouTube Innertube 采集、HTTP 与路由，零第三方依赖）。

端口分工（network_mode: host 三端口严格隔离）：
- 127.0.0.1:18765  LiveInteractionGateway（既有面板与 /health）
- 127.0.0.1:18766  LocalLiveEventGateway（v1.5.0-p3 L0/L1/Admin 网关，默认关）
- 127.0.0.1:18767  本服务手机端房主 Web 遥控面板（可通过 ADMIN_CONSOLE_PORT 覆盖）

安全红线：
- 严禁在 /api/status 或日志中泄露任何 API Key、RTMP_URL、LIVE_GATEWAY_TOKEN 或 ADMIN_CONSOLE_TOKEN；
- ADMIN_CONSOLE_BIND 为非回环地址且未设置 ADMIN_CONSOLE_TOKEN 时 fail-closed 拒绝启动；
- 回环地址若未设置 ADMIN_CONSOLE_TOKEN，/api/status 与 /api/action 同样 fail-closed 拒绝访问（403）；
- 所有自由文本均剥离控制字符/双向控制符并限长，绝不注入 LLM Prompt。
"""
from __future__ import annotations

import collections
import hmac
import html
import ipaddress
import json
import logging
import os
import re
import signal
import sys
import threading
import time
import urllib.error
import urllib.request
from dataclasses import dataclass, field
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from typing import Any, Callable, Deque, Dict, List, Optional, Tuple

LOG = logging.getLogger("yt_chat_bridge")

CONTROL_CHAR_RE = re.compile(r"[\x00-\x1f\x7f\u200b-\u200f\u202a-\u202e\u2066-\u2069]")
VIDEO_ID_RE = re.compile(r"^[A-Za-z0-9_-]{11}$")
CHANNEL_LIVE_VIDEO_RE = re.compile(r'"videoId"\s*:\s*"([A-Za-z0-9_-]{11})"')
MAX_RAW_TEXT_LEN = 120
MAX_ADMIN_SAY_LEN = 60
MAX_L1_TIP_LEN = 40
MAX_FOCUS_NAME_LEN = 24
MAX_HTTP_BODY_BYTES = 16 * 1024
MAX_DEDUP_IDS = 4096
MAX_AUDIT_LOGS = 30

DEFAULT_INNERTUBE_CLIENT_VERSION = "2.20260101.00.00"
DESKTOP_USER_AGENT = (
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) "
    "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
)
INNERTUBE_ACCEPT_LANGUAGE = "zh-CN,en;q=0.9"
INNERTUBE_API_KEY_RE = re.compile(r'"INNERTUBE_API_KEY"\s*:\s*"([^"]+)"')
INNERTUBE_CLIENT_VERSION_RE = re.compile(r'"INNERTUBE_CLIENT_VERSION"\s*:\s*"([^"]+)"')
YT_INITIAL_DATA_MARKER_RE = re.compile(r"""(?:var\s+ytInitialData|window\[["']ytInitialData["']\])\s*=\s*""")
ALL_MESSAGES_TITLE_RE = re.compile(
    r"(?:live\s*chat|all\s*messages|实时聊天|即时聊天|所有消息|全部消息)",
    re.IGNORECASE,
)
RELOAD_CONT_FALLBACK_RE = re.compile(
    r'"reloadContinuationData"\s*:\s*\{\s*"continuation"\s*:\s*"([^"]+)"'
)
# 长前缀必须在短前缀之前，避免 US$ / NT$ / CN¥ 被误匹配成 $ / ¥
CURRENCY_SYMBOL_PREFIXES: Tuple[Tuple[str, str], ...] = (
    ("US$", "USD"),
    ("CA$", "CAD"),
    ("A$", "AUD"),
    ("AU$", "AUD"),
    ("HK$", "HKD"),
    ("NT$", "TWD"),
    ("CN¥", "CNY"),
    ("JP¥", "JPY"),
    ("S$", "SGD"),
    ("SG$", "SGD"),
    ("NZ$", "NZD"),
    ("R$", "BRL"),
    ("USD", "USD"),
    ("CNY", "CNY"),
    ("RMB", "CNY"),
    ("HKD", "HKD"),
    ("TWD", "TWD"),
    ("JPY", "JPY"),
    ("EUR", "EUR"),
    ("GBP", "GBP"),
    ("CAD", "CAD"),
    ("AUD", "AUD"),
    ("KRW", "KRW"),
    ("SGD", "SGD"),
    ("$", "USD"),
    # YouTube 直播中裸 ¥ 默认指日元（人民币标识为 CN¥），避免把日元夸大为人民币档位
    ("¥", "JPY"),
    ("￥", "JPY"),
    ("€", "EUR"),
    ("£", "GBP"),
    ("₩", "KRW"),
)
PURCHASE_NUMBER_RE = re.compile(r"(\d[\d,\s]*(?:\.\d+)?)")

# 保守的常见币种 -> USD 折算系数（未知币种折算为 0.0，严禁夸大打赏档位）
CURRENCY_TO_USD: Dict[str, float] = {
    "USD": 1.0,
    "CNY": 0.14,
    "RMB": 0.14,
    "HKD": 0.13,
    "TWD": 0.031,
    "JPY": 0.0067,
    "EUR": 1.08,
    "GBP": 1.27,
    "CAD": 0.73,
    "AUD": 0.65,
    "KRW": 0.00073,
    "SGD": 0.74,
}

# L0 投票白名单（严格对齐 Core.Simulation/Live/LiveInteractionModels.cs）
VOTE_WHITELISTS: Dict[str, Tuple[str, ...]] = {
    "disaster_category": ("mixed", "natural", "kaiju", "other"),
    "disaster_intensity": ("high", "abyss", "standard"),
    "saboteur_mode": ("off", "random", "fixed2"),
    "pov_archetype": ("off", "random", "medic", "engineer", "hoarder", "whistleblower", "elder", "youth"),
}

VOTE_CATEGORY_ALIASES: Dict[str, str] = {
    "category": "disaster_category",
    "cat": "disaster_category",
    "灾种": "disaster_category",
    "灾害": "disaster_category",
    "分类": "disaster_category",
    "intensity": "disaster_intensity",
    "diff": "disaster_intensity",
    "难度": "disaster_intensity",
    "烈度": "disaster_intensity",
    "saboteur": "saboteur_mode",
    "sab": "saboteur_mode",
    "内奸": "saboteur_mode",
    "pov": "pov_archetype",
    "主角": "pov_archetype",
}

VOTE_OPTION_ALIASES: Dict[str, Tuple[str, str]] = {
    # 中文与英文简写 -> (category, canonical_option)
    "混合": ("disaster_category", "mixed"),
    "mixed": ("disaster_category", "mixed"),
    "自然": ("disaster_category", "natural"),
    "natural": ("disaster_category", "natural"),
    "怪兽": ("disaster_category", "kaiju"),
    "巨兽": ("disaster_category", "kaiju"),
    "kaiju": ("disaster_category", "kaiju"),
    "其他": ("disaster_category", "other"),
    "科幻": ("disaster_category", "other"),
    "other": ("disaster_category", "other"),
    "高危": ("disaster_intensity", "high"),
    "high": ("disaster_intensity", "high"),
    "深渊": ("disaster_intensity", "abyss"),
    "abyss": ("disaster_intensity", "abyss"),
    "标准": ("disaster_intensity", "standard"),
    "standard": ("disaster_intensity", "standard"),
    "关": ("saboteur_mode", "off"),
    "关闭": ("saboteur_mode", "off"),
    "无内奸": ("saboteur_mode", "off"),
    "随机内奸": ("saboteur_mode", "random"),
    "双内奸": ("saboteur_mode", "fixed2"),
    "fixed2": ("saboteur_mode", "fixed2"),
    "医生": ("pov_archetype", "medic"),
    "medic": ("pov_archetype", "medic"),
    "工程师": ("pov_archetype", "engineer"),
    "engineer": ("pov_archetype", "engineer"),
    "囤粮": ("pov_archetype", "hoarder"),
    "hoarder": ("pov_archetype", "hoarder"),
    "吹哨人": ("pov_archetype", "whistleblower"),
    "whistleblower": ("pov_archetype", "whistleblower"),
    "老街坊": ("pov_archetype", "elder"),
    "老人": ("pov_archetype", "elder"),
    "elder": ("pov_archetype", "elder"),
    "少年": ("pov_archetype", "youth"),
    "热血": ("pov_archetype", "youth"),
    "youth": ("pov_archetype", "youth"),
    "随机": ("pov_archetype", "random"),
    "random": ("pov_archetype", "random"),
    "off": ("saboteur_mode", "off"),
}

ADMIN_CAM_ALIASES: Dict[str, str] = {
    "overview": "overview",
    "全局": "overview",
    "全景": "overview",
    "resume": "resume",
    "恢复": "resume",
    "自动": "resume",
    "pause": "pause",
    "暂停": "pause",
    "pov": "pov",
    "主角": "pov",
    "helipad": "helipad",
    "停机坪": "helipad",
    "机坪": "helipad",
}


def parse_bool_env(raw: Optional[str], default: bool = False) -> bool:
    if raw is None or not raw.strip():
        return default
    return raw.strip().lower() in ("1", "true", "yes", "on")


def sanitize_text(raw: Optional[str], max_len: int = MAX_RAW_TEXT_LEN) -> str:
    """剥离控制字符/双向覆盖符并折叠空白、截断长度。"""
    if not raw:
        return ""
    cleaned = CONTROL_CHAR_RE.sub(" ", str(raw))
    cleaned = re.sub(r"\s+", " ", cleaned).strip()
    return cleaned[:max_len]


def is_loopback_bind(host: str) -> bool:
    """判断绑定地址是否仅限本机回环。"""
    normalized = (host or "").strip().lower()
    if normalized == "localhost":
        return True
    try:
        return ipaddress.ip_address(normalized).is_loopback
    except ValueError:
        return False


def estimate_usd(amount_value: float, currency: str) -> float:
    """按保守静态汇率估算 USD 金额；未知币种或非法值一律按 0.0 处理。"""
    if amount_value is None or amount_value <= 0:
        return 0.0
    rate = CURRENCY_TO_USD.get((currency or "").strip().upper(), 0.0)
    return float(amount_value) * rate


def classify_super_chat_tier(amount_value: float, currency: str) -> str:
    """按金额分档映射至物理诚实 L1 事件类型。"""
    usd = estimate_usd(amount_value, currency)
    if usd >= 20.0:
        return "localized_blackout"
    if usd >= 5.0:
        return "supply_airdrop"
    return "anonymous_tip_note"


def resolve_live_video_id(channel_id: str, timeout_sec: float = 5.0) -> Optional[str]:
    """通过频道公开 /live 页面解析当前开播的 11 位 YouTube videoId；失败或未开播返回 None。"""
    cid = (channel_id or "").strip()
    if not cid or not re.match(r"^[A-Za-z0-9_-]{10,48}$", cid):
        return None
    url = f"https://www.youtube.com/channel/{cid}/live"
    req = urllib.request.Request(
        url,
        headers={"User-Agent": "Mozilla/5.0 (compatible; DisasterSandboxBridge/1.6)"},
        method="GET",
    )
    try:
        with urllib.request.urlopen(req, timeout=timeout_sec) as resp:
            final_url = resp.geturl() or ""
            m_url = re.search(r"[?&]v=([A-Za-z0-9_-]{11})", final_url)
            if m_url:
                return m_url.group(1)
            body = resp.read(256 * 1024).decode("utf-8", errors="ignore")
            m_body = CHANNEL_LIVE_VIDEO_RE.search(body)
            if m_body:
                return m_body.group(1)
    except OSError as exc:
        LOG.warning("Failed to resolve live videoId for channel %s: %s", cid, exc)
    return None


@dataclass
class ChatMessage:
    message_id: str
    author_id: str
    author_name: str
    text: str
    is_owner: bool = False
    is_moderator: bool = False
    is_super_chat: bool = False
    is_super_sticker: bool = False
    amount_value: float = 0.0
    currency: str = "USD"
    timestamp: float = field(default_factory=time.time)


@dataclass
class BridgeConfig:
    live_gateway_url: str = "http://127.0.0.1:18766"
    live_gateway_token: str = ""
    godot_health_url: str = "http://127.0.0.1:18765/health"
    admin_console_bind: str = "127.0.0.1"
    admin_console_port: int = 18767
    admin_console_token: str = ""
    yt_video_id: str = ""
    yt_channel_id: str = ""
    enable_l1_paid_events: bool = False
    chat_user_cooldown_sec: float = 30.0
    chat_global_rate_limit_per_10s: int = 20

    @classmethod
    def from_env(cls) -> "BridgeConfig":
        raw_port = (os.getenv("ADMIN_CONSOLE_PORT") or "18767").strip()
        try:
            port = int(raw_port)
        except ValueError:
            port = 18767
        if not (1 <= port <= 65535):
            port = 18767

        raw_cd = (os.getenv("CHAT_USER_COOLDOWN_SEC") or "30").strip()
        try:
            cooldown = max(0.0, float(raw_cd))
        except ValueError:
            cooldown = 30.0

        raw_global = (os.getenv("CHAT_GLOBAL_RATE_LIMIT_PER_10S") or "20").strip()
        try:
            global_limit = max(1, int(raw_global))
        except ValueError:
            global_limit = 20

        gw_port = (os.getenv("LIVE_GATEWAY_PORT") or "18766").strip()
        default_gw_url = f"http://127.0.0.1:{gw_port}" if gw_port.isdigit() else "http://127.0.0.1:18766"
        return cls(
            live_gateway_url=(os.getenv("LIVE_GATEWAY_URL") or default_gw_url).strip().rstrip("/"),
            live_gateway_token=(os.getenv("LIVE_GATEWAY_TOKEN") or "").strip(),
            godot_health_url=(os.getenv("GODOT_HEALTH_URL") or "http://127.0.0.1:18765/health").strip(),
            admin_console_bind=(os.getenv("ADMIN_CONSOLE_BIND") or "127.0.0.1").strip(),
            admin_console_port=port,
            admin_console_token=(os.getenv("ADMIN_CONSOLE_TOKEN") or "").strip(),
            yt_video_id=(os.getenv("YT_VIDEO_ID") or "").strip(),
            yt_channel_id=(os.getenv("YT_CHANNEL_ID") or "").strip(),
            enable_l1_paid_events=parse_bool_env(os.getenv("ENABLE_L1_PAID_EVENTS"), False),
            chat_user_cooldown_sec=cooldown,
            chat_global_rate_limit_per_10s=global_limit,
        )

    def validate_security(self) -> None:
        """非回环监听且未设置管理员 Token 时 fail-closed 拒绝启动。"""
        if not is_loopback_bind(self.admin_console_bind) and not self.admin_console_token:
            raise ValueError(
                f"Refusing to bind admin console on non-loopback address {self.admin_console_bind!r} "
                "without ADMIN_CONSOLE_TOKEN configured (fail-closed)."
            )


class GatewayClient:
    """对接 v1.5.0-p3 LocalLiveEventGateway 及既有 Godot /health 端点。"""

    def __init__(self, base_url: str, token: str = "", godot_health_url: str = "http://127.0.0.1:18765/health", timeout_sec: float = 2.5):
        self.base_url = base_url.rstrip("/")
        self.token = token
        self.godot_health_url = godot_health_url
        self.timeout_sec = timeout_sec

    def post_json(self, path: str, payload: Dict[str, Any], include_token: bool = False) -> Tuple[int, Dict[str, Any]]:
        url = f"{self.base_url}{path}"
        data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        headers = {"Content-Type": "application/json; charset=utf-8"}
        if include_token and self.token:
            headers["X-Live-Token"] = self.token
        req = urllib.request.Request(url, data=data, headers=headers, method="POST")
        try:
            with urllib.request.urlopen(req, timeout=self.timeout_sec) as resp:
                raw = resp.read(16 * 1024).decode("utf-8", errors="ignore")
                return resp.status, json.loads(raw) if raw else {"ok": True}
        except urllib.error.HTTPError as exc:
            raw = exc.read(4096).decode("utf-8", errors="ignore")
            try:
                parsed = json.loads(raw) if raw else {"ok": False, "error": f"http_{exc.code}"}
            except json.JSONDecodeError:
                parsed = {"ok": False, "error": f"http_{exc.code}"}
            return exc.code, parsed
        except OSError as exc:
            return 503, {"ok": False, "error": str(exc)[:120]}

    def get_json(self, url: str) -> Tuple[bool, Dict[str, Any]]:
        req = urllib.request.Request(url, method="GET")
        try:
            with urllib.request.urlopen(req, timeout=self.timeout_sec) as resp:
                raw = resp.read(32 * 1024).decode("utf-8", errors="ignore")
                return resp.status == 200, json.loads(raw) if raw else {}
        except (OSError, json.JSONDecodeError) as exc:
            return False, {"ok": False, "error": str(exc)[:120]}

    def check_godot_health(self) -> Dict[str, Any]:
        ok, payload = self.get_json(self.godot_health_url)
        return {"reachable": ok, "data": payload if isinstance(payload, dict) else {}}

    def check_live_gateway_health(self) -> Dict[str, Any]:
        ok, payload = self.get_json(f"{self.base_url}/health")
        return {"reachable": ok, "data": payload if isinstance(payload, dict) else {}}


def parse_l0_vote(text: str) -> Optional[Tuple[str, str]]:
    """解析 #投票/#vote 弹幕指令，严格校验白名单。"""
    parts = text.split()
    if not parts:
        return None
    head = parts[0].lower()
    if head not in ("#投票", "#vote"):
        return None
    if len(parts) == 2:
        alias = VOTE_OPTION_ALIASES.get(parts[1].lower())
        if alias:
            return alias
        return None
    if len(parts) >= 3:
        raw_cat = parts[1].lower()
        raw_opt = parts[2].lower()
        cat = VOTE_CATEGORY_ALIASES.get(raw_cat, raw_cat)
        if cat in VOTE_WHITELISTS:
            # 支持中文选项别名
            opt = raw_opt
            if raw_opt in VOTE_OPTION_ALIASES and VOTE_OPTION_ALIASES[raw_opt][0] == cat:
                opt = VOTE_OPTION_ALIASES[raw_opt][1]
            elif raw_opt == "关闭":
                opt = "off"
            if opt in VOTE_WHITELISTS[cat]:
                return (cat, opt)
    return None


def parse_l0_predict(text: str) -> Optional[Tuple[str, int]]:
    """解析 #预测/#predict（及 #活/#传火 简写）竞猜指令。"""
    cleaned = text.strip()
    if cleaned == "#活":
        return ("victory", -1)
    if cleaned == "#传火":
        return ("defeat", -1)
    parts = cleaned.split(maxsplit=1)
    if len(parts) < 2:
        return None
    head = parts[0].lower()
    if head not in ("#预测", "#predict"):
        return None
    arg = parts[1].strip().lower()
    if arg in ("胜", "赢", "活", "守住", "victory", "win", "outcome_victory"):
        return ("victory", -1)
    if arg in ("负", "输", "寄", "全灭", "defeat", "lose", "outcome_defeat"):
        return ("defeat", -1)
    m_surv = re.match(r"^(?:活|survivor|npc)\s*[:：]\s*(\d{1,3})$", arg)
    if m_surv:
        return ("survivor", int(m_surv.group(1)))
    return None


def parse_l0_focus(text: str) -> Optional[Tuple[int, str]]:
    """解析 #看/#focus 低优先级聚焦指令。"""
    parts = text.split(maxsplit=1)
    if len(parts) < 2:
        return None
    if parts[0].lower() not in ("#看", "#focus"):
        return None
    arg = sanitize_text(parts[1], MAX_FOCUS_NAME_LEN)
    if not arg:
        return None
    if arg.isdigit():
        return (int(arg), "")
    return (-1, arg)


def parse_admin_command(text: str) -> Optional[Tuple[str, str]]:
    """解析房主/房管 ! 指令（调用方必须先校验 is_owner or is_moderator）。"""
    cleaned = text.strip()
    if not cleaned.startswith("!"):
        return None
    parts = cleaned.split(maxsplit=1)
    head = parts[0].lower()
    arg = parts[1].strip() if len(parts) > 1 else ""

    if head == "!cam":
        mapped = ADMIN_CAM_ALIASES.get(arg.lower())
        if mapped:
            return ("cam", mapped)
        return None
    if head == "!say":
        safe_say = sanitize_text(arg, MAX_ADMIN_SAY_LEN)
        if safe_say:
            return ("say", safe_say)
        return None
    if head == "!next":
        if not arg:
            return ("next", "")
        mapped = arg.lower()
        if mapped in VOTE_OPTION_ALIASES and VOTE_OPTION_ALIASES[mapped][0] == "disaster_category":
            mapped = VOTE_OPTION_ALIASES[mapped][1]
        if mapped in VOTE_WHITELISTS["disaster_category"]:
            return ("next", mapped)
        return None
    if head == "!disaster":
        mapped = arg.lower()
        if mapped in VOTE_OPTION_ALIASES and VOTE_OPTION_ALIASES[mapped][0] == "disaster_category":
            mapped = VOTE_OPTION_ALIASES[mapped][1]
        if mapped in VOTE_WHITELISTS["disaster_category"]:
            return ("disaster", mapped)
        return None
    return None


class BridgeRouter:
    """线程安全的弹幕三层路由器、幂等去重器、限流器与审计日志账本。"""

    def __init__(
        self,
        config: BridgeConfig,
        gateway: GatewayClient,
        now_provider: Callable[[], float] = time.time,
    ):
        self.config = config
        self.gateway = gateway
        self._now = now_provider
        self._lock = threading.Lock()
        self._seen_ids: "collections.OrderedDict[str, float]" = collections.OrderedDict()
        self._user_last_l0_ts: Dict[str, float] = {}
        self._global_l0_window: Deque[float] = collections.deque()
        self._audit_logs: Deque[Dict[str, Any]] = collections.deque(maxlen=MAX_AUDIT_LOGS)
        self.stats: Dict[str, int] = {
            "received": 0,
            "duplicates": 0,
            "l0_forwarded": 0,
            "l0_cooldown_dropped": 0,
            "l0_global_limited": 0,
            "l1_forwarded": 0,
            "l1_disabled_dropped": 0,
            "admin_forwarded": 0,
            "dropped_unauthorized_admin": 0,
            "ignored": 0,
            "gateway_errors": 0,
        }
        self.yt_connected: bool = False
        self.active_video_id: str = config.yt_video_id
        self.bridge_mode: str = "youtube" if (config.yt_video_id or config.yt_channel_id) else "admin-only"

    def _record_audit(self, source: str, action: str, status: str, detail: str) -> None:
        self._audit_logs.appendleft(
            {
                "ts": round(self._now(), 3),
                "source": source,
                "action": action,
                "status": status,
                "detail": sanitize_text(detail, 100),
            }
        )

    def _check_and_mark_seen(self, message_id: str) -> bool:
        if not message_id:
            return False
        if message_id in self._seen_ids:
            return True
        self._seen_ids[message_id] = self._now()
        while len(self._seen_ids) > MAX_DEDUP_IDS:
            self._seen_ids.popitem(last=False)
        return False

    def _check_l0_rate_limits(self, author_id: str) -> Optional[str]:
        now = self._now()
        last_ts = self._user_last_l0_ts.get(author_id, float("-inf"))
        if now - last_ts < self.config.chat_user_cooldown_sec:
            return "user_cooldown"
        while self._global_l0_window and now - self._global_l0_window[0] > 10.0:
            self._global_l0_window.popleft()
        if len(self._global_l0_window) >= self.config.chat_global_rate_limit_per_10s:
            return "global_rate_limit"
        self._user_last_l0_ts[author_id] = now
        self._global_l0_window.append(now)
        return None

    def _resolve_default_target_npc_id(self) -> Optional[int]:
        health = self.gateway.check_live_gateway_health()
        agents = health.get("data", {}).get("agents") if health.get("reachable") else None
        if isinstance(agents, list) and agents:
            first_id = agents[0].get("id")
            if isinstance(first_id, int) and first_id >= 0:
                return first_id
        if health.get("reachable") and health.get("data", {}).get("alive", 1) == 0:
            return None
        return 0

    def handle_message(self, msg: ChatMessage) -> Dict[str, Any]:
        """处理单条 YouTube 消息（线程安全、幂等、风控完备）。"""
        clean_text = sanitize_text(msg.text, MAX_RAW_TEXT_LEN)
        clean_nick = sanitize_text(msg.author_name, 16) or "观众"
        clean_author = sanitize_text(msg.author_id, 48) or "anon"

        with self._lock:
            self.stats["received"] += 1
            if self._check_and_mark_seen(msg.message_id):
                self.stats["duplicates"] += 1
                return {"handled": False, "reason": "duplicate"}

        # 1. L1 打赏（Super Chat / Super Stickers）
        if msg.is_super_chat or msg.is_super_sticker or msg.amount_value > 0:
            if not self.config.enable_l1_paid_events:
                with self._lock:
                    self.stats["l1_disabled_dropped"] += 1
                    self._record_audit("yt_l1", "super_chat", "blocked_disabled", f"{clean_nick} ({msg.currency} {msg.amount_value})")
                return {"handled": False, "reason": "l1_disabled"}

            event_type = classify_super_chat_tier(msg.amount_value, msg.currency)
            target_npc_id = -1
            tip = ""
            if event_type == "anonymous_tip_note":
                resolved = self._resolve_default_target_npc_id()
                if resolved is None:
                    with self._lock:
                        self.stats["ignored"] += 1
                        self._record_audit("yt_l1", event_type, "skipped_no_target", clean_nick)
                    return {"handled": False, "reason": "no_living_target"}
                target_npc_id = resolved
                tip = sanitize_text(clean_text, MAX_L1_TIP_LEN) or "注意避险保持冷静"

            payload = {
                "eventId": f"yt-{msg.message_id}"[:64],
                "viewerId": clean_author,
                "nickname": clean_nick,
                "eventType": event_type,
                "tip": tip,
                "targetNpcId": target_npc_id,
            }
            code, resp = self.gateway.post_json("/api/v1/l1/event", payload, include_token=True)
            with self._lock:
                ok = 200 <= code < 300
                if ok:
                    self.stats["l1_forwarded"] += 1
                else:
                    self.stats["gateway_errors"] += 1
                self._record_audit("yt_l1", event_type, f"http_{code}", f"{clean_nick} {msg.currency} {msg.amount_value}")
            return {"handled": ok, "layer": "l1", "eventType": event_type, "status": code, "response": resp}

        # 2. Admin 房主 / 房管 ! 指令（普通观众一律静默丢弃）
        if clean_text.startswith("!"):
            if not (msg.is_owner or msg.is_moderator):
                with self._lock:
                    self.stats["dropped_unauthorized_admin"] += 1
                    self._record_audit("yt_admin", "unauthorized", "dropped", f"{clean_nick}: {clean_text[:30]}")
                return {"handled": False, "reason": "unauthorized_admin"}

            parsed_admin = parse_admin_command(clean_text)
            if not parsed_admin:
                with self._lock:
                    self.stats["ignored"] += 1
                return {"handled": False, "reason": "invalid_admin_cmd"}

            action, value = parsed_admin
            payload = {"viewerId": clean_author, "nickname": clean_nick, "action": action, "value": value}
            code, resp = self.gateway.post_json("/api/v1/admin/command", payload, include_token=True)
            with self._lock:
                ok = 200 <= code < 300
                if ok:
                    self.stats["admin_forwarded"] += 1
                else:
                    self.stats["gateway_errors"] += 1
                self._record_audit("yt_admin", action, f"http_{code}", f"{clean_nick}: {value}")
            return {"handled": ok, "layer": "admin", "action": action, "status": code, "response": resp}

        # 3. L0 免费弹幕指令（#投票 / #预测 / #看）
        vote = parse_l0_vote(clean_text)
        predict = None if vote else parse_l0_predict(clean_text)
        focus = None if (vote or predict) else parse_l0_focus(clean_text)
        if not (vote or predict or focus):
            with self._lock:
                self.stats["ignored"] += 1
            return {"handled": False, "reason": "not_a_command"}

        with self._lock:
            limit_reason = self._check_l0_rate_limits(clean_author)
            if limit_reason == "user_cooldown":
                self.stats["l0_cooldown_dropped"] += 1
                return {"handled": False, "reason": "user_cooldown"}
            if limit_reason == "global_rate_limit":
                self.stats["l0_global_limited"] += 1
                return {"handled": False, "reason": "global_rate_limit"}

        if vote:
            cat, opt = vote
            path = "/api/v1/l0/vote"
            payload = {"viewerId": clean_author, "nickname": clean_nick, "category": cat, "option": opt}
            audit_act = f"vote:{cat}={opt}"
        elif predict:
            p_type, npc_id = predict
            path = "/api/v1/l0/predict"
            payload = {"viewerId": clean_author, "nickname": clean_nick, "type": p_type, "targetNpcId": npc_id}
            audit_act = f"predict:{p_type}"
        else:
            npc_id, target_name = focus  # type: ignore[misc]
            path = "/api/v1/l0/focus"
            payload = {"viewerId": clean_author, "nickname": clean_nick, "targetNpcId": npc_id, "targetName": target_name}
            audit_act = f"focus:{npc_id if npc_id >= 0 else target_name}"

        code, resp = self.gateway.post_json(path, payload, include_token=False)
        with self._lock:
            ok = 200 <= code < 300
            if ok:
                self.stats["l0_forwarded"] += 1
            else:
                self.stats["gateway_errors"] += 1
            self._record_audit("yt_l0", audit_act, f"http_{code}", clean_nick)
        return {"handled": ok, "layer": "l0", "path": path, "status": code, "response": resp}

    def execute_console_action(self, body: Dict[str, Any]) -> Tuple[int, Dict[str, Any]]:
        """执行手机端房主 Web 遥控面板动作（已通过 ADMIN_CONSOLE_TOKEN 鉴权）。"""
        action = sanitize_text(body.get("action"), 24).lower()
        value = sanitize_text(body.get("value"), MAX_ADMIN_SAY_LEN)
        if action in ("cam", "say", "next", "disaster"):
            code, resp = self.gateway.post_json(
                "/api/v1/admin/command",
                {"viewerId": "console_owner", "nickname": "房主面板", "action": action, "value": value},
                include_token=True,
            )
            with self._lock:
                self.stats["admin_forwarded" if 200 <= code < 300 else "gateway_errors"] += 1
                self._record_audit("console", action, f"http_{code}", value)
            return (code, {"ok": 200 <= code < 300, "gatewayStatus": code, "response": resp})

        if action == "l0_vote":
            cat = sanitize_text(body.get("category"), 32).lower()
            opt = sanitize_text(body.get("option"), 32).lower()
            if cat not in VOTE_WHITELISTS or opt not in VOTE_WHITELISTS[cat]:
                return 400, {"ok": False, "error": "invalid_vote_payload"}
            code, resp = self.gateway.post_json(
                "/api/v1/l0/vote",
                {"viewerId": "console_owner", "nickname": "房主测试", "category": cat, "option": opt},
            )
            with self._lock:
                self._record_audit("console", f"vote:{cat}={opt}", f"http_{code}", "manual_test")
            return code, {"ok": 200 <= code < 300, "gatewayStatus": code, "response": resp}

        if action == "l0_predict":
            p_type = sanitize_text(body.get("type"), 24).lower()
            target_npc_id = int(body.get("targetNpcId", -1)) if str(body.get("targetNpcId", "-1")).lstrip("-").isdigit() else -1
            code, resp = self.gateway.post_json(
                "/api/v1/l0/predict",
                {"viewerId": "console_owner", "nickname": "房主测试", "type": p_type, "targetNpcId": target_npc_id},
            )
            with self._lock:
                self._record_audit("console", f"predict:{p_type}", f"http_{code}", f"npc={target_npc_id}")
            return code, {"ok": 200 <= code < 300, "gatewayStatus": code, "response": resp}

        if action == "l0_focus":
            target_name = sanitize_text(body.get("targetName"), MAX_FOCUS_NAME_LEN)
            raw_id = str(body.get("targetNpcId", "-1"))
            target_npc_id = int(raw_id) if raw_id.lstrip("-").isdigit() else -1
            code, resp = self.gateway.post_json(
                "/api/v1/l0/focus",
                {"viewerId": "console_owner", "nickname": "房主聚焦", "targetNpcId": target_npc_id, "targetName": target_name},
            )
            with self._lock:
                self._record_audit("console", "l0_focus", f"http_{code}", target_name or f"npc={target_npc_id}")
            return code, {"ok": 200 <= code < 300, "gatewayStatus": code, "response": resp}

        if action == "l1_event":
            if not self.config.enable_l1_paid_events:
                with self._lock:
                    self.stats["l1_disabled_dropped"] += 1
                    self._record_audit("console", "l1_event", "blocked_disabled", value)
                return 403, {"ok": False, "error": "l1_disabled"}
            event_type = sanitize_text(body.get("eventType"), 32).lower()
            tip = sanitize_text(body.get("tip"), MAX_L1_TIP_LEN)
            raw_id = str(body.get("targetNpcId", "0"))
            target_npc_id = int(raw_id) if raw_id.lstrip("-").isdigit() else 0
            event_id = f"console-{int(self._now() * 1000)}"
            code, resp = self.gateway.post_json(
                "/api/v1/l1/event",
                {
                    "eventId": event_id,
                    "viewerId": "console_owner",
                    "nickname": "房主测试",
                    "eventType": event_type,
                    "tip": tip,
                    "targetNpcId": target_npc_id,
                },
                include_token=True,
            )
            with self._lock:
                self._record_audit("console", f"l1:{event_type}", f"http_{code}", event_id)
            return code, {"ok": 200 <= code < 300, "gatewayStatus": code, "response": resp}

        return 400, {"ok": False, "error": "unknown_action"}

    def build_status_snapshot(self) -> Dict[str, Any]:
        """构建严格脱敏的状态快照（严禁包含任何 API Key、RTMP_URL 或 Token）。"""
        godot_health = self.gateway.check_godot_health()
        with self._lock:
            return {
                "ok": True,
                "bridge_mode": self.bridge_mode,
                "yt_connected": self.yt_connected,
                "yt_video_id": self.active_video_id,
                "godot_health": godot_health,
                "enable_l1_paid_events": self.config.enable_l1_paid_events,
                "chat_user_cooldown_sec": self.config.chat_user_cooldown_sec,
                "global_rate_limit_per_10s": self.config.chat_global_rate_limit_per_10s,
                "admin_console_bind": self.config.admin_console_bind,
                "admin_console_port": self.config.admin_console_port,
                "live_gateway_url": self.config.live_gateway_url,
                "stats": dict(self.stats),
                "recent_events": list(self._audit_logs),
            }


def parse_purchase_amount(raw_text: Optional[str]) -> Tuple[float, str]:
    """解析 YouTube Super Chat / Sticker 金额文本为 (amount_value, currency_code)。"""
    cleaned = sanitize_text((raw_text or "").replace("\u00a0", " "), 64)
    if not cleaned:
        return (0.0, "USD")

    m_num = PURCHASE_NUMBER_RE.search(cleaned)
    if not m_num:
        return (0.0, "USD")

    num_str = m_num.group(1).replace(",", "").replace(" ", "")
    try:
        amount_value = float(num_str)
    except ValueError:
        return (0.0, "USD")

    prefix = cleaned[: m_num.start()].strip()
    suffix = cleaned[m_num.end() :].strip()
    label = (prefix or suffix).upper()
    currency = ""
    if label:
        # 严格精确匹配币种符号/代码，防止未知币种如 MX$ / ZZ$ 误命中 $ 被夸大为 USD
        for token, code in CURRENCY_SYMBOL_PREFIXES:
            if label == token.upper():
                currency = code
                break
        if not currency:
            m_code = re.search(r"\b([A-Z]{3})\b", label)
            currency = m_code.group(1) if m_code else label[:8]
    return (amount_value, currency or "USD")


def _extract_yt_initial_data(watch_html: str) -> Optional[Dict[str, Any]]:
    """使用 JSONDecoder.raw_decode 从桌面观看页 HTML 安全提取 ytInitialData。"""
    decoder = json.JSONDecoder()
    for match in YT_INITIAL_DATA_MARKER_RE.finditer(watch_html):
        start = match.end()
        while start < len(watch_html) and watch_html[start].isspace():
            start += 1
        if start >= len(watch_html) or watch_html[start] != "{":
            continue
        try:
            obj, _ = decoder.raw_decode(watch_html, start)
        except json.JSONDecodeError:
            continue
        if isinstance(obj, dict):
            return obj
    return None


def _find_first_dict_by_key(node: Any, target_key: str, max_depth: int = 32) -> Optional[Dict[str, Any]]:
    """受深度限制的迭代/DFS 查找第一个指定键的字典对象，防止恶意嵌套爆栈。"""
    stack: List[Tuple[Any, int]] = [(node, 0)]
    while stack:
        current, depth = stack.pop()
        if depth > max_depth:
            continue
        if isinstance(current, dict):
            val = current.get(target_key)
            if isinstance(val, dict):
                return val
            for v in reversed(list(current.values())):
                if isinstance(v, (dict, list)):
                    stack.append((v, depth + 1))
        elif isinstance(current, list):
            for item in reversed(current):
                if isinstance(item, (dict, list)):
                    stack.append((item, depth + 1))
    return None


def _extract_continuation_token(container: Any) -> str:
    """从 continuation 容器中按优先级提取分页游标字符串。"""
    if not isinstance(container, dict):
        return ""
    for key in ("invalidationContinuationData", "timedContinuationData", "reloadContinuationData"):
        block = container.get(key)
        if isinstance(block, dict):
            cont_cursor = block.get("continuation")
            if isinstance(cont_cursor, str) and cont_cursor.strip():
                return cont_cursor.strip()
    return ""


def _pick_live_chat_continuation(live_chat_renderer: Dict[str, Any]) -> str:
    """优先选择「Live chat / 全部消息」continuation，避免 Top chat 过滤掉观众 # 指令。"""
    sub_menu = _find_first_dict_by_key(live_chat_renderer, "sortFilterSubMenuRenderer", max_depth=12)
    items = sub_menu.get("subMenuItems") if isinstance(sub_menu, dict) else None
    if isinstance(items, list) and items:
        # 优先按标题精准识别「All messages / Live chat」，其次默认第 2 项
        for item in items:
            if not isinstance(item, dict):
                continue
            title = str(item.get("title") or "")
            if ALL_MESSAGES_TITLE_RE.search(title):
                cont_cursor = _extract_continuation_token(item.get("continuation"))
                if cont_cursor:
                    return cont_cursor
        if len(items) >= 2 and isinstance(items[1], dict):
            cont_cursor = _extract_continuation_token(items[1].get("continuation"))
            if cont_cursor:
                return cont_cursor
        if isinstance(items[0], dict):
            cont_cursor = _extract_continuation_token(items[0].get("continuation"))
            if cont_cursor:
                return cont_cursor

    continuations = live_chat_renderer.get("continuations")
    if isinstance(continuations, list):
        for cont in continuations:
            cont_cursor = _extract_continuation_token(cont)
            if cont_cursor:
                return cont_cursor
    return ""


def extract_innertube_bootstrap(watch_html: str) -> Tuple[str, str, str]:
    """从 YouTube 桌面版 watch HTML 提取 (api_key, client_version, continuation)。"""
    if not watch_html:
        raise RuntimeError("Empty YouTube watch page HTML.")

    m_key = INNERTUBE_API_KEY_RE.search(watch_html)
    if not m_key:
        raise RuntimeError("Could not extract INNERTUBE_API_KEY from YouTube watch page.")
    innertube_key = html.unescape(m_key.group(1)).strip()
    if not innertube_key:
        raise RuntimeError("Extracted empty INNERTUBE_API_KEY from YouTube watch page.")

    m_ver = INNERTUBE_CLIENT_VERSION_RE.search(watch_html)
    client_version = (
        html.unescape(m_ver.group(1)).strip() if m_ver and m_ver.group(1).strip() else DEFAULT_INNERTUBE_CLIENT_VERSION
    )

    continuation = ""
    initial_data = _extract_yt_initial_data(watch_html)
    if initial_data is not None:
        live_chat_renderer = _find_first_dict_by_key(initial_data, "liveChatRenderer")
        if live_chat_renderer is not None:
            continuation = _pick_live_chat_continuation(live_chat_renderer)

    if not continuation and "liveChatRenderer" in watch_html:
        anchor = watch_html.find("liveChatRenderer")
        m_cont = RELOAD_CONT_FALLBACK_RE.search(watch_html[anchor : anchor + 32768])
        if m_cont:
            continuation = html.unescape(m_cont.group(1)).strip()

    if not continuation:
        raise RuntimeError("Could not extract live chat continuation from YouTube watch page.")

    return (innertube_key, client_version, continuation)


def _extract_runs_text(message_obj: Any) -> str:
    """将 Innertube message.runs 拼接为纯文本，emoji 回退到 shortcuts[0]。"""
    if not isinstance(message_obj, dict):
        return ""
    simple = message_obj.get("simpleText")
    if isinstance(simple, str) and simple:
        return simple
    runs = message_obj.get("runs")
    if not isinstance(runs, list):
        return ""
    parts: List[str] = []
    for run in runs:
        if not isinstance(run, dict):
            continue
        txt = run.get("text")
        if isinstance(txt, str):
            parts.append(txt)
            continue
        emoji = run.get("emoji")
        if isinstance(emoji, dict):
            shortcuts = emoji.get("shortcuts")
            if isinstance(shortcuts, list) and shortcuts and isinstance(shortcuts[0], str):
                parts.append(shortcuts[0])
            elif isinstance(emoji.get("emojiId"), str):
                parts.append(emoji["emojiId"])
    return "".join(parts)


def _extract_author_badges(badges: Any) -> Tuple[bool, bool]:
    """解析 authorBadges 中的 OWNER / MODERATOR 身份标志。"""
    is_owner = False
    is_moderator = False
    if not isinstance(badges, list):
        return (is_owner, is_moderator)
    for badge in badges:
        if not isinstance(badge, dict):
            continue
        renderer = badge.get("liveChatAuthorBadgeRenderer")
        if not isinstance(renderer, dict):
            continue
        icon_type = str(((renderer.get("icon") or {}).get("iconType")) or "").upper()
        if icon_type == "OWNER":
            is_owner = True
        elif icon_type == "MODERATOR":
            is_moderator = True
    return (is_owner, is_moderator)


def _parse_timestamp_usec(raw_usec: Any) -> float:
    try:
        val = int(raw_usec)
        if val > 0:
            return val / 1_000_000.0
    except (TypeError, ValueError):
        pass
    return time.time()


def parse_innertube_actions(actions: Any) -> List[ChatMessage]:
    """解析 liveChatContinuation.actions 为标准 ChatMessage 列表。"""
    if not isinstance(actions, list):
        return []
    messages: List[ChatMessage] = []
    for action in actions:
        if not isinstance(action, dict):
            continue
        item = (action.get("addChatItemAction") or {}).get("item")
        if not isinstance(item, dict):
            continue

        if "liveChatTextMessageRenderer" in item:
            renderer = item["liveChatTextMessageRenderer"]
            if not isinstance(renderer, dict):
                continue
            is_owner, is_mod = _extract_author_badges(renderer.get("authorBadges"))
            messages.append(
                ChatMessage(
                    message_id=str(renderer.get("id") or ""),
                    author_id=str(renderer.get("authorExternalChannelId") or ""),
                    author_name=_extract_runs_text(renderer.get("authorName")),
                    text=_extract_runs_text(renderer.get("message")),
                    is_owner=is_owner,
                    is_moderator=is_mod,
                    timestamp=_parse_timestamp_usec(renderer.get("timestampUsec")),
                )
            )
            continue

        for paid_key, is_sc, is_sticker in (
            ("liveChatPaidMessageRenderer", True, False),
            ("liveChatPaidStickerRenderer", False, True),
        ):
            if paid_key not in item:
                continue
            renderer = item[paid_key]
            if not isinstance(renderer, dict):
                continue
            is_owner, is_mod = _extract_author_badges(renderer.get("authorBadges"))
            raw_amount = str(((renderer.get("purchaseAmountText") or {}).get("simpleText")) or "")
            amount_value, currency = parse_purchase_amount(raw_amount)
            text = _extract_runs_text(renderer.get("message"))
            if is_sticker and not text:
                label = (((renderer.get("sticker") or {}).get("accessibility") or {}).get("accessibilityData") or {}).get("label")
                if isinstance(label, str):
                    text = label
            messages.append(
                ChatMessage(
                    message_id=str(renderer.get("id") or ""),
                    author_id=str(renderer.get("authorExternalChannelId") or ""),
                    author_name=_extract_runs_text(renderer.get("authorName")),
                    text=text,
                    is_owner=is_owner,
                    is_moderator=is_mod,
                    is_super_chat=is_sc,
                    is_super_sticker=is_sticker,
                    amount_value=amount_value,
                    currency=currency,
                    timestamp=_parse_timestamp_usec(renderer.get("timestampUsec")),
                )
            )
            break
    return messages


def _default_http_get_text(url: str, headers: Dict[str, str], timeout_sec: float) -> str:
    req = urllib.request.Request(url, headers=headers, method="GET")
    with urllib.request.urlopen(req, timeout=timeout_sec) as resp:
        # 观看页桌面 HTML 可达 1~2 MB，放宽到 8 MB 上限避免截断 ytInitialData
        return resp.read(8 * 1024 * 1024).decode("utf-8", errors="ignore")


def _default_http_post_json(url: str, body: bytes, headers: Dict[str, str], timeout_sec: float) -> Dict[str, Any]:
    req = urllib.request.Request(url, data=body, headers=headers, method="POST")
    with urllib.request.urlopen(req, timeout=timeout_sec) as resp:
        raw = resp.read(4 * 1024 * 1024).decode("utf-8", errors="ignore")
        parsed = json.loads(raw) if raw else {}
        return parsed if isinstance(parsed, dict) else {}


class InnertubeLiveChatReader:
    """纯 Python 标准库 YouTube Innertube Live Chat 采集器（零第三方依赖）。"""

    def __init__(
        self,
        video_id: str,
        timeout_sec: float = 10.0,
        http_get: Optional[Callable[[str, Dict[str, str], float], str]] = None,
        http_post: Optional[Callable[[str, bytes, Dict[str, str], float], Dict[str, Any]]] = None,
    ):
        if not video_id or not VIDEO_ID_RE.match(video_id):
            raise RuntimeError(f"Invalid YouTube videoId: {video_id!r}")
        self.video_id = video_id
        self.timeout_sec = timeout_sec
        self._http_get = http_get or _default_http_get_text
        self._http_post = http_post or _default_http_post_json
        self._api_key = ""
        self._client_version = DEFAULT_INNERTUBE_CLIENT_VERSION
        self._continuation = ""
        self._alive = False
        self._skip_initial_batch = True
        self.poll_interval_sec = 2.0
        self._bootstrap()

    def _bootstrap(self) -> None:
        url = f"https://www.youtube.com/live_chat?is_popout=1&v={self.video_id}"
        headers = {
            "User-Agent": DESKTOP_USER_AGENT,
            "Accept-Language": INNERTUBE_ACCEPT_LANGUAGE,
        }
        watch_html = self._http_get(url, headers, self.timeout_sec)
        self._api_key, self._client_version, self._continuation = extract_innertube_bootstrap(watch_html)
        self._alive = True

    def is_alive(self) -> bool:
        return self._alive

    def terminate(self) -> None:
        self._alive = False

    def get(self) -> List[ChatMessage]:
        if not self._alive:
            return []
        url = f"https://www.youtube.com/youtubei/v1/live_chat/get_live_chat?key={self._api_key}"
        payload = {
            "context": {
                "client": {
                    "clientName": "WEB",
                    "clientVersion": self._client_version,
                }
            },
            "continuation": self._continuation,
        }
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        headers = {
            "Content-Type": "application/json; charset=utf-8",
            "User-Agent": DESKTOP_USER_AGENT,
            "Accept-Language": INNERTUBE_ACCEPT_LANGUAGE,
        }
        data = self._http_post(url, body, headers, self.timeout_sec)
        live_chat = (data.get("continuationContents") or {}).get("liveChatContinuation")
        if not isinstance(live_chat, dict):
            self._alive = False
            if self._skip_initial_batch:
                self._skip_initial_batch = False
            return []

        next_continuation = ""
        continuations = live_chat.get("continuations")
        if isinstance(continuations, list) and continuations and isinstance(continuations[0], dict):
            first = continuations[0]
            for key in ("invalidationContinuationData", "timedContinuationData", "reloadContinuationData"):
                block = first.get(key)
                if not isinstance(block, dict):
                    continue
                tok = block.get("continuation")
                if isinstance(tok, str) and tok.strip():
                    next_continuation = tok.strip()
                raw_timeout_ms = block.get("timeoutMs")
                if isinstance(raw_timeout_ms, (int, float)) and raw_timeout_ms > 0:
                    self.poll_interval_sec = max(1.5, min(10.0, float(raw_timeout_ms) / 1000.0))
                if next_continuation:
                    break

        if next_continuation:
            self._continuation = next_continuation
        else:
            self._alive = False

        # 首轮跳过历史弹幕回放，避免重启 yt-bridge 重复执行 !next / !cam / #投票
        if self._skip_initial_batch:
            self._skip_initial_batch = False
            return []

        return parse_innertube_actions(live_chat.get("actions"))


def create_innertube_reader(video_id: str) -> InnertubeLiveChatReader:
    """创建零依赖原生 YouTube Innertube 弹幕读取器。"""
    return InnertubeLiveChatReader(video_id=video_id)


def _convert_legacy_item(item: Any) -> ChatMessage:
    """兼容外部自定义 mock 对象的最小字段适配。"""
    author = getattr(item, "author", None)
    item_type = str(getattr(item, "type", "") or "").lower()
    raw_amount = getattr(item, "amountValue", 0.0)
    try:
        amount_value = float(raw_amount or 0.0)
    except (TypeError, ValueError):
        amount_value = 0.0
    return ChatMessage(
        message_id=str(getattr(item, "id", "") or ""),
        author_id=str(getattr(author, "channelId", "") or ""),
        author_name=str(getattr(author, "name", "") or ""),
        text=str(getattr(item, "message", "") or ""),
        is_owner=bool(getattr(author, "isChatOwner", False)),
        is_moderator=bool(getattr(author, "isChatModerator", False)),
        is_super_chat=item_type == "superchat" or amount_value > 0,
        is_super_sticker=item_type == "supersticker",
        amount_value=amount_value,
        currency=str(getattr(item, "currency", "") or "USD"),
    )


def run_chat_pump_loop(
    router: BridgeRouter,
    stop_event: threading.Event,
    reader_factory: Callable[[str], Any] = create_innertube_reader,
    channel_resolver: Callable[[str], Optional[str]] = resolve_live_video_id,
    initial_backoff_sec: float = 2.0,
    max_backoff_sec: float = 60.0,
) -> None:
    """后台采集循环：支持无 ID 静默 admin-only、频道解析、指数退避重连。"""
    if not router.config.yt_video_id and not router.config.yt_channel_id:
        router.bridge_mode = "admin-only"
        router.yt_connected = False
        LOG.info("No YT_VIDEO_ID or YT_CHANNEL_ID configured; running in admin-only / dry-run mode.")
        stop_event.wait()
        return

    backoff = initial_backoff_sec
    while not stop_event.is_set():
        video_id = router.config.yt_video_id
        if not video_id and router.config.yt_channel_id:
            video_id = channel_resolver(router.config.yt_channel_id) or ""
        if not video_id or not VIDEO_ID_RE.match(video_id):
            router.yt_connected = False
            LOG.info("Waiting for active YouTube live videoId (retry in %.1fs)...", backoff)
            stop_event.wait(backoff)
            backoff = min(max_backoff_sec, backoff * 2.0)
            continue

        router.active_video_id = video_id
        chat = None
        try:
            chat = reader_factory(video_id)
            router.yt_connected = True
            backoff = initial_backoff_sec
            LOG.info("Connected to YouTube Live Chat videoId=%s", video_id)
            while not stop_event.is_set() and chat.is_alive():
                batch = chat.get()
                items = batch.sync_items() if hasattr(batch, "sync_items") else list(batch)
                for item in items:
                    msg = item if isinstance(item, ChatMessage) else _convert_legacy_item(item)
                    router.handle_message(msg)
                raw_interval = getattr(chat, "poll_interval_sec", 1.0)
                try:
                    wait_sec = max(0.5, float(raw_interval))
                except (TypeError, ValueError):
                    wait_sec = 1.0
                stop_event.wait(wait_sec)
        except Exception as exc:
            router.yt_connected = False
            LOG.warning("YouTube chat reader error (%s); reconnecting in %.1fs", exc, backoff)
            stop_event.wait(backoff)
            backoff = min(max_backoff_sec, backoff * 2.0)
        finally:
            router.yt_connected = False
            if chat is not None and hasattr(chat, "terminate"):
                try:
                    chat.terminate()
                except Exception:
                    pass


ADMIN_CONSOLE_HTML = """<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1">
<title>DisasterSandbox 房主遥控台</title>
<style>
  :root { color-scheme: dark; --bg:#0f172a; --card:#1e293b; --line:#334155; --accent:#38bdf8; --ok:#22c55e; --warn:#f59e0b; --text:#e2e8f0; --muted:#94a3b8; }
  * { box-sizing: border-box; }
  body { margin:0; font-family: system-ui, -apple-system, sans-serif; background:var(--bg); color:var(--text); padding:12px; }
  .wrap { max-width:520px; margin:0 auto; display:grid; gap:12px; }
  .card { background:var(--card); border:1px solid var(--line); border-radius:12px; padding:12px; }
  h1 { font-size:17px; margin:0 0 8px; }
  h2 { font-size:14px; margin:0 0 8px; color:var(--accent); }
  .row { display:flex; gap:8px; flex-wrap:wrap; }
  input, select, button { font-size:14px; border-radius:8px; border:1px solid var(--line); background:#0b1220; color:var(--text); padding:9px 10px; }
  input, select { flex:1; min-width:120px; }
  button { cursor:pointer; background:#0ea5e9; border-color:#0284c7; font-weight:600; }
  button.secondary { background:#334155; border-color:#475569; }
  button.warn { background:#b45309; border-color:#d97706; }
  .meta { font-size:12px; color:var(--muted); line-height:1.6; }
  .log { max-height:260px; overflow:auto; font-size:12px; display:grid; gap:6px; }
  .log-item { border-left:3px solid var(--accent); padding-left:8px; color:var(--text); }
</style>
</head>
<body>
<div class="wrap">
  <div class="card">
    <h1>DisasterSandbox 房主遥控台</h1>
    <div class="row">
      <input id="tok" type="password" placeholder="输入 ADMIN_CONSOLE_TOKEN">
      <button id="btnSave">保存并连接</button>
    </div>
    <div id="statusText" class="meta">等待认证...</div>
  </div>

  <div class="card">
    <h2>镜头控制</h2>
    <div class="row">
      <button class="secondary" data-cam="overview">全景</button>
      <button class="secondary" data-cam="resume">恢复导播</button>
      <button class="secondary" data-cam="pause">暂停导播</button>
      <button class="secondary" data-cam="pov">POV跟随</button>
      <button class="secondary" data-cam="helipad">停机坪</button>
    </div>
  </div>

  <div class="card">
    <h2>顶部公告（合规清洗，不进 LLM）</h2>
    <div class="row">
      <input id="sayText" maxlength="60" placeholder="公告内容（<=60字）">
      <button id="btnSay">发送</button>
    </div>
  </div>

  <div class="card">
    <h2>局间控制与灾种预设</h2>
    <div class="row">
      <select id="catSel">
        <option value="">保持当前</option>
        <option value="mixed">mixed 混合</option>
        <option value="natural">natural 自然</option>
        <option value="kaiju">kaiju 怪兽</option>
        <option value="other">other 其他</option>
      </select>
      <button class="warn" id="btnNext">切换下一局</button>
    </div>
  </div>

  <div class="card">
    <h2>互动测试（L0 / L1）</h2>
    <div class="row" style="margin-bottom:8px;">
      <input id="focusTarget" maxlength="24" placeholder="居民姓名或ID">
      <button class="secondary" id="btnFocus">聚焦</button>
    </div>
    <div class="row">
      <button class="secondary" id="btnVoteTest">L0投票(怪兽)</button>
      <button class="secondary" id="btnPredTest">L0预测(胜)</button>
      <button class="warn" id="btnL1Air">L1测试(空投)</button>
    </div>
  </div>

  <div class="card">
    <h2>最近 30 条审计日志</h2>
    <div id="logs" class="log"></div>
  </div>
</div>
<script>
const KEY = "ds_admin_token";
const tokInput = document.getElementById("tok");
const statusText = document.getElementById("statusText");
const logsEl = document.getElementById("logs");
tokInput.value = sessionStorage.getItem(KEY) || "";

function headers() {
  const t = sessionStorage.getItem(KEY) || "";
  return { "Content-Type": "application/json", "Authorization": "Bearer " + t };
}
async function refresh() {
  try {
    const r = await fetch("/api/status", { headers: headers() });
    if (r.status === 401 || r.status === 403) {
      statusText.textContent = "未授权或未配置 Token（HTTP " + r.status + "）";
      return;
    }
    const d = await r.json();
    const gOk = d.godot_health && d.godot_health.reachable ? "在线" : "离线";
    const s = d.stats || {};
    statusText.textContent = "模式: " + d.bridge_mode + " | YT: " + (d.yt_connected ? "已连" : "未连") +
      " | Godot: " + gOk + " | L1: " + (d.enable_l1_paid_events ? "开" : "关") +
      " | L0=" + (s.l0_forwarded||0) + " L1=" + (s.l1_forwarded||0) + " Admin=" + (s.admin_forwarded||0);
    logsEl.textContent = "";
    (d.recent_events || []).forEach(ev => {
      const div = document.createElement("div");
      div.className = "log-item";
      div.textContent = "[" + ev.source + "] " + ev.action + " (" + ev.status + ") " + ev.detail;
      logsEl.appendChild(div);
    });
  } catch (e) {
    statusText.textContent = "请求失败: " + e.message;
  }
}
async function sendAction(payload) {
  const r = await fetch("/api/action", { method: "POST", headers: headers(), body: JSON.stringify(payload) });
  const d = await r.json().catch(() => ({}));
  if (!r.ok) alert("执行失败 HTTP " + r.status + ": " + (d.error || ""));
  refresh();
}
document.getElementById("btnSave").onclick = () => {
  sessionStorage.setItem(KEY, tokInput.value.trim());
  refresh();
};
document.querySelectorAll("[data-cam]").forEach(btn => {
  btn.onclick = () => sendAction({ action: "cam", value: btn.dataset.cam });
});
document.getElementById("btnSay").onclick = () => {
  const v = document.getElementById("sayText").value.trim();
  if (v) sendAction({ action: "say", value: v });
};
document.getElementById("btnNext").onclick = () => {
  sendAction({ action: "next", value: document.getElementById("catSel").value });
};
document.getElementById("btnFocus").onclick = () => {
  const v = document.getElementById("focusTarget").value.trim();
  if (!v) return;
  if (/^\\d+$/.test(v)) sendAction({ action: "l0_focus", targetNpcId: parseInt(v, 10) });
  else sendAction({ action: "l0_focus", targetName: v });
};
document.getElementById("btnVoteTest").onclick = () => sendAction({ action: "l0_vote", category: "disaster_category", option: "kaiju" });
document.getElementById("btnPredTest").onclick = () => sendAction({ action: "l0_predict", type: "victory" });
document.getElementById("btnL1Air").onclick = () => sendAction({ action: "l1_event", eventType: "supply_airdrop" });
if (tokInput.value) refresh();
setInterval(() => { if (sessionStorage.getItem(KEY)) refresh(); }, 5000);
</script>
</body>
</html>
"""


def build_http_server(router: BridgeRouter) -> ThreadingHTTPServer:
    """创建带严格鉴权的手机端房主 Web 遥控面板服务。"""
    router.config.validate_security()

    class AdminConsoleHandler(BaseHTTPRequestHandler):
        def log_message(self, format: str, *args: Any) -> None:
            # 抑制默认 stderr 访问日志，避免意外输出敏感请求头或刷屏
            return

        def _send_json(self, status: int, data: Dict[str, Any]) -> None:
            body = json.dumps(data, ensure_ascii=False).encode("utf-8")
            self.send_response(status)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Cache-Control", "no-store")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def _extract_token(self) -> str:
            auth = (self.headers.get("Authorization") or "").strip()
            if auth.lower().startswith("bearer "):
                return auth[7:].strip()
            return (self.headers.get("X-Admin-Token") or "").strip()

        def _require_auth(self) -> bool:
            expected = router.config.admin_console_token
            if not expected:
                self._send_json(403, {"ok": False, "error": "admin_console_token_required"})
                return False
            provided = self._extract_token()
            if not provided or not hmac.compare_digest(provided, expected):
                self._send_json(401, {"ok": False, "error": "unauthorized"})
                return False
            return True

        def do_GET(self) -> None:  # noqa: N802
            path = self.path.split("?", 1)[0].rstrip("/") or "/"
            if path == "/":
                body = ADMIN_CONSOLE_HTML.encode("utf-8")
                self.send_response(200)
                self.send_header("Content-Type", "text/html; charset=utf-8")
                self.send_header("Cache-Control", "no-store")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)
                return
            if path == "/api/status":
                if not self._require_auth():
                    return
                self._send_json(200, router.build_status_snapshot())
                return
            self._send_json(404, {"ok": False, "error": "not_found"})

        def do_POST(self) -> None:  # noqa: N802
            path = self.path.split("?", 1)[0].rstrip("/") or "/"
            if path != "/api/action":
                self._send_json(404, {"ok": False, "error": "not_found"})
                return
            if not self._require_auth():
                return
            try:
                content_len = int(self.headers.get("Content-Length") or "0")
            except ValueError:
                self._send_json(400, {"ok": False, "error": "invalid_content_length"})
                return
            if content_len < 0 or content_len > MAX_HTTP_BODY_BYTES:
                self._send_json(413, {"ok": False, "error": "payload_too_large"})
                return
            raw = self.rfile.read(content_len) if content_len > 0 else b"{}"
            try:
                body = json.loads(raw.decode("utf-8"))
            except (UnicodeDecodeError, json.JSONDecodeError):
                self._send_json(400, {"ok": False, "error": "invalid_json"})
                return
            if not isinstance(body, dict):
                self._send_json(400, {"ok": False, "error": "invalid_json_object"})
                return
            code, resp = router.execute_console_action(body)
            self._send_json(code, resp)

    server = ThreadingHTTPServer((router.config.admin_console_bind, router.config.admin_console_port), AdminConsoleHandler)
    server.daemon_threads = True
    return server


def main(argv: Optional[List[str]] = None) -> int:
    logging.basicConfig(level=logging.INFO, format="[%(asctime)s] %(levelname)s %(name)s: %(message)s")
    cfg = BridgeConfig.from_env()
    try:
        cfg.validate_security()
    except ValueError as exc:
        LOG.error("%s", exc)
        return 2

    if argv and "--check-only" in argv:
        LOG.info("Config check passed (bind=%s, port=%d, l1=%s)", cfg.admin_console_bind, cfg.admin_console_port, cfg.enable_l1_paid_events)
        return 0

    gateway = GatewayClient(cfg.live_gateway_url, token=cfg.live_gateway_token, godot_health_url=cfg.godot_health_url)
    router = BridgeRouter(cfg, gateway)
    stop_event = threading.Event()

    server = build_http_server(router)
    chat_thread = threading.Thread(target=run_chat_pump_loop, args=(router, stop_event), daemon=True)
    chat_thread.start()

    def _shutdown(signum: int, frame: Any) -> None:
        LOG.info("Received signal %s, shutting down...", signum)
        stop_event.set()
        threading.Thread(target=server.shutdown, daemon=True).start()

    signal.signal(signal.SIGTERM, _shutdown)
    signal.signal(signal.SIGINT, _shutdown)

    LOG.info(
        "Admin console listening on http://%s:%d (mode=%s, token_configured=%s)",
        cfg.admin_console_bind,
        cfg.admin_console_port,
        router.bridge_mode,
        bool(cfg.admin_console_token),
    )
    try:
        server.serve_forever()
    finally:
        stop_event.set()
        server.server_close()
        chat_thread.join(timeout=3.0)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
