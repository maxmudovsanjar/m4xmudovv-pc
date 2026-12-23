using System;
using System.IO;
using System.Linq;
using m4xmudovv.Linux.Services;
using m4xmudovv.Services;
using m4xmudovv.ViewModels;

namespace m4xmudovv.Linux.ViewModels;

/// <summary>
/// Settings surface of the Linux shell. The same settings.json is used as on Windows, but options that
/// have no Linux implementation (lock screen, gaming mode, desktop sound) are not offered here.
/// </summary>
public sealed partial class MainViewModel
{
    private void BuildSettingsBindings()
    {
        _category = Settings.RememberLastCategory ? Settings.LastCategory : LibraryCategory.Videos;
        if (!Enum.IsDefined(_category)) _category = LibraryCategory.Videos;
        ClearCacheCommand = new RelayCommand(ClearThumbnailCache);
        RefreshCacheInfo();
        OnPropertyChanged(nameof(ThemeName));
    }

    // ---------------- General ----------------

    private bool _isTrayAvailable = true;

    /// <summary>
    /// Whether closing to the tray can work here. Avalonia's X11 backend creates a tray icon object but its
    /// XEmbed implementation is a no-op, so a hidden window would be unreachable on X11.
    /// </summary>
    public bool IsTrayAvailable
    {
        get => _isTrayAvailable;
        internal set
        {
            if (_isTrayAvailable == value) return;
            _isTrayAvailable = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TrayAvailabilityNote));
        }
    }

    public string TrayAvailabilityNote => IsTrayAvailable
        ? "The close button hides the window to the tray; use Quit in the tray menu to stop the app."
        : "This desktop does not expose a usable system tray, so closing the window quits m4xmudovv.";

    public bool StartWithDesktop
    {
        get => LinuxAutostart.IsEnabled;
        set
        {
            if (LinuxAutostart.IsEnabled == value) return;
            if (LinuxAutostart.SetEnabled(value))
                StatusText = value ? "m4xmudovv will start with the desktop." : "Autostart turned off.";
            else
                StatusText = "Could not update the autostart entry.";
            OnPropertyChanged();
        }
    }

    public bool StartMinimizedToTray
    {
        get => Settings.StartMinimizedToTray;
        set => Commit(() => Settings.StartMinimizedToTray = value, nameof(StartMinimizedToTray));
    }

    public bool MinimizeToTrayOnClose
    {
        get => Settings.MinimizeToTrayOnClose;
        set => Commit(() => Settings.MinimizeToTrayOnClose = value, nameof(MinimizeToTrayOnClose));
    }

    public bool RememberWindowBounds
    {
        get => Settings.RememberWindowBounds;
        set => Commit(() => Settings.RememberWindowBounds = value, nameof(RememberWindowBounds));
    }

    public bool RestoreAppState
    {
        get => Settings.RestoreAppState;
        set => Commit(() => Settings.RestoreAppState = value, nameof(RestoreAppState));
    }

    // ---------------- Performance ----------------

    public bool PausePreviewsWhenMinimized
    {
        get => Settings.PausePreviewsWhenMinimized;
        set => Commit(() => Settings.PausePreviewsWhenMinimized = value, nameof(PausePreviewsWhenMinimized));
    }

    public bool PausePreviewsWhenInactive
    {
        get => Settings.PausePreviewsWhenInactive;
        set => Commit(() => Settings.PausePreviewsWhenInactive = value, nameof(PausePreviewsWhenInactive));
    }

    public bool HoverPreviewEnabled
    {
        get => Settings.HoverPreviewEnabled;
        set => Commit(() => Settings.HoverPreviewEnabled = value, nameof(HoverPreviewEnabled));
    }

    public double HoverDelayMs
    {
        get => Settings.HoverPreviewDelayMs;
        set
        {
            var clamped = (int)Math.Clamp(Math.Round(value), 0, 1000);
            if (Settings.HoverPreviewDelayMs == clamped) return;
            Settings.HoverPreviewDelayMs = clamped;
            _settingsService.ScheduleSave();
            OnPropertyChanged();
            OnPropertyChanged(nameof(HoverDelayText));
        }
    }

    public string HoverDelayText => Settings.HoverPreviewDelayMs == 0
        ? "Instant"
        : $"{Settings.HoverPreviewDelayMs} ms";

    public bool ReduceBackgroundActivityWhenIdle
    {
        get => Settings.ReduceBackgroundActivityWhenIdle;
        set => Commit(() => Settings.ReduceBackgroundActivityWhenIdle = value, nameof(ReduceBackgroundActivityWhenIdle));
    }

    // ---------------- Appearance ----------------

    /// <summary>The Linux shell ships one palette; the Windows build offers System/Dark/Light.</summary>
    public string ThemeName => "Dark";

    public string ThemeNote => "The Linux shell uses the dark m4xmudovv palette.";

    // ---------------- Automation ----------------

    public bool PlaylistEnabled
    {
        get => Settings.PlaylistEnabled;
        set => Commit(() => Settings.PlaylistEnabled = value, nameof(PlaylistEnabled));
    }

    public int PlaylistIntervalMinutes
    {
        get => Settings.PlaylistIntervalMinutes;
        set
        {
            if (Settings.PlaylistIntervalMinutes == value) return;
            Settings.PlaylistIntervalMinutes = value;
            _settingsService.ScheduleSave();
            OnPropertyChanged();
        }
    }

    public bool PlaylistShuffle
    {
        get => Settings.PlaylistShuffle;
        set => Commit(() => Settings.PlaylistShuffle = value, nameof(PlaylistShuffle));
    }

    public bool PlaylistPaused
    {
        get => Settings.PlaylistPaused;
        set => Commit(() => Settings.PlaylistPaused = value, nameof(PlaylistPaused));
    }

    // ---------------- Playback ----------------

    public int DefaultVolumePercent
    {
        get => (int)Math.Round(Settings.DefaultVolume * 100);
        set
        {
            var percent = Math.Clamp(value, 0, 100);
            var volume = percent / 100.0;
            if (Math.Abs(Settings.DefaultVolume - volume) < 0.001) return;
            Settings.DefaultVolume = volume;
            _settingsService.ScheduleSave();
            OnPropertyChanged();
            OnPropertyChanged(nameof(DefaultVolumeText));
            OnPropertyChanged(nameof(Volume));
            OnPropertyChanged(nameof(VolumeText));
        }
    }

    public string DefaultVolumeText => $"{DefaultVolumePercent}%";

    public bool MutePreviewsByDefault
    {
        get => Settings.MutePreviewsByDefault;
        set => Commit(() => Settings.MutePreviewsByDefault = value, nameof(MutePreviewsByDefault));
    }

    public bool LoopVideoPreviews
    {
        get => Settings.LoopVideoPreviews;
        set => Commit(() => Settings.LoopVideoPreviews = value, nameof(LoopVideoPreviews));
    }

    public double DefaultSpeedTag
    {
        get => Settings.DefaultSpeed;
        set
        {
            var speed = Math.Clamp(value, 0.25, 4);
            if (Math.Abs(Settings.DefaultSpeed - speed) < 0.001) return;
            Settings.DefaultSpeed = speed;
            _settingsService.ScheduleSave();
            OnPropertyChanged();
            OnPropertyChanged(nameof(Speed));
        }
    }

    // ---------------- Library ----------------

    public bool RememberLastCategory
    {
        get => Settings.RememberLastCategory;
        set => Commit(() => Settings.RememberLastCategory = value, nameof(RememberLastCategory));
    }

    public string WorkshopServerUrl
    {
        get => Settings.WorkshopApiUrl;
        set
        {
            var normalized = WorkshopService.NormalizeBaseUrl(value);
            if (string.Equals(Settings.WorkshopApiUrl, normalized, StringComparison.OrdinalIgnoreCase))
            {
                OnPropertyChanged();
                return;
            }
            Settings.WorkshopApiUrl = normalized;
            _settingsService.ScheduleSave();
            _workshopService.BaseUrl = normalized;
            OnPropertyChanged();
            if (_category == LibraryCategory.Workshop)
                _ = LoadWorkshopAsync(reset: true, forceRefresh: true);
        }
    }

    public string CacheInfoText { get; private set; } = "No cached thumbnails.";

    public RelayCommand ClearCacheCommand { get; private set; } = null!;

    private static string ThumbnailCacheRoot => Path.Combine(AppPaths.DataRoot, "thumbnails", "linux");

    private void RefreshCacheInfo()
    {
        try
        {
            var directory = ThumbnailCacheRoot;
            var files = Directory.Exists(directory)
                ? new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.AllDirectories).ToList()
                : [];
            var bytes = files.Sum(file => file.Length);
            CacheInfoText = files.Count == 0
                ? "No cached thumbnails."
                : $"{files.Count} cached thumbnail{(files.Count == 1 ? "" : "s")} · {FormatBytes(bytes)}";
        }
        catch (Exception)
        {
            CacheInfoText = "Thumbnail cache unavailable.";
        }
        OnPropertyChanged(nameof(CacheInfoText));
    }

    private void ClearThumbnailCache()
    {
        try
        {
            var directory = ThumbnailCacheRoot;
            if (Directory.Exists(directory))
            {
                foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                    File.Delete(file);
            }
            foreach (var wallpaper in Wallpapers) wallpaper.Thumbnail = null;
            RefreshCacheInfo();
            StatusText = "Thumbnail cache cleared. Cards will rebuild as they are shown.";
            foreach (var item in VisibleWallpapers) _ = LoadThumbnailAsync(item);
        }
        catch (Exception ex)
        {
            StatusText = $"Could not clear the thumbnail cache: {ex.Message}";
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} B" : $"{value:0.#} {units[unit]}";
    }

    // ---------------- ComboBox index projections ----------------

    private static readonly double[] Speeds = [0.5, 0.75, 1.0, 1.25, 1.5, 2.0];
    private static readonly int[] PlaylistIntervals = [5, 15, 30, 60];

    /// <summary>Index of the default playback speed in the 0.5x…2.0x list.</summary>
    public int SpeedIndex
    {
        get
        {
            var closest = 2;
            var distance = double.MaxValue;
            for (var index = 0; index < Speeds.Length; index++)
            {
                var delta = Math.Abs(Speeds[index] - Settings.DefaultSpeed);
                if (delta >= distance) continue;
                closest = index;
                distance = delta;
            }
            return closest;
        }
        set
        {
            if (value < 0 || value >= Speeds.Length) return;
            Settings.DefaultSpeed = Speeds[value];
            _settingsService.ScheduleSave();
            OnPropertyChanged();
            OnPropertyChanged(nameof(Speed));
            OnPropertyChanged(nameof(DefaultSpeedTag));
            OnPropertyChanged(nameof(Volume));
        }
    }

    /// <summary>Index of the selected fit mode in <see cref="FitModes"/>.</summary>
    public int FitIndex
    {
        get
        {
            var mode = SelectedFitMode;
            var index = Array.FindIndex(FitModes, candidate =>
            {
                var normalized = candidate == "Span across monitors" ? "Span" : candidate;
                return normalized == mode;
            });
            return index < 0 ? 0 : index;
        }
        set
        {
            if (value < 0 || value >= FitModes.Length) return;
            SelectedFitMode = FitModes[value];
            OnPropertyChanged();
        }
    }

    /// <summary>Index of the playlist interval in the 5 / 15 / 30 / 60 minute list.</summary>
    public int PlaylistIntervalIndex
    {
        get
        {
            var index = Array.IndexOf(PlaylistIntervals, Settings.PlaylistIntervalMinutes);
            return index < 0 ? 1 : index;
        }
        set
        {
            if (value < 0 || value >= PlaylistIntervals.Length) return;
            PlaylistIntervalMinutes = PlaylistIntervals[value];
            OnPropertyChanged();
        }
    }

    /// <summary>Persists the window bounds (called by the view on close).</summary>
    public void SaveWindowState(double width, double height, double left, double top, bool maximized)
    {
        if (!Settings.RememberWindowBounds) return;
        Settings.WindowWidth = width;
        Settings.WindowHeight = height;
        Settings.WindowLeft = left;
        Settings.WindowTop = top;
        Settings.WindowMaximized = maximized;
        _settingsService.ScheduleSave();
    }

    private void Commit(Action apply, params string[] names)
    {
        apply();
        _settingsService.ScheduleSave();
        foreach (var name in names) OnPropertyChanged(name);
    }
}
