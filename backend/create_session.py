#!/usr/bin/env python3
"""Create a Telethon StringSession for the Workshop backend.

Usage:
    python backend/create_session.py

The session string is printed once to stdout. Keep it secret and store it in the backend's
environment (TELEGRAM_SESSION) or a protected session file (TELEGRAM_SESSION_FILE). Never commit
it to the repository or embed it in the desktop application.
"""

from __future__ import annotations

import asyncio
import getpass
import os

from telethon import TelegramClient
from telethon.sessions import StringSession


async def main() -> None:
    api_id_raw = os.environ.get("TELEGRAM_API_ID") or input("Telegram API ID: ").strip()
    api_hash = os.environ.get("TELEGRAM_API_HASH") or getpass.getpass("Telegram API hash: ").strip()
    phone = os.environ.get("TELEGRAM_PHONE") or input("Phone number (+...): ").strip()
    try:
        api_id = int(api_id_raw)
    except ValueError:
        raise SystemExit("API ID must be an integer.")

    client = TelegramClient(StringSession(), api_id, api_hash)
    await client.start(
        phone=lambda: phone,
        password=lambda: getpass.getpass("Two-step verification password (if enabled): "),
    )
    try:
        print("\nTELEGRAM_SESSION=" + client.session.save())
        print("\nStore the value above only in the backend environment, never in the app repo.", flush=True)
    finally:
        await client.disconnect()


if __name__ == "__main__":
    asyncio.run(main())
