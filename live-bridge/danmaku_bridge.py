#!/usr/bin/env python3
"""
3D AI Disaster Sandbox · P4 平台弹幕白名单桥接器模板
严格红线：仅提取白名单命令（#蓝 / #红 / #查1~#6 / 7 / 8 / 9）转发至本地 HTTP 网关 127.0.0.1:18765，
严禁将任何自由文本直接注入 LLM Prompt 或上屏！
"""
from __future__ import annotations

import json
import os
import re
import urllib.request
from typing import Optional

GATEWAY_URL = os.getenv("SANDBOX_GATEWAY_URL", "http://127.0.0.1:18765/command")
GATEWAY_TOKEN = os.getenv("SANDBOX_GATEWAY_TOKEN", "")

WHITELIST_CMD_PATTERN = re.compile(
    r"^(#蓝|#红|#查[1-6]|#角[1-6]|#活|#传火|7|8|9|blue|red|c[1-6]|p[1-6])$",
    re.IGNORECASE,
)


def parse_whitelist_command(raw_text: str) -> Optional[str]:
    """仅放行白名单枚举口令，其他弹幕一律静默丢弃。"""
    if not raw_text:
        return None
    cleaned = raw_text.strip()
    if WHITELIST_CMD_PATTERN.match(cleaned):
        return cleaned
    return None


def forward_command_to_sandbox(viewer_id: str, nickname: str, raw_text: str) -> bool:
    """将合规白名单指令以 JSON 投递给本地互动网关。"""
    cmd = parse_whitelist_command(raw_text)
    if cmd is None:
        return False

    payload = json.dumps(
        {
            "viewerId": str(viewer_id)[:32],
            "nickname": str(nickname)[:16],
            "cmd": cmd,
        },
        ensure_ascii=False,
    ).encode("utf-8")

    headers = {"Content-Type": "application/json; charset=utf-8"}
    if GATEWAY_TOKEN:
        headers["X-Sandbox-Token"] = GATEWAY_TOKEN

    req = urllib.request.Request(GATEWAY_URL, data=payload, headers=headers, method="POST")
    try:
        with urllib.request.urlopen(req, timeout=2.0) as resp:
            return resp.status == 200
    except OSError:
        return False


if __name__ == "__main__":
    # 本地自检演示：仅输出白名单解析结果，不连接真实平台
    samples = ["#蓝", "#查3", "随便骂一句自由文本", "7", "https://spam.example"]
    for s in samples:
        print(f"{s!r} -> {parse_whitelist_command(s)!r}")
