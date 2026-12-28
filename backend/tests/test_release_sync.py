"""Unit tests for workshop_backend.release_sync (no network or Telegram secrets required).

Run:
    python -m unittest backend/tests/test_release_sync.py -v
"""

from __future__ import annotations

import hashlib
import sys
import tempfile
import unittest
from pathlib import Path

BACKEND = Path(__file__).resolve().parents[1]
if str(BACKEND) not in sys.path:
    sys.path.insert(0, str(BACKEND))

from workshop_backend.catalog import RawMessage, build_catalog  # noqa: E402
from workshop_backend.release_sync import (  # noqa: E402
    BotSyncConfig,
    asset_name_from_url,
    build_catalog_document,
    build_catalog_item,
    candidate_timestamps,
    choose_release_tag,
    compute_sha256,
    describe_message_for_report,
    entry_from_raw,
    evaluate_file_message,
    format_report_line,
    is_usable_frame,
    media_changed,
    metadata_changed,
    release_asset_url,
    safe_asset_filename,
    safe_thumb_filename,
)


class ReleaseSyncTests(unittest.TestCase):
    def test_config_redacts_secrets(self):
        cfg = BotSyncConfig.from_env({
            "TG_API_ID": "99999",
            "TG_API_HASH": "super-secret-hash",
            "TG_BOT_TOKEN": "123456:SECRET_TOKEN_VALUE",
            "WORKSHOP_CHANNEL": "https://t.me/m4xmudovvv",
        })
        self.assertTrue(cfg.configured)
        self.assertEqual(cfg.channel, "m4xmudovvv")
        self.assertNotIn("super-secret-hash", repr(cfg))
        self.assertNotIn("SECRET_TOKEN_VALUE", repr(cfg))
        redacted = cfg.redact("err: 123456:SECRET_TOKEN_VALUE super-secret-hash")
        self.assertNotIn("SECRET_TOKEN_VALUE", redacted)
        self.assertNotIn("super-secret-hash", redacted)

    def test_missing_secrets_names_only(self):
        cfg = BotSyncConfig.from_env({})
        self.assertFalse(cfg.configured)
        self.assertEqual(cfg.missing_secrets(), ["TG_API_ID", "TG_API_HASH", "TG_BOT_TOKEN"])

    def test_asset_naming_and_urls(self):
        name = safe_asset_filename("2585", "My Cool Video!.mp4", "mp4")
        self.assertEqual(name, "wp-2585-My_Cool_Video.mp4")
        rev_name = safe_asset_filename("2585", "My Cool Video!.mp4", "mp4", revision=2)
        self.assertEqual(rev_name, "wp-2585-r2-My_Cool_Video.mp4")
        self.assertEqual(safe_thumb_filename("2585"), "wp-2585.webp")
        self.assertEqual(safe_thumb_filename("2585", revision=3), "wp-2585-r3.webp")
        url = release_asset_url("owner/repo", "wallpapers-pack-1", name)
        self.assertEqual(
            url,
            "https://github.com/owner/repo/releases/download/wallpapers-pack-1/wp-2585-My_Cool_Video.mp4",
        )

    def test_release_rollover_before_limit(self):
        tag, create = choose_release_tag({}, prefix="wallpapers-pack-", needed_assets=2, max_assets=900)
        self.assertEqual((tag, create), ("wallpapers-pack-1", True))

        tag, create = choose_release_tag(
            {"wallpapers-pack-1": 898}, prefix="wallpapers-pack-", needed_assets=2, max_assets=900
        )
        self.assertEqual((tag, create), ("wallpapers-pack-1", False))

        tag, create = choose_release_tag(
            {"wallpapers-pack-1": 899}, prefix="wallpapers-pack-", needed_assets=2, max_assets=900
        )
        self.assertEqual((tag, create), ("wallpapers-pack-2", True))

    def test_sha256_and_frame_helpers(self):
        with tempfile.TemporaryDirectory() as tmp:
            sample = Path(tmp) / "data.bin"
            sample.write_bytes(b"m4xmudovv")
            self.assertEqual(
                compute_sha256(sample),
                hashlib.sha256(b"m4xmudovv").hexdigest(),
            )
        self.assertEqual(candidate_timestamps(None), [0.0])
        self.assertTrue(all(0.0 <= t <= 10.0 for t in candidate_timestamps(10.0)))
        self.assertFalse(is_usable_frame(5.0, 2.0))
        self.assertFalse(is_usable_frame(120.0, 1.0))
        self.assertTrue(is_usable_frame(80.0, 35.0))

    def test_edit_and_media_change_detection(self):
        raw = RawMessage(
            id=10,
            date="2026-12-20T10:00:00+00:00",
            caption="#cars #neon",
            filename="car.mp4",
            mime_type="video/mp4",
            size=1000,
            document_id="doc-10",
        )
        entry = build_catalog([raw], channel="m4xmudovvv")[0]
        existing = {
            "id": "10",
            "document_id": "doc-10",
            "source_size": 1000,
            "caption": "#cars #neon",
            "edit_date": "",
            "file_url": "https://example.com/file.mp4",
            "thumbnail_url": "https://example.com/thumb.webp",
        }
        self.assertFalse(media_changed(existing, entry, raw))
        self.assertFalse(metadata_changed(existing, "#cars #neon", ""))
        self.assertTrue(metadata_changed(existing, "#cars #dark", "2026-12-21T10:00:00+00:00"))

        replaced = RawMessage(
            id=10,
            date="2026-12-20T10:00:00+00:00",
            caption="#cars #neon",
            filename="car.mp4",
            mime_type="video/mp4",
            size=2000,
            document_id="doc-11",
        )
        replaced_entry = build_catalog([replaced], channel="m4xmudovvv")[0]
        self.assertTrue(media_changed(existing, replaced_entry, replaced))

    def test_catalog_schema_fields(self):
        item_state = {
            "id": "42",
            "title": "Cyber City",
            "type": "video",
            "tags": ["cyber", "city"],
            "thumbnail_url": "https://example.com/wp-42.webp",
            "file_url": "https://example.com/wp-42.mp4",
            "size": 1234567,
            "width": 3840,
            "height": 2160,
            "duration": 12.345,
            "sha256": "abc123",
            "date": "2026-12-25T12:00:00+00:00",
            "format": "mp4",
            "filename": "cyber.mp4",
            "caption": "Cyber City #cyber #city",
            "release_tag": "wallpapers-pack-1",
        }
        doc = build_catalog_document({"42": item_state}, channel="m4xmudovvv")
        self.assertEqual(doc["count"], 1)
        self.assertEqual(doc["channel"], "m4xmudovvv")
        item = doc["items"][0]
        for key in (
            "id",
            "title",
            "type",
            "tags",
            "thumbnail",
            "file",
            "size",
            "resolution",
            "duration",
            "sha256",
            "date",
        ):
            self.assertIn(key, item)
        self.assertEqual(item["resolution"], "3840x2160")
        self.assertEqual(item["duration"], 12.35)
        self.assertEqual(build_catalog_item(item_state, "m4xmudovvv")["tags"], ["cyber", "city"])

    def test_report_mode_config_and_formatting(self):
        cfg = BotSyncConfig.from_env({"TG_REPORT_ONLY": "true", "TG_START_ID": "2500", "TG_END_ID": "2510"})
        self.assertTrue(cfg.report_only)
        self.assertEqual(cfg.start_id, 2500)
        self.assertEqual(cfg.end_id, 2510)

        class DocumentAttributeFilename:
            def __init__(self, file_name):
                self.file_name = file_name

        class DocumentAttributeVideo:
            def __init__(self, supports_streaming):
                self.supports_streaming = supports_streaming

        class FakeDoc:
            def __init__(self):
                self.mime_type = "video/mp4"
                self.size = 13_302_023
                self.attributes = [
                    DocumentAttributeVideo(supports_streaming=True),
                    DocumentAttributeFilename("clip.mp4"),
                ]
                self.thumbs = [object()]

        class FakeMsg:
            def __init__(self):
                self.id = 2577
                self.media = object()
                self.document = FakeDoc()

        info = describe_message_for_report(FakeMsg())
        self.assertEqual(info["id"], 2577)
        self.assertEqual(info["media_kind"], "document")
        self.assertEqual(info["filename"], "clip.mp4")
        self.assertEqual(info["mime_type"], "video/mp4")
        self.assertEqual(info["size"], 13_302_023)
        self.assertEqual(info["attributes"], ["DocumentAttributeVideo", "DocumentAttributeFilename"])
        self.assertTrue(info["supports_streaming"])
        self.assertTrue(info["has_thumb"])
        line = format_report_line(info)
        self.assertIn("id=2577", line)
        self.assertIn("supports_streaming=True", line)
        self.assertIn("has_thumb=True", line)
        self.assertIn("attrs=[DocumentAttributeVideo,DocumentAttributeFilename]", line)

        class FakePhotoSize:
            size = 54321

        class FakePhoto:
            sizes = [FakePhotoSize()]

        class FakePhotoMsg:
            id = 2580
            media = object()
            document = None
            photo = FakePhoto()

        photo_info = describe_message_for_report(FakePhotoMsg())
        self.assertEqual(photo_info["media_kind"], "photo")
        self.assertEqual(photo_info["size"], 54321)
        self.assertIsNone(photo_info["supports_streaming"])
        self.assertTrue(photo_info["has_thumb"])
        self.assertIn("decision=SKIP(compressed_photo)", format_report_line(photo_info, "SKIP(compressed_photo)"))

    def test_strict_file_only_filter_rules(self):
        class DocumentAttributeFilename:
            def __init__(self, file_name):
                self.file_name = file_name

        class DocumentAttributeVideo:
            def __init__(self, supports_streaming=True):
                self.supports_streaming = supports_streaming

        class DocumentAttributeAnimated:
            pass

        class DocumentAttributeSticker:
            pass

        def make_doc_msg(msg_id, filename, mime_type, attrs, size=1000):
            class FakeDoc:
                pass
            class FakeMsg:
                pass
            doc = FakeDoc()
            doc.id = msg_id
            doc.mime_type = mime_type
            doc.size = size
            doc.attributes = attrs
            doc.thumbs = []
            msg = FakeMsg()
            msg.id = msg_id
            msg.media = object()
            msg.document = doc
            msg.date = None
            msg.message = ""
            return msg

        # 2577: video sent as File (only DocumentAttributeFilename) -> IMPORT
        raw_v, mtype, fmt, reason = evaluate_file_message(
            make_doc_msg(2577, "v520.mp4", "video/mp4", [DocumentAttributeFilename("v520.mp4")], size=13_000_000)
        )
        self.assertEqual(reason, "")
        self.assertIsNotNone(raw_v)
        self.assertEqual((mtype, fmt), ("video", "mp4"))

        # Image sent as File -> IMPORT
        raw_i, mtype, fmt, reason = evaluate_file_message(
            make_doc_msg(2585, "wall.png", "image/png", [DocumentAttributeFilename("wall.png")])
        )
        self.assertEqual(reason, "")
        self.assertEqual((mtype, fmt), ("image", "png"))

        # 2576: normal video with DocumentAttributeVideo -> SKIP
        raw_nv, _, _, reason = evaluate_file_message(
            make_doc_msg(2576, "v520.mp4", "video/mp4", [DocumentAttributeVideo(True), DocumentAttributeFilename("v520.mp4")])
        )
        self.assertIsNone(raw_nv)
        self.assertEqual(reason, "excluded_attr:DocumentAttributeVideo")

        # Animated document / GIF -> SKIP
        raw_a, _, _, reason = evaluate_file_message(
            make_doc_msg(101, "loop.mp4", "video/mp4", [DocumentAttributeAnimated(), DocumentAttributeFilename("loop.mp4")])
        )
        self.assertIsNone(raw_a)
        self.assertEqual(reason, "excluded_attr:DocumentAttributeAnimated")

        raw_gif, _, _, reason = evaluate_file_message(
            make_doc_msg(102, "anim.gif", "image/gif", [DocumentAttributeFilename("anim.gif")])
        )
        self.assertIsNone(raw_gif)
        self.assertEqual(reason, "gif_excluded")

        # Sticker -> SKIP
        raw_s, _, _, reason = evaluate_file_message(
            make_doc_msg(103, "sticker.webm", "video/webm", [DocumentAttributeSticker(), DocumentAttributeFilename("sticker.webm")])
        )
        self.assertIsNone(raw_s)
        self.assertEqual(reason, "excluded_attr:DocumentAttributeSticker")

        # Compressed photo -> SKIP
        class FakePhotoMsg:
            id = 2580
            media = object()
            document = None
            photo = object()

        raw_p, _, _, reason = evaluate_file_message(FakePhotoMsg())
        self.assertIsNone(raw_p)
        self.assertEqual(reason, "compressed_photo")

        # Unsupported file -> SKIP
        raw_u, _, _, reason = evaluate_file_message(
            make_doc_msg(104, "setup.exe", "application/octet-stream", [DocumentAttributeFilename("setup.exe")])
        )
        self.assertIsNone(raw_u)
        self.assertEqual(reason, "unsupported_format")

        # Standalone entry (no preview+original pairing)
        entry = entry_from_raw(raw_v, "video", "mp4", "m4xmudovvv")
        self.assertIsNone(entry.preview_message_id)
        self.assertEqual(entry.id, "2577")

        # Asset name extraction for cleanup deletion
        self.assertEqual(
            asset_name_from_url(
                "https://github.com/maxmudovsanjar/m4xmudovv-wallpapers/releases/download/wallpapers-pack-1/wp-2576-clip.mp4"
            ),
            "wp-2576-clip.mp4",
        )
        self.assertEqual(asset_name_from_url(""), "")


if __name__ == "__main__":
    unittest.main()
