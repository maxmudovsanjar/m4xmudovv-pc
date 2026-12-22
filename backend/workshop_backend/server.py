"""aiohttp HTTP API for the m4xmudovv Workshop.

The desktop app only talks to this API. Telegram credentials stay in the backend environment.
Browsing endpoints return metadata and cached/generated thumbnails; the original file is streamed
only when the user explicitly calls the download endpoint.
"""

from __future__ import annotations

import asyncio
import logging
import re
from urllib.parse import quote

from aiohttp import web

from .config import Config
from .service import WorkshopService, safe_error_message
from .telegram_source import SourceMessageMissing, SourceNotConfigured

logger = logging.getLogger("workshop_backend.server")

_SAFE_FILENAME = re.compile(r"[^A-Za-z0-9._()\- ]+")


def _json_error(status: int, code: str, message: str) -> web.Response:
    return web.json_response(
        {"error": code, "message": message},
        status=status,
        headers={"Cache-Control": "no-store", "X-Content-Type-Options": "nosniff"},
    )


def _parse_int(value: str | None, default: int, minimum: int = 0, maximum: int | None = None) -> int | None:
    if value is None or value.strip() == "":
        return default
    try:
        parsed = int(value)
    except (TypeError, ValueError):
        return None
    if parsed < minimum:
        return None
    if maximum is not None and parsed > maximum:
        return maximum
    return parsed


def _safe_download_name(entry) -> str:
    original = (entry.filename or f"{entry.title or 'wallpaper'}.{entry.format}").strip()
    original = original.replace("\\", "/").split("/")[-1]
    cleaned = _SAFE_FILENAME.sub("_", original).strip(" ._") or f"wallpaper-{entry.id}.{entry.format}"
    # Keep a reasonable extension from the catalog entry when the name lost it.
    suffix = f".{entry.format}" if entry.format and not cleaned.lower().endswith(f".{entry.format}") else ""
    return (cleaned + suffix)[:180]


def _content_disposition(filename: str) -> str:
    ascii_fallback = filename.encode("ascii", "ignore").decode("ascii") or "wallpaper"
    return f"attachment; filename=\"{ascii_fallback}\"; filename*=UTF-8''{quote(filename)}"


def create_app(config: Config | None = None, service: WorkshopService | None = None) -> web.Application:
    config = config or Config.from_env()
    service = service or WorkshopService(config)

    app = web.Application(client_max_size=1024 * 1024)

    async def on_startup(_app: web.Application) -> None:
        service.start_background()

    async def on_cleanup(_app: web.Application) -> None:
        await service.stop_background()

    app.on_startup.append(on_startup)
    app.on_cleanup.append(on_cleanup)

    async def health(_request: web.Request) -> web.Response:
        status = service.status_dict()
        return web.json_response(
            {"ok": True, "service": "m4xmudovv-workshop", **status},
            headers={"Cache-Control": "no-store"},
        )

    async def workshop_status(_request: web.Request) -> web.Response:
        return web.json_response(service.status_dict(), headers={"Cache-Control": "no-store"})

    async def list_catalog(request: web.Request) -> web.Response:
        page = _parse_int(request.query.get("page"), 0, 0)
        if page is None:
            return _json_error(400, "bad_request", "page must be a non-negative integer")
        page_size = _parse_int(
            request.query.get("pageSize"),
            config.page_size,
            1,
            60,
        )
        if page_size is None:
            return _json_error(400, "bad_request", "pageSize must be a positive integer")
        query = request.query.get("q") or request.query.get("query") or ""
        payload = service.get_page(page, page_size, query)
        return web.json_response(payload, headers={"Cache-Control": "no-cache"})

    async def refresh_catalog(request: web.Request) -> web.Response:
        full = request.query.get("full", "").lower() in {"1", "true", "yes"}
        result = await service.request_refresh(full=full)
        return web.json_response(result, status=202 if result.get("started") else 200,
                                 headers={"Cache-Control": "no-store"})

    def _entry_for(request: web.Request):
        entry_id = request.match_info.get("id", "")
        if not entry_id.isdigit():
            return None
        return service.find_entry(entry_id)

    async def get_entry(request: web.Request) -> web.Response:
        entry = _entry_for(request)
        if entry is None:
            return _json_error(404, "not_found", "Wallpaper is not in the Workshop catalog.")
        return web.json_response(entry.to_public_dict(), headers={"Cache-Control": "no-cache"})

    async def get_thumbnail(request: web.Request) -> web.Response:
        entry = _entry_for(request)
        if entry is None:
            return _json_error(404, "not_found", "Wallpaper is not in the Workshop catalog.")
        data, content_type = await service.get_thumbnail(entry)
        etag = f'"{entry.thumb_token or entry.id}-{len(data)}"'
        headers = {
            "Cache-Control": "public, max-age=86400",
            "ETag": etag,
            "X-Content-Type-Options": "nosniff",
        }
        if request.headers.get("If-None-Match") == etag:
            return web.Response(status=304, headers=headers)
        return web.Response(body=data, content_type=content_type, headers=headers)

    async def download(request: web.Request) -> web.StreamResponse:
        entry = _entry_for(request)
        if entry is None:
            return _json_error(404, "not_found", "Wallpaper is not in the Workshop catalog.")
        try:
            message = await service.prepare_download(entry)
        except SourceNotConfigured as exc:
            return _json_error(503, "telegram_not_configured", safe_error_message(exc))
        except SourceMessageMissing:
            return _json_error(410, "gone", "This wallpaper was deleted from the Telegram channel.")
        except Exception as exc:
            logger.warning("Download preparation failed for %s: %s", entry.id, safe_error_message(exc))
            return _json_error(502, "telegram_unavailable", "Could not reach Telegram for this wallpaper.")

        filename = _safe_download_name(entry)
        document = getattr(message, "document", None) or getattr(getattr(message, "media", None), "document", None)
        actual_size = int(getattr(document, "size", 0) or 0) or entry.file_size
        headers = {
            "Content-Type": entry.mime_type or "application/octet-stream",
            "Content-Disposition": _content_disposition(filename),
            "Cache-Control": "no-store",
            "X-Content-Type-Options": "nosniff",
        }
        if actual_size > 0:
            headers["Content-Length"] = str(actual_size)
        response = web.StreamResponse(status=200, headers=headers)
        await response.prepare(request)
        try:
            async for chunk in service.iter_download(message):
                await response.write(chunk)
            await response.write_eof()
        except (ConnectionResetError, asyncio.CancelledError):
            raise
        except Exception as exc:
            logger.warning("Download stream failed for %s: %s", entry.id, safe_error_message(exc))
            try:
                request.transport.close()
            except Exception:
                pass
        return response

    app.router.add_get("/health", health)
    app.router.add_get("/api/workshop", list_catalog)
    app.router.add_get("/api/workshop/status", workshop_status)
    app.router.add_post("/api/workshop/refresh", refresh_catalog)
    app.router.add_get("/api/workshop/{id}/thumbnail", get_thumbnail)
    app.router.add_get("/api/workshop/{id}/download", download)
    app.router.add_get("/api/workshop/{id}", get_entry)
    return app
