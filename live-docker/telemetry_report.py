#!/usr/bin/env python3
"""DisasterSandbox 24h/72h 遥测成本与 4核8G 压测门禁报告生成器（纯 Python 3 标准库，零第三方依赖）。"""

from __future__ import annotations

import argparse
import csv
import json
import math
import os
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


def to_optional_float(val: Any) -> float | None:
    if val is None or val == "":
        return None
    try:
        return float(val)
    except (TypeError, ValueError):
        return None


def to_int(val: Any, default: int = 0) -> int:
    try:
        return int(float(val))
    except (TypeError, ValueError):
        return default


def to_optional_int(val: Any) -> int | None:
    if val is None or val == "":
        return None
    try:
        return int(float(val))
    except (TypeError, ValueError):
        return None


def env_float(name: str, default: float) -> float:
    raw = os.getenv(name)
    if raw is None or raw.strip() == "":
        return default
    return to_float(raw, default)


def env_int(name: str, default: int) -> int:
    raw = os.getenv(name)
    if raw is None or raw.strip() == "":
        return default
    return to_int(raw, default)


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
            if not isinstance(row, dict):
                continue
            ts = parse_iso_ts(get_ci(row, "Timestamp", "ts"))
            if ts is not None and ts < cutoff:
                continue
            rows.append(row)
    return rows


def load_runtime_health(data_dir: Path, explicit_path: str = "") -> dict[str, Any]:
    """容错读取可选的容器运行时指标快照（不存在或缺失字段一律返回 None，触发 N/A 降级）。"""
    candidates: list[Path] = []
    if explicit_path:
        candidates.append(Path(explicit_path))
    else:
        candidates.append(data_dir / "runtime_health.json")
        candidates.append(data_dir / "watchdog_metrics.json")

    for path in candidates:
        if not path.is_file():
            continue
        try:
            raw = json.loads(path.read_text(encoding="utf-8-sig"))
        except (OSError, json.JSONDecodeError):
            continue
        if not isinstance(raw, dict):
            continue
        mem_mb = to_optional_float(get_ci(raw, "containerMemMb", "memoryMb", "memMb", "mem_mb"))
        restarts = to_optional_int(get_ci(raw, "restartCount", "restarts", "abnormalRestarts", "restart_count"))
        return {"source": str(path), "mem_mb": mem_mb, "restarts": restarts}

    return {"source": "", "mem_mb": None, "restarts": None}


def scan_jsonl_files(data_dir: Path, cutoff: datetime) -> dict[str, Any]:
    stats: dict[str, Any] = {
        "files": 0,
        "run_starts": 0,
        "run_ends": 0,
        "llm_calls": 0,
        "llm_malformed": 0,
        "llm_timeouts": 0,
        "llm_errors": 0,
        "llm_retries": 0,
        "has_token_fields": False,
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
                    reason = str(get_ci(ev, "endReason", default="N/A"))
                    stats["end_reasons"][reason] += 1
                elif name == "llm_done":
                    stats["llm_calls"] += 1
                    is_malformed = get_ci(ev, "malformedJson", default=False) is True
                    is_timeout = get_ci(ev, "timedOut", default=False) is True
                    is_rate_limited = get_ci(ev, "rateLimited", default=False) is True or to_int(get_ci(ev, "httpStatus", "statusCode", default=0)) == 429
                    has_err_field = bool(get_ci(ev, "error", "errorMessage", default=""))
                    is_failed = get_ci(ev, "success", default=True) is False
                    if is_malformed:
                        stats["llm_malformed"] += 1
                    if is_timeout:
                        stats["llm_timeouts"] += 1
                    if is_malformed or is_timeout or is_rate_limited or has_err_field or is_failed:
                        stats["llm_errors"] += 1

                    stats["llm_retries"] += to_int(get_ci(ev, "retryCount", default=0))
                    in_tok = to_optional_int(get_ci(ev, "inputTokens"))
                    ca_tok = to_optional_int(get_ci(ev, "cachedTokens"))
                    out_tok = to_optional_int(get_ci(ev, "outputTokens"))
                    if in_tok is not None or out_tok is not None:
                        stats["has_token_fields"] = True
                    stats["input_tokens"] += in_tok or 0
                    stats["cached_tokens"] += ca_tok or 0
                    stats["output_tokens"] += out_tok or 0

                    if get_ci(ev, "isMock", default=False) is not True:
                        ttft = to_optional_float(get_ci(ev, "ttftSec"))
                        gen = to_optional_float(get_ci(ev, "genSec"))
                        tot = to_optional_float(get_ci(ev, "totalSec"))
                        if ttft is not None and ttft >= 0.0:
                            stats["ttft_samples"].append(ttft)
                        if gen is not None and gen >= 0.0:
                            stats["gen_samples"].append(gen)
                        if tot is not None and tot > 0.0:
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


def evaluate_gates(
    stats: dict[str, Any],
    runtime: dict[str, Any],
    projected_24h_usd: float | None,
    mem_warn_mb: float,
    mem_crit_mb: float,
    max_restarts: int,
    max_llm_error_rate: float,
    max_daily_cost: float,
) -> tuple[bool, list[dict[str, str]]]:
    """根据 4核8G 压测验收门槛评估各指标状态，缺失字段标记 N/A 且不崩溃。"""
    checks: list[dict[str, str]] = []
    failed = False

    def add_check(name: str, current: str, threshold: str, status: str) -> None:
        nonlocal failed
        if status in ("WARN", "FAIL", "CRIT"):
            failed = True
        checks.append({"name": name, "current": current, "threshold": threshold, "status": status})

    mem_mb = runtime.get("mem_mb")
    if mem_mb is None:
        add_check("容器内存水位", "N/A", f"<{mem_warn_mb:g} MB PASS / >={mem_crit_mb:g} MB CRIT", "N/A")
    elif mem_mb >= mem_crit_mb:
        add_check("容器内存水位", f"{mem_mb:.0f} MB", f"<{mem_warn_mb:g} MB PASS / >={mem_crit_mb:g} MB CRIT", "CRIT")
    elif mem_mb >= mem_warn_mb:
        add_check("容器内存水位", f"{mem_mb:.0f} MB", f"<{mem_warn_mb:g} MB PASS / >={mem_crit_mb:g} MB CRIT", "WARN")
    else:
        add_check("容器内存水位", f"{mem_mb:.0f} MB", f"<{mem_warn_mb:g} MB PASS / >={mem_crit_mb:g} MB CRIT", "PASS")

    restarts = runtime.get("restarts")
    if restarts is None:
        add_check("异常重启次数", "N/A", f"<={max_restarts} PASS", "N/A")
    elif restarts > max_restarts:
        add_check("异常重启次数", str(restarts), f"<={max_restarts} PASS", "FAIL")
    else:
        add_check("异常重启次数", str(restarts), f"<={max_restarts} PASS", "PASS")

    llm_calls = stats["llm_calls"]
    if llm_calls <= 0:
        add_check("LLM 错误/限流率", "N/A", f"<={max_llm_error_rate:g}% PASS", "N/A")
    else:
        err_rate = stats["llm_errors"] * 100.0 / llm_calls
        status = "FAIL" if err_rate > max_llm_error_rate else "PASS"
        add_check("LLM 错误/限流率", f"{err_rate:.2f}% ({stats['llm_errors']}/{llm_calls})", f"<={max_llm_error_rate:g}% PASS", status)

    if projected_24h_usd is None:
        add_check("24h 预估 API 成本", "N/A", f"<=${max_daily_cost:.2f}/day PASS", "N/A")
    elif projected_24h_usd > max_daily_cost:
        add_check("24h 预估 API 成本", f"${projected_24h_usd:.4f}/day", f"<=${max_daily_cost:.2f}/day PASS", "FAIL")
    else:
        add_check("24h 预估 API 成本", f"${projected_24h_usd:.4f}/day", f"<=${max_daily_cost:.2f}/day PASS", "PASS")

    return (not failed), checks


def build_report(
    data_dir: Path,
    hours: float,
    input_price_per_m: float,
    cached_price_per_m: float,
    output_price_per_m: float,
    mem_warn_mb: float = 6144.0,
    mem_crit_mb: float = 7168.0,
    max_restarts: int = 0,
    max_llm_error_rate: float = 5.0,
    max_daily_cost: float = 5.0,
    runtime_json: str = "",
) -> tuple[str, bool, list[dict[str, str]]]:
    now = datetime.now(timezone.utc)
    cutoff = now - timedelta(hours=hours)
    csv_rows = load_summary_csv(data_dir / "runs_summary.csv", cutoff)
    j = scan_jsonl_files(data_dir, cutoff)
    runtime = load_runtime_health(data_dir, runtime_json)

    has_tokens = j["has_token_fields"]
    input_tok = j["input_tokens"]
    cached_tok = min(input_tok, j["cached_tokens"])
    uncached_tok = max(0, input_tok - cached_tok)
    output_tok = j["output_tokens"]
    cache_hit_pct = (cached_tok * 100.0 / input_tok) if input_tok > 0 else None

    if has_tokens:
        cost_usd: float | None = (
            (uncached_tok / 1_000_000.0) * input_price_per_m
            + (cached_tok / 1_000_000.0) * cached_price_per_m
            + (output_tok / 1_000_000.0) * output_price_per_m
        )
        projected_24h_usd: float | None = cost_usd * (24.0 / hours) if hours > 0 else None
    else:
        cost_usd = None
        projected_24h_usd = None

    avg_ttft = (sum(j["ttft_samples"]) / len(j["ttft_samples"])) if j["ttft_samples"] else None
    avg_gen = (sum(j["gen_samples"]) / len(j["gen_samples"])) if j["gen_samples"] else None
    p95_total = percentile(j["total_samples"], 95.0) if j["total_samples"] else None
    malformed_rate = (j["llm_malformed"] * 100.0 / j["llm_calls"]) if j["llm_calls"] > 0 else None
    timeout_rate = (j["llm_timeouts"] * 100.0 / j["llm_calls"]) if j["llm_calls"] > 0 else None
    retry_rate = (j["llm_retries"] * 100.0 / j["llm_calls"]) if j["llm_calls"] > 0 else None

    csv_runs = len(csv_rows)
    surv_vals = [to_optional_float(get_ci(r, "SurvivalRatePct")) for r in csv_rows]
    surv_vals_clean = [v for v in surv_vals if v is not None]
    avg_survival = (sum(surv_vals_clean) / len(surv_vals_clean)) if surv_vals_clean else None
    crisis_solved_runs = sum(
        1
        for r in csv_rows
        if to_int(get_ci(r, "CrisisTotalSteps")) > 0
        and to_int(get_ci(r, "CrisisStepsResolved")) >= to_int(get_ci(r, "CrisisTotalSteps"))
    )
    pre_vals = [v for v in (to_optional_float(get_ci(r, "PreDisasterRealMinutes")) for r in csv_rows) if v is not None]
    tot_vals = [v for v in (to_optional_float(get_ci(r, "TotalRealMinutes")) for r in csv_rows) if v is not None]
    avg_pre_min = (sum(pre_vals) / len(pre_vals)) if pre_vals else None
    avg_total_min = (sum(tot_vals) / len(tot_vals)) if tot_vals else None

    # 门禁红绿灯判定
    g_malformed = "N/A" if malformed_rate is None else ("PASS" if malformed_rate < 3.0 else ("WARN" if malformed_rate < 8.0 else "FAIL"))
    g_timeout = "N/A" if timeout_rate is None else ("PASS" if timeout_rate < 5.0 else ("WARN" if timeout_rate < 12.0 else "FAIL"))
    g_p95 = "N/A" if p95_total is None else ("PASS" if p95_total < 8.0 else ("WARN" if p95_total < 15.0 else "FAIL"))
    g_cache = "N/A" if cache_hit_pct is None else ("PASS" if cache_hit_pct >= 30.0 else ("WARN" if cache_hit_pct >= 10.0 else "FAIL"))

    gate_passed, soak_checks = evaluate_gates(
        stats=j,
        runtime=runtime,
        projected_24h_usd=projected_24h_usd,
        mem_warn_mb=mem_warn_mb,
        mem_crit_mb=mem_crit_mb,
        max_restarts=max_restarts,
        max_llm_error_rate=max_llm_error_rate,
        max_daily_cost=max_daily_cost,
    )

    def fmt(val: float | None, spec: str) -> str:
        return "N/A" if val is None else format(val, spec)

    story_lines = [f"- `{k}`: {v}" for k, v in sorted(j["story_events"].items())]
    if not story_lines:
        story_lines = ["- （窗口内暂无建筑剧情事件）"]

    end_lines = [f"- `{k}`: {v}" for k, v in sorted(j["end_reasons"].items())]
    if not end_lines:
        end_lines = ["- （窗口内暂无终局记录）"]

    soak_rows = [
        f"| {c['name']} | `{c['current']}` | `{c['threshold']}` | **{c['status']}** |"
        for c in soak_checks
    ]

    lines = [
        f"# DisasterSandbox 直播遥测报告（近 {hours:g} 小时）",
        "",
        f"- **生成时间 (UTC)**：{now.strftime('%Y-%m-%d %H:%M:%S')}Z",
        f"- **数据目录**：`{data_dir}`（扫描 JSONL `{j['files']}` 份，CSV 完局行 `{csv_runs}` 条）",
        f"- **压测门禁总结**：**`GATE={'PASS' if gate_passed else 'FAIL'}`**",
        f"- **运行时快照**：`{runtime['source'] or 'N/A（未提供 runtime_health.json）'}`",
        f"- **单价基准（$/1M tokens）**：input `${input_price_per_m:.2f}` / cached `${cached_price_per_m:.2f}` / output `${output_price_per_m:.2f}`",
        "",
        "## 1. 4核8G 压测验收门槛",
        "",
        "| 门禁项 | 当前值 | 阈值 | 状态 |",
        "| :--- | :---: | :--- | :---: |",
        *soak_rows,
        "",
        "## 2. 推理质量红绿灯",
        "",
        "| 指标 | 当前值 | 阈值参考 | 状态 |",
        "| :--- | :---: | :--- | :---: |",
        f"| JSON 畸形率 | `{fmt(malformed_rate, '.2f')}%` | `<3%` PASS / `<8%` WARN | **{g_malformed}** |",
        f"| 超时熔断率 | `{fmt(timeout_rate, '.2f')}%` | `<5%` PASS / `<12%` WARN | **{g_timeout}** |",
        f"| P95 总延迟 | `{fmt(p95_total, '.2f')}s` | `<8s` PASS / `<15s` WARN | **{g_p95}** |",
        f"| 前缀缓存命中率 | `{fmt(cache_hit_pct, '.1f')}%` | `>=30%` PASS / `>=10%` WARN | **{g_cache}** |",
        "",
        "## 3. Token 与成本核算",
        "",
        f"- **LLM 主思考调用次数**：`{j['llm_calls']}`（畸形 `{j['llm_malformed']}` / 超时 `{j['llm_timeouts']}` / 错误限流 `{j['llm_errors']}` / 重试率 `{fmt(retry_rate, '.2f')}%`）",
        f"- **Input Tokens**：`{'N/A' if not has_tokens else f'{input_tok:,}'}`（其中 Cached `{'N/A' if not has_tokens else f'{cached_tok:,}'}`，Uncached `{'N/A' if not has_tokens else f'{uncached_tok:,}'}`，命中率 `{fmt(cache_hit_pct, '.1f')}%`）",
        f"- **Output Tokens**：`{'N/A' if not has_tokens else f'{output_tok:,}'}`",
        f"- **窗口估算成本**：**`{'N/A' if cost_usd is None else f'${cost_usd:.4f}'}`**（折合 24h 预计 **`{'N/A' if projected_24h_usd is None else f'${projected_24h_usd:.4f}'}`**）",
        f"- **平均首字 / 生成延迟**：TTFT `{fmt(avg_ttft, '.2f')}s` / Gen `{fmt(avg_gen, '.2f')}s` / P95 `{fmt(p95_total, '.2f')}s`",
        "",
        "## 4. 局势与叙事指标",
        "",
        f"- **开局 / 完局数（JSONL）**：`{j['run_starts']}` / `{j['run_ends']}`",
        f"- **平均灾前 / 总现实耗时（CSV）**：`{fmt(avg_pre_min, '.2f')}` min / `{fmt(avg_total_min, '.2f')}` min",
        f"- **平均存活率（CSV）**：`{fmt(avg_survival, '.1f')}%`（满破局 `{crisis_solved_runs}/{csv_runs}`）",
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
    return "\n".join(lines), gate_passed, soak_checks


def main() -> int:
    parser = argparse.ArgumentParser(description="Generate DisasterSandbox telemetry cost & gate report")
    parser.add_argument("--dir", required=True, help="Telemetry directory containing runs_summary.csv & run_*.jsonl")
    parser.add_argument("--hours", type=float, default=24.0, help="Lookback window in hours (default: 24)")
    parser.add_argument("--input-price", type=float, default=env_float("INPUT_PRICE_PER_M", 0.8), help="Input price USD per 1M tokens")
    parser.add_argument("--cached-price", type=float, default=env_float("CACHED_PRICE_PER_M", 0.2), help="Cached input price USD per 1M tokens")
    parser.add_argument("--output-price", type=float, default=env_float("OUTPUT_PRICE_PER_M", 3.0), help="Output price USD per 1M tokens")
    parser.add_argument("--mem-warn-mb", type=float, default=env_float("GATE_MEM_WARN_MB", 6144.0), help="Container memory warning threshold in MB (default: 6144 / 75%%)")
    parser.add_argument("--mem-crit-mb", type=float, default=env_float("GATE_MEM_CRIT_MB", 7168.0), help="Container memory critical threshold in MB (default: 7168 / 88%%)")
    parser.add_argument("--max-restarts", type=int, default=env_int("GATE_MAX_RESTARTS", 0), help="Maximum allowed abnormal restarts (default: 0)")
    parser.add_argument("--max-llm-error-rate", type=float, default=env_float("GATE_MAX_LLM_ERROR_RATE", 5.0), help="Maximum LLM error/rate-limit percentage (default: 5.0)")
    parser.add_argument("--max-daily-cost", type=float, default=env_float("GATE_MAX_DAILY_COST_USD", 5.0), help="Maximum projected 24h API cost in USD (default: 5.0)")
    parser.add_argument("--runtime-json", default="", help="Optional runtime health JSON with containerMemMb / restartCount")
    parser.add_argument("--check-gate", action="store_true", help="Exit non-zero if any configured 4c8g soak threshold is breached")
    parser.add_argument("--out", default="", help="Output markdown report path")
    args = parser.parse_args()

    data_dir = Path(args.dir)
    if not data_dir.exists():
        print(f"[WARN] Telemetry directory does not exist: {data_dir}")
        return 1

    report_md, gate_passed, _ = build_report(
        data_dir=data_dir,
        hours=args.hours,
        input_price_per_m=args.input_price,
        cached_price_per_m=args.cached_price,
        output_price_per_m=args.output_price,
        mem_warn_mb=args.mem_warn_mb,
        mem_crit_mb=args.mem_crit_mb,
        max_restarts=args.max_restarts,
        max_llm_error_rate=args.max_llm_error_rate,
        max_daily_cost=args.max_daily_cost,
        runtime_json=args.runtime_json,
    )
    if args.out:
        out_path = Path(args.out)
        out_path.parent.mkdir(parents=True, exist_ok=True)
        out_path.write_text(report_md, encoding="utf-8")
        print(f"[OK] Report written to: {out_path}")
    else:
        print(report_md)

    if args.check_gate and not gate_passed:
        return 2
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
