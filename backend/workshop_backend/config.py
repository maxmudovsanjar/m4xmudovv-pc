"""Environment-driven backend configuration.

Secrets (api hash / session string) are read from the environment and are deliberately excluded
from repr()/logs. The desktop application never receives them.
"""

from __future__ import annotations

import os
from dataclasses import dataclass, field
from pathlib import Path
from typing import Mapping


def _env_int(env: Mapping[str, str], name: str, default: int, minimum: int | None = None) -> int:
    raw = (env.get(name) or "").strip()
    if not raw:
        return default
    try:
        value = int(raw)
    except ValueError:
        return default
    if minimum is not None and value < minimum:
        return minimum
    return value


def normalize_channel(value: str | None) -> str:
    """Accepts @username, username or a t.me link and returns the username."""
    channel = (value or "m4xmudovvv").strip()
    if "t.me/" in channel:
        channel = channel.split("t.me/", 1)[1]
    channel = channel.strip("/").split("?", 1)[0]
    if channel.startswith("@"):
        channel = channel[1:]
    channel = channel.split("/", 1)[0].strip()
    return channel or "m4xmudovvv"


@dataclass
class Config:
    api_id: int | None = None
    api_hash: str | None = field(default=None, repr=False)
    session: str | None = field(default=None, repr=False)
    channel: str = "m4xmudovvv"
    host: str = "127.0.0.1"
    port: int = 8787
    cache_dir: Path = field(default_factory=lambda: Path(__file__).resolve().parent.parent / "cache")
    page_size: int = 24
    poll_seconds: int = 300
    full_sync_seconds: int = 21600
    history_limit: int = 0

    @property
    def configured(self) -> bool:
        return bool(self.api_id and self.api_hash and self.session)

    def missing_configuration(self) -> list[str]:
        missing: list[str] = []
        if not self.api_id:
            missing.append("TELEGRAM_API_ID")
        if not self.api_hash:
            missing.append("TELEGRAM_API_HASH")
        if not self.session:
            missing.append("TELEGRAM_SESSION")
        return missing

    @classmethod
    def from_env(cls, env: Mapping[str, str] | None = None) -> "Config":
        source = os.environ if env is None else env
        api_id = _env_int(source, "TELEGRAM_API_ID", 0) or None
        api_hash = (source.get("TELEGRAM_API_HASH") or "").strip() or None
        session = (source.get("TELEGRAM_SESSION") or "").strip() or None
        session_file = (source.get("TELEGRAM_SESSION_FILE") or "").strip()
        if not session and session_file:
            try:
                session = Path(session_file).expanduser().read_text(encoding="utf-8").strip() or None
            except OSError:
                session = None

        cache_raw = (source.get("WORKSHOP_CACHE_DIR") or "").strip()
        cache_dir = Path(cache_raw).expanduser() if cache_raw else (
            Path(__file__).resolve().parent.parent / "cache"
        )

        channel = normalize_channel(source.get("WORKSHOP_CHANNEL"))
        host = (source.get("WORKSHOP_HOST") or "127.0.0.1").strip() or "127.0.0.1"
        port = _env_int(source, "WORKSHOP_PORT", 8787, 1)
        page_size = min(60, _env_int(source, "WORKSHOP_PAGE_SIZE", 24, 1))
        poll_seconds = _env_int(source, "WORKSHOP_POLL_SECONDS", 300, 0)
        full_sync_seconds = _env_int(source, "WORKSHOP_FULL_SYNC_SECONDS", 21600, 0)
        history_limit = _env_int(source, "WORKSHOP_HISTORY_LIMIT", 0, 0)
        return cls(
            api_id=api_id,
            api_hash=api_hash,
            session=session,
            channel=channel,
            host=host,
            port=port,
            cache_dir=cache_dir,
            page_size=page_size,
            poll_seconds=poll_seconds,
            full_sync_seconds=full_sync_seconds,
            history_limit=history_limit,
        )
