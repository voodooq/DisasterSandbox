"""将 raw_audio/ 中的 CC0 原始音频标准化转码为 Ogg Vorbis 并同步分发到 3 个目标目录。

标准化规范：
- 统一采样率 44100 Hz、双声道、libvorbis (.ogg)；
- ambient_city.ogg：-28 LUFS，3s 三角交叉淡化实现无缝循环（不足 35s 时动态按实际时长裁切）；
- alarm/onset_impact/kaiju_roar/clue_cleared/victory_cheer：分别按目标 LUFS、最长时长裁切并加末尾 0.3s 淡出；
- bgm_tension_loop (-26 LUFS) / bgm_calamity_loop (-24 LUFS)：保留完整循环长度；
- 输出 processed_manifest.json（含 SHA-256、时长、字节数、LUFS），并同步至 Release 与 Docker 挂载目录。
"""

from __future__ import annotations

import hashlib
import json
import logging
import shutil
import subprocess
import sys
from dataclasses import asdict, dataclass
from pathlib import Path

logging.basicConfig(level=logging.INFO, format="[%(levelname)s] %(message)s")
logger = logging.getLogger("process_cc0_audio")

REPO_ROOT = Path(__file__).resolve().parent.parent
RAW_AUDIO_DIR = REPO_ROOT / "raw_audio"
PRIMARY_OUT_DIR = REPO_ROOT / "Assets" / "Audio"
RELEASE_OUT_DIR = REPO_ROOT.parent / "DisasterSandbox_Release" / "Assets" / "Audio"
DOCKER_OUT_DIR = REPO_ROOT / "live-docker" / "data" / "audio"
MANIFEST_PATH = RAW_AUDIO_DIR / "processed_manifest.json"
SUPPORTED_EXTS = (".ogg", ".wav", ".mp3", ".flac", ".m4a")


@dataclass(frozen=True)
class SlotSpec:
    """单个音频槽位的转码与响度规格。"""

    slot: str
    target_lufs: float
    max_duration_sec: float | None
    seamless_crossfade_sec: float = 0.0
    fade_out_sec: float = 0.0


SLOTS: tuple[SlotSpec, ...] = (
    SlotSpec("ambient_city", -28.0, 35.0, seamless_crossfade_sec=3.0),
    SlotSpec("alarm", -16.0, 4.0, fade_out_sec=0.3),
    SlotSpec("onset_impact", -14.0, 5.0, fade_out_sec=0.3),
    SlotSpec("kaiju_roar", -14.0, 4.5, fade_out_sec=0.3),
    SlotSpec("clue_cleared", -18.0, 2.0, fade_out_sec=0.3),
    SlotSpec("victory_cheer", -16.0, 5.0, fade_out_sec=0.3),
    SlotSpec("bgm_tension_loop", -26.0, None),
    SlotSpec("bgm_calamity_loop", -24.0, None),
)


def probe_duration_sec(media_path: Path) -> float:
    """使用 ffprobe 获取音频时长（秒）。"""
    res = subprocess.run(
        [
            "ffprobe",
            "-v",
            "error",
            "-show_entries",
            "format=duration",
            "-of",
            "default=noprint_wrappers=1:nokey=1",
            str(media_path),
        ],
        capture_output=True,
        text=True,
        check=True,
    )
    return float(res.stdout.strip())


def sha256_file(path: Path) -> str:
    """计算文件大写 SHA-256。"""
    h = hashlib.sha256()
    with path.open("rb") as fh:
        for chunk in iter(lambda: fh.read(65536), b""):
            h.update(chunk)
    return h.hexdigest().upper()


def find_raw_source(slot: str) -> Path | None:
    """在 raw_audio/ 中查找指定槽位已就绪的原始音频。"""
    for ext in SUPPORTED_EXTS:
        candidate = RAW_AUDIO_DIR / f"{slot}{ext}"
        if candidate.is_file() and candidate.stat().st_size > 0:
            return candidate
    return None


def transcode_slot(spec: SlotSpec, src: Path, dst: Path) -> dict[str, object]:
    """按槽位规则运行 FFmpeg 转码输出 44100Hz 双声道 Ogg Vorbis。"""
    src_dur = probe_duration_sec(src)
    if src_dur <= 0.05:
        raise ValueError(f"原始音频时长异常: {src.name} ({src_dur:.3f}s)")

    loudnorm = f"loudnorm=I={spec.target_lufs:.1f}:TP=-1.5:LRA=11"
    cmd: list[str] = ["ffmpeg", "-y", "-hide_banner", "-loglevel", "error", "-i", str(src)]

    if spec.seamless_crossfade_sec > 0.0 and src_dur > spec.seamless_crossfade_sec * 2.5:
        cf = spec.seamless_crossfade_sec
        end_pos = min(spec.max_duration_sec or src_dur, src_dur)
        # 截取 [cf, end_pos] 与 [0, cf] 做三角交叉淡化，彻底消除循环接缝咔哒声
        filt = (
            f"[0:a]aformat=sample_rates=44100:channel_layouts=stereo,{loudnorm},asplit=2[a1][a2];"
            f"[a1]atrim=start={cf:.3f}:end={end_pos:.3f},asetpts=PTS-STARTPTS[body];"
            f"[a2]atrim=start=0:end={cf:.3f},asetpts=PTS-STARTPTS[head];"
            f"[body][head]acrossfade=d={cf:.3f}:c1=tri:c2=tri[out]"
        )
        cmd.extend(["-filter_complex", filt, "-map", "[out]"])
    else:
        filters = [f"aformat=sample_rates=44100:channel_layouts=stereo", loudnorm]
        target_dur = src_dur
        if spec.max_duration_sec is not None and src_dur > spec.max_duration_sec:
            target_dur = spec.max_duration_sec
            filters.insert(0, f"atrim=start=0:end={target_dur:.3f},asetpts=PTS-STARTPTS")
        if spec.fade_out_sec > 0.0 and target_dur > spec.fade_out_sec * 1.5:
            fade_start = max(0.0, target_dur - spec.fade_out_sec)
            filters.append(f"afade=t=out:st={fade_start:.3f}:d={spec.fade_out_sec:.3f}")
        cmd.extend(["-af", ",".join(filters)])

    cmd.extend([
        "-ar", "44100",
        "-ac", "2",
        "-c:a", "libvorbis",
        "-q:a", "5",
        str(dst),
    ])

    subprocess.run(cmd, check=True)
    out_dur = probe_duration_sec(dst)
    if out_dur <= 0.0:
        raise RuntimeError(f"转码输出时长无效: {dst}")

    return {
        "slot": spec.slot,
        "source_file": src.name,
        "output_file": dst.name,
        "target_lufs": spec.target_lufs,
        "duration_sec": round(out_dur, 2),
        "size_bytes": dst.stat().st_size,
        "sha256": sha256_file(dst),
    }


def sync_to_targets() -> dict[str, list[str]]:
    """将 Assets/Audio/*.ogg 完整同步复制到 Windows 发布目录与 Linux Docker 挂载目录。"""
    PRIMARY_OUT_DIR.mkdir(parents=True, exist_ok=True)
    RELEASE_OUT_DIR.mkdir(parents=True, exist_ok=True)
    DOCKER_OUT_DIR.mkdir(parents=True, exist_ok=True)

    synced: dict[str, list[str]] = {"primary": [], "release": [], "docker": []}
    for ogg in sorted(PRIMARY_OUT_DIR.glob("*.ogg")):
        synced["primary"].append(ogg.name)
        shutil.copy2(ogg, RELEASE_OUT_DIR / ogg.name)
        synced["release"].append(ogg.name)
        shutil.copy2(ogg, DOCKER_OUT_DIR / ogg.name)
        synced["docker"].append(ogg.name)
    return synced


def main() -> int:
    """扫描 raw_audio/ 并执行全量标准化转码与三目录同步。"""
    RAW_AUDIO_DIR.mkdir(parents=True, exist_ok=True)
    PRIMARY_OUT_DIR.mkdir(parents=True, exist_ok=True)

    processed: list[dict[str, object]] = []
    missing: list[str] = []

    for spec in SLOTS:
        src = find_raw_source(spec.slot)
        if src is None:
            missing.append(spec.slot)
            logger.warning("缺少原始文件，跳过槽位: %s", spec.slot)
            continue

        dst = PRIMARY_OUT_DIR / f"{spec.slot}.ogg"
        logger.info("转码 %s (%s -> %s, %.1f LUFS)...", spec.slot, src.name, dst.name, spec.target_lufs)
        info = transcode_slot(spec, src, dst)
        processed.append(info)
        logger.info(
            "完成 %s: %.2fs, %d bytes, SHA256=%s...",
            dst.name,
            info["duration_sec"],
            info["size_bytes"],
            str(info["sha256"])[:12],
        )

    synced = sync_to_targets()
    manifest = {"processed": processed, "missing": missing, "synced": synced}
    MANIFEST_PATH.write_text(json.dumps(manifest, ensure_ascii=False, indent=2), encoding="utf-8")
    logger.info("三目录同步完成：已输出 %d 个 .ogg，缺失 %d 个槽位", len(processed), len(missing))
    return 0


if __name__ == "__main__":
    sys.exit(main())
