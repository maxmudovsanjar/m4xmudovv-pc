#!/usr/bin/env python3
"""Static contracts for the Windows multi-monitor implementation."""
from pathlib import Path
import json
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
CORE = ROOT / "src/m4xmudovv.Core"
SRC = ROOT / "src/m4xmudovv"
failures = []

def check(condition, message):
    if not condition:
        failures.append(message)

def read(path):
    return path.read_text(encoding="utf-8")

def main():
    settings = read(CORE / "Services/AppSettings.cs")
    api = read(SRC / "Services/DesktopWallpaperApi.cs")
    host = read(SRC / "Services/DesktopWallpaperHost.cs")
    window = read(SRC / "MainWindow.xaml.cs")
    xaml = read(SRC / "MainWindow.xaml")
    catalog = json.loads(read(SRC / "Localization/strings.json"))

    for mode in ("Span", "Individual", "Duplicate"):
        check(mode in settings, f"missing persisted monitor mode: {mode}")
        check(f'Tag=\"{mode}\"' in xaml, f"missing UI mode tag: {mode}")
    check("MonitorWallpaperPaths" in settings, "per-monitor assignments are not persisted")
    check("MonitorWallpaperPaths" in window, "MainWindow does not read/write assignments")
    check("EnumDisplayMonitors" in api and "GetMonitorInfo" in api, "Win32 monitor discovery is missing")
    check("SM_XVIRTUALSCREEN" in api and "SM_YVIRTUALSCREEN" in api, "virtual desktop coordinate fallback is missing")
    check("IsPrimary" in api, "primary monitor marker is missing")
    check("SetImages" in api and "ApplyIndividualImagesAsync" in host, "individual static apply path is missing")
    check("_applyGate" in host, "individual apply is not serialized with normal apply")
    check("SystemEvents.DisplaySettingsChanged" in window, "display changes do not refresh monitor state")
    check("MonitorRowsPanel" in xaml and "MonitorModeCombo" in xaml, "monitor management UI is missing")
    check('LocalizationService.F("monitor.wallpaper"' in window, "monitor assignment label must format the wallpaper title")
    check('Text = LocalizationService.T("monitor.wallpaper")' not in window, "monitor assignment label still renders a literal {0}")
    check("selectedItem is null" in window and "MonitorWallpaperPaths.Remove" in window, "stale assignments are not cleared after library/display changes")
    for language in ("en", "uz", "ru"):
        for key in ("settings.monitors", "settings.monitorMode.title", "monitor.span", "monitor.individual", "monitor.duplicate", "monitor.primary", "monitor.wallpaper"):
            check(key in catalog[language], f"{language} missing localization key {key}")
    try:
        ET.parse(SRC / "MainWindow.xaml")
    except ET.ParseError as error:
        check(False, f"MainWindow.xaml is invalid XML: {error}")

    if failures:
        print("multi-monitor tests FAILED")
        for failure in failures:
            print(" -", failure)
        raise SystemExit(1)
    print("multi-monitor contract tests passed")

if __name__ == "__main__":
    main()
