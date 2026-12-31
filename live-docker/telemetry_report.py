#!/usr/bin/env python3
"""DisasterSandbox 24h/72h 遥测成本与直播门禁报告生成器（纯 Python 3 标准库，零第三方依赖）。"""

from __future__ import annotations

import argparse
import csv
import json
import math
from collections import Counter
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Any


STORY_EVENTS = {
    "pharmacy_depleted",
    "power_outage",
    "power_restored",
    "workshop_crafted",
    "workshop_craft",
    "workshop_depleted",
    "radar_omen_locked",
    "radar_clue_debunked",
    "supermarket_depleted",
    "supermarket_empty",
}


def parse_iso_ts(raw: Any) -> datetime | None:
    """容错解析 ISO-8601 时间戳为 UTC aware datetime。"""
    if not raw or not isinstance(raw, str):
        return None
    text = raw.strip()
    if text.endswith("Z"):
        text = text[:-1] + "+00:00"
    try:
        dt = datetime.fromisoformat(text)
    except ValueError:
        return None
    if dt.tzinfo is None:
        return dt.replace(tzinfo=timezone.utc)
    return dt.astimezone(timezone.utc)


def get_ci(obj: dict[str, Any], *keys: str, default: Any = None) -> Any:
    """大小写不敏感提取字典字段值。"""
    lower_map = {k.lower(): v for k, v in obj.items()}
    for k in keys:
        val = lower_map.get(k.lower())
        if val is not None and val != "":
            return val
    return default


def to_float(val: Any, default: float = 0.0) -> float:
    try:
        return float(val)
    except (TypeError, ValueError):
        return default


def to_int(val: Any, default: int = 0) -> int:
    try:
        return int(float(val))
    except (TypeError, ValueError):
        return default


def percentile(values: list[float], p: float) -> float:
    if not values:
        return 0.0
    ordered = sorted(values)
    idx = min(len(ordered) - 1, max(0, math.ceil((p / 100.0) * len(ordered)) - 1))
    return ordered[idx]


def load_summary_csv(csv_path: Path, cutoff: datetime) -> list[dict[str, Any]]:
    if not csv_path.exists():
        return []
    rows: list[dict[str, Any]] = []
    with csv_path.open("r", encoding="utf-8-sig", newline="") as f:
        reader = csv.DictReader(f)
        for row in reader:
            ts = parse_iso_ts(get_ci(row, "Timestamp", "ts"))
            if ts is not None and ts < cutoff:
                continue
            rows.append(row)
    return rows


def scan_jsonl_files(data_dir: Path, cutoff: datetime) -> dict[str, Any]:
    stats: dict[str, Any] = {
        "files": 0,
        "run_starts": 0,
        "run_ends": 0,
        "llm_calls": 0,
        "llm_malformed": 0,
        "llm_timeouts": 0,
        "llm_retries": 0,
        "input_tokens": 0,
        "cached_tokens": 0,
        "output_tokens": 0,
        "ttft_samples": [],
        "gen_samples": [],
        "total_samples": [],
        "torch_relays": 0,
        "pov_arc_beats": 0,
        "compliance_hits": 0,
        "story_events": Counter(),
        "end_reasons": Counter(),
    }

    for jf in sorted(data_dir.glob("run_*.jsonl")):
        stats["files"] += 1
        with jf.open("r", encoding="utf-8", errors="replace") as f:
            for line in f:
                line = line.strip()
                if not line:
                    continue
                try:
                    ev = json.loads(line)
                except json.JSONDecodeError:
                    continue
                if not isinstance(ev, dict):
                    continue
                ts = parse_iso_ts(get_ci(ev, "ts", "timestamp"))
                if ts is not None and ts < cutoff:
                    continue

                name = str(get_ci(ev, "event", "eventType", default="")).strip().lower()
                if name == "run_start":
                    stats["run_starts"] += 1
                elif name == "run_end":
                    stats["run_ends"] += 1
                    reason = str(get_ci(ev, "endReason", default="unknown"))
                    stats["end_reasons"][reason] += 1
                elif name == "llm_done":
                    stats["llm_calls"] += 1
                    if get_ci(ev, "malformedJson", default=False) is True:
                        stats["llm_malformed"] += 1
                    if get_ci(ev, "timedOut", default=False) is True:
                        stats["llm_timeouts"] += 1
                    stats["llm_retries"] += to_int(get_ci(ev, "retryCount", default=0))
                    stats["input_tokens"] += to_int(get_ci(ev, "inputTokens", default=0))
                    stats["cached_tokens"] += to_int(get_ci(ev, "cachedTokens", default=0))
                    stats["output_tokens"] += to_int(get_ci(ev, "outputTokens", default=0))
                    if get_ci(ev, "isMock", default=False) is not True:
                        ttft = to_float(get_ci(ev, "ttftSec", default=-1), -1.0)
                        gen = to_float(get_ci(ev, "genSec", default=-1), -1.0)
                        tot = to_float(get_ci(ev, "totalSec", default=-1), -1.0)
                        if ttft >= 0.0:
                            stats["ttft_samples"].append(ttft)
                        if gen >= 0.0:
                            stats["gen_samples"].append(gen)
                        if tot > 0.0:
                            stats["total_samples"].append(tot)
                elif name == "torch_relay":
                    stats["torch_relays"] += 1
                elif name == "pov_arc_beat":
                    stats["pov_arc_beats"] += 1
                elif "compliance" in name or "guard" in name:
                    stats["compliance_hits"] += 1
                elif name in STORY_EVENTS:
                    stats["story_events"][name] += 1

    return stats


def build_report(
    data_dir: Path,
    hours: float,
    input_price_per_m: float,
    cached_price_per_m: float,
    output_price_per_m: float,
) -> str:
    now = datetime.now(timezone.utc)
    cutoff = now - timedelta(hours=hours)
    csv_rows = load_summary_csv(data_dir / "runs_summary.csv", cutoff)
    j = scan_jsonl_files(data_dir, cutoff)

    input_tok = j["input_tokens"]
    cached_tok = min(input_tok, j["cached_tokens"])
    uncached_tok = max(0, input_tok - cached_tok)
    output_tok = j["output_tokens"]
    cache_hit_pct = (cached_tok * 100.0 / input_tok) if input_tok > 0 else 0.0

    cost_usd = (
        (uncached_tok / 1_000_000.0) * input_price_per_m
        + (cached_tok / 1_000_000.0) * cached_price_per_m
        + (output_tok / 1_000_000.0) * output_price_per_m
    )
    projected_24h_usd = cost_usd * (24.0 / hours) if hours > 0 else 0.0

    avg_ttft = sum(j["ttft_samples"]) / len(j["ttft_samples"]) if j["ttft_samples"] else 0.0
    avg_gen = sum(j["gen_samples"]) / len(j["gen_samples"]) if j["gen_samples"] else 0.0
    p95_total = percentile(j["total_samples"], 95.0)
    malformed_rate = (j["llm_malformed"] * 100.0 / j["llm_calls"]) if j["llm_calls"] > 0 else 0.0
    timeout_rate = (j["llm_timeouts"] * 100.0 / j["llm_calls"]) if j["llm_calls"] > 0 else 0.0
    retry_rate = (j["llm_retries"] * 100.0 / j["llm_calls"]) if j["llm_calls"] > 0 else 0.0

    csv_runs = len(csv_rows)
    avg_survival = (
        sum(to_float(get_ci(r, "SurvivalRatePct")) for r in csv_rows) / csv_runs
        if csv_runs > 0
        else 0.0
    )
    crisis_solved_runs = sum(
        1
        for r in csv_rows
        if to_int(get_ci(r, "CrisisTotalSteps")) > 0
        and to_int(get_ci(r, "CrisisStepsResolved")) >= to_int(get_ci(r, "CrisisTotalSteps"))
    )
    avg_pre_min = (
        sum(to_float(get_ci(r, "PreDisasterRealMinutes")) for r in csv_rows) / csv_runs
        if csv_runs > 0
        else 0.0
    )
    avg_total_min = (
        sum(to_float(get_ci(r, "TotalRealMinutes")) for r in csv_rows) / csv_runs
        if csv_runs > 0
        else 0.0
    )

    # 门禁红绿灯判定
    g_malformed = "PASS" if malformed_rate < 3.0 else ("WARN" if malformed_rate < 8.0 else "FAIL")
    g_timeout = "PASS" if timeout_rate < 5.0 else ("WARN" if timeout_rate < 12.0 else "FAIL")
    g_p95 = "PASS" if (p95_total == 0.0 or p95_total < 8.0) else ("WARN" if p95_total < 15.0 else "FAIL")
    g_cache = "PASS" if (input_tok == 0 or cache_hit_pct >= 30.0) else ("WARN" if cache_hit_pct >= 10.0 else "FAIL")

    story_lines = [f"- `{k}`: {v}" for k, v in sorted(j["story_events"].items())]
    if not story_lines:
        story_lines = ["- （窗口内暂无建筑剧情事件）"]

    end_lines = [f"- `{k}`: {v}" for k, v in sorted(j["end_reasons"].items())]
    if not end_lines:
        end_lines = ["- （窗口内暂无终局记录）"]

    lines = [
        f"# DisasterSandbox 直播遥测报告（近 {hours:g} 小时）",
        "",
        f"- **生成时间 (UTC)**：{now.strftime('%Y-%m-%d %H:%M:%S')}Z",
        f"- **数据目录**：`{data_dir}`（扫描 JSONL `{j['files']}` 份，CSV 完局行 `{csv_runs}` 条）",
        f"- **单价基准（$/1M tokens）**：input `${input_price_per_m:.2f}` / cached `${cached_price_per_m:.2f}` / output `${output_price_per_m:.2f}`",
        "",
        "## 1. 门禁红绿灯",
        "",
        "| 指标 | 当前值 | 阈值参考 | 状态 |",
        "| :--- | :---: | :--- | :---: |",
        f"| JSON 畸形率 | `{malformed_rate:.2f}%` | `<3%` PASS / `<8%` WARN | **{g_malformed}** |",
        f"| 超时熔断率 | `{timeout_rate:.2f}%` | `<5%` PASS / `<12%` WARN | **{g_timeout}** |",
        f"| P95 总延迟 | `{p95_total:.2f}s` | `<8s` PASS / `<15s` WARN | **{g_p95}** |",
        f"| 前缀缓存命中率 | `{cache_hit_pct:.1f}%` | `>=30%` PASS / `>=10%` WARN | **{g_cache}** |",
        "",
        "## 2. Token 与成本核算",
        "",
        f"- **LLM 主思考调用次数**：`{j['llm_calls']}`（畸形 `{j['llm_malformed']}` / 超时 `{j['llm_timeouts']}` / 重试率 `{retry_rate:.2f}%`）",
        f"- **Input Tokens**：`{input_tok:,}`（其中 Cached `{cached_tok:,}`，Uncached `{uncached_tok:,}`，命中率 `{cache_hit_pct:.1f}%`）",
        f"- **Output Tokens**：`{output_tok:,}`",
        f"- **窗口估算成本**：**`${cost_usd:.4f}`**（折合 24h 预计 **`${projected_24h_usd:.4f}`**）",
        f"- **平均首字 / 生成延迟**：TTFT `{avg_ttft:.2f}s` / Gen `{avg_gen:.2f}s` / P95 `{p95_total:.2f}s`",
        "",
        "## 3. 局势与叙事指标",
        "",
        f"- **开局 / 完局数（JSONL）**：`{j['run_starts']}` / `{j['run_ends']}`",
        f"- **平均灾前 / 总现实耗时（CSV）**：`{avg_pre_min:.2f}` min / `{avg_total_min:.2f}` min",
        f"- **平均存活率（CSV）**：`{avg_survival:.1f}%`（满破局 `{crisis_solved_runs}/{csv_runs}`）",
        f"- **POV 传火 / 弧光节拍**：`{j['torch_relays']}` / `{j['pov_arc_beats']}`",
        f"- **合规拦截记录**：`{j['compliance_hits']}`",
        "",
        "### 终局分布",
        *end_lines,
        "",
        "### 建筑剧情事件分布",
        *story_lines,
        "",
    ]
    return "\n".join(lines)


def main() -> int:
    parser = argparse.ArgumentParser(description="Generate DisasterSandbox telemetry cost & gate report")
    parser.add_argument("--dir", required=True, help="Telemetry directory containing runs_summary.csv & run_*.jsonl")
    parser.add_argument("--hours", type=float, default=24.0, help="Lookback window in hours (default: 24)")
    parser.add_argument("--input-price", type=float, default=0.8, help="Input price USD per 1M tokens")
    parser.add_argument("--cached-price", type=float, default=0.2, help="Cached input price USD per 1M tokens")
    parser.add_argument("--output-price", type=float, default=3.0, help="Output price USD per 1M tokens")
    parser.add_argument("--out", default="", help="Output markdown report path")
    args = parser.parse_args()

    data_dir = Path(args.dir)
    if not data_dir.exists():
        print(f"[WARN] Telemetry directory does not exist: {data_dir}")
        return 1

    report_md = build_report(data_dir, args.hours, args.input_price, args.cached_price, args.output_price)
    if args.out:
        out_path = Path(args.out)
        out_path.parent.mkdir(parents=True, exist_ok=True)
        out_path.write_text(report_md, encoding="utf-8")
        print(f"[OK] Report written to: {out_path}")
    else:
        print(report_md)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
