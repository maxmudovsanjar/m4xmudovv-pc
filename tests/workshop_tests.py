#!/usr/bin/env python3
"""Checks for the Workshop / Telegram catalog feature.

Covers the category order and migration, the app/backend security boundary (no Telegram secrets
inside the desktop app), the UI wiring on both shells, and the pure backend catalog rules.

Run: python3 tests/workshop_tests.py
"""

from __future__ import annotations

import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
CORE = ROOT / "src" / "m4xmudovv.Core"
WPF = ROOT / "src" / "m4xmudovv"
LINUX = ROOT / "src" / "m4xmudovv.Linux"
BACKEND = ROOT / "backend"

failures: list[str] = []


def check(condition: bool, message: str) -> None:
    if not condition:
        failures.append(message)


def read(path: Path) -> str:
    return path.read_text(encoding="utf-8")


def test_category_order_and_migration() -> None:
    settings = read(CORE / "Services" / "AppSettings.cs")
    check("public enum LibraryCategory { Videos, Images, Workshop }" in settings,
          "LibraryCategory must be exactly Videos, Images, Workshop in that order")
    check("LibraryCategory.All" not in settings,
          "the legacy All category must not remain in AppSettings")
    check("public LibraryCategory LastCategory { get; set; } = LibraryCategory.Videos;" in settings,
          "default category must be Videos (the first section)")
    check("WorkshopApiUrl" in settings and "NormalizeBaseUrl" in settings,
          "AppSettings must expose the server-side Workshop URL (no secrets)")

    store = read(CORE / "Services" / "SettingsStore.cs")
    check("LibraryCategoryJsonConverter" in store and "legacy \"All\"" in store,
          "SettingsStore must migrate legacy All category values safely")
    check("new LibraryCategoryJsonConverter()" in store,
          "LibraryCategoryJsonConverter must be registered before JsonStringEnumConverter")

    wpf_xaml = read(WPF / "MainWindow.xaml")
    order = [
        wpf_xaml.find("CategoryVideosButton"),
        wpf_xaml.find("CategoryImagesButton"),
        wpf_xaml.find("CategoryWorkshopButton"),
    ]
    check(all(index >= 0 for index in order) and order == sorted(order),
          "Windows library chips must be Video, Image, Workshop in that order")
    check("CategoryAllButton" not in wpf_xaml and "L.library.all" not in wpf_xaml,
          "the All chip must be gone from the Windows library")
    check('Content="{DynamicResource L.library.videos}"' in wpf_xaml
          and 'Content="{DynamicResource L.library.images}"' in wpf_xaml
          and 'Content="{DynamicResource L.library.workshop}"' in wpf_xaml,
          "Windows category chips must use the Videos / Images / Workshop labels")

    linux_xaml = read(LINUX / "Views" / "MainWindow.axaml")
    linux_order = [
        linux_xaml.find("IsVideosCategory"),
        linux_xaml.find("IsImagesCategory"),
        linux_xaml.find("IsWorkshopCategory"),
    ]
    check(all(index >= 0 for index in linux_order) and linux_order == sorted(linux_order),
          "Linux library chips must be Video, Image, Workshop in that order")
    check("IsAllCategory" not in linux_xaml and "ShowAllCategoryCommand" not in linux_xaml,
          "the All chip must be gone from the Linux library")

    main = read(WPF / "MainWindow.xaml.cs")
    check("LibraryCategory.Videos" in main and "LibraryCategory.All" not in main,
          "WPF default category must be Videos and never All")
    check("LibraryCategory.Videos" in read(LINUX / "ViewModels" / "MainViewModel.Navigation.cs")
          and "LibraryCategory.All" not in read(LINUX / "ViewModels" / "MainViewModel.Navigation.cs"),
          "Linux default category must be Videos and never All")


def test_existing_local_wallpapers_are_classified() -> None:
    importer = read(CORE / "Services" / "WallpaperImportService.cs")
    check("DetectType" in importer, "WallpaperImportService must detect types for existing files")
    wpf_main = read(WPF / "MainWindow.xaml.cs")
    check("WallpaperImportService.DetectType" in wpf_main,
          "WPF load must reclassify existing library entries into Video/Image")
    linux_main = read(LINUX / "ViewModels" / "MainViewModel.cs")
    check("WallpaperImportService.DetectType" in linux_main,
          "Linux load must reclassify existing library entries into Video/Image")


def test_workshop_ui_and_core_service_exist() -> None:
    for path in (
        CORE / "Models" / "WorkshopItem.cs",
        CORE / "Services" / "WorkshopService.cs",
        WPF / "MainWindow.Workshop.cs",
    ):
        check(path.is_file(), f"missing {path.relative_to(ROOT)}")

    wpf_xaml = read(WPF / "MainWindow.xaml")
    for needle in (
        "WorkshopCardTemplate",
        "WorkshopItems",
        "WorkshopDetailsPanel",
        "WorkshopDownloadButton",
        "WorkshopLoadMoreButton",
        "WorkshopRefreshButton",
        "WorkshopMessagePanel",
    ):
        check(needle in wpf_xaml, f"Windows Workshop UI is missing {needle}")

    workshop_cs = read(WPF / "MainWindow.Workshop.cs")
    for needle in (
        "GetPageAsync",
        "EnsureThumbnailAsync",
        "DownloadAsync",
        "EnsureThumbnailAsync(local",
        "SelectWallpaper(local)",
        "LibraryCategory.Workshop",
        "AutoRefreshWorkshopAsync",
    ):
        check(needle in workshop_cs, f"Windows Workshop code is missing {needle}")

    core_service = read(CORE / "Services" / "WorkshopService.cs")
    for needle in ("GetPageAsync", "EnsureThumbnailAsync", "DownloadAsync", "catalog-cache.json"):
        check(needle in core_service, f"core WorkshopService is missing {needle}")
    check("apiHash" not in core_service and "api_hash" not in core_service
          and "TELEGRAM_SESSION" not in core_service,
          "core WorkshopService must not contain Telegram credentials")

    linux_xaml = read(LINUX / "Views" / "MainWindow.axaml")
    for needle in ("WorkshopCardTemplate", "WorkshopItems", "IsWorkshopView",
                   "IsWorkshopDetailsVisible", "DownloadSelectedWorkshopCommand"):
        check(needle in linux_xaml, f"Linux Workshop UI is missing {needle}")
    check((LINUX / "ViewModels" / "MainViewModel.Workshop.cs").is_file(),
          "Linux Workshop view-model is missing")


def test_no_telegram_secrets_in_desktop_app() -> None:
    secret_patterns = (
        r"TELEGRAM_API_HASH",
        r"TELEGRAM_API_ID",
        r"TELEGRAM_SESSION",
        r"api_hash\s*=",
        r"bot[_-]?token\s*=",
        r"[0-9]{8,10}:[A-Za-z0-9_-]{30,}",  # Telegram bot token shape
    )
    for project in (WPF, CORE, LINUX):
        for path in project.rglob("*"):
            if not path.is_file() or path.suffix not in {".cs", ".xaml", ".axaml", ".json", ".csproj", ".config"}:
                continue
            if "obj" in path.parts or "bin" in path.parts:
                continue
            text = read(path)
            for pattern in secret_patterns:
                check(re.search(pattern, text) is None,
                      f"{path.relative_to(ROOT)} contains forbidden secret pattern {pattern!r}")
    check("M4XMUDOVV_WORKSHOP_URL" in read(CORE / "Services" / "WorkshopService.cs"),
          "app-side server URL override should be the only environment hook")


def test_backend_security_and_endpoints() -> None:
    for relative in (
        "requirements.txt",
        ".env.example",
        "README.md",
        "create_session.py",
        "workshop_backend/__init__.py",
        "workshop_backend/config.py",
        "workshop_backend/catalog.py",
        "workshop_backend/store.py",
        "workshop_backend/thumbnails.py",
        "workshop_backend/telegram_source.py",
        "workshop_backend/service.py",
        "workshop_backend/server.py",
        "workshop_backend/__main__.py",
    ):
        check((BACKEND / relative).is_file(), f"missing backend/{relative}")

    config = read(BACKEND / "workshop_backend" / "config.py")
    for env_name in ("TELEGRAM_API_ID", "TELEGRAM_API_HASH", "TELEGRAM_SESSION"):
        check(env_name in config, f"backend config is missing {env_name}")
    check("repr=False" in config, "backend config must hide secrets from repr/logs")

    example = read(BACKEND / ".env.example")
    check("replace_with" in example,
          ".env.example must only contain placeholders, never real credentials")
    check(not re.search(r"[0-9]{8,10}:[A-Za-z0-9_-]{30,}", example),
          ".env.example looks like it contains a real bot token")

    server = read(BACKEND / "workshop_backend" / "server.py")
    for route in (
        '"/health"',
        '"/api/workshop"',
        '"/api/workshop/status"',
        '"/api/workshop/refresh"',
        '"/api/workshop/{id}/thumbnail"',
        '"/api/workshop/{id}/download"',
    ):
        check(route in server, f"backend server is missing route {route}")

    source = read(BACKEND / "workshop_backend" / "telegram_source.py")
    for needle in ("StringSession", "iter_messages", "PhotoSize", "thumb=thumb", "iter_download"):
        check(needle in source, f"Telegram source is missing {needle}")
    check("download_media(message, file=bytes, thumb=thumb)" in source,
          "thumbnail fetching must use Telegram's small thumbnail, not the original file")


def test_backend_pure_catalog_rules() -> None:
    sys.path.insert(0, str(BACKEND))
    try:
        from workshop_backend.catalog import RawMessage, build_catalog, classify_document, page_entries
    except Exception as error:
        check(False, f"backend catalog module could not be imported: {error}")
        return

    check(classify_document("846.png", "image/png") == ("image", "png"),
          "PNG documents must be recognized as images")
    check(classify_document("IMG_2391.JPG", "application/binary") == ("image", "jpg"),
          "generic-MIME documents with a JPG extension must be recognized")
    check(classify_document("v520.mp4", "video/mp4") == ("video", "mp4"),
          "MP4 documents must be recognized as videos")
    check(classify_document("sticker.webm", "video/webm") is None,
          "Telegram stickers must not enter the wallpaper catalog")
    check(classify_document("m4xmudovv-Setup.exe", "application/octet-stream") is None,
          "installers must not enter the wallpaper catalog")

    messages = [
        RawMessage(id=2577, date="2026-12-22T18:36:42+00:00", caption="#cars #gtr",
                   filename="v520.mp4", mime_type="video/mp4", size=13_302_023,
                   has_thumbnail=True, thumb_token="a"),
        RawMessage(id=2576, date="2026-12-22T18:36:42+00:00", caption="#cars #gtr",
                   filename="v520.mp4", mime_type="video/mp4", size=446_517,
                   width=1280, height=720, duration=1.2, has_video_attribute=True,
                   has_thumbnail=True, thumb_token="b"),
        RawMessage(id=2585, date="2026-12-22T18:36:43+00:00", caption="#cars #gtr",
                   filename="846.png", mime_type="image/png", size=10_978_727,
                   width=3840, height=2160, has_thumbnail=True, thumb_token="c"),
    ]
    entries = build_catalog(messages, channel="m4xmudovvv")
    check(len(entries) == 2, "preview + original video pair must collapse into one catalog item")
    video = next((entry for entry in entries if entry.media_type == "video"), None)
    check(video is not None and video.id == "2577" and video.file_size == 13_302_023,
          "the full-quality original must be the downloadable item")
    check(video is not None and video.preview_message_id == 2576,
          "the paired preview clip must be recorded separately")
    paged = page_entries(entries, 0, 1)
    check(paged["total"] == 2 and len(paged["items"]) == 1 and paged["hasMore"],
          "pagination must be lazy and report hasMore")


def test_windows_xaml_still_parses() -> None:
    for path in (WPF / "MainWindow.xaml", LINUX / "Views" / "MainWindow.axaml", LINUX / "App.axaml"):
        try:
            ET.parse(path)
        except ET.ParseError as error:
            check(False, f"{path.relative_to(ROOT)} is not valid XML: {error}")


if __name__ == "__main__":
    test_category_order_and_migration()
    test_existing_local_wallpapers_are_classified()
    test_workshop_ui_and_core_service_exist()
    test_no_telegram_secrets_in_desktop_app()
    test_backend_security_and_endpoints()
    test_backend_pure_catalog_rules()
    test_windows_xaml_still_parses()
    if failures:
        print("workshop tests FAILED")
        for failure in failures:
            print(" -", failure)
        sys.exit(1)
    print("workshop catalog / backend tests passed")
