#!/usr/bin/env python3
"""live-docker/highlight_extractor.py 与 clip_highlights.sh 单元测试（纯 Python 标准库）。"""

from __future__ import annotations

import json
import shutil
import subprocess
import sys
import tempfile
import unittest
from datetime import datetime, timedelta, timezone
from pathlib import Path

LIVE_DOCKER_DIR = Path(__file__).resolve().parents[1]
EXTRACTOR_PATH = LIVE_DOCKER_DIR / "highlight_extractor.py"
CLIP_SCRIPT_PATH = LIVE_DOCKER_DIR / "clip_highlights.sh"


def _ts(base: datetime, offset_sec: float) -> str:
    return (base + timedelta(seconds=offset_sec)).strftime("%Y-%m-%dT%H:%M:%SZ")


def _write_lines(path: Path, lines: list[str]) -> None:
    path.write_text("\n".join(lines) + "\n", encoding="utf-8")


def _to_wsl_path(p: Path) -> str:
    resolved = str(p.resolve())
    drive = resolved[0].lower()
    rest = resolved[2:].replace("\\", "/")
    return f"/mnt/{drive}{rest}"


class HighlightPipelineTests(unittest.TestCase):
    def test_extracts_events_computes_offset_and_sorts_chronologically(self) -> None:
        base = datetime(2027, 1, 1, 10, 0, 0, tzinfo=timezone.utc)
        with tempfile.TemporaryDirectory() as tmp:
            d = Path(tmp)
            jsonl = d / "run_demo.jsonl"
            out_json = d / "highlights.json"
            events = [
                {"ts": _ts(base, 0), "event": "run_start", "runId": "demo01", "disasterTitle": "深海核能巨蜥"},
                {"ts": _ts(base, 40), "event": "disaster_onset", "title": "深海核能巨蜥", "mitigated": False},
                {"ts": _ts(base, 140), "event": "expulsion", "targetName": "王强", "targetWasRealSaboteur": True, "totalVotes": 4},
                {"ts": _ts(base, 240), "event": "helipad", "action": "depart", "departedCount": 5, "boardedCount": 5},
                {"ts": _ts(base, 360), "event": "crisis_eval", "actorName": "林医生", "completed": True, "progressAfter": 100, "feedback": "完成最后一步绝杀"},
                {"ts": _ts(base, 480), "event": "run_end", "endReason": "PreDisasterResolved"},
            ]
            _write_lines(jsonl, [json.dumps(e, ensure_ascii=False) for e in events])

            proc = subprocess.run(
                [sys.executable, str(EXTRACTOR_PATH), "--input", str(jsonl), "--out", str(out_json), "--top-k", "5"],
                capture_output=True,
                text=True,
                encoding="utf-8",
                check=False,
            )
            self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
            data = json.loads(out_json.read_text(encoding="utf-8"))
            self.assertEqual(data["run_id"], "demo01")
            self.assertEqual(len(data["clips"]), 5)
            # 按 start_sec 升序排列
            starts = [c["start_sec"] for c in data["clips"]]
            self.assertEqual(starts, sorted(starts))
            # 验证 offset_sec 与核心字段完备
            by_cat = {c["category"]: c for c in data["clips"]}
            self.assertIn("crisis_final_step", by_cat)
            self.assertEqual(by_cat["crisis_final_step"]["offset_sec"], 360.0)
            self.assertEqual(by_cat["crisis_final_step"]["score"], 100)
            self.assertIn("saboteur_exposed", by_cat)
            self.assertIn("disaster_onset", by_cat)
            self.assertIn("helipad_evac", by_cat)
            self.assertIn("run_end", by_cat)
            for clip in data["clips"]:
                for key in ("clip_id", "category", "score", "offset_sec", "start_sec", "end_sec", "duration_sec", "title_draft", "subtitle_hook", "event_ts"):
                    self.assertIn(key, clip)
                self.assertGreaterEqual(clip["duration_sec"], 20.0)
                self.assertLessEqual(clip["duration_sec"], 60.0)

    def test_merges_nearby_windows_enforces_top_k_and_duration_bounds(self) -> None:
        base = datetime(2027, 1, 1, 10, 0, 0, tzinfo=timezone.utc)
        with tempfile.TemporaryDirectory() as tmp:
            d = Path(tmp)
            jsonl = d / "run_merge.jsonl"
            out_json = d / "highlights.json"
            # 100s 与 110s 间隔 < 15s 必须合并，且保留更高分 crisis_final_step
            events = [
                {"ts": _ts(base, 0), "event": "run_start", "runId": "merge01"},
                {"ts": _ts(base, 100), "event": "sabotage", "actorName": "甲", "target": "电塔", "witnessed": True},
                {"ts": _ts(base, 110), "event": "crisis_eval", "actorName": "乙", "completed": True, "progressAfter": 100},
                {"ts": _ts(base, 250), "event": "torch_relay", "fromNpcName": "张三", "toNpcName": "李四", "deathCause": "火灾"},
                {"ts": _ts(base, 400), "event": "kaiju_spawn", "archetype": "Dino", "heightMeters": 45},
                {"ts": _ts(base, 560), "event": "run_end", "endReason": "DisasterSurvived"},
            ]
            _write_lines(jsonl, [json.dumps(e, ensure_ascii=False) for e in events])

            proc = subprocess.run(
                [
                    sys.executable,
                    str(EXTRACTOR_PATH),
                    "--input", str(jsonl),
                    "--out", str(out_json),
                    "--top-k", "2",
                    "--min-sec", "25",
                    "--max-sec", "40",
                    "--merge-gap-sec", "15",
                ],
                capture_output=True,
                text=True,
                encoding="utf-8",
                check=False,
            )
            self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
            data = json.loads(out_json.read_text(encoding="utf-8"))
            self.assertEqual(len(data["clips"]), 2)
            self.assertEqual(data["clips"][0]["category"], "crisis_final_step")
            self.assertEqual(data["clips"][1]["category"], "disaster_onset")
            for clip in data["clips"]:
                self.assertGreaterEqual(clip["duration_sec"], 25.0)
                self.assertLessEqual(clip["duration_sec"], 40.0)

    def test_graceful_fallback_on_bad_lines_missing_fields_and_empty_dir(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            empty_dir = Path(tmp) / "empty"
            empty_dir.mkdir()
            out_empty = empty_dir / "highlights.json"
            p_empty = subprocess.run(
                [sys.executable, str(EXTRACTOR_PATH), "--dir", str(empty_dir), "--out", str(out_empty)],
                capture_output=True,
                text=True,
                encoding="utf-8",
                check=False,
            )
            self.assertEqual(p_empty.returncode, 0, p_empty.stdout + p_empty.stderr)
            self.assertEqual(json.loads(out_empty.read_text(encoding="utf-8"))["clips"], [])

            bad_jsonl = Path(tmp) / "run_bad.jsonl"
            out_bad = Path(tmp) / "bad_highlights.json"
            _write_lines(
                bad_jsonl,
                [
                    "{not valid json",
                    "[]",
                    json.dumps({"event": "llm_done"}),
                    json.dumps({"event": "run_end"}),
                ],
            )
            p_bad = subprocess.run(
                [sys.executable, str(EXTRACTOR_PATH), "--input", str(bad_jsonl), "--out", str(out_bad)],
                capture_output=True,
                text=True,
                encoding="utf-8",
                check=False,
            )
            self.assertEqual(p_bad.returncode, 0, p_bad.stdout + p_bad.stderr)
            bad_data = json.loads(out_bad.read_text(encoding="utf-8"))
            self.assertEqual(len(bad_data["clips"]), 1)
            self.assertEqual(bad_data["clips"][0]["category"], "run_end")

    def test_clip_highlights_dry_run_formats_via_wsl_or_bash(self) -> None:
        wsl = shutil.which("wsl")
        bash = wsl if wsl else shutil.which("bash")
        if not bash:
            self.skipTest("Neither wsl nor bash available")

        with tempfile.TemporaryDirectory() as tmp:
            d = Path(tmp)
            hl_path = d / "highlights.json"
            hl_path.write_text(
                json.dumps(
                    {
                        "schema_version": "1.0",
                        "run_id": "test_run",
                        "clips": [
                            {
                                "clip_id": "clip_01",
                                "category": "disaster_onset",
                                "score": 90,
                                "offset_sec": 30.0,
                                "start_sec": 22.0,
                                "end_sec": 57.0,
                                "duration_sec": 35.0,
                                "title_draft": "灾变爆发",
                                "subtitle_hook": "倒计时归零",
                                "event_ts": "2027-01-01T10:00:30Z",
                            }
                        ],
                    },
                    ensure_ascii=False,
                ),
                encoding="utf-8",
            )
            for fmt, expected_jobs in (("landscape", 1), ("portrait", 1), ("both", 2)):
                if wsl:
                    cmd = [
                        wsl, "bash", _to_wsl_path(CLIP_SCRIPT_PATH),
                        "--input", "/tmp/source.mp4",
                        "--highlights", _to_wsl_path(hl_path),
                        "--out-dir", _to_wsl_path(d / "clips"),
                        "--format", fmt,
                        "--dry-run",
                    ]
                else:
                    cmd = [
                        bash, str(CLIP_SCRIPT_PATH),
                        "--input", "/tmp/source.mp4",
                        "--highlights", str(hl_path),
                        "--out-dir", str(d / "clips"),
                        "--format", fmt,
                        "--dry-run",
                    ]
                proc = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", check=False)
                self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
                plan = json.loads(proc.stdout)
                self.assertEqual(plan["mode"], "dry-run")
                self.assertEqual(plan["clip_count"], expected_jobs)
                joined = " ".join(" ".join(j["ffmpeg_cmd"]) for j in plan["jobs"])
                if fmt in ("landscape", "both"):
                    self.assertIn("1280:720", joined)
                if fmt in ("portrait", "both"):
                    self.assertIn("1080:1920", joined)
                    self.assertIn("boxblur", joined)
                for j in plan["jobs"]:
                    self.assertTrue(j["output_srt"].endswith(".srt"))
                    self.assertNotIn("drawtext", " ".join(j["ffmpeg_cmd"]))
                # dry-run 不落盘任何 .srt 或 .mp4
                self.assertFalse((d / "clips").exists())

    def test_all_live_docker_shell_scripts_are_pure_unix_lf(self) -> None:
        sh_files = sorted(LIVE_DOCKER_DIR.glob("*.sh"))
        self.assertTrue(any(p.name == "clip_highlights.sh" for p in sh_files))
        for sf in sh_files:
            raw = sf.read_bytes()
            self.assertNotIn(b"\r", raw, f"Shell script must use pure Unix LF (found CR): {sf.name}")


if __name__ == "__main__":
    unittest.main()
