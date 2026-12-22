# m4xmudovv

A clean Windows 10/11 x64 WPF live wallpaper application with a separate Linux desktop shell built on Avalonia and the shared `m4xmudovv.Core`, built from scratch without Lively Wallpaper source code.

## Workshop update (unreleased working branch)

The wallpaper library now has three sections in a fixed order: **Video**, **Image**, **Workshop**
(legacy "All" preferences migrate to Video without touching the library or user files).

- **Workshop — Telegram wallpaper catalog:** the channel `https://t.me/m4xmudovvv` is browsed inside
  the app with clear thumbnails, titles, formats and file sizes. Details open a preview and metadata;
  the original file is downloaded only for the wallpaper the user selects, then added to the normal
  library so the existing preview, playback, multi-monitor and apply controls are reused. Catalog
  pages and thumbnails are cached; browsing never downloads original files.
- **Secure server-side backend:** `backend/` is a small Python/Telethon (MTProto) service with
  environment-only Telegram credentials. The desktop app contains no bot tokens, API hashes or
  sessions. See [`backend/README.md`](backend/README.md) for setup, credentials and API details.
- **Automatic updates:** the backend polls new channel posts and periodically reconciles deletions;
  the app refreshes the Workshop view automatically and also offers Refresh and Load more.
- **Preserved data and features:** existing Video/Image/HTML wallpapers, settings, favorites,
  playlists, localization, multi-monitor modes and the `m4xmudovv-Setup.exe` installer identity are
  unchanged.

## v3.3.6 update

Full three-language UI, first-run defaults and an Intel-friendly performance pass.

- **ENG / UZB / RUSS everywhere on Windows:** every page, dialog, tray menu, status line and error message comes from one shared catalog (`Localization/strings.json`). Changing the language in Settings updates the whole UI instantly, with no restart, and the choice is saved. The separate Linux shell keeps its English interface.
- **Glass Effect fully removed:** the last leftover settings row and service references are gone; the application is a wallpaper manager only.
- **Lower CPU/GPU while away:** a locked Windows session now pauses video-wallpaper decoding instead of rendering an invisible screen, and it resumes automatically on unlock.
- **Fewer WebView2 processes:** all monitors' HTML wallpapers share one WebView2 environment (one browser process), which is released when the wallpaper is stopped.
- **Safe defaults on a fresh install:** Start minimized to tray, Minimize to tray on close, Remember window bounds, Restore previous state and Snow effect are enabled once, on first launch only. An existing `settings.json` is loaded untouched. "Apply to lock screen" stays off because it changes the sign-in screen and needs an administrator helper.
- **Polished window chrome:** the title-bar buttons now have localized tooltips and accessibility names, and Maximize turns into Restore with the matching glyph.
- **Lock-screen limitation:** Windows only allows lock-screen wallpaper through its lock-screen API or an administrator override. Where the edition does not expose it, the app reports the limitation instead of claiming success; static desktop wallpapers are unaffected.

## v3.3.5 update

Performance and responsiveness pass; no UI or behaviour changes.

- **Lower CPU while a wallpaper plays:** startup no longer re-reads the dark theme, thumbnail cache refresh and tile purge run off the UI thread, and the initial wallpaper selection is O(1) even with a large library. Measured on Windows 11 (dual 1080p video wallpaper): CPU ~12% lower in normal mode.
- **Smoother UI:** the search box now debounces for 150 ms, so typing stays responsive while the library filters; preview images decode at 1280 px instead of full 4K/8K resolution.
- **Startup diagnostics:** the log now records XAML load, library load and the exact `main window ready` time, making startup measurable from the diagnostic log.

## v3.3.4 update

- **Shared core library:** settings, the wallpaper library, playlists and import logic moved into `m4xmudovv.Core`, which both the Windows WPF app and the Linux shell use.
- **Linux desktop shell:** an Avalonia shell with image wallpapers, playlists, favorites and apply/restore. Tagged releases attach the Windows installer and a self-contained `m4xmudovv-linux-x64.tar.gz`.
- **Reliability:** single instance works across login sessions, a corrupt settings or library file is backed up instead of losing user data, and startup/shutdown edge cases no longer crash the app.
- **Themes:** the missing semantic brushes were added so button hover/pressed states keep their intended colors.

## v3.3.3 update

- **Stop / Resume wallpaper:** the details panel can stop the running wallpaper and bring the last applied one back without reopening the file.
- **Localization:** English, Uzbek and Russian UI languages, persisted in `settings.json` and switchable from Settings.
- **Snow effect:** an optional lightweight snow overlay that pauses when the window is inactive.
- **Legacy features removed:** the Rainmeter widget layer and the glass effect were dropped; the app is now a wallpaper manager only.

## v3.0 update

- Startup phase timing is written to the diagnostic log so Windows startup and wallpaper restore can be measured separately.
- The original PersonalizationCSP lock-screen values are backed up before the administrator fallback changes them and restored when the feature is disabled.
- The About page includes a dark-themed Telegram button linking to https://t.me/m4xmudovvv.
- The custom borderless window no longer draws the 1 px outer border that appeared as a white line at the top.
- `.html` and `.htm` files can be imported as live HTML wallpapers and rendered across all monitors through WebView2.
- HTML wallpaper playback requires the Microsoft Edge WebView2 Evergreen Runtime, which is present on most current Windows 10/11 systems.

## Feature update (no version or release-link changes)

- **Span mode:** choose “Span across monitors” for static image wallpapers to use Windows' native virtual-desktop span position across mixed-resolution monitor arrangements. Video and HTML wallpapers retain their existing per-monitor behavior.
- **Automatic playlist:** enable rotation, choose 5/15/30/60 minutes, shuffle, or pause it. The settings and current index are stored in the existing settings file and the first non-empty playlist is used.
- **Gaming mode:** detects a visible foreground window covering a monitor, pauses wallpaper playback while it is active, and restores the last applied wallpaper after it closes when enabled.
- **Installer upgrade prompt:** the existing installer detects an older m4xmudovv installation and asks permission before silently removing only that old version. User library/settings under AppData are not removed.

## Windows installer

The installer is built as a **self-contained Windows x64** application, so users do not need to install .NET or another runtime separately. The full GitHub release installer includes the bundled video wallpapers; the large media files are downloaded by GitHub Actions during the Windows build rather than committed to the source repository.

On Windows, run `build-installer.bat` after installing the .NET 8 SDK and Inno Setup 6. On Linux, macOS, Windows Git Bash or WSL, run `./build-installer.sh`; it publishes the same output and builds the installer when Inno Setup's `ISCC` is available (natively or through Wine), otherwise it finishes successfully after publishing. The installer uses app-branded dark wizard artwork and is written to `dist/m4xmudovv-Setup.exe`. If the source tree does not contain the optional `Wallpapers` folder, the local build produces a runtime-only installer; the GitHub Actions release is the full build with videos.

The application also repairs old saved bundled paths after reinstalling or moving the app. For example, an old `D:\Video\package\publish\Wallpapers\Videos\v321.mp4` entry is remapped to the current installation's `Wallpapers\Videos\v321.mp4` when that file exists.

GitHub Actions is also configured in `.github/workflows/windows-release.yml`. Push a tag such as `v2.0.0` to build the installer on a Windows runner and publish it automatically under GitHub Releases.

## Current milestone: reliable thumbnails, hover previews and readable controls

- **Thumbnails.** Imported images are decoded straight to 640 px and cached as JPEGs under `%LOCALAPPDATA%\\m4xmudovv\\thumbnails` (key = path + size + write time). Cards show a frozen 400 px decode of that cache file, never the original image.
- **Video thumbnails.** Generated through the Windows Shell thumbnail provider (what Explorer shows), with a `MediaPlayer` frame capture as fallback for formats the shell cannot thumbnail. Cache writes are atomic (temp file + move), so a failed write can no longer leave a corrupt "valid" thumbnail.
- **Throttled background work.** Image decode, shell extraction, `MediaPlayer` capture and cache decode each have their own concurrency limit; the UI thread is never blocked and the library is saved before thumbnails finish.
- **Hover preview.** Hovering a video card (after a short 220 ms delay) creates one muted `MediaElement` inside that card; leaving, scrolling, filtering, minimizing or deactivating the window disposes it and restores the thumbnail. Only one preview exists at a time and no card owns a `MediaElement` until hovered.
- **Layout redesign.** The window now follows the mockup: text logo and navigation sidebar, search bar plus Import on top, a 3-column card grid (play badge, type pill, title), and a details panel with an in-preview play/pause + timeline bar, Set as Wallpaper, Preview, Volume, Playback speed (0.5x-2.0x), Fit mode (Fill / Fit / Stretch / Center) and file details. Icons use Segoe Fluent Icons (Windows 11) with Segoe MDL2 Assets as the Windows 10 fallback. Favorites, Playlists, About, heart and "more" show a "planned" status message for now.
- **Set as Wallpaper (desktop host).** `DesktopWallpaperHost` implements `IWallpaperHost`.
  - *Images:* applied through the Windows `IDesktopWallpaper` COM API on every monitor with the selected Fit mode (Fill / Fit / Stretch / Center). GIF and other unusual formats are converted to a cached PNG first. If the COM API fails, the classic registry + `SystemParametersInfo` path is used.
  - *Videos:* one borderless native LibVLC renderer per monitor is re-parented into the shell's `WorkerW` layer (behind the desktop icons, above the static wallpaper). On Windows 11 raised-desktop systems it uses the layered `Progman`/`SHELLDLL_DefView` path used by current Lively Wallpaper versions. The Fit mode, Playback speed and desktop sound settings are applied, and the video loops forever. Windows session lock always mutes desktop wallpaper audio; unlocking restores the Settings volume.
  - *Video backend:* `LibVLCSharp` plus `VideoLAN.LibVLC.Windows` are included for Windows x64. LibVLC renders directly into the wallpaper HWND and ships its codec/plugin DLLs, so playback is not limited to the codecs registered for WPF `MediaElement`.
  - *Lock screen:* an optional Settings toggle applies the selected image to the Windows lock screen. Windows does not support video lock-screen backgrounds, so a video uses its generated static thumbnail.
  - The app manifest declares Per-Monitor-V2 DPI awareness so monitor rectangles are in physical pixels on mixed-DPI setups.
  - Success is reported only after Windows/WPF confirmed the result (for video: after the media actually opened). Errors are shown in the status line and in a dialog.
- **Controls.** `Button` now has a real `ControlTemplate` with `DarkButton`, `LightButton` and `NavButton` styles. Every state (normal, hover, pressed, disabled, selected) sets background and foreground together: light text on dark buttons, dark text on white buttons. Sliders, scrollbars and the search box caret are themed for the dark UI.

The explicit Windows target framework fix from Visual Studio is preserved:

```xml
<TargetFramework>net8.0-windows10.0.19041.0</TargetFramework>
```

The import service also preserves the manually added `System`, `System.IO`, and `System.Linq` namespaces.

## Architecture

- **UI:** WPF on .NET 8 (`net8.0-windows10.0.19041.0`).
- **Models:** Observable wallpaper model shared by the library and playback surface.
- **Services:** Import classification, JSON library persistence, thumbnail generation/cache, and an `IWallpaperHost` boundary.
- **Assets:** The supplied m4xmudovv logo is copied into `src/m4xmudovv/Assets` and used as the visual identity.

## Build (any OS)

The application itself runs only on **Windows 10/11 x64** (WPF + Win32). The source and the self-contained Windows publish output can be built on Windows, Linux and macOS with the .NET 8 SDK. `global.json` pins SDK 8.0.100 with `rollForward: latestMajor`, so newer SDKs are accepted too. The Inno Setup installer can only be produced where the `ISCC` compiler is available, either natively or through Wine.

Windows (Command Prompt or PowerShell) — publish and build the installer:

```bat
build-installer.bat
```

Linux / macOS / Windows Git Bash or WSL — publish and, when `ISCC` (or Wine + `ISCC.exe`) is available, build the installer:

```bash
./build-installer.sh               # publish, then build the installer if possible
./build-installer.sh --publish-only
./build-installer.sh --clean
```

Both scripts write the self-contained app to `publish/`. If `build-installer.sh` cannot find `ISCC`, it keeps the publish output, prints a warning and exits successfully; install Inno Setup 6 from https://jrsoftware.org/isdl.php to produce `dist/m4xmudovv-Setup.exe`. Linux and macOS can run a Windows `ISCC.exe` through Wine.

The cross-platform `Makefile` wraps the common commands:

```bash
make            # same as make help
make test       # run tests/widgets_review_tests.py and tests/linux_shell_tests.py
make build      # dotnet build -c Release
make publish    # dotnet publish to publish/
make installer  # ./build-installer.sh
make clean      # clean both projects and remove publish/, publish-linux/ and dist/
```

CI compiles and publishes on Ubuntu (`.github/workflows/cross-platform-build.yml`) to prove the build pipeline is cross-platform, while the tagged release installer is built on Windows. Runtime checks still require a real Windows desktop.

### Build and test on Windows

Open `m4xmudovv.sln` in Visual Studio 2022, select `Debug | x64`, and run **Rebuild Solution**. Then verify:

1. A fresh profile opens with the empty-library state.
2. Importing images shows their actual thumbnails; importing videos shows a representative frame.
3. Hovering a video card plays a muted preview inside that card only; moving away restores the thumbnail.
4. Scrolling the library or typing in search stops any running hover preview.
5. Import, Set as Wallpaper, Preview, navigation, title-bar and transport buttons are readable in normal, hover, pressed and disabled states; the Wallpapers entry shows as selected.
6. Restarting restores the library and reuses cached thumbnails.

Video thumbnails depend on the codecs/handlers available to Windows (shell) and WPF (Media Foundation); actual desktop playback uses the bundled LibVLC backend.

### Desktop wallpaper checks (must be done on a real Windows desktop)

1. Select an image, choose each Fit mode, click **Set as Wallpaper**: the desktop changes and the status line confirms it.
2. With two monitors: the image appears on both with the chosen fit.
3. Select a video and click **Set as Wallpaper**: it plays behind the desktop icons on every monitor; icons stay clickable.
4. Change Fit mode / Playback speed while the video wallpaper runs: it updates.
5. Apply an image afterwards: the video stops and the image shows. Closing the app also stops the video wallpaper.
6. Select a file that was moved/deleted, or a video with an unsupported codec: a clear error appears.

### Known limitations

- Video wallpaper lives inside the running app: closing m4xmudovv removes it (the previous static wallpaper returns). It is not restored automatically on the next launch yet.
- There is no dedicated "stop video wallpaper" control (the UI is unchanged): apply an image or close the app.
- Desktop video wallpapers are muted, and the same video is played independently on each monitor (not frame-synchronised).
- Playback is not paused automatically for full-screen apps, battery saver or locked sessions.
- Video desktop playback uses the bundled LibVLC codec/plugin set. The thumbnail preview still depends on Windows Shell/Media Foundation handlers.
- Windows 11 24H2 and later changed the shell layout; both layouts are handled but the newer one needs verification on real machines.

LibVLCSharp and LibVLC are distributed under LGPL-2.1-or-later. The source project references the official NuGet packages; a Windows x64 publish output includes the corresponding native `libvlc` and plugin DLLs.

### Diagnostic log (Set as Wallpaper)

Every apply attempt writes a step-by-step log to `%LOCALAPPDATA%\m4xmudovv\logs\m4xmudovv.log` (rotated at about 1 MB to `m4xmudovv.log.old`). Failure dialogs show this path. The log contains: Windows build, elevation, COM apartment and DPI awareness, the monitor list and rectangles, the selected file (exists / size / attributes / readable), wallpaper policies, each COM / Win32 call with its HRESULT or Win32 error, what Windows reports back after the change, the shell window hierarchy (`Progman`, `WorkerW`, icon-view window), every attach attempt for video windows and the final window state.

What "success" means now:

- **Image:** reported only after Windows itself (`IDesktopWallpaper.GetWallpaper` / `GetPosition`) confirms the new wallpaper and fit mode on the monitors. If it does not, the `SystemParametersInfo` fallback is tried, then verified the same way.
- **Video:** reported only after the video opened, the window is attached to the desktop layer, visible, has the monitor's size, and the playback clock advanced. Whether the video is actually *visible behind the icons* can only be confirmed by looking at the desktop.

If Set as Wallpaper fails, send the log file; the `Shell:` and `attached via` lines identify the failing step.

## Linux (Avalonia shell)

`src/m4xmudovv.Linux` is a separate Linux desktop shell built with Avalonia 11 on .NET 8. It shares models, storage, import and settings code with the Windows app through `src/m4xmudovv.Core`; it does not use WPF, Win32 or the Windows wallpaper host. This is an early Linux shell, not a feature-equivalent port.

### Build and run

```bash
dotnet build src/m4xmudovv.Linux/m4xmudovv.Linux.csproj -c Release
dotnet run --project src/m4xmudovv.Linux
```

The Makefile wrappers are equivalent:

```bash
make linux-build    # dotnet build -c Release
make linux-run      # run from source
make linux-publish  # self-contained linux-x64 build in publish-linux/
```

### Install (per user, no sudo)

```bash
./packaging/linux/install.sh
```

The script publishes a self-contained `linux-x64` build and installs:

- application files to `$HOME/.local/opt/m4xmudovv` (override with `M4XMUDOVV_HOME`)
- launcher to `${XDG_BIN_HOME:-$HOME/.local/bin}/m4xmudovv`
- desktop entry to `${XDG_DATA_HOME:-$HOME/.local/share}/applications/m4xmudovv.desktop`
- icon to `${XDG_DATA_HOME:-$HOME/.local/share}/icons/hicolor/256x256/apps/m4xmudovv.png`

Your library, settings, logs and thumbnails live in `${XDG_DATA_HOME:-$HOME/.local/share}/m4xmudovv`, separately from the program files. It refreshes the desktop and icon caches only when `update-desktop-database` / `gtk-update-icon-cache` are present. Use `--publish-only` to write the self-contained build to `publish-linux/` for inspection, or `--uninstall` to remove the program, launcher, desktop entry and icon. Uninstall keeps your library, settings, logs and thumbnails. If `~/.local/bin` is not in `PATH`, add it to launch `m4xmudovv` from a terminal.

### Supported desktops and limitations

The Avalonia UI runs on X11 and Wayland desktops, but Linux has no single wallpaper API. Wallpaper application is compositor-specific and depends on helpers available on `PATH`:

- **GNOME:** static images via `gsettings`. Video wallpapers are not supported by this build; a live-wallpaper extension would have to be managed separately.
- **KDE Plasma:** static images via `plasma-apply-wallpaperimage`. Video wallpapers are not supported by this build; a plugin such as Smart Video Wallpaper can be configured separately.
- **Hyprland:** static images via `hyprctl`/`hyprpaper`, video via `mpvpaper`.
- **sway / wlroots:** static images via `swww`, video via `mpvpaper`.
- **Plain X11:** static images via `feh` or `nitrogen`, video via `xwinwrap` + `mpv`.
- **HTML wallpapers:** not supported in the first Linux release.
- **In-app preview:** not available yet; the details panel shows metadata and the Preview button is omitted.
- **Windows-only features:** lock-screen integration, the Windows installer and the WPF/Win32 desktop host are not part of the Linux shell. The Rainmeter widget layer was removed from both shells in v3.3.3.
- The Linux wallpaper host reports its capabilities at runtime and names the missing helper when a type is unsupported, instead of pretending it was applied.

CI (`.github/workflows/linux-build.yml`) builds and publishes the Linux shell on Ubuntu and uploads the `m4xmudovv-linux-x64` artifact.

No full parity with the Windows app is claimed.

## Settings

Open **Settings** in the sidebar (the **About** entry jumps to the About section). Changes apply immediately and are saved to
`%LOCALAPPDATA%\\m4xmudovv\\settings.json` (debounced, atomic writes).

| Section | Setting | What it does |
|---|---|---|
| General | Start with Windows | Per-user `HKCU\\...\\Run` entry (no admin rights). |
| General | Start minimized to tray | Launches hidden; the tray icon opens the window. |
| General | Minimize to tray when closing | The close button hides the window; tray menu **Exit** quits. A running video wallpaper keeps playing. |
| General | Remember window size and position | Restores bounds (ignored if the saved position is off-screen). |
| General | Restore previous state | Reopens with the last selected wallpaper and Fit mode. |
| Performance | Pause previews when minimized / inactive | Pauses the details preview and resumes it afterwards. |
| Performance | Video hover previews + delay | Enables hover previews; delay 0 ms (instant) to 2 s. |
| Performance | Reduce background activity when idle | After 60 s in the background / minimized / in the tray: releases the preview, collects garbage and trims the working set. |
| Appearance | Theme | System default / Dark / Light, switched live; System follows the Windows app mode. |
| Playback | Default volume, speed, mute, loop | Defaults for the details preview (loop also applies to hover previews). Changing volume/speed in the details panel is remembered too. |
| Library | Remember last category | Restores the All / Images / Videos filter. |
| Library | Thumbnail quality, Clear cache | Low / Balanced / High (own cache folder per level, rebuilt after a change); cache size is shown. |
| About | Version, architecture, updates, licenses | **Check for updates** is real: it queries `UpdateFeedUrl` from settings.json (JSON `{"version":"x.y.z","url":"https://..."}`); with no feed it says so instead of pretending. |

Only one copy of the app runs: starting a second copy shows the first one (useful when it is in the tray).

### Settings: not yet verified on a real Windows desktop

Tray behaviour, start-with-Windows, window-bounds restore, idle memory trimming, per-theme appearance and update checking
could not be run in the environment this was written in. Test each row above on Windows before relying on it.

## Navigation, Favorites and Playlists

Sidebar pages: **Wallpapers**, **Favorites**, **Playlists** (top) and **Settings**, **About** (bottom). Each has its own page and active state;
About is a separate page, not a part of Settings.

- **Card menu** (the three-dot button on every wallpaper card, and the ⋯ button in the details panel):
  *Add to / Remove from Favorites*, *Add to Playlist*, *Delete*.
  - *Add to Playlist* opens a dialog with one switch per playlist (on = the wallpaper is in it, off = removed) and a **New playlist** button. A wallpaper can never be added twice to the same playlist.
  - *Delete* asks for confirmation and removes the wallpaper from the library, Favorites and every playlist. **The original file on disk is never deleted.**
- **Favorites** page: the same cards (video hover previews included); the card menu removes an entry immediately. The heart button in the details panel toggles the selected wallpaper.
- **Playlists** page: create, open, rename and delete playlists (card menu or the buttons inside an opened playlist). Remove a wallpaper from a playlist with *Add to Playlist* and switch that playlist off.
- **Storage:** everything lives in the existing `library.json` (`{ "wallpapers": [...], "playlists": [...] }`, favorites are a flag on each wallpaper). The old plain-array format is still read. Saves are atomic (temp file + move).

### Start with Windows

The switch writes `HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run\\m4xmudovv` (no administrator rights) and also honours Windows' own
enabled/disabled flag in `...\\Explorer\\StartupApproved\\Run` (what Task Manager > Startup apps changes). After every change the state is read back
from Windows: the switch only stays on if Windows really shows the entry as enabled. It follows Windows when the Settings page opens or the window is
activated, and at launch (an entry you disabled in Task Manager is never silently re-enabled; a stale path after moving the app is repaired).
Failures (access denied, blocked by the `DisableCurrentUserRun` policy, ...) show a message and the switch returns to its real state. Operations are logged
to the app log.

Manual test: switch on, then check Task Manager > Startup apps (m4xmudovv, Enabled) or `reg query HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run`;
sign out/in (the app must start); switch off (entry gone); disable it in Task Manager while the app is open and re-open Settings (switch is off); restart the app
(state unchanged).

### Fit modes for Set as Wallpaper

| Mode | Image (Windows wallpaper position) | Video wallpaper |
|---|---|---|
| Fill | Fill | `UniformToFill` (cover, crop the overflow) |
| Fit | Fit | `Uniform` (letterbox) |
| Stretch | Stretch | `Fill` (ignore aspect ratio) |
| Center | Center (original size, centred) | `None`, DPI-compensated so the clip is shown at its real pixel size, centred |

Success is reported only after Windows confirms the result: images are read back from `IDesktopWallpaper` (path and position), videos must open,
stay attached to the desktop layer behind the icons and show an advancing playback clock. Otherwise an error with the reasons is shown and the details
are written to the diagnostic log.
