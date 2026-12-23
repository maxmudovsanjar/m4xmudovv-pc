"""Telegram Workshop backend for m4xmudovv.

The backend talks to Telegram over MTProto (Telethon), imports channel metadata, caches small
thumbnails, and streams original wallpaper files only when the desktop app explicitly downloads
one. Telegram credentials live only in server-side environment variables.
"""

__version__ = "1.0.0"
