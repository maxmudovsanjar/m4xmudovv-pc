using System.Collections.Generic;
using System.Linq;
using m4xmudovv.Models;

namespace m4xmudovv.Services;

public enum AppTheme { System, Dark, Light }

public enum AppLanguage { English, Uzbek, Russian }

public enum ThumbnailQuality { Low, Balanced, High }

/// <summary>The three library sections in their fixed order: Video, Image, Workshop.</summary>
public enum LibraryCategory { Videos, Images, Workshop }

public enum MultiMonitorMode { Span, Individual, Duplicate }

/// <summary>Persisted user preferences and remembered application state (settings.json).</summary>
public sealed class AppSettings
{
    // ---- General ----
    public bool StartWithWindows { get; set; }
    public bool StartMinimizedToTray { get; set; }
    public bool MinimizeToTrayOnClose { get; set; }
    public bool RememberWindowBounds { get; set; } = true;
    public bool RestoreAppState { get; set; } = true;

    // ---- Performance ----
    public bool PausePreviewsWhenMinimized { get; set; } = true;
    public bool PausePreviewsWhenInactive { get; set; }
    public bool HoverPreviewEnabled { get; set; } = true;
    public int HoverPreviewDelayMs { get; set; } = 220;
    public bool ReduceBackgroundActivityWhenIdle { get; set; } = true;

    // ---- Appearance (Dark is the approved default look) ----
    public AppTheme Theme { get; set; } = AppTheme.Dark;

    // ---- Playback ----
    public double DefaultVolume { get; set; } = 0.3;
    public double DefaultSpeed { get; set; } = 1.0;
    public bool LoopVideoPreviews { get; set; } = true;
    public bool MutePreviewsByDefault { get; set; }
    public bool DesktopWallpaperSoundEnabled { get; set; } = true;
    public bool ApplyToLockScreen { get; set; }
    public AppLanguage Language { get; set; } = AppLanguage.English;
    public bool SnowEffectEnabled { get; set; }

    /// <summary>The lock screen was set through the administrator (registry) fallback and can be handed back to Windows.</summary>
    public bool LockScreenPolicyApplied { get; set; }

    // ---- Library ----
    public bool RememberLastCategory { get; set; } = true;
    public LibraryCategory LastCategory { get; set; } = LibraryCategory.Videos;
    public ThumbnailQuality ThumbnailQuality { get; set; } = ThumbnailQuality.Balanced;

    /// <summary>Address of the server-side Workshop backend. No Telegram secrets are stored in the app.</summary>
    public string WorkshopApiUrl { get; set; } = "http://127.0.0.1:8787";

    // ---- Remembered state ----
    public double WindowLeft { get; set; } = double.NaN;
    public double WindowTop { get; set; } = double.NaN;
    public double WindowWidth { get; set; }
    public double WindowHeight { get; set; }
    public bool WindowMaximized { get; set; }
    public string? LastSelectedPath { get; set; }

    /// <summary>Version of the bundled wallpaper set that has already been added to the library (0 = none yet).</summary>
    public int BundledWallpaperSet { get; set; }
    public string LastFitMode { get; set; } = "Fill";
    public string? LastAppliedWallpaperPath { get; set; }
    public string LastAppliedFitMode { get; set; } = "Fill";
    public bool SpanAcrossMonitors { get; set; }
    public MultiMonitorMode MonitorMode { get; set; } = MultiMonitorMode.Duplicate;
    public Dictionary<string, string> MonitorWallpaperPaths { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Selected monitor device IDs for the next apply; empty means all currently connected monitors.</summary>
    public List<string> MonitorTargetIds { get; set; } = new();
    public double LastAppliedSpeed { get; set; } = 1.0;

    // ---- Automatic playlist ----
    public bool PlaylistEnabled { get; set; }
    public bool PlaylistPaused { get; set; }
    public bool PlaylistShuffle { get; set; }
    public int PlaylistIntervalMinutes { get; set; } = 15;
    public string? ActivePlaylistId { get; set; }
    public int PlaylistIndex { get; set; }
    public Dictionary<string, List<string>> PlaylistOrders { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // ---- Gaming ----
    public bool GamingModeEnabled { get; set; }
    public bool GamingModeRestoreWallpaper { get; set; } = true;

    /// <summary>Optional https URL of a JSON update feed: {"version":"1.2.0","url":"https://..."}. Empty = no update source.</summary>
    public string UpdateFeedUrl { get; set; } = string.Empty;

    /// <summary>
    /// Enables the General switches that are safe on a fresh install: reversible, no administrator rights and no
    /// way to lock the user out. Only called when settings.json did not exist, so saved preferences are never touched.
    /// "Start with Windows" is registered by each shell (the registry on Windows, an XDG entry on Linux) and is
    /// therefore not set here. "Apply to lock screen" stays off on purpose: Windows only accepts it through an
    /// administrator override or the lock-screen API, and it changes the sign-in screen, so it must stay opt-in.
    /// </summary>
    public void ApplyFirstRunDefaults()
    {
        StartMinimizedToTray = true;
        MinimizeToTrayOnClose = true;
        RememberWindowBounds = true;
        RestoreAppState = true;
        SnowEffectEnabled = true;
    }

    /// <summary>Clamps values that could have been edited by hand to safe ranges.</summary>
    public void Sanitize()
    {
        DefaultVolume = double.IsNaN(DefaultVolume) ? 0.3 : Math.Clamp(DefaultVolume, 0, 1);
        DefaultSpeed = double.IsNaN(DefaultSpeed) ? 1.0 : Math.Clamp(DefaultSpeed, 0.25, 4);
        HoverPreviewDelayMs = Math.Clamp(HoverPreviewDelayMs, 0, 2000);
        if (!Enum.IsDefined(Theme)) Theme = AppTheme.Dark;
        if (!Enum.IsDefined(ThumbnailQuality)) ThumbnailQuality = ThumbnailQuality.Balanced;
        if (!Enum.IsDefined(Language)) Language = AppLanguage.English;
        if (!Enum.IsDefined(LastCategory)) LastCategory = LibraryCategory.Videos;
        WorkshopApiUrl = WorkshopService.NormalizeBaseUrl(WorkshopApiUrl);
        if (!Enum.IsDefined(MonitorMode)) MonitorMode = SpanAcrossMonitors ? MultiMonitorMode.Span : MultiMonitorMode.Duplicate;
        MonitorWallpaperPaths ??= new(StringComparer.OrdinalIgnoreCase);
        MonitorWallpaperPaths = new(MonitorWallpaperPaths, StringComparer.OrdinalIgnoreCase);
        MonitorTargetIds ??= new();
        MonitorTargetIds = MonitorTargetIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // NaN/Infinity cannot be written to JSON (System.Text.Json throws), and the defaults for the window
        // position are NaN until the window has actually been moved. RestoreWindowBounds only uses these when
        // WindowWidth/Height are large enough, so normalising the position to 0 is safe and keeps settings savable.
        if (!double.IsFinite(WindowLeft)) WindowLeft = 0;
        if (!double.IsFinite(WindowTop)) WindowTop = 0;
        WindowWidth = double.IsFinite(WindowWidth) ? Math.Clamp(WindowWidth, 0, 100000) : 0;
        WindowHeight = double.IsFinite(WindowHeight) ? Math.Clamp(WindowHeight, 0, 100000) : 0;
        LastFitMode = LastFitMode is "Fit" or "Stretch" or "Center" or "Span" ? LastFitMode : "Fill";
        LastAppliedFitMode = LastAppliedFitMode is "Fit" or "Stretch" or "Center" or "Span" ? LastAppliedFitMode : "Fill";
        PlaylistIntervalMinutes = PlaylistIntervalMinutes is 5 or 15 or 30 or 60 ? PlaylistIntervalMinutes : 15;
        PlaylistIndex = Math.Max(0, PlaylistIndex);
        PlaylistOrders ??= new(StringComparer.OrdinalIgnoreCase);
        LastAppliedSpeed = double.IsNaN(LastAppliedSpeed) ? 1.0 : Math.Clamp(LastAppliedSpeed, 0.25, 4);
        UpdateFeedUrl ??= string.Empty;
    }
}
