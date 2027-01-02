#!/usr/bin/env python3
"""live-docker/telemetry_report.py 与 *.sh 纯 Unix LF 单元测试（仅 Python 标准库）。"""

from __future__ import annotations

import json
import subprocess
import sys
import tempfile
import unittest
from datetime import datetime, timezone
from pathlib import Path

LIVE_DOCKER_DIR = Path(__file__).resolve().parents[1]
SCRIPT_PATH = LIVE_DOCKER_DIR / "telemetry_report.py"


def _now_iso() -> str:
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def _write_jsonl(path: Path, events: list[dict]) -> None:
    path.write_text("\n".join(json.dumps(e, ensure_ascii=False) for e in events) + "\n", encoding="utf-8")


def _run_report(data_dir: Path, *extra_args: str) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        [sys.executable, str(SCRIPT_PATH), "--dir", str(data_dir), "--hours", "24", "--check-gate", *extra_args],
        capture_output=True,
        text=True,
        encoding="utf-8",
        check=False,
    )


class TelemetryReportGateTests(unittest.TestCase):
    def test_pass_when_all_metrics_within_4c8g_thresholds(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            d = Path(tmp)
            _write_jsonl(
                d / "run_ok.jsonl",
                [
                    {"ts": _now_iso(), "event": "run_start"},
                    {
                        "ts": _now_iso(),
                        "event": "llm_done",
                        "inputTokens": 2000,
                        "cachedTokens": 1200,
                        "outputTokens": 300,
                        "ttftSec": 0.4,
                        "genSec": 1.1,
                        "totalSec": 1.5,
                        "malformedJson": False,
                        "timedOut": False,
                    },
                    {"ts": _now_iso(), "event": "run_end", "endReason": "DisasterAvertedVictory"},
                ],
            )
            (d / "runtime_health.json").write_text(
                json.dumps({"containerMemMb": 3200, "restartCount": 0}),
                encoding="utf-8",
            )
            proc = _run_report(d)
            self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
            self.assertIn("GATE=PASS", proc.stdout)

    def test_fail_on_memory_warning_and_critical(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            d = Path(tmp)
            (d / "runtime_health.json").write_text(json.dumps({"containerMemMb": 6200, "restartCount": 0}), encoding="utf-8")
            proc_warn = _run_report(d)
            self.assertNotEqual(proc_warn.returncode, 0)
            self.assertIn("WARN", proc_warn.stdout)

            (d / "runtime_health.json").write_text(json.dumps({"containerMemMb": 7200, "restartCount": 0}), encoding="utf-8")
            proc_crit = _run_report(d)
            self.assertNotEqual(proc_crit.returncode, 0)
            self.assertIn("CRIT", proc_crit.stdout)

    def test_fail_on_restarts_llm_error_rate_and_daily_cost(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            d = Path(tmp)
            (d / "runtime_health.json").write_text(json.dumps({"containerMemMb": 2500, "restartCount": 2}), encoding="utf-8")
            proc_restart = _run_report(d)
            self.assertNotEqual(proc_restart.returncode, 0)
            self.assertIn("异常重启次数", proc_restart.stdout)

        with tempfile.TemporaryDirectory() as tmp:
            d = Path(tmp)
            events = [{"ts": _now_iso(), "event": "llm_done", "inputTokens": 100, "outputTokens": 20} for _ in range(18)]
            events.append({"ts": _now_iso(), "event": "llm_done", "httpStatus": 429, "inputTokens": 100, "outputTokens": 0})
            events.append({"ts": _now_iso(), "event": "llm_done", "malformedJson": True, "inputTokens": 100, "outputTokens": 10})
            _write_jsonl(d / "run_err.jsonl", events)
            proc_err = _run_report(d)
            self.assertNotEqual(proc_err.returncode, 0)
            self.assertIn("10.00%", proc_err.stdout)

        with tempfile.TemporaryDirectory() as tmp:
            d = Path(tmp)
            _write_jsonl(
                d / "run_cost.jsonl",
                [
                    {
                        "ts": _now_iso(),
                        "event": "llm_done",
                        "inputTokens": 10_000_000,
                        "cachedTokens": 0,
                        "outputTokens": 1_000_000,
                    }
                ],
            )
            proc_cost = _run_report(d, "--max-daily-cost", "5.0")
            self.assertNotEqual(proc_cost.returncode, 0)
            self.assertIn("GATE=FAIL", proc_cost.stdout)

    def test_legacy_logs_and_missing_optional_fields_graceful_na(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            d = Path(tmp)
            _write_jsonl(
                d / "run_legacy.jsonl",
                [
                    {"ts": _now_iso(), "event": "run_start"},
                    {"ts": _now_iso(), "event": "llm_done"},
                    {"ts": _now_iso(), "event": "run_end"},
                ],
            )
            proc = _run_report(d)
            self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
            self.assertIn("N/A", proc.stdout)

    def test_all_live_docker_shell_scripts_are_pure_unix_lf(self) -> None:
        sh_files = sorted(LIVE_DOCKER_DIR.glob("*.sh"))
        self.assertTrue(len(sh_files) >= 1, "Expected at least ops_watchdog.sh")
        for sf in sh_files:
            raw = sf.read_bytes()
            self.assertNotIn(b"\r", raw, f"Shell script must use pure Unix LF (found CR): {sf.name}")

    def test_compose_limits_and_watchdog_disk_check_path(self) -> None:
        compose = (LIVE_DOCKER_DIR / "docker-compose.yml").read_text(encoding="utf-8")
        self.assertIn("LIVE_CPUS", compose)
        self.assertIn("LIVE_MEM_LIMIT", compose)
        env_example = (LIVE_DOCKER_DIR / ".env.example").read_text(encoding="utf-8")
        self.assertIn("LIVE_CPUS=", env_example)
        self.assertIn("LIVE_MEM_LIMIT=", env_example)
        self.assertIn("DISK_CHECK_PATH=", env_example)
        watchdog = (LIVE_DOCKER_DIR / "ops_watchdog.sh").read_text(encoding="utf-8")
        self.assertIn("DISK_CHECK_PATH", watchdog)


if __name__ == "__main__":
    unittest.main()
