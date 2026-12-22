"""Thumbnail placeholders for posts that have no Telegram preview image.

Telegram uploads normally include a 320x180 PhotoSize; when a document has no thumbnail at all the
backend still serves a clear branded card instead of a broken image. Original wallpaper files are
never downloaded to build a placeholder.
"""

from __future__ import annotations

import struct
import zlib
from typing import Iterable


def _gradient_colors(media_type: str) -> tuple[tuple[int, int, int], tuple[int, int, int]]:
    if media_type == "video":
        return (26, 40, 72), (105, 133, 210)
    return (42, 31, 66), (159, 116, 214)


def _wrap_text(draw, text: str, font, max_width: int) -> list[str]:
    words = text.split()
    if not words:
        return ["Wallpaper"]
    lines: list[str] = []
    current = ""
    for word in words:
        candidate = f"{current} {word}".strip()
        if draw.textlength(candidate, font=font) <= max_width or not current:
            current = candidate
        else:
            lines.append(current)
            current = word
        if len(lines) >= 3:
            break
    if current and len(lines) < 3:
        lines.append(current)
    return lines


def _placeholder_with_pillow(title: str, format_label: str, media_type: str) -> bytes | None:
    try:
        from io import BytesIO

        from PIL import Image, ImageDraw, ImageFont
    except Exception:
        return None

    width, height = 640, 360
    start, end = _gradient_colors(media_type)
    image = Image.new("RGB", (width, height), start)
    pixels = image.load()
    for y in range(height):
        ratio = y / max(1, height - 1)
        color = tuple(int(start[i] + (end[i] - start[i]) * ratio) for i in range(3))
        for x in range(width):
            pixels[x, y] = color
    draw = ImageDraw.Draw(image, "RGBA")
    try:
        title_font = ImageFont.truetype("DejaVuSans-Bold.ttf", 34)
        small_font = ImageFont.truetype("DejaVuSans.ttf", 20)
    except Exception:
        title_font = ImageFont.load_default()
        small_font = ImageFont.load_default()

    # Badge (VIDEO / IMAGE + format)
    badge_text = f"{'VIDEO' if media_type == 'video' else 'IMAGE'} · {format_label.upper()}"
    badge_width = int(draw.textlength(badge_text, font=small_font)) + 32
    draw.rounded_rectangle((28, 28, 28 + badge_width, 72), radius=12, fill=(0, 0, 0, 105))
    draw.text((44, 38), badge_text, font=small_font, fill=(245, 247, 250))

    lines = _wrap_text(draw, title or "Wallpaper", title_font, width - 64)
    y = height - 42 - 42 * len(lines)
    for line in lines:
        draw.text((32, y), line, font=title_font, fill=(255, 255, 255))
        y += 42

    buffer = BytesIO()
    image.save(buffer, format="JPEG", quality=86, optimize=True)
    return buffer.getvalue()


def _png_chunk(kind: bytes, payload: bytes) -> bytes:
    return (
        struct.pack(">I", len(payload))
        + kind
        + payload
        + struct.pack(">I", zlib.crc32(kind + payload) & 0xFFFFFFFF)
    )


def _plain_png(media_type: str, width: int = 320, height: int = 180) -> bytes:
    """Small dependency-free PNG gradient used only if Pillow is unavailable."""
    start, end = _gradient_colors(media_type)
    raw = bytearray()
    for y in range(height):
        ratio = y / max(1, height - 1)
        row = bytes(
            int(start[channel] + (end[channel] - start[channel]) * ratio)
            for channel in range(3)
        )
        raw.append(0)
        raw.extend(row * width)
    header = struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)
    return (
        b"\x89PNG\r\n\x1a\n"
        + _png_chunk(b"IHDR", header)
        + _png_chunk(b"IDAT", zlib.compress(bytes(raw), 6))
        + _png_chunk(b"IEND", b"")
    )


def generate_placeholder(title: str, format_label: str, media_type: str) -> tuple[bytes, str]:
    """Returns (image_bytes, content_type)."""
    jpeg = _placeholder_with_pillow(title, format_label, media_type)
    if jpeg is not None:
        return jpeg, "image/jpeg"
    return _plain_png(media_type), "image/png"


def looks_like_image(data: bytes) -> bool:
    if len(data) < 12:
        return False
    return (
        data.startswith(b"\xff\xd8\xff")  # JPEG
        or data.startswith(b"\x89PNG\r\n\x1a\n")  # PNG
        or data.startswith(b"GIF8")  # GIF
        or (data.startswith(b"RIFF") and b"WEBP" in data[:16])  # WebP
    )
