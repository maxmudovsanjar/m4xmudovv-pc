using System;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using m4xmudovv.Services;

namespace m4xmudovv.ViewModels;

/// <summary>
/// Binding surface of the Settings page. Every property writes straight into <see cref="AppSettings"/>,
/// schedules a debounced save to settings.json, and raises <see cref="SettingChanged"/> (with the AppSettings
/// property name) so the main window can apply the change immediately.
/// </summary>
public sealed class SettingsViewModel : ObservableObject
{
    private static readonly string[] SpeedTags = ["0.5", "0.75", "1", "1.25", "1.5", "2"];

    private readonly AppSettings _settings;
    private readonly SettingsService _service;
    private readonly WallpaperThumbnailService _thumbnails;
    private readonly Func<(int Total, int Images, int Videos)> _libraryStats;
    private string _cacheInfoText = LocalizationService.T("vm.cache.calculating");
    private string _libraryCountText = LocalizationService.T("count.zeroWallpapers");
    private string _updateStatusText = LocalizationService.T("update.initial");
    private string _updateStatusKey = "update.initial";
    private object?[] _updateStatusArgs = [];

    public SettingsViewModel(AppSettings settings, SettingsService service, WallpaperThumbnailService thumbnails,
                             Func<(int Total, int Images, int Videos)> libraryStats)
    {
        _settings = settings;
        _service = service;
        _thumbnails = thumbnails;
        _libraryStats = libraryStats;
        ClearCacheCommand = new AsyncRelayCommand(ClearCacheAsync);
        CheckForUpdatesCommand = new AsyncRelayCommand(CheckForUpdatesAsync);
    }

    /// <summary>Raised after a setting changed from the Settings page. The argument is the AppSettings property name.</summary>
    public event Action<string>? SettingChanged;

    /// <summary>Raised when an operation needs to tell the user something in a dialog (e.g. the startup entry failed).</summary>
    public event Action<string>? ErrorRaised;

    public ICommand ClearCacheCommand { get; }
    public ICommand CheckForUpdatesCommand { get; }

    // ---------------- General ----------------
    public bool StartWithWindows
    {
        get => _settings.StartWithWindows;
        set
        {
            var result = StartupRegistration.SetEnabled(value);
            if (!result.Success)
            {
                // Windows did not accept the change: the saved value follows reality (never "on" after a failure),
                // the user is told why, and the switch snaps back once the binding has finished updating.
                _settings.StartWithWindows = result.State.IsEnabled;
                _service.ScheduleSave();
                var state = LocalizationService.T(value ? "common.on" : "common.off");
                var reason = string.IsNullOrEmpty(result.MessageKey)
                    ? result.Message
                    : LocalizationService.F(result.MessageKey, result.MessageArgs ?? []);
                ErrorRaised?.Invoke(LocalizationService.F("vm.startup.failed", state, reason));
                Application.Current.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => OnPropertyChanged(nameof(StartWithWindows))));
                return;
            }
            // Store what Windows reports, not what was asked for.
            Commit(nameof(AppSettings.StartWithWindows), () => _settings.StartWithWindows = result.State.IsEnabled, nameof(StartWithWindows));
        }
    }

    /// <summary>
    /// Re-reads the startup state from Windows. The user can change it outside the app (Task Manager, Settings >
    /// Startup apps), so the switch follows Windows whenever the Settings page is shown or the window is activated.
    /// </summary>
    public void RefreshStartupState()
    {
        var actual = StartupRegistration.Synchronize().IsEnabled;
        if (_settings.StartWithWindows == actual) return;
        _settings.StartWithWindows = actual;
        _service.ScheduleSave();
        OnPropertyChanged(nameof(StartWithWindows));
    }

    public bool StartMinimizedToTray
    {
        get => _settings.StartMinimizedToTray;
        set => Commit(nameof(AppSettings.StartMinimizedToTray), () => _settings.StartMinimizedToTray = value, nameof(StartMinimizedToTray));
    }

    public bool MinimizeToTrayOnClose
    {
        get => _settings.MinimizeToTrayOnClose;
        set => Commit(nameof(AppSettings.MinimizeToTrayOnClose), () => _settings.MinimizeToTrayOnClose = value, nameof(MinimizeToTrayOnClose));
    }

    public bool RememberWindowBounds
    {
        get => _settings.RememberWindowBounds;
        set => Commit(nameof(AppSettings.RememberWindowBounds), () => _settings.RememberWindowBounds = value, nameof(RememberWindowBounds));
    }

    public bool RestoreAppState
    {
        get => _settings.RestoreAppState;
        set => Commit(nameof(AppSettings.RestoreAppState), () => _settings.RestoreAppState = value, nameof(RestoreAppState));
    }

    // ---------------- Performance ----------------
    public bool PausePreviewsWhenMinimized
    {
        get => _settings.PausePreviewsWhenMinimized;
        set => Commit(nameof(AppSettings.PausePreviewsWhenMinimized), () => _settings.PausePreviewsWhenMinimized = value, nameof(PausePreviewsWhenMinimized));
    }

    public bool PausePreviewsWhenInactive
    {
        get => _settings.PausePreviewsWhenInactive;
        set => Commit(nameof(AppSettings.PausePreviewsWhenInactive), () => _settings.PausePreviewsWhenInactive = value, nameof(PausePreviewsWhenInactive));
    }

    public bool HoverPreviewEnabled
    {
        get => _settings.HoverPreviewEnabled;
        set => Commit(nameof(AppSettings.HoverPreviewEnabled), () => _settings.HoverPreviewEnabled = value, nameof(HoverPreviewEnabled));
    }

    public int HoverDelayMs
    {
        get => _settings.HoverPreviewDelayMs;
        set
        {
            var clamped = Math.Clamp(value, 0, 2000);
            Commit(nameof(AppSettings.HoverPreviewDelayMs), () => _settings.HoverPreviewDelayMs = clamped, nameof(HoverDelayMs), nameof(HoverDelayText));
        }
    }

    public string HoverDelayText => _settings.HoverPreviewDelayMs == 0
        ? LocalizationService.T("vm.hover.instant")
        : LocalizationService.F("vm.hover.ms", _settings.HoverPreviewDelayMs);

    public bool ReduceBackgroundActivityWhenIdle
    {
        get => _settings.ReduceBackgroundActivityWhenIdle;
        set => Commit(nameof(AppSettings.ReduceBackgroundActivityWhenIdle), () => _settings.ReduceBackgroundActivityWhenIdle = value, nameof(ReduceBackgroundActivityWhenIdle));
    }

    // ---------------- Appearance ----------------
    /// <summary>0 = System default, 1 = Dark, 2 = Light (same order as the dropdown).</summary>
    public int ThemeIndex
    {
        get => (int)_settings.Theme;
        set
        {
            if (!Enum.IsDefined(typeof(AppTheme), value)) return;
            Commit(nameof(AppSettings.Theme), () => _settings.Theme = (AppTheme)value, nameof(ThemeIndex));
        }
    }

    public int LanguageIndex
    {
        get => (int)_settings.Language;
        set
        {
            if (!Enum.IsDefined(typeof(AppLanguage), value)) return;
            Commit(nameof(AppSettings.Language), () => _settings.Language = (AppLanguage)value, nameof(LanguageIndex));
        }
    }

    public bool SnowEffectEnabled
    {
        get => _settings.SnowEffectEnabled;
        set => Commit(nameof(AppSettings.SnowEffectEnabled), () => _settings.SnowEffectEnabled = value, nameof(SnowEffectEnabled));
    }

    // ---------------- Playback ----------------
    public double DefaultVolumePercent
    {
        get => Math.Round(_settings.DefaultVolume * 100);
        set
        {
            var volume = Math.Clamp(value, 0, 100) / 100.0;
            Commit(nameof(AppSettings.DefaultVolume), () => _settings.DefaultVolume = volume, nameof(DefaultVolumePercent), nameof(DefaultVolumeText));
        }
    }

    public string DefaultVolumeText => $"{Math.Round(_settings.DefaultVolume * 100)}%";

    /// <summary>Invariant text of the speed ("0.5", "1", "1.25" …) so it can be matched against the dropdown items' Tag.</summary>
    public string DefaultSpeedTag
    {
        get => _settings.DefaultSpeed.ToString("0.##", CultureInfo.InvariantCulture);
        set
        {
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var speed)) return;
            Commit(nameof(AppSettings.DefaultSpeed), () => _settings.DefaultSpeed = Math.Clamp(speed, 0.25, 4), nameof(DefaultSpeedTag));
        }
    }

    public bool MutePreviewsByDefault
    {
        get => _settings.MutePreviewsByDefault;
        set => Commit(nameof(AppSettings.MutePreviewsByDefault), () => _settings.MutePreviewsByDefault = value, nameof(MutePreviewsByDefault));
    }

    public bool DesktopWallpaperSoundEnabled
    {
        get => _settings.DesktopWallpaperSoundEnabled;
        set => Commit(nameof(AppSettings.DesktopWallpaperSoundEnabled), () => _settings.DesktopWallpaperSoundEnabled = value, nameof(DesktopWallpaperSoundEnabled));
    }

    public bool ApplyToLockScreen
    {
        get => _settings.ApplyToLockScreen;
        set => Commit(nameof(AppSettings.ApplyToLockScreen), () => _settings.ApplyToLockScreen = value, nameof(ApplyToLockScreen));
    }

    public bool LoopVideoPreviews
    {
        get => _settings.LoopVideoPreviews;
        set => Commit(nameof(AppSettings.LoopVideoPreviews), () => _settings.LoopVideoPreviews = value, nameof(LoopVideoPreviews));
    }

    public bool PlaylistEnabled
    {
        get => _settings.PlaylistEnabled;
        set => Commit(nameof(AppSettings.PlaylistEnabled), () => _settings.PlaylistEnabled = value, nameof(PlaylistEnabled));
    }

    public bool PlaylistPaused
    {
        get => _settings.PlaylistPaused;
        set => Commit(nameof(AppSettings.PlaylistPaused), () => _settings.PlaylistPaused = value, nameof(PlaylistPaused));
    }

    public bool PlaylistShuffle
    {
        get => _settings.PlaylistShuffle;
        set => Commit(nameof(AppSettings.PlaylistShuffle), () => _settings.PlaylistShuffle = value, nameof(PlaylistShuffle));
    }

    public int PlaylistIntervalMinutes
    {
        get => _settings.PlaylistIntervalMinutes;
        set => Commit(nameof(AppSettings.PlaylistIntervalMinutes), () => _settings.PlaylistIntervalMinutes = value is 5 or 15 or 30 or 60 ? value : 15, nameof(PlaylistIntervalMinutes));
    }

    public bool GamingModeEnabled
    {
        get => _settings.GamingModeEnabled;
        set => Commit(nameof(AppSettings.GamingModeEnabled), () => _settings.GamingModeEnabled = value, nameof(GamingModeEnabled));
    }

    public bool GamingModeRestoreWallpaper
    {
        get => _settings.GamingModeRestoreWallpaper;
        set => Commit(nameof(AppSettings.GamingModeRestoreWallpaper), () => _settings.GamingModeRestoreWallpaper = value, nameof(GamingModeRestoreWallpaper));
    }

    // ---------------- Library ----------------
    public bool RememberLastCategory
    {
        get => _settings.RememberLastCategory;
        set => Commit(nameof(AppSettings.RememberLastCategory), () => _settings.RememberLastCategory = value, nameof(RememberLastCategory));
    }

    /// <summary>0 = Low, 1 = Balanced, 2 = High (same order as the dropdown).</summary>
    public int ThumbnailQualityIndex
    {
        get => (int)_settings.ThumbnailQuality;
        set
        {
            if (!Enum.IsDefined(typeof(ThumbnailQuality), value)) return;
            Commit(nameof(AppSettings.ThumbnailQuality), () => _settings.ThumbnailQuality = (ThumbnailQuality)value, nameof(ThumbnailQualityIndex));
        }
    }

    /// <summary>Server-side Workshop backend URL. No Telegram tokens or API hashes are stored here.</summary>
    public string WorkshopServerUrl
    {
        get => _settings.WorkshopApiUrl;
        set
        {
            var normalized = WorkshopService.NormalizeBaseUrl(value);
            if (string.Equals(_settings.WorkshopApiUrl, normalized, StringComparison.OrdinalIgnoreCase))
            {
                OnPropertyChanged(nameof(WorkshopServerUrl));
                return;
            }
            Commit(nameof(AppSettings.WorkshopApiUrl), () => _settings.WorkshopApiUrl = normalized, nameof(WorkshopServerUrl));
        }
    }

    public string CacheInfoText
    {
        get => _cacheInfoText;
        private set => SetField(ref _cacheInfoText, value);
    }

    public string LibraryCountText
    {
        get => _libraryCountText;
        private set => SetField(ref _libraryCountText, value);
    }

    // ---------------- About ----------------
    public string AppName => "m4xmudovv";

    public Version AppVersion => Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0, 0);

    public string VersionText => $"{AppVersion.Major}.{AppVersion.Minor}.{AppVersion.Build}";

    public string ArchitectureText =>
        $"{RuntimeInformation.OSDescription.Trim()} • system {RuntimeInformation.OSArchitecture} • app {RuntimeInformation.ProcessArchitecture}";

    public string UpdateStatusText
    {
        get => _updateStatusText;
        private set => SetField(ref _updateStatusText, value);
    }

    public string LicenseText => LocalizationService.T("about.license.body");

    public string AcknowledgementsText => LocalizationService.T("about.credits.body");

    // ---------------- Refresh helpers (called by the main window) ----------------
    /// <summary>Recomputes the cache size and library counts; call when the Settings page opens or the library changes.</summary>
    public void Refresh()
    {
        RefreshStartupState();
        RefreshLibrary();
        RefreshCache();
    }

    public void RefreshLibrary()
    {
        var (total, images, videos) = _libraryStats();
        LibraryCountText = total == 1
            ? LocalizationService.F("vm.libraryCountOne", total, images, videos)
            : LocalizationService.F("vm.libraryCount", total, images, videos);
    }

    public void RefreshCache()
    {
        // Enumerating every cached thumbnail can take a moment with a large library, so it never runs on the UI thread.
        var version = ++_cacheRefreshVersion;
        _ = RefreshCacheAsync(version);
    }

    private int _cacheRefreshVersion;

    private async System.Threading.Tasks.Task RefreshCacheAsync(int version)
    {
        var (files, bytes) = await System.Threading.Tasks.Task.Run(() => _thumbnails.GetCacheStats());
        if (version != _cacheRefreshVersion) return;   // a newer refresh (or a clear) superseded this one
        CacheInfoText = files == 0
            ? LocalizationService.T("vm.cache.empty")
            : LocalizationService.F("vm.cache.info", FormatBytes(bytes), FileCount(files));
    }

    /// <summary>The main window changed a setting itself (e.g. the Volume slider): refresh the page and save, without re-applying it.</summary>
    public void NotifyChangedExternally(string settingName)
    {
        switch (settingName)
        {
            case nameof(AppSettings.DefaultVolume):
                OnPropertyChanged(nameof(DefaultVolumePercent));
                OnPropertyChanged(nameof(DefaultVolumeText));
                break;
            case nameof(AppSettings.DefaultSpeed):
                OnPropertyChanged(nameof(DefaultSpeedTag));
                break;
        }
        _service.ScheduleSave();
    }

    // ---------------- Commands ----------------
    private async System.Threading.Tasks.Task ClearCacheAsync()
    {
        _cacheRefreshVersion++;   // discard any in-flight stats read
        CacheInfoText = LocalizationService.T("vm.cache.clearing");
        var (files, bytes) = await System.Threading.Tasks.Task.Run(() => _thumbnails.ClearCache());
        CacheInfoText = files == 0
            ? LocalizationService.T("vm.cache.clearedEmpty")
            : LocalizationService.F("vm.cache.cleared", FileCount(files), FormatBytes(bytes));
        AppLog.Info($"Thumbnail cache cleared: {files} files, {bytes} bytes.");
    }

    private async System.Threading.Tasks.Task CheckForUpdatesAsync()
    {
        SetUpdateStatus("update.checking");
        try
        {
            var result = await UpdateChecker.CheckAsync(_settings.UpdateFeedUrl, AppVersion);
            switch (result.Status)
            {
                case UpdateCheckStatus.Available:
                    var message = LocalizationService.F("update.available", result.Version, result.Detail);
                    if (!string.IsNullOrWhiteSpace(result.Link))
                        message += LocalizationService.F("update.download", result.Link);
                    SetUpdateStatusLiteral(message);
                    break;
                case UpdateCheckStatus.UpToDate:
                    SetUpdateStatus("update.upToDate", result.Version);
                    break;
                case UpdateCheckStatus.NoSource:
                    SetUpdateStatus("update.noSource", result.Version);
                    break;
                case UpdateCheckStatus.InvalidUrl:
                    SetUpdateStatus("update.invalidUrl");
                    break;
                case UpdateCheckStatus.InvalidVersion:
                    SetUpdateStatus("update.invalidVersion");
                    break;
                case UpdateCheckStatus.ServerUnreachable:
                    SetUpdateStatus("update.serverUnreachable", result.Detail ?? string.Empty);
                    break;
                case UpdateCheckStatus.Timeout:
                    SetUpdateStatus("update.timeout");
                    break;
                default:
                    SetUpdateStatus("update.invalidJson");
                    break;
            }
        }
        catch (Exception ex)
        {
            SetUpdateStatus("update.failed", ex.Message);
        }
    }

    /// <summary>Re-renders every text this page owns after the UI language changed.</summary>
    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(HoverDelayText));
        OnPropertyChanged(nameof(DefaultVolumeText));
        OnPropertyChanged(nameof(LicenseText));
        OnPropertyChanged(nameof(AcknowledgementsText));
        RefreshLibrary();
        RefreshCache();
        // A composed "update available" line has no catalog key; leave it as it is instead of blanking it.
        if (!string.IsNullOrEmpty(_updateStatusKey))
            UpdateStatusText = LocalizationService.F(_updateStatusKey, _updateStatusArgs);
    }

    private void SetUpdateStatus(string key, params object?[] args)
    {
        _updateStatusKey = key;
        _updateStatusArgs = args;
        UpdateStatusText = LocalizationService.F(key, args);
    }

    private void SetUpdateStatusLiteral(string text)
    {
        _updateStatusKey = string.Empty;
        _updateStatusArgs = [];
        UpdateStatusText = text;
    }

    private static string FileCount(int files) => files == 1
        ? LocalizationService.T("vm.cache.fileOne")
        : LocalizationService.F("vm.cache.files", files);

    // ---------------- Plumbing ----------------
    private void Commit(string settingName, Action write, params string[] changedProperties)
    {
        write();
        foreach (var property in changedProperties) OnPropertyChanged(property);
        _service.ScheduleSave();
        SettingChanged?.Invoke(settingName);
    }

    private static string FormatBytes(long bytes) =>
        bytes >= 1024L * 1024 ? $"{bytes / 1024d / 1024d:0.0} MB" : $"{Math.Max(1, bytes / 1024d):0} KB";
}
