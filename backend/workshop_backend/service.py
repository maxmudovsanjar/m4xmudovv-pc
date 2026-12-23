"""Catalog service: syncs Telegram metadata in the background and serves catalog/thumbnail/download data."""

from __future__ import annotations

import asyncio
import logging
import time
from datetime import datetime, timezone
from pathlib import Path
from typing import AsyncIterator

from .catalog import (
    CatalogState,
    RawMessage,
    WorkshopEntry,
    build_catalog,
    make_state,
    page_entries,
)
from .config import Config
from .store import CatalogStore
from .telegram_source import (
    SourceMessageMissing,
    SourceNotConfigured,
    TelegramSource,
    TelegramSourceError,
)
from .thumbnails import generate_placeholder, looks_like_image

logger = logging.getLogger("workshop_backend.service")


def _now_iso() -> str:
    return datetime.now(timezone.utc).replace(microsecond=0).isoformat()


def safe_error_message(error: Exception) -> str:
    if isinstance(error, TelegramSourceError):
        return str(error)
    if isinstance(error, asyncio.TimeoutError):
        return "Telegram request timed out."
    text = f"{error.__class__.__name__}: {error}"
    return text[:240]


def _image_content_type(data: bytes) -> str:
    if data.startswith(b"\xff\xd8\xff"):
        return "image/jpeg"
    if data.startswith(b"\x89PNG"):
        return "image/png"
    if data.startswith(b"GIF8"):
        return "image/gif"
    if data.startswith(b"RIFF") and b"WEBP" in data[:16]:
        return "image/webp"
    return "application/octet-stream"


class WorkshopService:
    def __init__(
        self,
        config: Config,
        store: CatalogStore | None = None,
        source: TelegramSource | None = None,
    ):
        self.config = config
        self.store = store or CatalogStore(config.cache_dir)
        self.source = source if source is not None else (TelegramSource(config) if config.configured else None)
        self.state = self.store.load_catalog() or CatalogState(channel=config.channel)
        self.raw = self.store.load_raw()
        if self.state.channel and self.state.channel != config.channel:
            # The configured channel changed: do not mix another channel's cached catalog.
            self.state = CatalogState(channel=config.channel)
            self.raw = []
        if not self.state.entries and self.raw:
            self._set_state(make_state(build_catalog(self.raw, config.channel), config.channel))
            self._save_catalog()
        elif not self.state.channel:
            self.state.channel = config.channel

        self.syncing = False
        self.last_error: str | None = None
        self.last_sync_at: str | None = self.state.updated_at or None
        self.last_full_sync: float | None = None
        self._entries_by_id = {entry.id: entry for entry in self.state.entries}
        self._sync_lock: asyncio.Lock | None = None
        self._connect_lock: asyncio.Lock | None = None
        self._download_semaphore: asyncio.Semaphore | None = None
        self._background_task: asyncio.Task | None = None
        self._stop_event: asyncio.Event | None = None
        self._last_refresh_request = 0.0

    # ---------------- state helpers ----------------

    def _get_sync_lock(self) -> asyncio.Lock:
        if self._sync_lock is None:
            self._sync_lock = asyncio.Lock()
        return self._sync_lock

    def _get_connect_lock(self) -> asyncio.Lock:
        if self._connect_lock is None:
            self._connect_lock = asyncio.Lock()
        return self._connect_lock

    def _get_download_semaphore(self) -> asyncio.Semaphore:
        if self._download_semaphore is None:
            self._download_semaphore = asyncio.Semaphore(4)
        return self._download_semaphore

    def _set_state(self, state: CatalogState) -> None:
        self.state = state
        self._entries_by_id = {entry.id: entry for entry in state.entries}
        self.last_sync_at = state.updated_at or self.last_sync_at

    def _save_catalog(self) -> None:
        try:
            self.store.save_catalog(self.state)
        except OSError:
            logger.exception("Could not persist catalog cache")

    def status_dict(self) -> dict:
        missing = self.config.missing_configuration()
        error = self.last_error
        if not self.config.configured and not error:
            error = (
                "Telegram credentials are not configured on the backend (missing "
                + ", ".join(missing)
                + "). See backend/README.md."
            )
        return {
            "configured": self.config.configured,
            "channel": self.config.channel,
            "syncing": self.syncing,
            "total": len(self.state.entries),
            "version": self.state.version,
            "updatedAt": self.state.updated_at or None,
            "lastSyncAt": self.last_sync_at,
            "lastError": error,
        }

    # ---------------- background loop ----------------

    def start_background(self) -> None:
        if self._background_task is not None and not self._background_task.done():
            return
        self._stop_event = asyncio.Event()
        self._background_task = asyncio.create_task(self._run_background(), name="workshop-sync")

    async def stop_background(self) -> None:
        if self._stop_event is not None:
            self._stop_event.set()
        task = self._background_task
        self._background_task = None
        if task is not None:
            task.cancel()
            try:
                await task
            except (asyncio.CancelledError, Exception):
                pass
        if self.source is not None:
            await self.source.close()

    async def _run_background(self) -> None:
        if self.source is None:
            return
        # Initial sync: use cache immediately if present, refresh in the background.
        try:
            await self.sync_full()
        except asyncio.CancelledError:
            raise
        except Exception as exc:
            self.last_error = safe_error_message(exc)
            logger.warning("Initial Telegram sync failed: %s", self.last_error)
        while self._stop_event is not None and not self._stop_event.is_set():
            poll = max(1, self.config.poll_seconds)
            try:
                await asyncio.wait_for(self._stop_event.wait(), timeout=poll)
                break
            except asyncio.TimeoutError:
                pass
            if self._stop_event.is_set():
                break
            try:
                full_due = (
                    self.config.full_sync_seconds > 0
                    and (
                        self.last_full_sync is None
                        or time.monotonic() - self.last_full_sync >= self.config.full_sync_seconds
                    )
                )
                if full_due:
                    await self.sync_full()
                else:
                    await self.sync_incremental()
            except asyncio.CancelledError:
                raise
            except Exception as exc:
                self.last_error = safe_error_message(exc)
                logger.warning("Telegram background sync failed: %s", self.last_error)

    # ---------------- sync ----------------

    async def _ensure_connected(self) -> None:
        if self.source is None:
            missing = ", ".join(self.config.missing_configuration())
            raise SourceNotConfigured(
                f"Telegram credentials are not configured on the backend (missing {missing})."
            )
        async with self._get_connect_lock():
            await self.source.connect()

    async def sync_full(self) -> None:
        if self.source is None:
            raise SourceNotConfigured(
                "Telegram credentials are not configured on the backend (missing "
                + ", ".join(self.config.missing_configuration())
                + ")."
            )
        async with self._get_sync_lock():
            self.syncing = True
            try:
                await self._ensure_connected()
                raw = await self.source.fetch_history(self.config.history_limit)
                entries = build_catalog(raw, self.config.channel)
                state = make_state(entries, self.config.channel)
                self.store.save_raw(raw)
                self.store.save_catalog(state)
                self.raw = raw
                self._set_state(state)
                self.last_full_sync = time.monotonic()
                self.last_error = None
            except Exception as exc:
                self.last_error = safe_error_message(exc)
                raise
            finally:
                self.syncing = False

    async def sync_incremental(self) -> None:
        if self.source is None:
            raise SourceNotConfigured(
                "Telegram credentials are not configured on the backend (missing "
                + ", ".join(self.config.missing_configuration())
                + ")."
            )
        async with self._get_sync_lock():
            self.syncing = True
            try:
                await self._ensure_connected()
                latest = await self.source.fetch_latest(60)
                by_id = {message.id: message for message in self.raw}
                for message in latest:
                    by_id[message.id] = message
                raw = sorted(by_id.values(), key=lambda message: (message.date, message.id))
                entries = build_catalog(raw, self.config.channel)
                old_version = self.state.version
                state = make_state(entries, self.config.channel)
                if state.version != old_version or not self.state.updated_at:
                    self.store.save_raw(raw)
                    self.store.save_catalog(state)
                    self.raw = raw
                    self._set_state(state)
                else:
                    # Keep the old updated timestamp if nothing changed, but remember successful sync.
                    self.last_sync_at = _now_iso()
                self.last_error = None
            except Exception as exc:
                self.last_error = safe_error_message(exc)
                raise
            finally:
                self.syncing = False

    async def request_refresh(self, full: bool = False) -> dict:
        if self.source is None:
            return {"started": False, **self.status_dict()}
        now = time.monotonic()
        if self.syncing or (now - self._last_refresh_request < 5 and not full):
            return {"started": False, **self.status_dict()}
        self._last_refresh_request = now

        async def runner() -> None:
            try:
                if full:
                    await self.sync_full()
                else:
                    await self.sync_incremental()
            except asyncio.CancelledError:
                raise
            except Exception as exc:
                self.last_error = safe_error_message(exc)
                logger.warning("Requested refresh failed: %s", self.last_error)

        asyncio.create_task(runner(), name="workshop-refresh")
        return {"started": True, **self.status_dict()}

    # ---------------- queries ----------------

    def get_page(self, page: int, page_size: int, query: str | None = None) -> dict:
        result = page_entries(self.state.entries, page, page_size, query)
        result.update(
            {
                "version": self.state.version,
                "updatedAt": self.state.updated_at or None,
                "channel": self.config.channel,
                "syncing": self.syncing,
                "status": self.status_dict(),
            }
        )
        return result

    def find_entry(self, entry_id: str) -> WorkshopEntry | None:
        return self._entries_by_id.get(str(entry_id))

    def _remove_entry(self, entry_id: str) -> None:
        entry_id = str(entry_id)
        entry = self.find_entry(entry_id)
        if entry is None:
            return
        removed_ids = {entry_id}
        if entry.preview_message_id is not None:
            removed_ids.add(str(entry.preview_message_id))
        remaining = [item for item in self.state.entries if item.id != entry_id]
        self.raw = [message for message in self.raw if str(message.id) not in removed_ids]
        try:
            self.store.save_raw(self.raw)
        except OSError:
            logger.exception("Could not save raw metadata after removing deleted post")
        self._set_state(make_state(remaining, self.config.channel))
        self._save_catalog()

    # ---------------- thumbnails ----------------

    async def get_thumbnail(self, entry: WorkshopEntry) -> tuple[bytes, str]:
        cached = self.store.read_thumbnail(entry.id, entry.thumb_token)
        if cached is not None:
            return cached

        data: bytes | None = None
        content_type = "image/jpeg"
        should_cache = True
        if self.source is not None and entry.thumbnail_message_id:
            try:
                await self._ensure_connected()
                candidate = await self.source.download_thumbnail(
                    entry.thumbnail_message_id, entry.thumb_token
                )
                if candidate and looks_like_image(candidate):
                    data = candidate
                    content_type = _image_content_type(candidate)
                elif not entry.thumb_token:
                    # The post really has no Telegram preview; a placeholder is the final answer.
                    should_cache = True
                else:
                    # Telegram had a preview token but did not return it now; do not pin a placeholder.
                    should_cache = False
            except Exception as exc:
                should_cache = False
                logger.info("Telegram thumbnail unavailable for %s: %s", entry.id, safe_error_message(exc))

        if data is None:
            data, content_type = generate_placeholder(entry.title, entry.format, entry.media_type)

        if should_cache:
            try:
                self.store.write_thumbnail(entry.id, entry.thumb_token, data, content_type)
            except OSError:
                logger.exception("Could not cache thumbnail for %s", entry.id)
        return data, content_type

    # ---------------- downloads ----------------

    async def prepare_download(self, entry: WorkshopEntry):
        if self.source is None:
            raise SourceNotConfigured(
                "Telegram credentials are not configured on the backend (missing "
                + ", ".join(self.config.missing_configuration())
                + ")."
            )
        await self._ensure_connected()
        try:
            return await self.source.prepare_download(entry.message_id)
        except SourceMessageMissing:
            self._remove_entry(entry.id)
            raise

    async def iter_download(self, message) -> AsyncIterator[bytes]:
        if self.source is None:
            raise SourceNotConfigured("Telegram source is not configured.")
        semaphore = self._get_download_semaphore()
        async with semaphore:
            async for chunk in self.source.iter_media(message):
                yield chunk
