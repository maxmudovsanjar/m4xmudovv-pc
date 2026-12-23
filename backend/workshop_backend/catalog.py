"""Pure catalog logic: document format detection, pairing, grouping, search and paging.

Nothing here talks to Telegram or the network, which keeps the rules easy to test.
"""

from __future__ import annotations

import hashlib
import json
import re
from dataclasses import asdict, dataclass, field
from datetime import datetime, timezone
from pathlib import Path

IMAGE_EXTENSIONS = {".png", ".jpg", ".jpeg", ".bmp", ".gif"}
VIDEO_EXTENSIONS = {".mp4", ".webm", ".wmv", ".mov", ".mkv"}

IMAGE_MIME_TO_FORMAT = {
    "image/png": "png",
    "image/jpeg": "jpg",
    "image/jpg": "jpg",
    "image/bmp": "bmp",
    "image/gif": "gif",
}
VIDEO_MIME_TO_FORMAT = {
    "video/mp4": "mp4",
    "video/webm": "webm",
    "video/quicktime": "mov",
    "video/x-ms-wmv": "wmv",
    "video/x-msvideo": "wmv",
    "video/x-matroska": "mkv",
}

# Generic MIME types Telegram uses when a file was uploaded as a document without a proper type.
GENERIC_MIME_TYPES = {"", "application/octet-stream", "application/binary", "binary/octet-stream"}
PAIR_WINDOW_SECONDS = 6 * 60 * 60  # a preview clip and its original are posted together

TAG_PATTERN = re.compile(r"#([\w\-]+)", re.UNICODE)
WHITESPACE_PATTERN = re.compile(r"\s+")


@dataclass
class RawMessage:
    """Small metadata record extracted from one Telegram channel message (no original bytes)."""

    id: int
    date: str
    caption: str = ""
    filename: str = ""
    mime_type: str = ""
    size: int = 0
    width: int = 0
    height: int = 0
    duration: float | None = None
    has_video_attribute: bool = False
    has_thumbnail: bool = False
    thumb_token: str = ""
    document_id: str = ""

    def to_dict(self) -> dict:
        return asdict(self)

    @classmethod
    def from_dict(cls, value: dict) -> "RawMessage":
        return cls(
            id=int(value.get("id", 0)),
            date=str(value.get("date") or ""),
            caption=str(value.get("caption") or ""),
            filename=str(value.get("filename") or ""),
            mime_type=str(value.get("mime_type") or ""),
            size=int(value.get("size") or 0),
            width=int(value.get("width") or 0),
            height=int(value.get("height") or 0),
            duration=float(value["duration"]) if value.get("duration") is not None else None,
            has_video_attribute=bool(value.get("has_video_attribute", False)),
            has_thumbnail=bool(value.get("has_thumbnail", False)),
            thumb_token=str(value.get("thumb_token") or ""),
            document_id=str(value.get("document_id") or ""),
        )


@dataclass
class WorkshopEntry:
    id: str
    message_id: int
    title: str
    caption: str
    filename: str
    format: str
    mime_type: str
    media_type: str  # "video" | "image"
    file_size: int
    width: int = 0
    height: int = 0
    duration_seconds: float | None = None
    published_at: str = ""
    tags: list[str] = field(default_factory=list)
    channel: str = ""
    # Internal fields used by the backend to fetch a thumbnail or stream the original on demand.
    thumbnail_message_id: int = 0
    thumb_token: str = ""
    preview_message_id: int | None = None

    @property
    def type_label(self) -> str:
        return "VIDEO" if self.media_type == "video" else "IMAGE"

    def to_storage_dict(self) -> dict:
        return asdict(self)

    @classmethod
    def from_storage_dict(cls, value: dict) -> "WorkshopEntry":
        return cls(
            id=str(value.get("id") or value.get("message_id") or ""),
            message_id=int(value.get("message_id") or 0),
            title=str(value.get("title") or ""),
            caption=str(value.get("caption") or ""),
            filename=str(value.get("filename") or ""),
            format=str(value.get("format") or ""),
            mime_type=str(value.get("mime_type") or ""),
            media_type=str(value.get("media_type") or "image"),
            file_size=int(value.get("file_size") or 0),
            width=int(value.get("width") or 0),
            height=int(value.get("height") or 0),
            duration_seconds=float(value["duration_seconds"])
            if value.get("duration_seconds") is not None
            else None,
            published_at=str(value.get("published_at") or ""),
            tags=[str(tag) for tag in (value.get("tags") or [])],
            channel=str(value.get("channel") or ""),
            thumbnail_message_id=int(
                value.get("thumbnail_message_id") or value.get("message_id") or 0
            ),
            thumb_token=str(value.get("thumb_token") or ""),
            preview_message_id=int(value["preview_message_id"])
            if value.get("preview_message_id") is not None
            else None,
        )

    def to_public_dict(self) -> dict:
        """JSON sent to the desktop app. Original file URLs are only hints for selected downloads."""
        return {
            "id": self.id,
            "messageId": self.message_id,
            "title": self.title,
            "caption": self.caption,
            "filename": self.filename,
            "format": self.format,
            "mimeType": self.mime_type,
            "mediaType": self.media_type,
            "fileSize": self.file_size,
            "width": self.width,
            "height": self.height,
            "durationSeconds": self.duration_seconds,
            "publishedAt": self.published_at,
            "tags": list(self.tags),
            "channel": self.channel,
            "thumbnailUrl": f"/api/workshop/{self.id}/thumbnail",
            "downloadUrl": f"/api/workshop/{self.id}/download",
            "previewAvailable": self.preview_message_id is not None,
        }


@dataclass
class CatalogState:
    entries: list[WorkshopEntry] = field(default_factory=list)
    version: str = ""
    updated_at: str = ""
    channel: str = ""

    def to_storage_dict(self) -> dict:
        return {
            "version": self.version,
            "updated_at": self.updated_at,
            "channel": self.channel,
            "entries": [entry.to_storage_dict() for entry in self.entries],
        }

    @classmethod
    def from_storage_dict(cls, value: dict) -> "CatalogState":
        return cls(
            entries=[
                WorkshopEntry.from_storage_dict(item)
                for item in (value.get("entries") or [])
                if isinstance(item, dict)
            ],
            version=str(value.get("version") or ""),
            updated_at=str(value.get("updated_at") or ""),
            channel=str(value.get("channel") or ""),
        )


def classify_document(filename: str, mime_type: str) -> tuple[str, str] | None:
    """Returns (media_type, format) for a supported wallpaper document, otherwise None."""
    clean_name = (filename or "").strip()
    lower_name = clean_name.lower()
    mime = (mime_type or "").strip().lower().split(";", 1)[0]
    extension = Path(lower_name).suffix

    # Telegram stickers are tiny animations/images, not wallpapers.
    if lower_name.startswith("sticker.") or mime in {"image/webp", "application/x-tgsticker"}:
        return None

    if extension in IMAGE_EXTENSIONS:
        return "image", extension.lstrip(".")
    if extension in VIDEO_EXTENSIONS:
        return "video", extension.lstrip(".")

    if mime in GENERIC_MIME_TYPES:
        return None
    if mime in IMAGE_MIME_TO_FORMAT:
        return "image", IMAGE_MIME_TO_FORMAT[mime]
    if mime in VIDEO_MIME_TO_FORMAT:
        return "video", VIDEO_MIME_TO_FORMAT[mime]
    return None


def extract_tags(caption: str) -> list[str]:
    tags: list[str] = []
    for match in TAG_PATTERN.finditer(caption or ""):
        tag = match.group(1).strip()
        if tag and tag.lower() not in [existing.lower() for existing in tags]:
            tags.append(tag)
    return tags


def derive_title(caption: str, filename: str) -> str:
    tags = extract_tags(caption)
    plain = WHITESPACE_PATTERN.sub(" ", TAG_PATTERN.sub("", caption or "")).strip(" -_·|")
    if plain:
        title = plain
    elif tags:
        title = " ".join(tag.replace("_", " ") for tag in tags)
    else:
        title = Path(filename or "Wallpaper").stem.replace("_", " ").strip() or "Wallpaper"
    return WHITESPACE_PATTERN.sub(" ", title).strip()[:120]


def _parse_date(value: str) -> datetime:
    try:
        parsed = datetime.fromisoformat((value or "").replace("Z", "+00:00"))
        return parsed if parsed.tzinfo else parsed.replace(tzinfo=timezone.utc)
    except ValueError:
        return datetime.fromtimestamp(0, tz=timezone.utc)


def _normalized_filename(raw: RawMessage) -> str:
    return Path((raw.filename or "").strip()).name.lower()


def build_catalog(raw_messages: list[RawMessage], channel: str = "") -> list[WorkshopEntry]:
    """Filters supported documents, pairs video preview/original uploads and builds catalog entries.

    The channel publishes many video wallpapers as two documents with the same filename: a small
    preview clip with a video attribute and the full-quality original document. They are merged
    into one catalog entry; the larger file is always the downloadable original.
    """
    supported: list[tuple[RawMessage, str, str]] = []
    for raw in sorted(raw_messages, key=lambda item: (_parse_date(item.date), item.id)):
        classified = classify_document(raw.filename, raw.mime_type)
        if classified is None:
            continue
        media_type, format_name = classified
        supported.append((raw, media_type, format_name))

    groups: list[list[tuple[RawMessage, str, str]]] = []
    open_video_groups: dict[str, tuple[list[tuple[RawMessage, str, str]], datetime]] = {}
    for item in supported:
        raw, media_type, _ = item
        key = _normalized_filename(raw)
        if media_type == "video" and key:
            last = open_video_groups.get(key)
            current_date = _parse_date(raw.date)
            if last is not None and abs((current_date - last[1]).total_seconds()) <= PAIR_WINDOW_SECONDS:
                last[0].append(item)
                open_video_groups[key] = (last[0], current_date)
                continue
            group: list[tuple[RawMessage, str, str]] = [item]
            groups.append(group)
            open_video_groups[key] = (group, current_date)
        else:
            groups.append([item])

    entries: list[WorkshopEntry] = []
    for group in groups:
        # The full-quality file is the largest document; preview clips are much smaller.
        original, media_type, format_name = max(group, key=lambda item: (item[0].size, item[0].id))
        others = [item[0] for item in group if item[0] is not original]
        preview = max(others, key=lambda raw: raw.size) if others else None
        thumbnail_source = original
        if not original.has_thumbnail and preview is not None and preview.has_thumbnail:
            thumbnail_source = preview
        if not original.has_thumbnail and not original.thumb_token and preview is not None:
            thumbnail_source = preview

        caption = original.caption or (preview.caption if preview is not None else "")
        filename = original.filename or (preview.filename if preview is not None else "")
        if not filename:
            filename = f"wallpaper-{original.id}.{format_name}"
        width = original.width or (preview.width if preview is not None else 0)
        height = original.height or (preview.height if preview is not None else 0)
        entries.append(
            WorkshopEntry(
                id=str(original.id),
                message_id=original.id,
                title=derive_title(caption, filename),
                caption=caption.strip(),
                filename=filename,
                format=format_name,
                mime_type=original.mime_type or (preview.mime_type if preview is not None else ""),
                media_type=media_type,
                file_size=original.size,
                width=width,
                height=height,
                duration_seconds=original.duration,
                published_at=original.date,
                tags=extract_tags(caption),
                channel=channel,
                thumbnail_message_id=thumbnail_source.id or original.id,
                thumb_token=thumbnail_source.thumb_token or original.thumb_token,
                preview_message_id=preview.id if preview is not None else None,
            )
        )

    entries.sort(key=lambda entry: (entry.published_at, entry.message_id), reverse=True)
    return entries


def compute_version(entries: list[WorkshopEntry]) -> str:
    payload = json.dumps(
        [
            {
                "id": entry.id,
                "message_id": entry.message_id,
                "title": entry.title,
                "filename": entry.filename,
                "size": entry.file_size,
                "thumb": entry.thumb_token,
                "media": entry.media_type,
            }
            for entry in entries
        ],
        sort_keys=True,
        ensure_ascii=True,
    )
    return hashlib.sha256(payload.encode("utf-8")).hexdigest()[:16]


def make_state(entries: list[WorkshopEntry], channel: str = "") -> CatalogState:
    return CatalogState(
        entries=entries,
        version=compute_version(entries),
        updated_at=datetime.now(timezone.utc).replace(microsecond=0).isoformat(),
        channel=channel,
    )


def filter_entries(entries: list[WorkshopEntry], query: str | None) -> list[WorkshopEntry]:
    text = (query or "").strip().lower()
    if not text:
        return list(entries)
    tokens = [token for token in text.split() if token]
    filtered: list[WorkshopEntry] = []
    for entry in entries:
        haystack = " ".join(
            [
                entry.title,
                entry.caption,
                entry.filename,
                entry.format,
                entry.media_type,
                " ".join(entry.tags),
            ]
        ).lower()
        if all(token in haystack for token in tokens):
            filtered.append(entry)
    return filtered


def page_entries(
    entries: list[WorkshopEntry],
    page: int,
    page_size: int,
    query: str | None = None,
) -> dict:
    page = max(0, int(page))
    page_size = max(1, min(60, int(page_size)))
    filtered = filter_entries(entries, query)
    total = len(filtered)
    start = page * page_size
    items = filtered[start : start + page_size]
    return {
        "items": [entry.to_public_dict() for entry in items],
        "page": page,
        "pageSize": page_size,
        "total": total,
        "hasMore": start + len(items) < total,
    }
