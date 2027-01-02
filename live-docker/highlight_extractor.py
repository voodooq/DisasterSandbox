#!/usr/bin/env python3
"""DisasterSandbox 自动高光打点器（纯 Python 3 标准库，零额外 LLM 调用）。

从 RunTelemetryLogger 产出的 run_*.jsonl 黑匣子日志中确定性识别高能事件，
执行窗口合并、时长裁剪、Top-K 评分排序并导出 highlights.json。
"""

from __future__ import annotations

import argparse
import json
from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Any


SCHEMA_VERSION = "1.0"

# 7 大确定性高光类别规格：(基础评分, 向前缓冲秒, 向后缓冲秒, 中文标签)
HIGHLIGHT_SPECS: dict[str, tuple[int, float, float, str]] = {
    "crisis_final_step": (100, 15.0, 20.0, "绝杀化解"),
    "saboteur_exposed": (95, 12.0, 23.0, "暗流曝光"),
    "disaster_onset": (90, 8.0, 27.0, "灾变降临"),
    "helipad_evac": (88, 12.0, 23.0, "机坪撤离"),
    "pov_critical": (85, 12.0, 23.0, "主角高燃"),
    "relic_awakened": (82, 10.0, 20.0, "遗物唤醒"),
    "run_end": (80, 18.0, 12.0, "终局定格"),
}


@dataclass
class HighlightCandidate:
    """单条高光候选事件及其初始裁剪窗口。"""

    category: str
    score: int
    offset_sec: float
    start_sec: float
    end_sec: float
    title_draft: str
    subtitle_hook: str
    event_ts: str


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
    """大小写不敏感提取字典非空字段值。"""
    lower_map = {str(k).lower(): v for k, v in obj.items()}
    for key in keys:
        val = lower_map.get(key.lower())
        if val is not None and val != "":
            return val
    return default


def to_int(val: Any, default: int = 0) -> int:
    try:
        return int(float(val))
    except (TypeError, ValueError):
        return default


def to_float(val: Any, default: float = 0.0) -> float:
    try:
        return float(val)
    except (TypeError, ValueError):
        return default


def to_bool(val: Any) -> bool:
    if isinstance(val, bool):
        return val
    if isinstance(val, str):
        return val.strip().lower() in {"true", "1", "yes", "on"}
    if isinstance(val, (int, float)):
        return val != 0
    return False


def _clean_text(val: Any, fallback: str = "") -> str:
    text = str(val or "").replace("\r", " ").replace("\n", " ").strip()
    return text if text else fallback


def _contains_any(text: str, keywords: tuple[str, ...]) -> bool:
    return any(kw in text for kw in keywords)


def _fmt_end_reason(reason: str) -> str:
    mapping = {
        "PreDisasterResolved": "危机提前化解",
        "DisasterAvertedVictory": "危机提前化解",
        "DisasterSurvived": "灾难幸存落幕",
        "SurvivorsVictory": "灾难幸存落幕",
        "Extinction": "文明彻底覆灭",
        "DisasterVictory": "文明彻底覆灭",
        "ManualAbort": "推演中断落幕",
    }
    return mapping.get(reason, reason or "本局落幕")


def classify_event(ev: dict[str, Any], disaster_title: str) -> tuple[str, int, str, str] | None:
    """依据 RunTelemetryLogger 真实事件名与字段确定性识别高光类别与文案。"""
    name = str(get_ci(ev, "event", "eventType", default="")).strip().lower()
    if not name:
        return None

    title_prefix = disaster_title or "灾变推演"

    # 1. 危机最后一步绝杀化解（crisis_eval 或显式别名）
    if name in {"crisis_eval", "crisis_final_step"}:
        completed = to_bool(get_ci(ev, "completed", default=False))
        started_deploy = to_bool(get_ci(ev, "startedDeployment", default=False))
        progress_after = to_int(get_ci(ev, "progressAfter", default=0))
        feedback = _clean_text(get_ci(ev, "feedback", "summary", "detail"))
        is_final = (
            name == "crisis_final_step"
            or completed
            or started_deploy
            or progress_after >= 100
            or (
                to_int(get_ci(ev, "delta", default=0)) > 0
                and _contains_any(feedback, ("最后一步", "满破", "绝杀", "全部化解", "最终部署"))
            )
        )
        if is_final:
            actor = _clean_text(get_ci(ev, "actorName", "npcName"), "市民")
            title = f"绝杀化解！{actor}推开《{title_prefix}》最后一道门"
            hook = feedback or f"{actor} 完成关键破局，全城迎来逆转！"
            return ("crisis_final_step", HIGHLIGHT_SPECS["crisis_final_step"][0], title, hook[:80])
        return None

    # 2. 内奸当众指控 / 破坏曝光 / 公决驱逐
    if name in {"expulsion", "saboteur_exposed"}:
        target = _clean_text(get_ci(ev, "targetName", "actorName"), "嫌疑人")
        is_real = to_bool(get_ci(ev, "targetWasRealSaboteur", default=False))
        tag = "真内鬼" if is_real else "嫌疑人"
        title = f"全城公决！{tag}{target}当场被驱逐"
        hook = f"累计 {to_int(get_ci(ev, 'totalVotes', default=0))} 票指认，信任彻底撕裂！"
        return ("saboteur_exposed", HIGHLIGHT_SPECS["saboteur_exposed"][0], title, hook)

    if name == "accusation":
        is_real = to_bool(get_ci(ev, "targetWasRealSaboteur", default=False))
        votes = to_int(get_ci(ev, "totalVotes", default=0))
        reason = _clean_text(get_ci(ev, "reason", "summary"))
        if is_real or votes >= 2 or _contains_any(reason, ("内鬼", "内奸", "破坏", "暴露", "指控")):
            accuser = _clean_text(get_ci(ev, "accuserName"), "市民")
            target = _clean_text(get_ci(ev, "targetName"), "目标")
            title = f"当众指控！{accuser}怒指{target}藏有暗流"
            hook = reason or f"现场公开质询，累计 {votes} 票！ "
            return ("saboteur_exposed", HIGHLIGHT_SPECS["saboteur_exposed"][0] - 1, title, hook.strip()[:80])
        return None

    if name == "sabotage":
        witnessed = to_bool(get_ci(ev, "witnessed", default=False))
        actor = _clean_text(get_ci(ev, "actorName"), "暗流角色")
        target = _clean_text(get_ci(ev, "target", "targetSummary"), "关键设施")
        reason = _clean_text(get_ci(ev, "reason", "detail"))
        score = HIGHLIGHT_SPECS["saboteur_exposed"][0] if witnessed else HIGHLIGHT_SPECS["saboteur_exposed"][0] - 3
        prefix = "现场撞破" if witnessed else "暗流出手"
        title = f"{prefix}！{actor}潜向{target}"
        hook = reason or f"{target} 遭异常干扰，危机骤然升级！"
        return ("saboteur_exposed", score, title, hook[:80])

    # 3. 灾变爆发 / 怪兽降临
    if name in {"disaster_onset", "disaster_burst", "kaiju_spawn", "kaiju_ability"}:
        if name == "kaiju_spawn":
            arch = _clean_text(get_ci(ev, "archetype", "archetypeName"), "巨兽")
            title = f"巨兽现身！{arch}踏入城市防线"
            hook = f"体高约 {to_float(get_ci(ev, 'heightMeters', default=40.0)):.0f}m，压迫感拉满！"
            return ("disaster_onset", HIGHLIGHT_SPECS["disaster_onset"][0], title, hook)
        if name == "kaiju_ability":
            arch = _clean_text(get_ci(ev, "archetype", "archetypeName"), "巨兽")
            detail = _clean_text(get_ci(ev, "detail", "summary"), "释放毁灭技")
            title = f"巨兽蓄力！{arch}{detail}"
            hook = detail[:80]
            return ("disaster_onset", HIGHLIGHT_SPECS["disaster_onset"][0] - 2, title, hook)
        ev_title = _clean_text(get_ci(ev, "title", "disasterName"), title_prefix)
        mitigated = to_bool(get_ci(ev, "mitigated", default=False))
        title = f"满破拦截！《{ev_title}》迎面逆转" if mitigated else f"灾变爆发！《{ev_title}》席卷全城"
        hook = "防护阵线启动拦截演出！" if mitigated else "倒计时归零，全城转入极限求生！"
        return ("disaster_onset", HIGHLIGHT_SPECS["disaster_onset"][0], title, hook)

    # 4. 停机坪登机撤离 / 起飞
    if name in {"helipad", "helipad_evac"}:
        action = str(get_ci(ev, "action", default="")).strip().lower()
        departed = to_int(get_ci(ev, "departedCount", default=0))
        boarded = to_int(get_ci(ev, "boardedCount", default=0))
        reason = _clean_text(get_ci(ev, "reason", "detail"))
        is_key = (
            name == "helipad_evac"
            or action in {"board", "warmup_start", "depart", "takeoff", "evacuate", "destroyed"}
            or departed > 0
            or boarded >= 4
            or _contains_any(reason, ("起飞", "升空", "登机", "撤离", "坠毁"))
        )
        if is_key:
            actor = _clean_text(get_ci(ev, "actorName"), "幸存者")
            if action in {"depart", "takeoff"} or departed > 0:
                title = f"直升机升空！{max(departed, boarded)}人脱离灾区"
                hook = reason or "最后的空中通道开启，有人成功突围！"
                score = HIGHLIGHT_SPECS["helipad_evac"][0]
            elif action == "warmup_start":
                title = f"旋翼启动！停机坪进入起飞倒计时（{boarded}人）"
                hook = reason or "最后席位争夺白热化！"
                score = HIGHLIGHT_SPECS["helipad_evac"][0] - 1
            else:
                title = f"抢占机位！{actor}登上城郊直升机"
                hook = reason or f"当前已登机 {boarded} 人，时间所剩无几！"
                score = HIGHLIGHT_SPECS["helipad_evac"][0] - 3
            return ("helipad_evac", score, title, hook[:80])
        return None

    # 5. POV 主角濒危 / 传火 / 关键死亡遗言
    if name in {"torch_relay", "pov_critical"}:
        from_name = _clean_text(get_ci(ev, "fromNpcName"), "前代主角")
        to_name = _clean_text(get_ci(ev, "toNpcName"), "继承者")
        cause = _clean_text(get_ci(ev, "deathCause"), "遇难")
        from_gen = to_int(get_ci(ev, "fromGeneration", default=1), 1)
        to_gen = to_int(get_ci(ev, "toGeneration", default=from_gen + 1), from_gen + 1)
        title = f"薪火相传！{from_name}({cause})传火给{to_name}"
        hook = f"第{from_gen}代落幕，第{to_gen}代接过遗留线索继续前行！"
        return ("pov_critical", HIGHLIGHT_SPECS["pov_critical"][0], title, hook)

    if name == "pov_arc_beat":
        is_reversal = to_bool(get_ci(ev, "isReversal", default=False))
        stage = str(get_ci(ev, "stage", default="")).strip().lower()
        kind = str(get_ci(ev, "kind", default="")).strip().lower()
        summary = _clean_text(get_ci(ev, "summary", "detail"))
        critical = (
            is_reversal
            or stage in {"turningpoint", "climax"}
            or _contains_any(kind, ("death", "critical", "injured", "betray", "reversal"))
            or _contains_any(summary, ("濒危", "重伤", "阵亡", "遗言", "死亡", "反转", "蜕变", "破防", "回头"))
        )
        if critical:
            bearer = _clean_text(get_ci(ev, "bearerName"), "主角")
            title = f"主角名场面！{bearer}迎来命运转折"
            hook = summary or "心境发生剧烈转变！"
            return ("pov_critical", HIGHLIGHT_SPECS["pov_critical"][0] - (0 if is_reversal else 2), title, hook[:80])
        return None

    # 6. 跨代遗物唤醒 / 雷达前兆锁定
    if (
        name in {"relic_awakened", "radar_omen_locked"}
        or "relic" in name
        or "legacy" in name
        or "archive" in name
        or (
            name in {"anomaly", "story_event"}
            and _contains_any(
                _clean_text(get_ci(ev, "category", "message", "detail")),
                ("遗物", "唤醒", "档案", "资料馆", "传世", "密封盒", "信标", "手记"),
            )
        )
    ):
        detail = _clean_text(get_ci(ev, "detail", "message", "summary"), "跨代档案触发新线索")
        title = "前兆锁定！观潮雷达捕获异常信号" if name == "radar_omen_locked" else "遗物唤醒！前代火种留下关键启示"
        return ("relic_awakened", HIGHLIGHT_SPECS["relic_awakened"][0], title, detail[:80])

    # 7. 局末高潮结局
    if name == "run_end":
        end_reason = _fmt_end_reason(_clean_text(get_ci(ev, "endReason")))
        title = f"终局定格！《{title_prefix}》{end_reason}"
        hook = f"本局结局：{end_reason}，完整过程已归档。"
        return ("run_end", HIGHLIGHT_SPECS["run_end"][0], title, hook)

    return None


def _clamp_window(
    start_sec: float,
    end_sec: float,
    peak_offset_sec: float,
    run_duration_sec: float,
    min_sec: float,
    max_sec: float,
) -> tuple[float, float]:
    """将高光窗口夹紧到 [0, run_duration_sec]，并尽量满足 [min_sec, max_sec] 时长约束。"""
    cap = max(0.0, run_duration_sec)
    s = max(0.0, min(start_sec, cap))
    e = max(s, min(end_sec, cap))

    if max_sec > 0.0 and (e - s) > max_sec:
        half = max_sec * 0.5
        s = max(0.0, peak_offset_sec - half)
        e = s + max_sec
        if e > cap:
            e = cap
            s = max(0.0, e - max_sec)

    if min_sec > 0.0 and (e - s) < min_sec:
        target_dur = min(min_sec, cap) if cap > 0.0 else min_sec
        missing = target_dur - (e - s)
        # 优先向后扩展，剩余空间再向前补足
        add_after = min(missing, max(0.0, cap - e))
        e += add_after
        missing -= add_after
        add_before = min(missing, s)
        s -= add_before

    return (round(s, 2), round(max(s, e), 2))


def merge_and_select_clips(
    candidates: list[HighlightCandidate],
    run_duration_sec: float,
    top_k: int,
    min_sec: float,
    max_sec: float,
    merge_gap_sec: float,
) -> list[dict[str, Any]]:
    """合并相邻窗口、应用时长裁剪，按评分取 Top-K 后按时间升序返回。"""
    if not candidates or top_k <= 0:
        return []

    ordered = sorted(candidates, key=lambda c: (c.start_sec, -c.score))
    merged: list[HighlightCandidate] = [ordered[0]]
    for cand in ordered[1:]:
        prev = merged[-1]
        if (cand.start_sec - prev.end_sec) < merge_gap_sec:
            # 合并窗口：保留更高分事件的类别与标题
            winner = cand if cand.score > prev.score else prev
            merged[-1] = HighlightCandidate(
                category=winner.category,
                score=winner.score,
                offset_sec=winner.offset_sec,
                start_sec=min(prev.start_sec, cand.start_sec),
                end_sec=max(prev.end_sec, cand.end_sec),
                title_draft=winner.title_draft,
                subtitle_hook=winner.subtitle_hook,
                event_ts=winner.event_ts,
            )
        else:
            merged.append(cand)

    normalized: list[HighlightCandidate] = []
    for item in merged:
        s, e = _clamp_window(item.start_sec, item.end_sec, item.offset_sec, run_duration_sec, min_sec, max_sec)
        normalized.append(
            HighlightCandidate(
                category=item.category,
                score=item.score,
                offset_sec=round(max(0.0, item.offset_sec), 2),
                start_sec=s,
                end_sec=e,
                title_draft=item.title_draft,
                subtitle_hook=item.subtitle_hook,
                event_ts=item.event_ts,
            )
        )

    top_items = sorted(normalized, key=lambda c: (-c.score, c.start_sec))[:top_k]
    chronological = sorted(top_items, key=lambda c: (c.start_sec, -c.score))

    clips: list[dict[str, Any]] = []
    for idx, c in enumerate(chronological, start=1):
        clips.append(
            {
                "clip_id": f"clip_{idx:02d}",
                "category": c.category,
                "score": c.score,
                "offset_sec": c.offset_sec,
                "start_sec": c.start_sec,
                "end_sec": c.end_sec,
                "duration_sec": round(max(0.0, c.end_sec - c.start_sec), 2),
                "title_draft": c.title_draft,
                "subtitle_hook": c.subtitle_hook,
                "event_ts": c.event_ts,
            }
        )
    return clips


def extract_highlights_from_file(
    jsonl_path: Path | None,
    top_k: int = 5,
    min_sec: float = 20.0,
    max_sec: float = 60.0,
    merge_gap_sec: float = 15.0,
) -> dict[str, Any]:
    """解析单个 run_*.jsonl 文件并生成标准 highlights.json 字典（损坏行优雅跳过）。"""
    generated_at = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    empty_payload: dict[str, Any] = {
        "schema_version": SCHEMA_VERSION,
        "generated_at": generated_at,
        "source_file": str(jsonl_path) if jsonl_path else "",
        "run_id": "",
        "run_start_ts": "",
        "run_duration_sec": 0.0,
        "clips": [],
    }
    if jsonl_path is None or not jsonl_path.is_file():
        return empty_payload

    events: list[tuple[dict[str, Any], datetime | None]] = []
    run_id = ""
    disaster_title = ""
    run_start_dt: datetime | None = None
    first_valid_dt: datetime | None = None

    with jsonl_path.open("r", encoding="utf-8-sig", errors="replace") as f:
        for line in f:
            raw_line = line.strip()
            if not raw_line:
                continue
            try:
                ev = json.loads(raw_line)
            except json.JSONDecodeError:
                continue
            if not isinstance(ev, dict):
                continue

            ts = parse_iso_ts(get_ci(ev, "ts", "timestamp"))
            if ts is not None and first_valid_dt is None:
                first_valid_dt = ts

            ev_name = str(get_ci(ev, "event", "eventType", default="")).strip().lower()
            if not run_id:
                run_id = _clean_text(get_ci(ev, "runId"))
            if not disaster_title:
                disaster_title = _clean_text(get_ci(ev, "disasterTitle", "disasterName", "title"))
            if ev_name == "run_start" and ts is not None and run_start_dt is None:
                run_start_dt = ts

            events.append((ev, ts))

    base_dt = run_start_dt or first_valid_dt
    if not events:
        return empty_payload

    run_start_iso = base_dt.strftime("%Y-%m-%dT%H:%M:%SZ") if base_dt is not None else ""
    max_offset = 0.0
    candidates: list[HighlightCandidate] = []

    for ev, ts in events:
        if ts is not None and base_dt is not None:
            offset_sec = max(0.0, (ts - base_dt).total_seconds())
            event_ts = ts.strftime("%Y-%m-%dT%H:%M:%SZ")
        else:
            offset_sec = max(0.0, to_float(get_ci(ev, "offsetSec", "elapsedSec", default=max_offset), max_offset))
            event_ts = ""

        if offset_sec > max_offset:
            max_offset = offset_sec

        classified = classify_event(ev, disaster_title)
        if classified is None:
            continue

        category, score, title_draft, subtitle_hook = classified
        _, pre_sec, post_sec, _ = HIGHLIGHT_SPECS[category]
        candidates.append(
            HighlightCandidate(
                category=category,
                score=score,
                offset_sec=offset_sec,
                start_sec=max(0.0, offset_sec - pre_sec),
                end_sec=offset_sec + post_sec,
                title_draft=title_draft,
                subtitle_hook=subtitle_hook,
                event_ts=event_ts,
            )
        )

    clips = merge_and_select_clips(
        candidates=candidates,
        run_duration_sec=max_offset,
        top_k=max(0, top_k),
        min_sec=max(0.0, min_sec),
        max_sec=max(min_sec, max_sec) if max_sec > 0.0 else 0.0,
        merge_gap_sec=max(0.0, merge_gap_sec),
    )
    return {
        "schema_version": SCHEMA_VERSION,
        "generated_at": generated_at,
        "source_file": str(jsonl_path),
        "run_id": run_id or jsonl_path.stem,
        "run_start_ts": run_start_iso,
        "run_duration_sec": round(max_offset, 2),
        "clips": clips,
    }


def resolve_latest_jsonl(data_dir: Path, hours: float | None = None) -> Path | None:
    """在遥测目录中定位最新的一份 run_*.jsonl（可选时间窗过滤）。"""
    if not data_dir.is_dir():
        return None
    files = list(data_dir.glob("run_*.jsonl"))
    if not files:
        return None

    cutoff_ts: float | None = None
    if hours is not None and hours > 0:
        cutoff_ts = (datetime.now(timezone.utc) - timedelta(hours=hours)).timestamp()

    filtered = [f for f in files if cutoff_ts is None or f.stat().st_mtime >= cutoff_ts]
    if not filtered:
        return None
    filtered.sort(key=lambda p: (p.stat().st_mtime, p.name), reverse=True)
    return filtered[0]


def main() -> int:
    parser = argparse.ArgumentParser(description="Extract deterministic highlight clips JSON from DisasterSandbox JSONL telemetry")
    group = parser.add_mutually_exclusive_group(required=True)
    group.add_argument("--dir", help="Telemetry directory containing run_*.jsonl")
    group.add_argument("--input", help="Single run_*.jsonl file path")
    parser.add_argument("--out", default="", help="Output highlights.json path (default: <input_dir>/highlights.json)")
    parser.add_argument("--hours", type=float, default=None, help="Optional lookback window in hours when using --dir")
    parser.add_argument("--top-k", type=int, default=5, help="Maximum number of highlight clips (default: 5)")
    parser.add_argument("--min-sec", type=float, default=20.0, help="Minimum clip duration in seconds (default: 20)")
    parser.add_argument("--max-sec", type=float, default=60.0, help="Maximum clip duration in seconds (default: 60)")
    parser.add_argument("--merge-gap-sec", type=float, default=15.0, help="Merge gap threshold in seconds (default: 15)")
    args = parser.parse_args()

    if args.input:
        source_path = Path(args.input)
        default_out = source_path.parent / "highlights.json"
    else:
        data_dir = Path(args.dir)
        source_path = resolve_latest_jsonl(data_dir, hours=args.hours)
        default_out = data_dir / "highlights.json"

    out_path = Path(args.out) if args.out else default_out
    payload = extract_highlights_from_file(
        source_path,
        top_k=args.top_k,
        min_sec=args.min_sec,
        max_sec=args.max_sec,
        merge_gap_sec=args.merge_gap_sec,
    )

    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_text(json.dumps(payload, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"[OK] Highlights written to: {out_path} (clips={len(payload['clips'])})")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
