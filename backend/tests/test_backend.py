"""Backend unit/integration tests (run without Telegram credentials or network).

Run from the repository root:
    python -m unittest discover -s backend/tests -v
"""

from __future__ import annotations

import asyncio
import sys
import tempfile
import unittest
from pathlib import Path

BACKEND = Path(__file__).resolve().parents[1]
if str(BACKEND) not in sys.path:
    sys.path.insert(0, str(BACKEND))

from workshop_backend.catalog import (  # noqa: E402
    RawMessage,
    build_catalog,
    classify_document,
    derive_title,
    extract_tags,
    page_entries,
)
from workshop_backend.config import Config, normalize_channel  # noqa: E402
from workshop_backend.service import WorkshopService, safe_error_message  # noqa: E402
from workshop_backend.store import CatalogStore  # noqa: E402
from workshop_backend.telegram_source import SourceMessageMissing  # noqa: E402
from workshop_backend.thumbnails import generate_placeholder, looks_like_image  # noqa: E402

try:
    from aiohttp.test_utils import TestClient, TestServer
except Exception:  # pragma: no cover
    TestClient = None
    TestServer = None


def raw(
    message_id: int,
    *,
    filename: str,
    mime: str,
    size: int,
    date: str = "2026-12-22T18:36:42+00:00",
    caption: str = "",
    width: int = 0,
    height: int = 0,
    duration: float | None = None,
    has_video_attribute: bool = False,
    has_thumbnail: bool = True,
    thumb_token: str = "",
) -> RawMessage:
    return RawMessage(
        id=message_id,
        date=date,
        caption=caption,
        filename=filename,
        mime_type=mime,
        size=size,
        width=width,
        height=height,
        duration=duration,
        has_video_attribute=has_video_attribute,
        has_thumbnail=has_thumbnail,
        thumb_token=thumb_token or f"doc-{message_id}",
        document_id=f"doc-{message_id}",
    )


class CatalogTests(unittest.TestCase):
    def test_supported_document_formats(self):
        self.assertEqual(classify_document("846.png", "image/png"), ("image", "png"))
        self.assertEqual(classify_document("IMG_2391.JPG", "application/binary"), ("image", "jpg"))
        self.assertEqual(classify_document("v520.mp4", "video/mp4"), ("video", "mp4"))
        self.assertEqual(classify_document("clip.mkv", "application/octet-stream"), ("video", "mkv"))
        self.assertIsNone(classify_document("sticker.webm", "video/webm"))
        self.assertIsNone(classify_document("sticker.webp", "image/webp"))
        self.assertIsNone(classify_document("m4xmudovv-Setup.exe", "application/octet-stream"))
        self.assertIsNone(classify_document("archive.zip", "application/zip"))

    def test_titles_and_tags(self):
        self.assertEqual(extract_tags("#cars #gtr #CARS"), ["cars", "gtr"])
        self.assertEqual(derive_title("#cars #gtr", "846.png"), "cars gtr")
        self.assertEqual(derive_title("", "v520.mp4"), "v520")
        self.assertEqual(derive_title("", "my_wallpaper.png"), "my wallpaper")

    def test_video_pair_keeps_full_original_and_preview_metadata(self):
        messages = [
            raw(2577, filename="v520.mp4", mime="video/mp4", size=13_302_023,
                caption="#invicible #hero #dark #men", has_thumbnail=True),
            raw(2576, filename="v520.mp4", mime="video/mp4", size=446_517,
                caption="#invicible #hero #dark #men", width=1280, height=720,
                duration=1.238, has_video_attribute=True, has_thumbnail=True),
            raw(2585, filename="846.png", mime="image/png", size=10_978_727,
                caption="#cars #gtr", width=3840, height=2160, has_thumbnail=True),
            raw(2206, filename="m4xmudovv-Setup.exe", mime="application/octet-stream",
                size=166_778_456, date="2026-10-01T10:00:00+00:00", has_thumbnail=False),
        ]
        entries = build_catalog(messages, channel="m4xmudovvv")
        self.assertEqual(len(entries), 2)
        video = next(item for item in entries if item.media_type == "video")
        self.assertEqual(video.id, "2577")
        self.assertEqual(video.file_size, 13_302_023)
        self.assertEqual(video.preview_message_id, 2576)
        self.assertEqual(video.width, 1280)
        self.assertEqual(video.height, 720)
        self.assertEqual(video.title, "invicible hero dark men")
        image = next(item for item in entries if item.media_type == "image")
        self.assertEqual(image.id, "2585")
        self.assertEqual(image.width, 3840)
        self.assertEqual(image.format, "png")
        public = video.to_public_dict()
        self.assertEqual(public["thumbnailUrl"], "/api/workshop/2577/thumbnail")
        self.assertEqual(public["downloadUrl"], "/api/workshop/2577/download")
        self.assertTrue(public["previewAvailable"])
        self.assertNotIn("thumb_token", public)

    def test_preview_thumbnail_used_when_original_has_none(self):
        messages = [
            raw(10, filename="v1.mp4", mime="video/mp4", size=5_000_000, has_thumbnail=False),
            raw(9, filename="v1.mp4", mime="video/mp4", size=100_000, has_thumbnail=True,
                has_video_attribute=True, date="2026-12-22T18:36:41+00:00"),
        ]
        entries = build_catalog(messages, channel="m4xmudovvv")
        self.assertEqual(len(entries), 1)
        self.assertEqual(entries[0].message_id, 10)
        self.assertEqual(entries[0].thumbnail_message_id, 9)

    def test_unpaired_videos_with_same_name_far_apart_stay_separate(self):
        messages = [
            raw(1, filename="v1.mp4", mime="video/mp4", size=1_000_000,
                date="2026-11-01T10:00:00+00:00"),
            raw(2, filename="v1.mp4", mime="video/mp4", size=2_000_000,
                date="2026-12-01T10:00:00+00:00"),
        ]
        entries = build_catalog(messages, channel="m4xmudovvv")
        self.assertEqual(len(entries), 2)

    def test_search_and_paging(self):
        messages = [
            raw(i, filename=f"{i}.png", mime="image/png", size=1000 + i,
                caption="#cars #gtr" if i % 2 == 0 else "#anime",
                date=f"2026-12-2{i}T10:00:00+00:00")
            for i in range(1, 8)
        ]
        entries = build_catalog(messages, channel="m4xmudovvv")
        first = page_entries(entries, page=0, page_size=3)
        self.assertEqual(first["total"], 7)
        self.assertEqual(len(first["items"]), 3)
        self.assertTrue(first["hasMore"])
        second = page_entries(entries, page=1, page_size=3)
        self.assertEqual(len(second["items"]), 3)
        third = page_entries(entries, page=2, page_size=3)
        self.assertEqual(len(third["items"]), 1)
        self.assertFalse(third["hasMore"])
        filtered = page_entries(entries, page=0, page_size=10, query="cars")
        self.assertEqual(filtered["total"], 3)
        self.assertTrue(all("cars" in item["caption"] for item in filtered["items"]))

    def test_placeholder_is_a_valid_image(self):
        data, content_type = generate_placeholder("Cars gtr", "PNG", "image")
        self.assertTrue(data)
        self.assertIn(content_type, {"image/jpeg", "image/png"})
        self.assertTrue(looks_like_image(data))


class StoreAndConfigTests(unittest.TestCase):
    def test_config_redacts_secrets_and_normalizes_channel(self):
        config = Config.from_env({
            "TELEGRAM_API_ID": "12345",
            "TELEGRAM_API_HASH": "secret-hash-value",
            "TELEGRAM_SESSION": "secret-session-value",
            "WORKSHOP_CHANNEL": "https://t.me/m4xmudovvv/",
            "WORKSHOP_PAGE_SIZE": "999",
        })
        self.assertTrue(config.configured)
        self.assertEqual(config.channel, "m4xmudovvv")
        self.assertEqual(config.page_size, 60)
        rendered = repr(config) + str(config.__dict__)
        # repr must not contain the secret values; __dict__ is expected to (it's the real config).
        self.assertNotIn("secret-hash-value", repr(config))
        self.assertNotIn("secret-session-value", repr(config))
        self.assertNotIn("secret-hash-value", str(config))
        self.assertEqual(normalize_channel("@channel"), "channel")

    def test_config_reports_missing_names_without_values(self):
        config = Config.from_env({})
        self.assertFalse(config.configured)
        self.assertEqual(config.missing_configuration(),
                         ["TELEGRAM_API_ID", "TELEGRAM_API_HASH", "TELEGRAM_SESSION"])

    def test_store_roundtrip_and_thumbnail_token_invalidation(self):
        with tempfile.TemporaryDirectory() as folder:
            store = CatalogStore(Path(folder))
            messages = [raw(50, filename="a.png", mime="image/png", size=10, thumb_token="t1")]
            entries = build_catalog(messages, channel="m4xmudovvv")
            from workshop_backend.catalog import make_state
            state = make_state(entries, channel="m4xmudovvv")
            store.save_raw(messages)
            store.save_catalog(state)
            loaded = store.load_catalog()
            self.assertIsNotNone(loaded)
            self.assertEqual(loaded.entries[0].id, "50")
            self.assertEqual(store.load_raw()[0].filename, "a.png")

            store.write_thumbnail("50", "t1", b"\xff\xd8\xffimage", "image/jpeg")
            self.assertEqual(store.read_thumbnail("50", "t1")[0], b"\xff\xd8\xffimage")
            self.assertIsNone(store.read_thumbnail("50", "different-token"))


class FakeSource:
    def __init__(self, payload: bytes = b"wallpaper-bytes"):
        self.deleted = False
        self.connected = False
        self.payload = payload

    async def connect(self):
        self.connected = True

    async def close(self):
        self.connected = False

    async def fetch_history(self, limit=0):
        return []

    async def fetch_latest(self, limit=50):
        return []

    async def download_thumbnail(self, message_id, thumb_token=""):
        return None

    async def prepare_download(self, message_id):
        if self.deleted:
            raise SourceMessageMissing("gone")
        return {"id": message_id}

    async def iter_media(self, message):
        yield self.payload


class ServiceAndApiTests(unittest.TestCase):
    def _service_with_catalog(self, folder: str, source=None):
        config = Config(channel="m4xmudovvv", cache_dir=Path(folder))
        store = CatalogStore(config.cache_dir)
        messages = [
            raw(2, filename="v1.mp4", mime="video/mp4", size=2_000_000,
                caption="#snow #ninja"),
            raw(1, filename="v1.mp4", mime="video/mp4", size=200_000,
                caption="#snow #ninja", has_video_attribute=True, width=1280, height=720,
                duration=1.2),
            raw(3, filename="pic.png", mime="image/png", size=500_000,
                caption="#cars", width=3840, height=2160),
        ]
        entries = build_catalog(messages, channel="m4xmudovvv")
        from workshop_backend.catalog import make_state
        store.save_raw(messages)
        store.save_catalog(make_state(entries, channel="m4xmudovvv"))
        service = WorkshopService(config, store=store, source=source)
        service.start_background = lambda: None
        async def noop():
            return None
        service.stop_background = noop
        return service

    def test_service_without_telegram_serves_cached_metadata_and_placeholder(self):
        with tempfile.TemporaryDirectory() as folder:
            service = self._service_with_catalog(folder)
            status = service.status_dict()
            self.assertFalse(status["configured"])
            self.assertIn("TELEGRAM_API_ID", status["lastError"])
            page = service.get_page(0, 1, None)
            self.assertEqual(page["total"], 2)
            self.assertEqual(len(page["items"]), 1)
            self.assertEqual(page["items"][0]["id"], "3")

            async def run():
                entry = service.find_entry("2")
                data, content_type = await service.get_thumbnail(entry)
                self.assertTrue(looks_like_image(data))
                self.assertTrue(content_type.startswith("image/"))
                # Second call is served from the thumbnail cache (same bytes).
                again, _ = await service.get_thumbnail(entry)
                self.assertEqual(data, again)
            asyncio.run(run())

    def test_download_streams_and_removes_deleted_post(self):
        with tempfile.TemporaryDirectory() as folder:
            source = FakeSource(b"wallpaper-bytes")
            service = self._service_with_catalog(folder, source=source)

            async def run():
                entry = service.find_entry("3")
                message = await service.prepare_download(entry)
                chunks = []
                async for chunk in service.iter_download(message):
                    chunks.append(chunk)
                self.assertEqual(b"".join(chunks), b"wallpaper-bytes")

                source.deleted = True
                with self.assertRaises(SourceMessageMissing):
                    await service.prepare_download(entry)
                self.assertIsNone(service.find_entry("3"))
                self.assertEqual(service.get_page(0, 10, None)["total"], 1)
            asyncio.run(run())

    @unittest.skipIf(TestClient is None, "aiohttp is not installed")
    def test_http_endpoints(self):
        from workshop_backend.server import create_app

        with tempfile.TemporaryDirectory() as folder:
            # Match the fake payload length to the selected catalog entry (pic.png, 500000 bytes).
            source = FakeSource(b"x" * 500_000)
            service = self._service_with_catalog(folder, source=source)
            app = create_app(Config(channel="m4xmudovvv", cache_dir=Path(folder)), service)

            async def run():
                async with TestClient(TestServer(app)) as client:
                    response = await client.get("/api/workshop?page=0&pageSize=10")
                    self.assertEqual(response.status, 200)
                    payload = await response.json()
                    self.assertEqual(payload["total"], 2)
                    self.assertEqual(len(payload["items"]), 2)

                    item_id = payload["items"][0]["id"]
                    detail = await client.get(f"/api/workshop/{item_id}")
                    self.assertEqual(detail.status, 200)
                    self.assertEqual((await detail.json())["id"], item_id)

                    thumb = await client.get(f"/api/workshop/{item_id}/thumbnail")
                    self.assertEqual(thumb.status, 200)
                    self.assertTrue(looks_like_image(await thumb.read()))

                    download = await client.get(f"/api/workshop/{item_id}/download")
                    self.assertEqual(download.status, 200)
                    self.assertEqual(len(await download.read()), 500_000)

                    missing = await client.get("/api/workshop/999/download")
                    self.assertEqual(missing.status, 404)

                    bad = await client.get("/api/workshop?page=abc")
                    self.assertEqual(bad.status, 400)
            asyncio.run(run())


if __name__ == "__main__":
    unittest.main()
