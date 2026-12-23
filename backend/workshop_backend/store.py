"""Atomic on-disk cache for catalog metadata and small thumbnails.

Original wallpaper files are never stored here; the download endpoint streams them straight to
the client.
"""

from __future__ import annotations

import json
import os
import tempfile
from pathlib import Path

from .catalog import CatalogState, RawMessage


class CatalogStore:
    def __init__(self, cache_dir: Path):
        self.cache_dir = Path(cache_dir)
        self.thumbnails_dir = self.cache_dir / "thumbnails"
        self.catalog_file = self.cache_dir / "catalog.json"
        self.raw_file = self.cache_dir / "raw_messages.json"

    def ensure_directories(self) -> None:
        self.thumbnails_dir.mkdir(parents=True, exist_ok=True)
        try:
            os.chmod(self.cache_dir, 0o700)
        except OSError:
            pass

    def _atomic_write(self, path: Path, data: bytes) -> None:
        self.cache_dir.mkdir(parents=True, exist_ok=True)
        handle, temp_name = tempfile.mkstemp(prefix=path.name + ".", suffix=".tmp", dir=self.cache_dir)
        try:
            with os.fdopen(handle, "wb") as stream:
                stream.write(data)
            os.replace(temp_name, path)
        finally:
            try:
                if os.path.exists(temp_name):
                    os.unlink(temp_name)
            except OSError:
                pass

    def load_catalog(self) -> CatalogState | None:
        try:
            if not self.catalog_file.is_file():
                return None
            payload = json.loads(self.catalog_file.read_text(encoding="utf-8"))
            if not isinstance(payload, dict):
                return None
            return CatalogState.from_storage_dict(payload)
        except (OSError, ValueError, TypeError, KeyError):
            return None

    def save_catalog(self, state: CatalogState) -> None:
        payload = json.dumps(state.to_storage_dict(), ensure_ascii=False, indent=1).encode("utf-8")
        self._atomic_write(self.catalog_file, payload)

    def load_raw(self) -> list[RawMessage]:
        try:
            if not self.raw_file.is_file():
                return []
            payload = json.loads(self.raw_file.read_text(encoding="utf-8"))
            if not isinstance(payload, list):
                return []
            return [RawMessage.from_dict(item) for item in payload if isinstance(item, dict)]
        except (OSError, ValueError, TypeError, KeyError):
            return []

    def save_raw(self, messages: list[RawMessage]) -> None:
        payload = json.dumps([message.to_dict() for message in messages], ensure_ascii=True).encode("utf-8")
        self._atomic_write(self.raw_file, payload)

    def thumbnail_path(self, entry_id: str) -> Path:
        return self.thumbnails_dir / f"{entry_id}.img"

    def thumbnail_content_type_path(self, entry_id: str) -> Path:
        return self.thumbnails_dir / f"{entry_id}.ctype"

    def read_thumbnail(self, entry_id: str, thumb_token: str = "") -> tuple[bytes, str] | None:
        if not str(entry_id).isdigit():
            return None
        marker = self.thumbnail_content_type_path(str(entry_id))
        image_path = self.thumbnail_path(str(entry_id))
        try:
            # The token file invalidates old cached thumbnails if a post's media changes.
            stored = marker.read_text(encoding="utf-8").strip() if marker.is_file() else ""
            stored_token, _, content_type = stored.partition("|")
            if thumb_token and stored_token and stored_token != thumb_token:
                return None
            data = image_path.read_bytes()
            if not data:
                return None
            return data, content_type or "image/jpeg"
        except OSError:
            return None

    def write_thumbnail(self, entry_id: str, thumb_token: str, data: bytes, content_type: str) -> None:
        if not str(entry_id).isdigit():
            return
        self.ensure_directories()
        self._atomic_write(self.thumbnail_path(str(entry_id)), data)
        self._atomic_write(
            self.thumbnail_content_type_path(str(entry_id)),
            f"{thumb_token}|{content_type}".encode("utf-8"),
        )
