"""Telethon (MTProto) source.

Bot API cannot walk the complete historical channel archive, so the backend uses a user MTProto
session configured server-side. Only message metadata and small Telegram preview thumbnails are
fetched eagerly; original files are streamed only when the app explicitly requests a download.
"""

from __future__ import annotations

import io
from datetime import timezone
from typing import AsyncIterator

from .catalog import RawMessage
from .config import Config

try:  # Imported lazily enough that pure catalog tests do not need Telethon installed.
    from telethon import TelegramClient, types
    from telethon.sessions import StringSession
except Exception:  # pragma: no cover - only happens when dependencies are not installed
    TelegramClient = None  # type: ignore[assignment]
    types = None  # type: ignore[assignment]
    StringSession = None  # type: ignore[assignment]


class TelegramSourceError(RuntimeError):
    pass


class SourceNotConfigured(TelegramSourceError):
    pass


class SourceAuthError(TelegramSourceError):
    pass


class SourceMessageMissing(TelegramSourceError):
    pass


class TelegramSource:
    def __init__(self, config: Config):
        self._config = config
        self._client = None
        self._entity = None
        self._lock = None

    @property
    def configured(self) -> bool:
        return self._config.configured

    async def connect(self) -> None:
        if not self._config.configured:
            missing = ", ".join(self._config.missing_configuration())
            raise SourceNotConfigured(
                f"Telegram credentials are not configured on the backend: missing {missing}."
            )
        if TelegramClient is None or StringSession is None:
            raise SourceNotConfigured(
                "The backend dependencies are not installed. Run: pip install -r backend/requirements.txt"
            )
        if self._client is not None and self._client.is_connected():
            return
        import asyncio

        self._lock = asyncio.Lock()
        client = TelegramClient(
            StringSession(self._config.session),
            int(self._config.api_id or 0),
            self._config.api_hash or "",
            connection_retries=5,
            retry_delay=1,
            timeout=30,
        )
        await client.connect()
        try:
            if not await client.is_user_authorized():
                raise SourceAuthError(
                    "The Telegram session string is not authorized. Generate a new one with "
                    "python backend/create_session.py and set TELEGRAM_SESSION."
                )
            self._entity = await client.get_entity(self._config.channel)
        except Exception:
            await client.disconnect()
            raise
        self._client = client

    async def close(self) -> None:
        client, self._client = self._client, None
        self._entity = None
        if client is not None:
            try:
                await client.disconnect()
            except Exception:
                pass

    @property
    def client(self):
        if self._client is None:
            raise SourceNotConfigured("Backend is not connected to Telegram.")
        return self._client

    async def fetch_history(self, limit: int = 0) -> list[RawMessage]:
        messages: list[RawMessage] = []
        async for message in self.client.iter_messages(self._entity, limit=limit or None):
            raw = extract_raw_message(message)
            if raw is not None:
                messages.append(raw)
        return messages

    async def fetch_latest(self, limit: int = 50) -> list[RawMessage]:
        messages = await self.client.get_messages(self._entity, limit=limit)
        result: list[RawMessage] = []
        for message in messages or []:
            raw = extract_raw_message(message)
            if raw is not None:
                result.append(raw)
        return result

    async def get_message(self, message_id: int):
        try:
            message = await self.client.get_messages(self._entity, ids=int(message_id))
        except Exception:
            return None
        if isinstance(message, list):
            message = message[0] if message else None
        return message

    async def download_thumbnail(self, message_id: int, thumb_token: str = "") -> bytes | None:
        """Downloads only the small Telegram PhotoSize preview (never the original document)."""
        message = await self.get_message(message_id)
        if message is None:
            return None
        document = _document_of(message)
        if document is None:
            return None
        thumb = _pick_document_thumbnail(document)
        if thumb is None:
            return None
        try:
            data = await self.client.download_media(message, file=bytes, thumb=thumb)
        except Exception:
            return None
        if isinstance(data, (bytes, bytearray, memoryview)):
            return bytes(data)
        if isinstance(data, io.BytesIO):
            return data.getvalue()
        return None

    async def prepare_download(self, message_id: int):
        """Fetches the message and verifies the original document still exists."""
        message = await self.get_message(message_id)
        if message is None:
            raise SourceMessageMissing("Message was deleted from the Telegram channel.")
        document = _document_of(message)
        if document is None:
            raise SourceMessageMissing("The Telegram post no longer contains a document.")
        return message

    async def iter_media(self, message) -> AsyncIterator[bytes]:
        document = _document_of(message)
        if document is None:
            raise SourceMessageMissing("The Telegram post no longer contains a document.")
        async for chunk in self.client.iter_download(message.media):
            if chunk:
                yield bytes(chunk)


def _document_of(message):
    if message is None:
        return None
    document = getattr(message, "document", None)
    if document is not None:
        return document
    media = getattr(message, "media", None)
    return getattr(media, "document", None)


def _find_attribute(document, class_name: str):
    for attribute in getattr(document, "attributes", None) or []:
        if getattr(attribute, "className", attribute.__class__.__name__) == class_name:
            return attribute
    return None


def _pick_document_thumbnail(document):
    if types is None:
        return None
    candidates = []
    for thumb in getattr(document, "thumbs", None) or []:
        if isinstance(thumb, types.PhotoSize):
            size = int(getattr(thumb, "size", 0) or 0)
            candidates.append((size, thumb))
        elif isinstance(thumb, types.PhotoSizeProgressive):
            sizes = getattr(thumb, "sizes", None) or []
            size = int(max(sizes)) if sizes else 0
            candidates.append((size, thumb))
    if not candidates:
        return None
    candidates.sort(key=lambda item: item[0])
    return candidates[-1][1]


def extract_raw_message(message) -> RawMessage | None:
    """Extracts supported document metadata from a Telethon message without downloading media."""
    document = _document_of(message)
    if document is None:
        return None
    if _find_attribute(document, "DocumentAttributeSticker") is not None:
        return None
    mime_type = str(getattr(document, "mime_type", "") or "")
    filename_attr = _find_attribute(document, "DocumentAttributeFilename")
    filename = str(getattr(filename_attr, "file_name", "") or "") if filename_attr else ""

    width = 0
    height = 0
    duration: float | None = None
    has_video_attribute = False
    image_attr = _find_attribute(document, "DocumentAttributeImageSize")
    if image_attr is not None:
        width = int(getattr(image_attr, "w", 0) or 0)
        height = int(getattr(image_attr, "h", 0) or 0)
    video_attr = _find_attribute(document, "DocumentAttributeVideo")
    if video_attr is not None:
        has_video_attribute = True
        width = width or int(getattr(video_attr, "w", 0) or 0)
        height = height or int(getattr(video_attr, "h", 0) or 0)
        raw_duration = getattr(video_attr, "duration", None)
        if raw_duration is not None:
            try:
                duration = float(raw_duration)
            except (TypeError, ValueError):
                duration = None

    thumb = _pick_document_thumbnail(document)
    doc_id = str(getattr(document, "id", "") or "")
    size = int(getattr(document, "size", 0) or 0)
    thumb_token = ""
    if thumb is not None:
        thumb_size = 0
        if hasattr(thumb, "size"):
            thumb_size = int(getattr(thumb, "size", 0) or 0)
        elif hasattr(thumb, "sizes"):
            thumb_size = int(max(getattr(thumb, "sizes", None) or [0]))
        thumb_token = f"{doc_id}:{size}:{getattr(thumb, 'type', '')}:{thumb_size}"

    date = getattr(message, "date", None)
    if date is not None:
        try:
            date_text = date.astimezone(timezone.utc).replace(microsecond=0).isoformat()
        except Exception:
            date_text = str(date)
    else:
        date_text = ""

    return RawMessage(
        id=int(getattr(message, "id", 0) or 0),
        date=date_text,
        caption=str(getattr(message, "message", "") or ""),
        filename=filename,
        mime_type=mime_type,
        size=size,
        width=width,
        height=height,
        duration=duration,
        has_video_attribute=has_video_attribute,
        has_thumbnail=thumb is not None,
        thumb_token=thumb_token,
        document_id=doc_id,
    )
