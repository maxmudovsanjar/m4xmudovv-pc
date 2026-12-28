"""GitHub Actions content pipeline for the separate m4xmudovv-wallpapers repository.

Reuses the pure catalog rules and message extractor from workshop_backend so there is no
duplicate Workshop logic. Logs in with a Telegram **bot** token via Telethon (MTProto) using an
in-memory session, fetches messages by message ID (since bots cannot call iter_messages on
channel history), generates sharp 640px WebP thumbnails with FFmpeg (avoiding black frames),
reads resolution/duration/size/SHA-256, uploads assets to GitHub Releases in the wallpapers
repository (rolling over to a new release before hitting GitHub's 1000-asset limit), and
generates catalog.json.

Secrets are read strictly from environment variables (GitHub Secrets in Actions):
    TG_BOT_TOKEN, TG_API_ID, TG_API_HASH
They are never embedded in code, logs, state files, or the desktop app.

Usage:
    python -m workshop_backend.release_sync --state sync_state.json --catalog catalog.json
"""

from __future__ import annotations

import argparse
import asyncio
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
from dataclasses import dataclass, field
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Mapping
from urllib.parse import quote, unquote, urlparse

from .catalog import (
    RawMessage,
    WorkshopEntry,
    classify_document,
    derive_title,
    extract_tags,
)
from .config import normalize_channel
from .telegram_source import extract_raw_message

try:  # Keep pure unit tests runnable without Telethon installed.
    from telethon import TelegramClient
    from telethon.sessions import MemorySession
except Exception:  # pragma: no cover
    TelegramClient = None  # type: ignore[assignment]
    MemorySession = None  # type: ignore[assignment]

DEFAULT_CHANNEL = "m4xmudovvv"
DEFAULT_WALLPAPERS_REPO = "maxmudovsanjar/m4xmudovv-wallpapers"
DEFAULT_RELEASE_PREFIX = "wallpapers-pack-"
DEFAULT_MAX_ASSETS_PER_RELEASE = 900  # GitHub hard limit is 1000 assets per release
GITHUB_MAX_ASSET_BYTES = 2 * 1024 * 1024 * 1024 - 1024 * 1024  # ~2 GiB safety margin
DEFAULT_THUMB_WIDTH = 640
DEFAULT_BATCH_SIZE = 100
DEFAULT_SCAN_GAP_LIMIT = 500
CHUNK_BYTES = 1024 * 1024
STATE_SCHEMA_VERSION = 1

_SAFE_NAME_RE = re.compile(r"[^A-Za-z0-9._-]+")
_RELEASE_NUM_RE = re.compile(r"(\d+)$")
EXCLUDED_DOC_ATTRIBUTES = (
    "DocumentAttributeVideo",
    "DocumentAttributeAnimated",
    "DocumentAttributeSticker",
)


def _env_int(env: Mapping[str, str], name: str, default: int, minimum: int = 0) -> int:
    raw = (env.get(name) or "").strip()
    if not raw:
        return default
    try:
        value = int(raw)
    except ValueError:
        return default
    return max(minimum, value)


@dataclass
class BotSyncConfig:
    api_id: int | None = None
    api_hash: str | None = field(default=None, repr=False)
    bot_token: str | None = field(default=None, repr=False)
    channel: str = DEFAULT_CHANNEL
    repo: str = DEFAULT_WALLPAPERS_REPO
    release_prefix: str = DEFAULT_RELEASE_PREFIX
    max_assets_per_release: int = DEFAULT_MAX_ASSETS_PER_RELEASE
    start_id: int = 1
    explicit_start_id: bool = False
    end_id: int = 0  # 0 = auto-probe upward until gap limit
    scan_gap_limit: int = DEFAULT_SCAN_GAP_LIMIT
    batch_size: int = DEFAULT_BATCH_SIZE
    recheck_all: bool = False
    recheck_recent: int = 200
    thumb_width: int = DEFAULT_THUMB_WIDTH
    report_only: bool = False
    dry_run: bool = False

    @property
    def configured(self) -> bool:
        return bool(self.api_id and self.api_hash and self.bot_token)

    def missing_secrets(self) -> list[str]:
        missing: list[str] = []
        if not self.api_id:
            missing.append("TG_API_ID")
        if not self.api_hash:
            missing.append("TG_API_HASH")
        if not self.bot_token:
            missing.append("TG_BOT_TOKEN")
        return missing

    def redact(self, text: str) -> str:
        """Removes any secret values from a string before printing to stdout/stderr."""
        result = str(text or "")
        for secret in (self.bot_token, self.api_hash):
            if secret:
                result = result.replace(secret, "***")
        return result

    @classmethod
    def from_env(cls, env: Mapping[str, str] | None = None) -> "BotSyncConfig":
        source = os.environ if env is None else env
        return cls(
            api_id=_env_int(source, "TG_API_ID", 0, 0) or None,
            api_hash=(source.get("TG_API_HASH") or "").strip() or None,
            bot_token=(source.get("TG_BOT_TOKEN") or "").strip() or None,
            channel=normalize_channel(source.get("WORKSHOP_CHANNEL") or DEFAULT_CHANNEL),
            repo=(source.get("WALLPAPERS_REPO") or DEFAULT_WALLPAPERS_REPO).strip(),
            release_prefix=(source.get("RELEASE_TAG_PREFIX") or DEFAULT_RELEASE_PREFIX).strip()
            or DEFAULT_RELEASE_PREFIX,
            max_assets_per_release=min(
                990,
                _env_int(
                    source,
                    "MAX_ASSETS_PER_RELEASE",
                    DEFAULT_MAX_ASSETS_PER_RELEASE,
                    2,
                ),
            ),
            start_id=_env_int(source, "TG_START_ID", 1, 1),
            explicit_start_id=bool((source.get("TG_START_ID") or "").strip()),
            end_id=_env_int(source, "TG_END_ID", 0, 0),
            scan_gap_limit=_env_int(
                source, "TG_SCAN_GAP_LIMIT", DEFAULT_SCAN_GAP_LIMIT, 50
            ),
            batch_size=min(200, _env_int(source, "TG_BATCH_SIZE", DEFAULT_BATCH_SIZE, 1)),
            recheck_all=(source.get("TG_RECHECK_ALL") or "").strip().lower()
            in {"1", "true", "yes"},
            recheck_recent=_env_int(source, "TG_RECHECK_RECENT", 200, 0),
            report_only=(source.get("TG_REPORT_ONLY") or "").strip().lower()
            in {"1", "true", "yes"},
            dry_run=(source.get("DRY_RUN") or "").strip().lower()
            in {"1", "true", "yes"},
        )


# ---------------------------------------------------------------------------
# Pure helpers (file naming, hashing, black-frame scoring, catalog schema)
# ---------------------------------------------------------------------------


def compute_sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        while True:
            chunk = handle.read(CHUNK_BYTES)
            if not chunk:
                break
            digest.update(chunk)
    return digest.hexdigest()


def safe_asset_filename(
    item_id: str,
    original_filename: str,
    fmt: str,
    revision: int = 1,
) -> str:
    """Produces a deterministic, URL-safe GitHub Release asset name."""
    ext = (fmt or Path(original_filename).suffix.lstrip(".") or "bin").lower()
    ext = re.sub(r"[^a-z0-9]", "", ext) or "bin"
    stem = Path(original_filename or f"wallpaper-{item_id}").stem
    clean = _SAFE_NAME_RE.sub("_", stem).strip("._-")
    if not clean:
        clean = "wallpaper"
    clean = clean[:64]
    suffix = f"-r{revision}" if revision > 1 else ""
    return f"wp-{item_id}{suffix}-{clean}.{ext}"


def safe_thumb_filename(item_id: str, revision: int = 1) -> str:
    suffix = f"-r{revision}" if revision > 1 else ""
    return f"wp-{item_id}{suffix}.webp"


def release_asset_url(repo: str, tag: str, asset_name: str) -> str:
    return (
        f"https://github.com/{repo}/releases/download/"
        f"{quote(tag, safe='')}/{quote(asset_name, safe='-_.')}"
    )


def asset_name_from_url(url: str) -> str:
    """Extracts the decoded GitHub Release asset filename from a download URL."""
    if not url:
        return ""
    path = urlparse(url).path
    name = path.rsplit("/", 1)[-1]
    return unquote(name)


def format_resolution(width: int, height: int) -> str:
    return f"{width}x{height}" if width > 0 and height > 0 else ""


def parse_iso_date(value: Any) -> str:
    if value is None:
        return ""
    if isinstance(value, datetime):
        dt = value if value.tzinfo else value.replace(tzinfo=timezone.utc)
        return dt.astimezone(timezone.utc).replace(microsecond=0).isoformat()
    return str(value)


def extract_edit_date(message: Any) -> str:
    edit_date = getattr(message, "edit_date", None)
    return parse_iso_date(edit_date) if edit_date is not None else ""


def describe_message_for_report(message: Any) -> dict[str, Any]:
    """Extracts read-only diagnostic metadata for a Telegram post without downloading media."""
    msg_id = int(getattr(message, "id", 0) or 0)
    media = getattr(message, "media", None)
    document = getattr(message, "document", None) or getattr(media, "document", None)
    if document is not None:
        attrs = list(getattr(document, "attributes", None) or [])
        attr_names: list[str] = []
        filename = ""
        supports_streaming: bool | None = None
        for attr in attrs:
            cls_name = str(getattr(attr, "className", attr.__class__.__name__))
            attr_names.append(cls_name)
            if cls_name == "DocumentAttributeFilename":
                filename = str(getattr(attr, "file_name", "") or "")
            elif cls_name == "DocumentAttributeVideo":
                raw_streaming = getattr(attr, "supports_streaming", None)
                supports_streaming = bool(raw_streaming) if raw_streaming is not None else None
        thumbs = list(getattr(document, "thumbs", None) or [])
        return {
            "id": msg_id,
            "media_kind": "document",
            "filename": filename,
            "mime_type": str(getattr(document, "mime_type", "") or ""),
            "size": int(getattr(document, "size", 0) or 0),
            "attributes": attr_names,
            "supports_streaming": supports_streaming,
            "has_thumb": len(thumbs) > 0,
        }

    photo = getattr(message, "photo", None) or getattr(media, "photo", None)
    if photo is not None:
        sizes = list(getattr(photo, "sizes", None) or [])
        best_size = 0
        for size_obj in sizes:
            if hasattr(size_obj, "size"):
                best_size = max(best_size, int(getattr(size_obj, "size", 0) or 0))
            elif hasattr(size_obj, "sizes"):
                sz_list = getattr(size_obj, "sizes", None) or []
                if sz_list:
                    best_size = max(best_size, int(max(sz_list)))
        return {
            "id": msg_id,
            "media_kind": "photo",
            "filename": "",
            "mime_type": "image/jpeg",
            "size": best_size,
            "attributes": [],
            "supports_streaming": None,
            "has_thumb": len(sizes) > 0,
        }

    kind = media.__class__.__name__ if media is not None else "none"
    return {
        "id": msg_id,
        "media_kind": kind,
        "filename": "",
        "mime_type": "",
        "size": 0,
        "attributes": [],
        "supports_streaming": None,
        "has_thumb": False,
    }


def format_report_line(info: Mapping[str, Any], decision: str = "") -> str:
    attrs = ",".join(info.get("attributes") or [])
    suffix = f" decision={decision}" if decision else ""
    return (
        f"id={info.get('id')} "
        f"kind={info.get('media_kind')} "
        f'filename="{info.get("filename", "")}" '
        f'mime="{info.get("mime_type", "")}" '
        f"size={info.get('size', 0)} "
        f"attrs=[{attrs}] "
        f"supports_streaming={info.get('supports_streaming')} "
        f"has_thumb={info.get('has_thumb')}"
        f"{suffix}"
    )


def evaluate_file_message(message: Any) -> tuple[RawMessage | None, str, str, str]:
    """Strict File-only rule for release_sync.

    Accepts ONLY MessageMediaDocument image/video files that have NO
    DocumentAttributeVideo, DocumentAttributeAnimated, or DocumentAttributeSticker,
    and excludes .gif / image/gif and compressed photos.

    Returns (raw_message_or_none, media_type, format_name, skip_reason).
    Empty skip_reason means the message should be imported.
    """
    if message is None:
        return None, "", "", "no_media"
    media = getattr(message, "media", None)
    document = getattr(message, "document", None) or getattr(media, "document", None)
    if document is None:
        photo = getattr(message, "photo", None) or getattr(media, "photo", None)
        if photo is not None:
            return None, "", "", "compressed_photo"
        if media is None:
            return None, "", "", "no_media"
        return None, "", "", "not_document"

    attr_names = {
        str(getattr(attr, "className", attr.__class__.__name__))
        for attr in (getattr(document, "attributes", None) or [])
    }
    for blocked in EXCLUDED_DOC_ATTRIBUTES:
        if blocked in attr_names:
            return None, "", "", f"excluded_attr:{blocked}"

    raw = extract_raw_message(message)
    if raw is None:
        return None, "", "", "unsupported_format"

    mime = (raw.mime_type or "").strip().lower().split(";", 1)[0]
    ext = Path((raw.filename or "").strip().lower()).suffix
    if ext == ".gif" or mime == "image/gif":
        return None, "", "", "gif_excluded"

    classified = classify_document(raw.filename, raw.mime_type)
    if classified is None:
        return None, "", "", "unsupported_format"
    media_type, format_name = classified
    if format_name == "gif":
        return None, "", "", "gif_excluded"
    return raw, media_type, format_name, ""


def entry_from_raw(
    raw: RawMessage,
    media_type: str,
    format_name: str,
    channel: str,
) -> WorkshopEntry:
    """Creates one standalone WorkshopEntry without preview+original pairing."""
    filename = raw.filename or f"wallpaper-{raw.id}.{format_name}"
    return WorkshopEntry(
        id=str(raw.id),
        message_id=raw.id,
        title=derive_title(raw.caption, filename),
        caption=(raw.caption or "").strip(),
        filename=filename,
        format=format_name,
        mime_type=raw.mime_type,
        media_type=media_type,
        file_size=raw.size,
        width=raw.width,
        height=raw.height,
        duration_seconds=raw.duration,
        published_at=raw.date,
        tags=extract_tags(raw.caption),
        channel=channel,
        thumbnail_message_id=raw.id,
        thumb_token=raw.thumb_token,
        preview_message_id=None,
    )


def choose_release_tag(
    existing_counts: Mapping[str, int],
    *,
    prefix: str,
    needed_assets: int,
    max_assets: int,
) -> tuple[str, bool]:
    """Selects an existing release with capacity or computes the next sequential release tag.

    Returns (tag_name, needs_create).
    """
    numbered: list[tuple[int, str, int]] = []
    for tag, count in existing_counts.items():
        if not tag.startswith(prefix):
            continue
        match = _RELEASE_NUM_RE.search(tag[len(prefix) :])
        number = int(match.group(1)) if match else 0
        numbered.append((number, tag, count))

    numbered.sort(key=lambda item: item[0])
    for _, tag, count in numbered:
        if count + needed_assets <= max_assets:
            return tag, False

    next_number = (numbered[-1][0] + 1) if numbered else 1
    return f"{prefix}{next_number}", True


def candidate_timestamps(duration: float | None) -> list[float]:
    """Returns video seek positions chosen to skip common black fade-in/fade-out frames."""
    if duration is None or duration <= 0.2:
        return [0.0]
    safe_end = max(0.0, duration - 0.15)
    raw = [
        duration * 0.15,
        duration * 0.25,
        duration * 0.35,
        duration * 0.50,
        min(2.0, safe_end),
        duration * 0.10,
        min(0.5, safe_end),
    ]
    result: list[float] = []
    for ts in raw:
        clamped = round(max(0.0, min(ts, safe_end)), 2)
        if all(abs(clamped - existing) >= 0.2 for existing in result):
            result.append(clamped)
    return result or [0.0]


def score_frame_bytes(image_path: Path) -> tuple[float, float, float]:
    """Computes (mean_luma, stddev_luma, combined_score) for black-frame avoidance."""
    from PIL import Image, ImageStat

    with Image.open(image_path) as img:
        gray = img.convert("L")
        stat = ImageStat.Stat(gray)
        mean = float(stat.mean[0]) if stat.mean else 0.0
        std = float(stat.stddev[0]) if stat.stddev else 0.0
    score = mean * 0.35 + std * 0.65
    return mean, std, score


def is_usable_frame(mean_luma: float, std_luma: float) -> bool:
    """Rejects near-black or flat solid-color frames."""
    return mean_luma >= 22.0 and std_luma >= 12.0


def build_catalog_item(entry_state: Mapping[str, Any], channel: str) -> dict[str, Any]:
    """Formats one catalog.json item with all required Workshop fields."""
    width = int(entry_state.get("width") or 0)
    height = int(entry_state.get("height") or 0)
    duration = entry_state.get("duration")
    caption = str(entry_state.get("caption") or "")
    filename = str(entry_state.get("filename") or "")
    media_type = str(entry_state.get("type") or "image")
    return {
        "id": str(entry_state.get("id") or ""),
        "title": str(entry_state.get("title") or derive_title(caption, filename)),
        "type": media_type,
        "tags": list(entry_state.get("tags") or extract_tags(caption)),
        "thumbnail": str(entry_state.get("thumbnail_url") or ""),
        "file": str(entry_state.get("file_url") or ""),
        "size": int(entry_state.get("size") or 0),
        "resolution": format_resolution(width, height),
        "width": width,
        "height": height,
        "duration": round(float(duration), 2) if duration is not None else None,
        "sha256": str(entry_state.get("sha256") or ""),
        "date": str(entry_state.get("date") or ""),
        "edited_at": entry_state.get("edited_at") or None,
        "format": str(entry_state.get("format") or ""),
        "filename": filename,
        "caption": caption.strip(),
        "channel": channel,
        "release_tag": str(entry_state.get("release_tag") or ""),
    }


def build_catalog_document(
    items_by_id: Mapping[str, Mapping[str, Any]],
    channel: str,
) -> dict[str, Any]:
    items = [build_catalog_item(item, channel) for item in items_by_id.values()]
    items.sort(
        key=lambda item: (item["date"], int(item["id"]) if item["id"].isdigit() else 0),
        reverse=True,
    )
    version_payload = json.dumps(
        [
            {
                "id": item["id"],
                "title": item["title"],
                "tags": item["tags"],
                "sha256": item["sha256"],
                "file": item["file"],
                "thumbnail": item["thumbnail"],
            }
            for item in items
        ],
        sort_keys=True,
        ensure_ascii=True,
    )
    version = hashlib.sha256(version_payload.encode("utf-8")).hexdigest()[:16]
    return {
        "version": version,
        "updated_at": datetime.now(timezone.utc).replace(microsecond=0).isoformat(),
        "channel": channel,
        "count": len(items),
        "items": items,
    }


def media_changed(existing: Mapping[str, Any] | None, entry: WorkshopEntry, raw: RawMessage) -> bool:
    """True when a post is new or its underlying media document/photo was replaced."""
    if existing is None:
        return True
    old_doc = str(existing.get("document_id") or "")
    new_doc = str(raw.document_id or "")
    if old_doc and new_doc and old_doc != new_doc:
        return True
    old_source_size = int(existing.get("source_size") or 0)
    if old_source_size and entry.file_size and old_source_size != entry.file_size:
        return True
    if not existing.get("file_url") or not existing.get("thumbnail_url"):
        return True
    return False


def metadata_changed(existing: Mapping[str, Any], caption: str, edit_date: str) -> bool:
    """True when an edited post changed caption/title/tags without replacing the media file."""
    if caption.strip() != str(existing.get("caption") or "").strip():
        return True
    if edit_date and edit_date != str(existing.get("edit_date") or ""):
        return True
    return False


# ---------------------------------------------------------------------------
# FFmpeg / ffprobe media analysis & WebP thumbnail generation
# ---------------------------------------------------------------------------


def probe_media(path: Path) -> tuple[int, int, float | None]:
    """Reads (width, height, duration_seconds) via ffprobe."""
    if shutil.which("ffprobe") is None:
        return 0, 0, None
    cmd = [
        "ffprobe",
        "-v",
        "quiet",
        "-print_format",
        "json",
        "-show_format",
        "-show_streams",
        str(path),
    ]
    proc = subprocess.run(cmd, capture_output=True, text=True, check=False)
    if proc.returncode != 0 or not proc.stdout.strip():
        return 0, 0, None
    try:
        data = json.loads(proc.stdout)
    except json.JSONDecodeError:
        return 0, 0, None

    width = 0
    height = 0
    duration: float | None = None
    for stream in data.get("streams") or []:
        if stream.get("codec_type") == "video":
            w = int(stream.get("width") or 0)
            h = int(stream.get("height") or 0)
            if w > 0 and h > 0:
                width, height = w, h
            if duration is None and stream.get("duration") not in (None, "N/A"):
                try:
                    duration = float(stream["duration"])
                except (TypeError, ValueError):
                    pass
            break
    if duration is None:
        fmt_dur = (data.get("format") or {}).get("duration")
        if fmt_dur not in (None, "N/A"):
            try:
                duration = float(fmt_dur)
            except (TypeError, ValueError):
                pass
    return width, height, duration


def _run_ffmpeg_webp(source: Path, output: Path, width: int, timestamp: float | None = None) -> bool:
    if shutil.which("ffmpeg") is None:
        return False
    cmd = ["ffmpeg", "-y", "-hide_banner", "-loglevel", "error"]
    if timestamp is not None and timestamp > 0:
        cmd.extend(["-ss", f"{timestamp:.2f}"])
    cmd.extend([
        "-i",
        str(source),
        "-frames:v",
        "1",
        "-vf",
        f"scale={width}:-2:flags=lanczos",
        "-c:v",
        "libwebp",
        "-quality",
        "84",
        "-compression_level",
        "6",
        str(output),
    ])
    proc = subprocess.run(cmd, capture_output=True, text=True, check=False)
    return proc.returncode == 0 and output.is_file() and output.stat().st_size > 0


def _pillow_webp_fallback(source: Path, output: Path, width: int) -> bool:
    try:
        from PIL import Image, ImageOps

        with Image.open(source) as img:
            img = ImageOps.exif_transpose(img)
            if img.mode not in ("RGB", "RGBA"):
                img = img.convert("RGB")
            ratio = width / max(1, img.width)
            target_h = max(1, int(round(img.height * ratio)))
            if img.width > width:
                img = img.resize((width, target_h), Image.Resampling.LANCZOS)
            img.save(output, format="WEBP", quality=84, method=6)
        return output.is_file() and output.stat().st_size > 0
    except Exception:
        return False


def generate_webp_thumbnail(
    source: Path,
    output: Path,
    media_type: str,
    duration: float | None,
    width: int = DEFAULT_THUMB_WIDTH,
) -> None:
    """Generates a sharp WebP thumbnail, avoiding black fade-in/out frames for videos."""
    if media_type == "video":
        timestamps = candidate_timestamps(duration)
        best_ts = timestamps[0]
        best_score = -1.0
        with tempfile.TemporaryDirectory(prefix="wp-probe-") as tmpdir:
            for idx, ts in enumerate(timestamps):
                sample = Path(tmpdir) / f"frame-{idx}.jpg"
                cmd = [
                    "ffmpeg",
                    "-y",
                    "-hide_banner",
                    "-loglevel",
                    "error",
                    "-ss",
                    f"{ts:.2f}",
                    "-i",
                    str(source),
                    "-frames:v",
                    "1",
                    "-vf",
                    "scale=160:-2",
                    str(sample),
                ]
                proc = subprocess.run(cmd, capture_output=True, text=True, check=False)
                if proc.returncode != 0 or not sample.is_file():
                    continue
                try:
                    mean_luma, std_luma, score = score_frame_bytes(sample)
                except Exception:
                    continue
                if score > best_score:
                    best_score = score
                    best_ts = ts
                if is_usable_frame(mean_luma, std_luma):
                    best_ts = ts
                    break
        if _run_ffmpeg_webp(source, output, width, timestamp=best_ts):
            return
        if best_ts != 0.0 and _run_ffmpeg_webp(source, output, width, timestamp=0.0):
            return
        raise RuntimeError(f"FFmpeg could not create WebP thumbnail for {source.name}")

    if _run_ffmpeg_webp(source, output, width, timestamp=None):
        return
    if _pillow_webp_fallback(source, output, width):
        return
    raise RuntimeError(f"Could not create WebP thumbnail for image {source.name}")


# ---------------------------------------------------------------------------
# GitHub Releases publisher (via gh CLI; zero hardcoded tokens)
# ---------------------------------------------------------------------------


class GitHubReleasePublisher:
    def __init__(self, repo: str, prefix: str, max_assets: int, dry_run: bool = False):
        self._repo = repo
        self._prefix = prefix
        self._max_assets = max_assets
        self._dry_run = dry_run
        self._counts: dict[str, int] | None = None

    def _run_gh(self, args: list[str]) -> str:
        proc = subprocess.run(["gh", *args], capture_output=True, text=True, check=False)
        if proc.returncode != 0:
            raise RuntimeError(
                f"gh {' '.join(args[:3])} failed ({proc.returncode}): {proc.stderr.strip()}"
            )
        return proc.stdout

    def _load_counts(self) -> dict[str, int]:
        if self._counts is not None:
            return self._counts
        if self._dry_run:
            self._counts = {}
            return self._counts
        raw = self._run_gh([
            "release",
            "list",
            "--repo",
            self._repo,
            "--json",
            "tagName",
            "--limit",
            "100",
        ])
        counts: dict[str, int] = {}
        for item in json.loads(raw or "[]"):
            tag = str(item.get("tagName") or "")
            if not tag.startswith(self._prefix):
                continue
            detail = self._run_gh([
                "release",
                "view",
                tag,
                "--repo",
                self._repo,
                "--json",
                "assets",
            ])
            assets = json.loads(detail or "{}").get("assets") or []
            counts[tag] = len(assets)
        self._counts = counts
        return counts

    def ensure_release(self, needed_assets: int = 2) -> str:
        counts = self._load_counts()
        tag, create = choose_release_tag(
            counts,
            prefix=self._prefix,
            needed_assets=needed_assets,
            max_assets=self._max_assets,
        )
        if create and not self._dry_run:
            print(f"[release] Creating new release {tag} in {self._repo}")
            self._run_gh([
                "release",
                "create",
                tag,
                "--repo",
                self._repo,
                "--title",
                f"Wallpapers Pack ({tag})",
                "--notes",
                "Automated wallpaper media storage for m4xmudovv Workshop.",
            ])
            counts[tag] = 0
        elif create:
            counts[tag] = 0
        return tag

    def upload_pair(self, media_path: Path, thumb_path: Path) -> tuple[str, str, str]:
        """Uploads (media, webp thumbnail) to a release with capacity.

        Returns (release_tag, file_url, thumbnail_url).
        """
        tag = self.ensure_release(needed_assets=2)
        if not self._dry_run:
            self._run_gh([
                "release",
                "upload",
                tag,
                str(media_path),
                str(thumb_path),
                "--repo",
                self._repo,
                "--clobber",
            ])
        counts = self._load_counts()
        counts[tag] = counts.get(tag, 0) + 2
        return (
            tag,
            release_asset_url(self._repo, tag, media_path.name),
            release_asset_url(self._repo, tag, thumb_path.name),
        )

    def delete_asset(self, tag: str, asset_name: str) -> bool:
        """Deletes one asset from a GitHub Release. Returns False if it was already gone."""
        if not tag or not asset_name:
            return False
        if self._dry_run:
            return True
        proc = subprocess.run(
            [
                "gh",
                "release",
                "delete-asset",
                tag,
                asset_name,
                "--repo",
                self._repo,
                "--yes",
            ],
            capture_output=True,
            text=True,
            check=False,
        )
        if proc.returncode == 0:
            counts = self._load_counts()
            if tag in counts and counts[tag] > 0:
                counts[tag] -= 1
            return True
        stderr = (proc.stderr or "").lower()
        if "not found" in stderr or "404" in stderr:
            return False
        raise RuntimeError(
            f"gh release delete-asset failed ({proc.returncode}): {proc.stderr.strip()}"
        )


# ---------------------------------------------------------------------------
# State persistence
# ---------------------------------------------------------------------------


def load_state(path: Path) -> dict[str, Any]:
    if not path.is_file():
        return {
            "schema_version": STATE_SCHEMA_VERSION,
            "last_scanned_id": 0,
            "items": {},
        }
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
        if not isinstance(data, dict):
            raise ValueError("state root is not a JSON object")
        data.setdefault("schema_version", STATE_SCHEMA_VERSION)
        data.setdefault("last_scanned_id", 0)
        data.setdefault("items", {})
        return data
    except Exception as exc:
        print(f"[warn] Could not read state file {path}: {exc}. Starting fresh.")
        return {
            "schema_version": STATE_SCHEMA_VERSION,
            "last_scanned_id": 0,
            "items": {},
        }


def save_json_atomic(path: Path, data: Mapping[str, Any]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    temp = path.with_suffix(path.suffix + ".tmp")
    temp.write_text(json.dumps(data, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    temp.replace(path)


# ---------------------------------------------------------------------------
# Telethon bot sync runner
# ---------------------------------------------------------------------------


async def _fetch_messages_by_id(client: Any, entity: Any, ids: list[int], batch_size: int) -> dict[int, Any]:
    found: dict[int, Any] = {}
    for start in range(0, len(ids), batch_size):
        batch = ids[start : start + batch_size]
        messages = await client.get_messages(entity, ids=batch)
        if not isinstance(messages, list):
            messages = [messages]
        for msg in messages:
            if msg is not None and getattr(msg, "id", None) is not None:
                found[int(msg.id)] = msg
    return found


async def _scan_new_messages(
    client: Any,
    entity: Any,
    config: BotSyncConfig,
    start_id: int,
) -> tuple[dict[int, Any], int]:
    """Scans channel posts strictly by message ID (compatible with bot tokens)."""
    found: dict[int, Any] = {}
    highest_seen = max(0, start_id - 1)
    cursor = max(1, start_id)
    end_id = config.end_id
    empty_streak = 0

    while True:
        if end_id > 0 and cursor > end_id:
            break
        batch_end = cursor + config.batch_size - 1
        if end_id > 0:
            batch_end = min(batch_end, end_id)
        batch = list(range(cursor, batch_end + 1))
        messages = await client.get_messages(entity, ids=batch)
        if not isinstance(messages, list):
            messages = [messages]

        batch_has_any = False
        for msg in messages:
            if msg is None:
                continue
            msg_id = int(getattr(msg, "id", 0) or 0)
            if msg_id <= 0:
                continue
            batch_has_any = True
            highest_seen = max(highest_seen, msg_id)
            if getattr(msg, "media", None) is not None:
                found[msg_id] = msg

        if batch_has_any:
            empty_streak = 0
        else:
            empty_streak += len(batch)
            if end_id <= 0 and empty_streak >= config.scan_gap_limit:
                break

        cursor = batch_end + 1

    return found, highest_seen


async def run_sync(config: BotSyncConfig, state_path: Path, catalog_path: Path) -> int:
    if not config.configured:
        missing = ", ".join(config.missing_secrets())
        print(f"[error] Missing required environment variables: {missing}", file=sys.stderr)
        return 2
    if TelegramClient is None or MemorySession is None:
        print("[error] Telethon is not installed. Run: pip install telethon Pillow", file=sys.stderr)
        return 2

    state = load_state(state_path)
    items_state: dict[str, dict[str, Any]] = state["items"]
    last_scanned = int(state.get("last_scanned_id") or 0)

    start_scan = (
        config.start_id
        if (config.explicit_start_id or last_scanned == 0)
        else last_scanned + 1
    )

    publisher = GitHubReleasePublisher(
        repo=config.repo,
        prefix=config.release_prefix,
        max_assets=config.max_assets_per_release,
        dry_run=config.dry_run,
    )

    client = TelegramClient(
        MemorySession(),
        int(config.api_id or 0),
        config.api_hash or "",
        connection_retries=5,
        retry_delay=1,
        timeout=30,
    )

    uploaded_count = 0
    edited_count = 0
    removed_count = 0
    skipped_count = 0
    failed_count = 0

    try:
        await client.start(bot_token=config.bot_token)
        entity = await client.get_entity(config.channel)
        print(f"[sync] Connected via bot token to @{config.channel}")

        if config.report_only:
            report_start = config.start_id
            range_desc = f"{report_start}..{config.end_id}" if config.end_id > 0 else f"{report_start}..auto"
            print(f"[report] Read-only scan for message IDs {range_desc} (nothing downloaded or modified).")
            report_msgs, highest_seen = await _scan_new_messages(client, entity, config, report_start)
            would_import = 0
            would_skip = 0
            for msg_id in sorted(report_msgs.keys()):
                msg = report_msgs[msg_id]
                info = describe_message_for_report(msg)
                _, media_type, format_name, reason = evaluate_file_message(msg)
                if reason:
                    would_skip += 1
                    decision = f"SKIP({reason})"
                else:
                    would_import += 1
                    decision = f"IMPORT({media_type}/{format_name})"
                print(f"[report] {format_report_line(info, decision=decision)}")
            print(
                f"[report] Done. would_import={would_import} skipped={would_skip} "
                f"total_media={len(report_msgs)} highest_id_seen={highest_seen} "
                "(no files downloaded, no releases/state/catalog changed)."
            )
            return 0

        # 1. Re-check known IDs (metadata only) to catch edited captions, replaced files, or items that no longer match.
        known_ids = sorted(int(k) for k in items_state.keys() if k.isdigit())
        if not config.recheck_all and config.recheck_recent > 0:
            recheck_ids = known_ids[-config.recheck_recent :]
        elif config.recheck_all:
            recheck_ids = known_ids
        else:
            recheck_ids = []

        rechecked_msgs: dict[int, Any] = {}
        if recheck_ids:
            print(f"[sync] Re-checking {len(recheck_ids)} known post(s) for edits and filter compliance...")
            rechecked_msgs = await _fetch_messages_by_id(client, entity, recheck_ids, config.batch_size)

            # Remove already-imported items that no longer exist or fail the strict File-only rule.
            for msg_id in recheck_ids:
                item_id = str(msg_id)
                existing = items_state.get(item_id)
                if existing is None:
                    continue
                msg = rechecked_msgs.get(msg_id)
                if msg is None:
                    remove_reason = "deleted"
                else:
                    _, _, _, remove_reason = evaluate_file_message(msg)
                if not remove_reason:
                    continue

                tag = str(existing.get("release_tag") or "")
                for url_key in ("file_url", "thumbnail_url"):
                    asset_name = asset_name_from_url(str(existing.get(url_key) or ""))
                    if tag and asset_name:
                        try:
                            publisher.delete_asset(tag, asset_name)
                        except Exception as exc:
                            print(
                                f"[warn] Could not delete asset {asset_name} from {tag}: "
                                f"{config.redact(str(exc))}",
                                file=sys.stderr,
                            )
                items_state.pop(item_id, None)
                removed_count += 1
                print(f"[remove] Removed #{item_id} ({remove_reason}) from state, catalog, and release assets.")

        # 2. Scan new posts by message ID.
        print(f"[sync] Scanning channel messages starting from ID {start_scan}...")
        new_msgs, highest_seen = await _scan_new_messages(client, entity, config, start_scan)
        print(f"[sync] Found {len(new_msgs)} media message(s) in scan (highest ID seen: {highest_seen}).")

        all_msgs = {**rechecked_msgs, **new_msgs}
        candidates: list[tuple[WorkshopEntry, RawMessage, Any]] = []
        for msg_id, msg in sorted(all_msgs.items()):
            raw, media_type, format_name, reason = evaluate_file_message(msg)
            if raw is None:
                continue
            entry = entry_from_raw(raw, media_type, format_name, config.channel)
            candidates.append((entry, raw, msg))

        # Process oldest -> newest so releases fill chronologically.
        candidates.sort(key=lambda item: (item[0].published_at, item[0].message_id))

        with tempfile.TemporaryDirectory(prefix="m4x-wp-sync-") as workdir:
            work_path = Path(workdir)
            for entry, raw, msg in candidates:
                item_id = entry.id

                existing = items_state.get(item_id)
                edit_date = extract_edit_date(msg)

                if not media_changed(existing, entry, raw):
                    assert existing is not None
                    if metadata_changed(existing, entry.caption, edit_date):
                        existing["caption"] = entry.caption.strip()
                        existing["title"] = derive_title(entry.caption, entry.filename)
                        existing["tags"] = extract_tags(entry.caption)
                        existing["edit_date"] = edit_date or existing.get("edit_date") or ""
                        existing["edited_at"] = (
                            edit_date
                            or datetime.now(timezone.utc).replace(microsecond=0).isoformat()
                        )
                        edited_count += 1
                        print(f"[edit] Updated metadata for #{item_id}: {existing['title']}")
                    else:
                        skipped_count += 1
                    continue

                if entry.file_size > GITHUB_MAX_ASSET_BYTES:
                    print(
                        f"[warn] Skipping #{item_id} ({entry.filename}): "
                        f"{entry.file_size} bytes exceeds GitHub 2 GiB release asset limit."
                    )
                    skipped_count += 1
                    continue

                revision = int(existing.get("revision") or 0) + 1 if existing else 1
                media_name = safe_asset_filename(item_id, entry.filename, entry.format, revision)
                thumb_name = safe_thumb_filename(item_id, revision)
                media_path = work_path / media_name
                thumb_path = work_path / thumb_name

                try:
                    print(f"[dl] Downloading #{item_id} ({entry.media_type}, {entry.filename})...")
                    downloaded = await client.download_media(msg, file=str(media_path))
                    if not downloaded or not media_path.is_file() or media_path.stat().st_size == 0:
                        raise RuntimeError("Telegram returned an empty media file.")

                    file_size = media_path.stat().st_size
                    if file_size > GITHUB_MAX_ASSET_BYTES:
                        print(
                            f"[warn] Skipping #{item_id}: actual size {file_size} bytes exceeds 2 GiB."
                        )
                        continue

                    probed_w, probed_h, probed_dur = probe_media(media_path)
                    width = probed_w or entry.width
                    height = probed_h or entry.height
                    duration = (
                        probed_dur
                        if probed_dur is not None and entry.media_type == "video"
                        else (entry.duration_seconds if entry.media_type == "video" else None)
                    )
                    sha256 = compute_sha256(media_path)

                    generate_webp_thumbnail(
                        media_path,
                        thumb_path,
                        media_type=entry.media_type,
                        duration=duration,
                        width=config.thumb_width,
                    )

                    release_tag, file_url, thumb_url = publisher.upload_pair(media_path, thumb_path)
                    items_state[item_id] = {
                        "id": item_id,
                        "message_id": entry.message_id,
                        "document_id": raw.document_id,
                        "source_size": entry.file_size,
                        "revision": revision,
                        "title": entry.title,
                        "caption": entry.caption.strip(),
                        "type": entry.media_type,
                        "format": entry.format,
                        "filename": entry.filename,
                        "tags": list(entry.tags),
                        "size": file_size,
                        "width": width,
                        "height": height,
                        "duration": duration,
                        "sha256": sha256,
                        "date": entry.published_at,
                        "edit_date": edit_date,
                        "edited_at": edit_date or (existing.get("edited_at") if existing else None),
                        "release_tag": release_tag,
                        "file_url": file_url,
                        "thumbnail_url": thumb_url,
                    }
                    uploaded_count += 1
                    print(f"[ok] Published #{item_id} -> {release_tag} ({width}x{height}, {file_size} B)")
                except Exception as exc:
                    failed_count += 1
                    print(
                        f"[warn] Failed processing #{item_id}: {config.redact(str(exc))}",
                        file=sys.stderr,
                    )
                finally:
                    for temp_file in (media_path, thumb_path):
                        try:
                            if temp_file.exists():
                                temp_file.unlink()
                        except OSError:
                            pass

        if highest_seen > last_scanned:
            state["last_scanned_id"] = highest_seen
        state["schema_version"] = STATE_SCHEMA_VERSION

        catalog = build_catalog_document(items_state, channel=config.channel)
        if not config.dry_run:
            save_json_atomic(state_path, state)
            save_json_atomic(catalog_path, catalog)
        print(
            f"[done] uploaded={uploaded_count} edited={edited_count} removed={removed_count} "
            f"skipped={skipped_count} failed={failed_count} total={catalog['count']}"
        )
        return 0
    except Exception as exc:
        print(f"[error] Sync failed: {config.redact(str(exc))}", file=sys.stderr)
        return 1
    finally:
        try:
            await client.disconnect()
        except Exception:
            pass


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Sync Telegram channel wallpapers to GitHub Releases and catalog.json."
    )
    parser.add_argument("--state", type=Path, default=Path("sync_state.json"))
    parser.add_argument("--catalog", type=Path, default=Path("catalog.json"))
    parser.add_argument("--start-id", type=int, default=0)
    parser.add_argument("--end-id", type=int, default=0)
    parser.add_argument("--recheck-all", action="store_true")
    parser.add_argument("--report-only", action="store_true")
    parser.add_argument("--dry-run", action="store_true")
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    config = BotSyncConfig.from_env()
    if args.start_id > 0:
        config.start_id = args.start_id
        config.explicit_start_id = True
    if args.end_id > 0:
        config.end_id = args.end_id
    if args.recheck_all:
        config.recheck_all = True
    if args.report_only:
        config.report_only = True
    if args.dry_run:
        config.dry_run = True
    return asyncio.run(run_sync(config, args.state, args.catalog))


if __name__ == "__main__":
    raise SystemExit(main())
