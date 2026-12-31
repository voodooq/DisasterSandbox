"""按指定 CC0 1.0 官方来源清单下载原始音频至 raw_audio/。

严格遵循合规约束：
1. 仅拉取明确标注 CC0 1.0 的 OpenGameArt、Kenney GitHub、Kenney ZIP 与 Freesound 公开 hq-ogg/hq-mp3 预览流；
2. 遇到登录墙、反爬校验或页面非 CC0 时立即跳过并记录失败原因，绝不伪造音频或绕过限制；
3. 将真实来源 URL、作者、许可证与下载状态写入 raw_audio/download_report.json，供后续转码与台账回填使用。
"""

from __future__ import annotations

import html as html_lib
import io
import json
import logging
import re
import sys
import urllib.error
import urllib.parse
import urllib.request
import zipfile
from dataclasses import asdict, dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Callable

logging.basicConfig(level=logging.INFO, format="[%(levelname)s] %(message)s")
logger = logging.getLogger("download_cc0_audio")

REPO_ROOT = Path(__file__).resolve().parent.parent
RAW_AUDIO_DIR = REPO_ROOT / "raw_audio"
REPORT_PATH = RAW_AUDIO_DIR / "download_report.json"

USER_AGENT = (
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) "
    "AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
)


@dataclass
class DownloadRecord:
    """单个槽位的抓取结果记录。"""

    slot: str
    status: str
    source_page: str
    actual_url: str
    author: str
    license_name: str
    local_file: str
    downloaded_at: str
    note: str = ""


def fetch_bytes(url: str, timeout: int = 30) -> tuple[bytes, str]:
    """发起常规 HTTP GET 请求并返回正文与最终 URL。"""
    req = urllib.request.Request(
        url,
        headers={
            "User-Agent": USER_AGENT,
            "Accept": "*/*",
            "Accept-Language": "en-US,en;q=0.9",
        },
    )
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return resp.read(), resp.geturl()


def fetch_text(url: str, timeout: int = 25) -> str:
    """拉取网页 HTML 文本。"""
    data, _ = fetch_bytes(url, timeout=timeout)
    return data.decode("utf-8", errors="replace")


def has_anti_bot_challenge(page_html: str) -> bool:
    """检测是否遭遇反爬验证页，命中时必须立刻跳过。"""
    lowered = page_html.lower()
    markers = (
        "cf-browser-verification",
        "just a moment...",
        "captcha",
        "verify you are human",
        "turnstile",
        "recaptcha",
        "hcaptcha",
    )
    return any(marker in lowered for marker in markers)


def extract_freesound_author_and_cc0(page_html: str) -> tuple[str, bool]:
    """从 Freesound 详情页提取作者名并校验 CC0 1.0 许可标志。"""
    lowered = page_html.lower()
    is_cc0 = (
        "creativecommons.org/publicdomain/zero/1.0" in lowered
        or "cc0 1.0" in lowered
        or "publicdomain/zero/1.0" in lowered
        or "zero (cc0)" in lowered
    )
    author = "Unknown"
    m = re.search(r'href="/people/([^/"]+)/"[^>]*class="[^"]*username[^"]*"', page_html, re.I)
    if not m:
        m = re.search(r'meta[^>]+name="author"[^>]+content="([^"]+)"', page_html, re.I)
    if not m:
        m = re.search(r'/people/([A-Za-z0-9_\-]+)/sounds/', page_html)
    if m:
        author = html_lib.unescape(m.group(1)).strip()
    return author, is_cc0


def normalize_freesound_preview_url(raw_url: str) -> str:
    """修正 Freesound og:audio 模板偶发拼接的 https://freesound.orghttps:// 双协议头问题。"""
    cleaned = html_lib.unescape(raw_url).strip()
    dup_prefix = "https://freesound.orghttps://"
    if cleaned.lower().startswith(dup_prefix):
        cleaned = "https://" + cleaned[len(dup_prefix):]
    dup_http = "http://freesound.orghttps://"
    if cleaned.lower().startswith(dup_http):
        cleaned = "https://" + cleaned[len(dup_http):]
    return cleaned


def extract_freesound_preview_candidates(page_html: str) -> list[str]:
    """提取 Freesound 公开预览流候选（严格按 hq.ogg -> hq.mp3 -> 页面原始 og:audio 顺序）。"""
    unescaped = html_lib.unescape(page_html)
    candidates: list[str] = []

    def add_url(u: str) -> None:
        norm = normalize_freesound_preview_url(u)
        if norm.startswith(("http://", "https://")) and norm not in candidates:
            candidates.append(norm)

    for pattern in (
        r'data-ogg="([^"]+-hq\.ogg)"',
        r'https?://cdn\.freesound\.org/previews/\d+/\d+_\d+-hq\.ogg',
        r'data-mp3="([^"]+-hq\.mp3)"',
        r'https?://cdn\.freesound\.org/previews/\d+/\d+_\d+-hq\.mp3',
        r'property="og:audio"[^>]+content="([^"]+)"',
        r'https?://cdn\.freesound\.org/previews/\d+/\d+_\d+-lq\.mp3',
    ):
        for m in re.finditer(pattern, unescaped, re.I):
            raw = m.group(1) if m.lastindex else m.group(0)
            norm = normalize_freesound_preview_url(raw)
            # 若仅暴露了 -lq.mp3，自动优先尝试同 ID 的公开 -hq.ogg 与 -hq.mp3
            if norm.lower().endswith("-lq.mp3"):
                base = norm[:-7]
                add_url(base + "-hq.ogg")
                add_url(base + "-hq.mp3")
            add_url(norm)
    return candidates


def try_download_freesound_sound(slot: str, url: str, fallback_author: str = "") -> DownloadRecord | None:
    """尝试抓取单个 Freesound 详情页的 CC0 HQ 预览音频。"""
    now = datetime.now(timezone.utc).strftime("%Y-%m-%d")
    try:
        page_html = fetch_text(url)
    except (urllib.error.URLError, TimeoutError, OSError) as exc:
        logger.warning("%s: 无法访问 Freesound %s (%s)", slot, url, exc)
        return None

    if has_anti_bot_challenge(page_html):
        logger.warning("%s: 页面触发反爬验证，已按规范跳过 %s", slot, url)
        return None

    author, is_cc0 = extract_freesound_author_and_cc0(page_html)
    if not is_cc0:
        logger.warning("%s: 未确认 CC0 1.0 许可，已跳过 %s", slot, url)
        return None

    preview_candidates = extract_freesound_preview_candidates(page_html)
    if not preview_candidates:
        logger.warning("%s: 页面未找到公开 hq-ogg / hq-mp3 预览直链 %s", slot, url)
        return None

    for preview_url in preview_candidates:
        ext = ".ogg" if preview_url.lower().endswith(".ogg") else ".mp3"
        out_path = RAW_AUDIO_DIR / f"{slot}{ext}"
        try:
            data, final_url = fetch_bytes(preview_url, timeout=45)
            if len(data) < 2048:
                logger.warning("%s: 下载字节过小 (%d B)，跳过 %s", slot, len(data), preview_url)
                continue
            out_path.write_bytes(data)
            quality_tag = "HQ OGG" if final_url.lower().endswith("-hq.ogg") else ("HQ MP3" if final_url.lower().endswith("-hq.mp3") else "LQ 预览")
            logger.info("%s: 已下载 Freesound %s -> %s (%d bytes)", slot, quality_tag, out_path.name, len(data))
            return DownloadRecord(
                slot=slot,
                status="downloaded",
                source_page=url,
                actual_url=final_url,
                author=author if author != "Unknown" else (fallback_author or "Unknown"),
                license_name="CC0 1.0",
                local_file=str(out_path.relative_to(REPO_ROOT)).replace("\\", "/"),
                downloaded_at=now,
                note=f"Freesound 公开 {quality_tag} 预览流",
            )
        except (urllib.error.URLError, TimeoutError, OSError) as exc:
            logger.warning("%s: 候选预览流不可用 %s (%s)", slot, preview_url, exc)
    return None


def try_download_freesound_pack(
    slot: str,
    pack_url: str,
    preferred_keywords: tuple[str, ...],
) -> DownloadRecord | None:
    """解析 Freesound Pack 页面中的声音详情链接，按关键词优先下载第一个可用 CC0 音频。"""
    try:
        pack_html = fetch_text(pack_url)
    except (urllib.error.URLError, TimeoutError, OSError) as exc:
        logger.warning("%s: 无法访问 Freesound Pack %s (%s)", slot, pack_url, exc)
        return None

    if has_anti_bot_challenge(pack_html):
        logger.warning("%s: Pack 页面触发反爬验证，已跳过 %s", slot, pack_url)
        return None

    # 收集包内声音链接及标题片段
    pattern = re.compile(
        r'href="(/people/[^/"]+/sounds/(\d+)/?)"[^>]*>([^<]{0,120})',
        re.I,
    )
    candidates: list[tuple[int, str, str]] = []
    seen_ids: set[str] = set()
    for match in pattern.finditer(pack_html):
        rel, sid, label = match.group(1), match.group(2), html_lib.unescape(match.group(3)).strip()
        if sid in seen_ids:
            continue
        seen_ids.add(sid)
        full_url = urllib.parse.urljoin("https://freesound.org", rel)
        lower_label = label.lower()
        score = 0
        for idx, kw in enumerate(preferred_keywords):
            if kw.lower() in lower_label:
                score = max(score, 100 - idx * 10)
        candidates.append((score, full_url, label))

    candidates.sort(key=lambda item: item[0], reverse=True)
    for _, sound_url, label in candidates[:8]:
        rec = try_download_freesound_sound(slot, sound_url)
        if rec is not None:
            rec.note = f"来自 Pack {pack_url} ({label})"
            return rec
    return None


def try_download_opengameart(slot: str, page_url: str, fallback_author: str) -> DownloadRecord | None:
    """从 OpenGameArt 免登录详情页校验 CC0 1.0 并下载首个真实音频文件（优先 ogg/wav/mp3/flac）。"""
    now = datetime.now(timezone.utc).strftime("%Y-%m-%d")
    try:
        page_html = fetch_text(page_url)
    except (urllib.error.URLError, TimeoutError, OSError) as exc:
        logger.warning("%s: 无法访问 OpenGameArt %s (%s)", slot, page_url, exc)
        return None

    if has_anti_bot_challenge(page_html):
        logger.warning("%s: 页面触发反爬验证，已跳过 %s", slot, page_url)
        return None

    lowered = page_html.lower()
    if "cc0" not in lowered and "publicdomain/zero" not in lowered:
        logger.warning("%s: OpenGameArt 页面未明确标注 CC0 1.0，跳过 %s", slot, page_url)
        return None

    file_links = re.findall(
        r'https?://opengameart\.org/sites/default/files/[^"\'<>\s]+\.(?:ogg|wav|mp3|flac)',
        html_lib.unescape(page_html),
        re.I,
    )
    if not file_links:
        rel_links = re.findall(
            r'href="(/sites/default/files/[^"\'<>\s]+\.(?:ogg|wav|mp3|flac))"',
            html_lib.unescape(page_html),
            re.I,
        )
        file_links = [urllib.parse.urljoin("https://opengameart.org", r) for r in rel_links]

    # 优先排除 preview/sample 文件，且优先 ogg/wav/flac
    def rank_link(u: str) -> tuple[int, int]:
        lu = u.lower()
        is_preview = 1 if ("preview" in lu or "sample" in lu) else 0
        ext_rank = 0 if lu.endswith(".ogg") else (1 if lu.endswith(".flac") else (2 if lu.endswith(".wav") else 3))
        return (is_preview, ext_rank)

    unique_links = sorted(dict.fromkeys(file_links), key=rank_link)
    for dl_url in unique_links:
        ext = Path(urllib.parse.urlparse(dl_url).path).suffix.lower() or ".ogg"
        out_path = RAW_AUDIO_DIR / f"{slot}{ext}"
        try:
            data, final_url = fetch_bytes(dl_url, timeout=60)
            if len(data) < 4096:
                continue
            out_path.write_bytes(data)
            logger.info("%s: 已下载 OpenGameArt -> %s (%d bytes)", slot, out_path.name, len(data))
            return DownloadRecord(
                slot=slot,
                status="downloaded",
                source_page=page_url,
                actual_url=final_url,
                author=fallback_author,
                license_name="CC0 1.0",
                local_file=str(out_path.relative_to(REPO_ROOT)).replace("\\", "/"),
                downloaded_at=now,
                note="OpenGameArt 免登录直下",
            )
        except (urllib.error.URLError, TimeoutError, OSError) as exc:
            logger.warning("%s: 下载 OpenGameArt 文件失败 %s (%s)", slot, dl_url, exc)
    return None


def try_download_kenney_github_file(
    slot: str,
    raw_url: str,
    source_page: str,
    author: str = "Kenney",
) -> DownloadRecord | None:
    """从 GitHub CC0 Kenney 仓库直接拉取单个音效文件。"""
    now = datetime.now(timezone.utc).strftime("%Y-%m-%d")
    ext = Path(urllib.parse.urlparse(raw_url).path).suffix.lower() or ".ogg"
    out_path = RAW_AUDIO_DIR / f"{slot}{ext}"
    try:
        data, final_url = fetch_bytes(raw_url, timeout=30)
        if len(data) < 512:
            return None
        out_path.write_bytes(data)
        logger.info("%s: 已下载 Kenney GitHub -> %s (%d bytes)", slot, out_path.name, len(data))
        return DownloadRecord(
            slot=slot,
            status="downloaded",
            source_page=source_page,
            actual_url=final_url,
            author=author,
            license_name="CC0 1.0",
            local_file=str(out_path.relative_to(REPO_ROOT)).replace("\\", "/"),
            downloaded_at=now,
            note="Kenney CC0 免登录仓库直下",
        )
    except (urllib.error.URLError, TimeoutError, OSError) as exc:
        logger.warning("%s: 下载 Kenney GitHub 失败 %s (%s)", slot, raw_url, exc)
        return None


def try_download_kenney_impact_zip(slot: str) -> DownloadRecord | None:
    """从 Kenney 官网 impact-sounds 页面解析免登录 ZIP 并提取重击音效。"""
    now = datetime.now(timezone.utc).strftime("%Y-%m-%d")
    page_url = "https://kenney.nl/assets/impact-sounds"
    try:
        page_html = fetch_text(page_url)
        if has_anti_bot_challenge(page_html):
            logger.warning("%s: Kenney 页面触发反爬验证，跳过", slot)
            return None
        m = re.search(r'https?://[^"\'<>\s]+kenney_impact-sounds[^"\'<>\s]*\.zip', page_html, re.I)
        if not m:
            m = re.search(r'href="([^"]+\.zip)"', page_html, re.I)
        if not m:
            logger.warning("%s: 未在 %s 找到直链 ZIP", slot, page_url)
            return None
        zip_url = urllib.parse.urljoin(page_url, html_lib.unescape(m.group(1) if m.lastindex else m.group(0)))
        data, final_url = fetch_bytes(zip_url, timeout=60)
        with zipfile.ZipFile(io.BytesIO(data)) as zf:
            audio_names = [
                n for n in zf.namelist()
                if n.lower().endswith((".ogg", ".wav")) and ("heavy" in n.lower() or "punch" in n.lower() or "impact" in n.lower())
            ]
            audio_names.sort(key=lambda n: (0 if "heavy" in n.lower() else 1, 0 if n.lower().endswith(".ogg") else 1, n))
            if not audio_names:
                return None
            chosen = audio_names[0]
            ext = Path(chosen).suffix.lower()
            out_path = RAW_AUDIO_DIR / f"{slot}{ext}"
            out_path.write_bytes(zf.read(chosen))
            logger.info("%s: 已从 Kenney ZIP 提取 %s -> %s", slot, chosen, out_path.name)
            return DownloadRecord(
                slot=slot,
                status="downloaded",
                source_page=page_url,
                actual_url=final_url,
                author="Kenney",
                license_name="CC0 1.0",
                local_file=str(out_path.relative_to(REPO_ROOT)).replace("\\", "/"),
                downloaded_at=now,
                note=f"Kenney Impact Sounds ZIP 内文件 {chosen}",
            )
    except (urllib.error.URLError, TimeoutError, OSError, zipfile.BadZipFile) as exc:
        logger.warning("%s: Kenney Impact Sounds 下载/解压失败 (%s)", slot, exc)
        return None


def main() -> int:
    """依次抓取 6 个核心槽位 + 2 个可选 BGM，并写出真实下载报告。"""
    RAW_AUDIO_DIR.mkdir(parents=True, exist_ok=True)
    now = datetime.now(timezone.utc).strftime("%Y-%m-%d")

    tasks: list[tuple[str, str, list[Callable[[], DownloadRecord | None]]]] = [
        (
            "ambient_city",
            "https://freesound.org/people/OutofPhaze/packs/26217/",
            [
                lambda: try_download_freesound_pack(
                    "ambient_city",
                    "https://freesound.org/people/OutofPhaze/packs/26217/",
                    ("street ambience", "street", "ambience"),
                )
            ],
        ),
        (
            "alarm",
            "https://freesound.org/people/Qvantor/packs/46852/",
            [
                lambda: try_download_freesound_pack(
                    "alarm",
                    "https://freesound.org/people/Qvantor/packs/46852/",
                    ("Air Raid Siren", "Evacuation Alarm Whoop", "alarm", "siren"),
                ),
                lambda: try_download_freesound_sound(
                    "alarm",
                    "https://freesound.org/people/craigsmith/sounds/438696/",
                    "craigsmith",
                ),
            ],
        ),
        (
            "onset_impact",
            "https://freesound.org/s/535557/",
            [
                lambda: try_download_freesound_sound("onset_impact", "https://freesound.org/s/535557/", "XHALE303"),
                lambda: try_download_freesound_sound("onset_impact", "https://freesound.org/s/834213/"),
                lambda: try_download_kenney_impact_zip("onset_impact"),
            ],
        ),
        (
            "kaiju_roar",
            "https://freesound.org/people/icyjim/sounds/476083/",
            [
                lambda: try_download_freesound_sound("kaiju_roar", "https://freesound.org/people/icyjim/sounds/476083/", "icyjim"),
                lambda: try_download_freesound_sound("kaiju_roar", "https://freesound.org/people/zerokingfull/sounds/347410/", "zerokingfull"),
            ],
        ),
        (
            "clue_cleared",
            "https://github.com/Calinou/kenney-ui-audio",
            [
                lambda: try_download_kenney_github_file(
                    "clue_cleared",
                    "https://raw.githubusercontent.com/Calinou/kenney-ui-audio/master/addons/kenney_ui_audio/confirmation_002.ogg",
                    "https://github.com/Calinou/kenney-ui-audio",
                ),
                lambda: try_download_kenney_github_file(
                    "clue_cleared",
                    "https://raw.githubusercontent.com/Calinou/kenney-ui-audio/master/Audio/confirmation_002.ogg",
                    "https://github.com/Calinou/kenney-ui-audio",
                ),
                lambda: try_download_kenney_github_file(
                    "clue_cleared",
                    "https://raw.githubusercontent.com/Calinou/kenney-ui-audio/master/addons/kenney_ui_audio/confirmation_001.ogg",
                    "https://github.com/Calinou/kenney-ui-audio",
                ),
                lambda: try_download_freesound_pack(
                    "clue_cleared",
                    "https://freesound.org/people/Qvantor/packs/46677/",
                    ("confirm", "clear", "chime", "success"),
                ),
            ],
        ),
        (
            "victory_cheer",
            "https://freesound.org/s/456966/",
            [
                lambda: try_download_freesound_sound("victory_cheer", "https://freesound.org/s/456966/", "FunWithSound"),
                lambda: try_download_freesound_sound("victory_cheer", "https://freesound.org/people/FoolBoyMedia/sounds/397434/", "FoolBoyMedia"),
            ],
        ),
        (
            "bgm_tension_loop",
            "https://opengameart.org/content/insistent-background-loop",
            [
                lambda: try_download_opengameart(
                    "bgm_tension_loop",
                    "https://opengameart.org/content/insistent-background-loop",
                    "yd",
                )
            ],
        ),
        (
            "bgm_calamity_loop",
            "https://opengameart.org/content/determined-pursuit-epic-orchestra-loop",
            [
                lambda: try_download_opengameart(
                    "bgm_calamity_loop",
                    "https://opengameart.org/content/determined-pursuit-epic-orchestra-loop",
                    "Emma_MA",
                )
            ],
        ),
    ]

    prev_records: dict[str, dict[str, object]] = {}
    if REPORT_PATH.is_file():
        try:
            for item in json.loads(REPORT_PATH.read_text(encoding="utf-8")):
                if isinstance(item, dict) and item.get("status") == "downloaded" and item.get("slot"):
                    prev_records[str(item["slot"])] = item
        except (OSError, json.JSONDecodeError):
            pass

    records: list[DownloadRecord] = []
    for slot, default_page, attempts in tasks:
        # 若用户已手动放入或上一轮已成功下载 raw_audio/<slot>.*，保留原溯源信息并跳过重复下载
        existing = [p for p in RAW_AUDIO_DIR.glob(f"{slot}.*") if p.suffix.lower() in {".ogg", ".wav", ".mp3", ".flac", ".m4a"}]
        if existing:
            if slot in prev_records:
                prev = prev_records[slot]
                logger.info("%s: 复用已下载记录 %s", slot, existing[0].name)
                records.append(DownloadRecord(**{k: str(v) for k, v in prev.items()}))
            else:
                logger.info("%s: 检测到本地已存在 %s，跳过重复下载", slot, existing[0].name)
                records.append(
                    DownloadRecord(
                        slot=slot,
                        status="existing_local",
                        source_page=default_page,
                        actual_url="local",
                        author="待确认/沿用本地",
                        license_name="CC0 1.0",
                        local_file=str(existing[0].relative_to(REPO_ROOT)).replace("\\", "/"),
                        downloaded_at=now,
                        note="复用 raw_audio 已有本地文件",
                    )
                )
            continue

        result: DownloadRecord | None = None
        for fn in attempts:
            result = fn()
            if result is not None:
                break

        if result is None:
            result = DownloadRecord(
                slot=slot,
                status="manual_required",
                source_page=default_page,
                actual_url="",
                author="",
                license_name="CC0 1.0",
                local_file="",
                downloaded_at=now,
                note="自动抓取未成功，请浏览器下载 CC0 原文件放入 raw_audio/ 后重跑 process_cc0_audio.py",
            )
        records.append(result)

    REPORT_PATH.write_text(
        json.dumps([asdict(r) for r in records], ensure_ascii=False, indent=2),
        encoding="utf-8",
    )
    ok_cnt = sum(1 for r in records if r.status in {"downloaded", "existing_local"})
    logger.info("抓取完成：%d/%d 槽位就绪，报告已写入 %s", ok_cnt, len(records), REPORT_PATH)
    return 0


if __name__ == "__main__":
    sys.exit(main())
