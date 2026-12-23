using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using m4xmudovv.Linux.Services;
using m4xmudovv.Models;
using m4xmudovv.Services;
using m4xmudovv.ViewModels;

namespace m4xmudovv.Linux.ViewModels;

/// <summary>
/// Avalonia counterpart of the WPF main window. The class is split into partial files that mirror the
/// Windows files (core / navigation / collections / settings / about) so the two shells stay in sync.
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly LinuxSettingsService _settingsService;
    private readonly AppSettings _settings;
    private readonly LibraryData _library;
    private readonly WallpaperLibraryStore _libraryStore;
    private readonly ILinuxWallpaperHost _host;
    private readonly WallpaperImportService _importService = new();
    private readonly WorkshopService _workshopService;
    internal readonly LinuxThumbnailService ThumbnailService = new();

    // Apply and Stop both mutate the host state; serialise them so a Stop clicked during an apply wins.
    private readonly SemaphoreSlim _operationGate = new(1, 1);

    private WallpaperItem? _selectedWallpaper;
    private WallpaperItem? _activeWallpaper;
    private Playlist? _selectedPlaylist;
    private string _statusText = "Ready to preview";
    private bool _isBusy;

    public MainViewModel(
        LinuxSettingsService settingsService,
        WallpaperLibraryStore libraryStore,
        ILinuxWallpaperHost wallpaperHost)
    {
        _settingsService = settingsService;
        _settings = settingsService.Settings;
        _libraryStore = libraryStore;
        _host = wallpaperHost;
        _workshopService = new WorkshopService(_settings.WorkshopApiUrl);

        _library = _libraryStore.Load();
        Wallpapers = new ObservableCollection<WallpaperItem>(_library.Wallpapers);
        Playlists = new ObservableCollection<Playlist>(_library.Playlists);
        VisibleWallpapers = new ObservableCollection<WallpaperItem>();
        Favorites = new ObservableCollection<WallpaperItem>();
        PlaylistWallpapers = new ObservableCollection<WallpaperItem>();
        Capabilities = wallpaperHost.Capabilities;

        var organized = false;
        foreach (var wallpaper in Wallpapers)
        {
            var detectedType = WallpaperImportService.DetectType(wallpaper.FilePath);
            if (wallpaper.Type == detectedType) continue;
            wallpaper.Type = detectedType;
            organized = true;
        }
        if (organized) SaveLibrary();

        ApplyCommand = new AsyncRelayCommand(ApplySelectedAsync);
        StopCommand = new AsyncRelayCommand(StopAsync);
        RemoveCommand = new RelayCommand(RemoveSelected, () => _selectedWallpaper is not null);
        CheckUpdatesCommand = new AsyncRelayCommand(CheckForUpdatesAsync);
        ToggleFavoriteCommand = new RelayCommand(ToggleSelectedFavorite, () => _selectedWallpaper is not null);

        BuildNavigation();
        BuildSettingsBindings();
        BuildCollections();
        BuildAbout();

        if (_settings.LastSelectedPath is { } last)
            _selectedWallpaper = Wallpapers.FirstOrDefault(item => SamePath(item.FilePath, last));
        _selectedWallpaper ??= Wallpapers.FirstOrDefault();

        RebuildVisibleWallpapers();
        RebuildFavorites();
        RebuildPlaylists();
        RefreshCounts();
        ShowWallpapers(silent: true);
    }

    public AppSettings Settings => _settingsService.Settings;

    public ObservableCollection<WallpaperItem> Wallpapers { get; }
    public ObservableCollection<WallpaperItem> VisibleWallpapers { get; }
    public ObservableCollection<WallpaperItem> Favorites { get; }
    public ObservableCollection<Playlist> Playlists { get; }
    public ObservableCollection<WallpaperItem> PlaylistWallpapers { get; }

    public LinuxCapabilities Capabilities { get; }

    public string CapabilitySummary => string.IsNullOrEmpty(Capabilities.SessionType)
        ? $"{Capabilities.BackendName} · Linux"
        : $"{Capabilities.BackendName} · {char.ToUpperInvariant(Capabilities.SessionType[0])}{Capabilities.SessionType[1..]}";

    public string CapabilityDetail => Capabilities.Limitation ?? Capabilities.Summary;

    public WallpaperItem? SelectedWallpaper
    {
        get => _selectedWallpaper;
        set
        {
            if (ReferenceEquals(_selectedWallpaper, value)) return;
            _selectedWallpaper = value;
            _settings.LastSelectedPath = value?.FilePath;
            _settingsService.ScheduleSave();
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(IsSelectedVideo));
            OnPropertyChanged(nameof(SelectedTitle));
            OnPropertyChanged(nameof(SelectedPath));
            OnPropertyChanged(nameof(SelectedType));
            OnPropertyChanged(nameof(SelectedTypeLine));
            OnPropertyChanged(nameof(SelectedResolution));
            OnPropertyChanged(nameof(SelectedDuration));
            OnPropertyChanged(nameof(SelectedFileSize));
            OnPropertyChanged(nameof(IsSelectedFavorite));
            ((RelayCommand)RemoveCommand).RaiseCanExecuteChanged();
            ((RelayCommand)ToggleFavoriteCommand).RaiseCanExecuteChanged();
            _ = RefreshMetadataAsync(value);
        }
    }

    public bool HasSelection => _selectedWallpaper is not null;

    /// <summary>True when a wallpaper is actually on the desktop; selection alone does not activate one.</summary>
    public bool IsWallpaperActive => _activeWallpaper is not null;

    public bool IsSelectedVideo => _selectedWallpaper?.Type == WallpaperType.Video;

    public string SelectedTitle => _selectedWallpaper?.Title ?? "No wallpaper selected";
    public string SelectedPath => _selectedWallpaper?.FilePath ?? "Import a wallpaper to begin";
    public string SelectedType => _selectedWallpaper?.TypeLabel ?? string.Empty;
    public string SelectedTypeLine => _selectedWallpaper?.Type switch
    {
        WallpaperType.Video => "LOCAL VIDEO · ready for playback",
        WallpaperType.Html => "LOCAL HTML · preview unavailable on Linux",
        WallpaperType.Image => "LOCAL IMAGE · static preview",
        _ => "Import a wallpaper to begin"
    };
    public string SelectedResolution => _selectedMetadata.Resolution;
    public string SelectedDuration => _selectedMetadata.Duration;
    public string SelectedFileSize => _selectedMetadata.FileSize;

    public string StatusText
    {
        get => _statusText;
        set { if (_statusText == value) return; _statusText = value; OnPropertyChanged(); }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set { if (_isBusy == value) return; _isBusy = value; OnPropertyChanged(); }
    }

    public string[] FitModes { get; } = ["Fill", "Fit", "Stretch", "Center", "Span across monitors"];

    public string SelectedFitMode
    {
        get => Settings.LastFitMode is "Fit" or "Stretch" or "Center" or "Span" ? Settings.LastFitMode : "Fill";
        set
        {
            var normalized = value == "Span across monitors" ? "Span" : value;
            if (Settings.LastFitMode == normalized) return;
            Settings.LastFitMode = normalized;
            _settingsService.ScheduleSave();
            OnPropertyChanged();
        }
    }

    public double Volume
    {
        get => Settings.DefaultVolume;
        set
        {
            if (Math.Abs(Settings.DefaultVolume - value) < 0.001) return;
            Settings.DefaultVolume = Math.Clamp(value, 0, 1);
            _settingsService.ScheduleSave();
            OnPropertyChanged();
            OnPropertyChanged(nameof(VolumeText));
            OnPropertyChanged(nameof(DefaultVolumePercent));
            OnPropertyChanged(nameof(DefaultVolumeText));
        }
    }

    public string VolumeText => $"{Math.Round(Settings.DefaultVolume * 100)}%";

    public double Speed
    {
        get => Settings.DefaultSpeed;
        set
        {
            if (Math.Abs(Settings.DefaultSpeed - value) < 0.001) return;
            Settings.DefaultSpeed = Math.Clamp(value, 0.25, 4);
            _settingsService.ScheduleSave();
            OnPropertyChanged();
            OnPropertyChanged(nameof(DefaultSpeedTag));
        }
    }

    public RelayCommand RemoveCommand { get; }
    public AsyncRelayCommand ApplyCommand { get; }
    public AsyncRelayCommand StopCommand { get; }
    public AsyncRelayCommand CheckUpdatesCommand { get; }
    public RelayCommand ToggleFavoriteCommand { get; }

    public async Task InitializeAsync()
    {
        if (_category == LibraryCategory.Workshop)
            await LoadWorkshopAsync(reset: true);
        await RefreshMetadataAsync(_selectedWallpaper);
        foreach (var item in Wallpapers) _ = LoadThumbnailAsync(item);
        foreach (var playlist in Playlists) RefreshPlaylistCover(playlist);

        if (Settings.RestoreAppState && Settings.LastAppliedWallpaperPath is { } lastPath)
        {
            var item = Wallpapers.FirstOrDefault(w => SamePath(w.FilePath, lastPath));
            if (item is not null && File.Exists(item.FilePath))
            {
                SelectedWallpaper = item;
                await ApplyAsync(item, announce: false);
            }
        }
    }

    public async Task AddFilesAsync(IEnumerable<string> paths)
    {
        var added = 0;
        var skipped = 0;
        foreach (var path in paths.Where(File.Exists))
        {
            // Anything unknown would be stored as an image and fail later; skip it like the Windows importer.
            if (!_importService.IsSupported(path)) { skipped++; continue; }
            if (Wallpapers.Any(item => SamePath(item.FilePath, path))) continue;
            var item = _importService.CreateItem(path);
            Wallpapers.Add(item);
            _ = LoadThumbnailAsync(item);
            added++;
        }

        if (added == 0)
        {
            StatusText = skipped > 0
                ? "Those files are not supported wallpapers."
                : "Those files are already in the library.";
            return;
        }

        SaveLibrary();
        RebuildVisibleWallpapers();
        RebuildFavorites();
        RefreshCounts();
        SelectedWallpaper ??= Wallpapers[^1];
        StatusText = $"Added {added} wallpaper{(added == 1 ? "" : "s")}." +
                     (skipped > 0 ? $" Skipped {skipped} unsupported file{(skipped == 1 ? "" : "s")}." : string.Empty);
        await Task.CompletedTask;
    }

    private async Task ApplySelectedAsync()
    {
        if (_selectedWallpaper is null)
        {
            StatusText = "Select a wallpaper first.";
            return;
        }
        await ApplyAsync(_selectedWallpaper, announce: true);
    }

    private async Task ApplyAsync(WallpaperItem item, bool announce)
    {
        if (IsBusy) return;

        await _operationGate.WaitAsync();
        try
        {
            if (IsBusy) return;
            IsBusy = true;

            var options = new WallpaperApplyOptions(
                WallpaperApplyOptions.ParseFitMode(Settings.LastFitMode),
                Settings.DefaultSpeed,
                Settings.MutePreviewsByDefault ? 0 : Settings.DefaultVolume);

            StatusText = $"Applying “{item.Title}”…";
            var result = await _host.ApplyAsync(item, options);
            StatusText = result.Message;

            if (result.Success)
            {
                _activeWallpaper = item;
                OnPropertyChanged(nameof(IsWallpaperActive));
                foreach (var wallpaper in Wallpapers) wallpaper.IsActive = ReferenceEquals(wallpaper, item);
                Settings.LastAppliedWallpaperPath = item.FilePath;
                Settings.LastAppliedFitMode = Settings.LastFitMode;
                Settings.LastAppliedSpeed = Settings.DefaultSpeed;
                _settingsService.ScheduleSave();
            }
            else if (!announce)
            {
                AppLog.Warn($"Last wallpaper could not be restored: {result.Message}");
            }
        }
        finally
        {
            IsBusy = false;
            _operationGate.Release();
        }
    }

    private async Task StopAsync()
    {
        // Wait for an apply that is already running, then stop it. Without this a Stop during an apply could
        // be overwritten when the apply finishes and restores LastAppliedWallpaperPath.
        await _operationGate.WaitAsync();
        IsBusy = true;
        try
        {
            await _host.StopAsync();
            _activeWallpaper = null;
            OnPropertyChanged(nameof(IsWallpaperActive));
            foreach (var wallpaper in Wallpapers) wallpaper.IsActive = false;
            Settings.LastAppliedWallpaperPath = null;
            _settingsService.ScheduleSave();
            StatusText = "Wallpaper playback stopped. A static desktop image stays until you change it.";
        }
        finally
        {
            IsBusy = false;
            _operationGate.Release();
        }
    }

    private void RemoveSelected()
    {
        if (_selectedWallpaper is null) return;
        var removed = _selectedWallpaper;
        Wallpapers.Remove(removed);
        foreach (var playlist in Playlists)
        {
            if (playlist.Contains(removed.FilePath))
            {
                playlist.Items.RemoveAll(path => SamePath(path, removed.FilePath));
                playlist.RaiseContentChanged();
            }
        }
        if (SamePath(Settings.LastAppliedWallpaperPath ?? string.Empty, removed.FilePath))
            Settings.LastAppliedWallpaperPath = null;
        if (ReferenceEquals(_activeWallpaper, removed)) _activeWallpaper = null;
        OnPropertyChanged(nameof(IsWallpaperActive));

        SaveLibrary();
        RebuildVisibleWallpapers();
        RebuildFavorites();
        RebuildPlaylists();
        RefreshCounts();
        SelectedWallpaper = Wallpapers.FirstOrDefault();
        StatusText = $"Removed “{removed.Title}” from the library.";
    }

    private async Task CheckForUpdatesAsync()
    {
        var version = typeof(MainViewModel).Assembly.GetName().Version ?? new Version(3, 3, 2);
        var result = await UpdateChecker.CheckAsync(Settings.UpdateFeedUrl, version);
        var message = UpdateChecker.Describe(result);
        UpdateStatusText = message;
        StatusText = message;
    }

    private async Task LoadThumbnailAsync(WallpaperItem item)
    {
        if (item.Thumbnail is not null) return;
        try
        {
            var bitmap = await ThumbnailService.LoadAsync(item);
            if (bitmap is null) return;
            item.Thumbnail = bitmap;
            foreach (var playlist in Playlists.Where(p => p.Contains(item.FilePath)))
                RefreshPlaylistCover(playlist);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not load a thumbnail for '{item.FilePath}'.", ex);
        }
    }

    internal void SaveLibrary()
    {
        if (_libraryStore.Save(Wallpapers, Playlists)) return;
        // Edits would otherwise appear to succeed and vanish on restart.
        AppLog.Warn("The wallpaper library could not be saved to disk.");
        StatusText = "Could not save the library to disk. Check free space and folder permissions.";
    }

    internal static bool SamePath(string a, string b) => PathIdentity.Same(a, b);
}
