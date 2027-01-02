#!/usr/bin/env bash
# DisasterSandbox 宿主机 FFmpeg 自动高光切片脚本（纯标准库 python3 解析，零 jq 依赖，严格纯 Unix LF）
# 默认生成独立 .srt 字幕文件，不依赖可能缺失中文字体的 FFmpeg drawtext。
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
INPUT_VIDEO=""
HIGHLIGHTS_JSON=""
OUT_DIR="${SCRIPT_DIR}/data/clips"
FORMAT="landscape"
DRY_RUN=0

usage() {
  cat <<'EOF'
Usage: clip_highlights.sh --input <video_file> --highlights <highlights.json> [--out-dir <dir>] [--format landscape|portrait|both] [--dry-run]
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --input) INPUT_VIDEO="${2:-}"; shift 2 ;;
    --highlights) HIGHLIGHTS_JSON="${2:-}"; shift 2 ;;
    --out-dir) OUT_DIR="${2:-}"; shift 2 ;;
    --format) FORMAT="${2:-}"; shift 2 ;;
    --dry-run) DRY_RUN=1; shift ;;
    -h|--help) usage; exit 0 ;;
    *) echo "[ERROR] Unknown argument: $1" >&2; usage >&2; exit 2 ;;
  esac
done

if [[ -z "$INPUT_VIDEO" || -z "$HIGHLIGHTS_JSON" ]]; then
  echo "[ERROR] --input and --highlights are required." >&2
  usage >&2
  exit 2
fi

case "$FORMAT" in
  landscape|portrait|both) ;;
  *)
    echo "[ERROR] Invalid --format '$FORMAT' (expected: landscape|portrait|both)." >&2
    exit 2
    ;;
esac

if [[ ! -f "$HIGHLIGHTS_JSON" ]]; then
  echo "[ERROR] Highlights JSON not found: $HIGHLIGHTS_JSON" >&2
  exit 1
fi

if ! command -v python3 >/dev/null 2>&1; then
  echo "[ERROR] python3 is required to parse highlights.json." >&2
  exit 1
fi

if (( DRY_RUN == 0 )); then
  if [[ ! -f "$INPUT_VIDEO" ]]; then
    echo "[ERROR] Source video not found: $INPUT_VIDEO" >&2
    exit 1
  fi
  if ! command -v ffmpeg >/dev/null 2>&1; then
    echo "[ERROR] ffmpeg CLI not found on host." >&2
    exit 1
  fi
fi

python3 - "$INPUT_VIDEO" "$HIGHLIGHTS_JSON" "$OUT_DIR" "$FORMAT" "$DRY_RUN" <<'PYEOF'
import json
import re
import subprocess
import sys
from pathlib import Path

input_video = sys.argv[1]
highlights_path = Path(sys.argv[2])
out_dir = Path(sys.argv[3])
fmt = sys.argv[4]
dry_run = sys.argv[5] == "1"

raw = json.loads(highlights_path.read_text(encoding="utf-8-sig"))
clips = raw.get("clips", []) if isinstance(raw, dict) else []
run_id = str(raw.get("run_id") or highlights_path.stem) if isinstance(raw, dict) else highlights_path.stem
safe_run_id = re.sub(r"[^A-Za-z0-9_.-]+", "_", run_id).strip("_") or "run"

if fmt == "both":
    targets = ["landscape", "portrait"]
else:
    targets = [fmt]


def fmt_srt_time(seconds: float) -> str:
    ms_total = max(0, int(round(seconds * 1000.0)))
    hrs = ms_total // 3_600_000
    ms_total %= 3_600_000
    mins = ms_total // 60_000
    ms_total %= 60_000
    secs = ms_total // 1000
    ms = ms_total % 1000
    return f"{hrs:02d}:{mins:02d}:{secs:02d},{ms:03d}"


def build_ffmpeg_cmd(start_sec: float, duration_sec: float, out_mp4: Path, mode: str) -> list[str]:
    base = [
        "ffmpeg",
        "-y",
        "-hide_banner",
        "-loglevel", "error",
        "-ss", f"{start_sec:.2f}",
        "-i", input_video,
        "-t", f"{duration_sec:.2f}",
    ]
    if mode == "landscape":
        vf = "scale=1280:720:force_original_aspect_ratio=decrease,pad=1280:720:(ow-iw)/2:(oh-ih)/2,format=yuv420p"
        return base + [
            "-vf", vf,
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "22",
            "-c:a", "aac", "-b:a", "128k",
            "-movflags", "+faststart",
            str(out_mp4),
        ]
    # portrait 9:16（1080x1920）：上下高斯模糊背景 + 居中清晰主画面，适配抖音/Shorts/视频号
    fc = (
        "[0:v]split=2[bg][fg];"
        "[bg]scale=1080:1920:force_original_aspect_ratio=increase,crop=1080:1920,boxblur=20:5[bgb];"
        "[fg]scale=1080:-2:force_original_aspect_ratio=decrease[fgc];"
        "[bgb][fgc]overlay=(W-w)/2:(H-h)/2,format=yuv420p[vout]"
    )
    return base + [
        "-filter_complex", fc,
        "-map", "[vout]",
        "-map", "0:a?",
        "-c:v", "libx264", "-preset", "veryfast", "-crf", "22",
        "-c:a", "aac", "-b:a", "128k",
        "-movflags", "+faststart",
        str(out_mp4),
    ]


plan = []
for idx, clip in enumerate(clips, start=1):
    if not isinstance(clip, dict):
        continue
    clip_id = re.sub(r"[^A-Za-z0-9_.-]+", "_", str(clip.get("clip_id") or f"clip_{idx:02d}"))
    category = re.sub(r"[^A-Za-z0-9_.-]+", "_", str(clip.get("category") or "highlight"))
    start_sec = max(0.0, float(clip.get("start_sec") or 0.0))
    end_sec = max(start_sec, float(clip.get("end_sec") or start_sec))
    duration_sec = float(clip.get("duration_sec") or (end_sec - start_sec))
    if duration_sec <= 0.1:
        continue
    title_draft = str(clip.get("title_draft") or "精彩高光").strip()
    subtitle_hook = str(clip.get("subtitle_hook") or "").strip()

    for mode in targets:
        stem = f"{safe_run_id}_{clip_id}_{category}_{mode}"
        out_mp4 = out_dir / f"{stem}.mp4"
        out_srt = out_dir / f"{stem}.srt"
        cmd = build_ffmpeg_cmd(start_sec, duration_sec, out_mp4, mode)
        plan.append(
            {
                "clip_id": clip_id,
                "category": category,
                "format": mode,
                "start_sec": round(start_sec, 2),
                "end_sec": round(end_sec, 2),
                "duration_sec": round(duration_sec, 2),
                "output_video": str(out_mp4),
                "output_srt": str(out_srt),
                "title_draft": title_draft,
                "subtitle_hook": subtitle_hook,
                "ffmpeg_cmd": cmd,
            }
        )

if dry_run:
    print(
        json.dumps(
            {
                "mode": "dry-run",
                "format": fmt,
                "source_video": input_video,
                "highlights_json": str(highlights_path),
                "out_dir": str(out_dir),
                "clip_count": len(plan),
                "jobs": plan,
            },
            ensure_ascii=False,
            indent=2,
        )
    )
    sys.exit(0)

out_dir.mkdir(parents=True, exist_ok=True)
for job in plan:
    srt_lines = [
        "1",
        f"{fmt_srt_time(0.0)} --> {fmt_srt_time(job['duration_sec'])}",
        job["title_draft"],
    ]
    if job["subtitle_hook"]:
        srt_lines.append(job["subtitle_hook"])
    Path(job["output_srt"]).write_text("\n".join(srt_lines) + "\n", encoding="utf-8")
    subprocess.run(job["ffmpeg_cmd"], check=True)

print(f"[OK] Generated {len(plan)} clip(s) into {out_dir}")
PYEOF
