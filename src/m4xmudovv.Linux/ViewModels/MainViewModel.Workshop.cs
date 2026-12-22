using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using m4xmudovv.Models;
using m4xmudovv.Services;

namespace m4xmudovv.Linux.ViewModels;

/// <summary>
/// Linux shell port of the Workshop Telegram catalog. Uses the shared core <see cref="WorkshopService"/>
/// so no Telegram credentials or backend API logic live in the desktop app.
/// </summary>
public sealed partial class MainViewModel
{
    private const int WorkshopPageSize = 24;
    private readonly ObservableCollection<WorkshopItem> _workshopItems = new();
    private WorkshopItem? _selectedWorkshopItem;
    private bool _workshopLoaded;
    private bool _workshopLoading;
    private bool _workshopHasMore;
    private int _workshopTotal;
    private int _workshopNextPage;
    private int _workshopRequestVersion;
    private string _workshopQuery = string.Empty;
    private string? _workshopErrorMessage;
    private string? _workshopVersion;

    public ObservableCollection<WorkshopItem> WorkshopItems => _workshopItems;

    public AsyncRelayCommand LoadMoreWorkshopCommand { get; private set; } = null!;
    public AsyncRelayCommand RefreshWorkshopCommand { get; private set; } = null!;
    public AsyncRelayCommand RetryWorkshopCommand { get; private set; } = null!;
    public AsyncRelayCommand DownloadSelectedWorkshopCommand { get; private set; } = null!;

    private void BuildWorkshop()
    {
        LoadMoreWorkshopCommand = new AsyncRelayCommand(() => LoadWorkshopAsync(reset: false));
        RefreshWorkshopCommand = new AsyncRelayCommand(RefreshWorkshopAsync);
        RetryWorkshopCommand = new AsyncRelayCommand(() => LoadWorkshopAsync(reset: true, forceRefresh: true));
        DownloadSelectedWorkshopCommand = new AsyncRelayCommand(DownloadSelectedWorkshopAsync);
    }

    public bool IsWorkshopView => _page == ShellPage.Wallpapers && _category == LibraryCategory.Workshop;

    public bool IsWorkshopDetailsVisible => _page == ShellPage.Wallpapers && _category == LibraryCategory.Workshop;

    public bool IsLocalDetailsVisible => IsDetailsVisible && !IsWorkshopDetailsVisible;

    public bool HasWorkshopItems => _workshopItems.Count > 0;

    public bool ShowWorkshopMessage => _workshopItems.Count == 0;

    public bool ShowWorkshopRetry => !_workshopLoading && _workshopErrorMessage is not null;

    public bool ShowWorkshopLoadMore => _workshopHasMore && !_workshopLoading && _workshopItems.Count > 0;

    public string WorkshopCountText => _workshopTotal > 0
        ? $"{_workshopItems.Count} of {_workshopTotal} wallpapers"
        : "0 wallpapers";

    public string WorkshopMessageTitle { get; private set; } = "Loading Workshop…";

    public string WorkshopMessageBody { get; private set; } = string.Empty;

    // ---------------- Selected Workshop item details ----------------

    public WorkshopItem? SelectedWorkshopItem
    {
        get => _selectedWorkshopItem;
        set
        {
            if (ReferenceEquals(_selectedWorkshopItem, value)) return;
            if (_selectedWorkshopItem is not null) _selectedWorkshopItem.IsSelected = false;
            _selectedWorkshopItem = value;
            if (_selectedWorkshopItem is not null) _selectedWorkshopItem.IsSelected = true;
            OnPropertyChanged();
            NotifySelectedWorkshopChanged();
            if (value is not null && value.Thumbnail is null)
                _ = LoadWorkshopThumbnailAsync(value);
        }
    }

    public bool HasSelectedWorkshop => _selectedWorkshopItem is not null;

    public string SelectedWorkshopTitle => _selectedWorkshopItem?.Title ?? string.Empty;

    public string SelectedWorkshopTypeLine => _selectedWorkshopItem is null
        ? "Select a Workshop wallpaper to see its details and download it."
        : $"{_selectedWorkshopItem.TypeLabel} · {_selectedWorkshopItem.FormatSizeLabel}";

    public string SelectedWorkshopFormat => _selectedWorkshopItem?.FormatLabel ?? "—";

    public string SelectedWorkshopSize => _selectedWorkshopItem?.SizeLabel ?? "—";

    public string SelectedWorkshopDimensions => _selectedWorkshopItem?.DimensionsLabel ?? "—";

    public string SelectedWorkshopDuration => _selectedWorkshopItem?.DurationLabel ?? "—";

    public string SelectedWorkshopFilename => string.IsNullOrWhiteSpace(_selectedWorkshopItem?.Filename)
        ? "—"
        : _selectedWorkshopItem!.Filename;

    public string SelectedWorkshopPublished => string.IsNullOrWhiteSpace(_selectedWorkshopItem?.PublishedLabel)
        ? "—"
        : _selectedWorkshopItem!.PublishedLabel;

    public string SelectedWorkshopTags => string.IsNullOrWhiteSpace(_selectedWorkshopItem?.TagsLabel)
        ? "—"
        : _selectedWorkshopItem!.TagsLabel;

    public string SelectedWorkshopChannel
    {
        get
        {
            var channel = string.IsNullOrWhiteSpace(_selectedWorkshopItem?.Channel)
                ? AppLinks.TelegramChannelUsername
                : _selectedWorkshopItem!.Channel;
            return _selectedWorkshopItem is null ? "—" : "@" + channel;
        }
    }

    public string SelectedWorkshopCaption => string.IsNullOrWhiteSpace(_selectedWorkshopItem?.Caption)
        ? "—"
        : _selectedWorkshopItem!.Caption;

    public string SelectedWorkshopDownloadLabel => _selectedWorkshopItem?.IsDownloading == true
        ? "Downloading…"
        : _selectedWorkshopItem?.IsDownloaded == true ? "Downloaded" : "Download";

    public string SelectedWorkshopDownloadStatus
    {
        get
        {
            if (_selectedWorkshopItem is not { } item) return string.Empty;
            if (item.IsDownloading) return $"Downloading… {item.DownloadProgressText}";
            return item.IsDownloaded ? "Downloaded — added to library" : string.Empty;
        }
    }

    public bool HasSelectedWorkshopDownloadStatus =>
        _selectedWorkshopItem is { IsDownloading: true } or { IsDownloaded: true };

    private void NotifySelectedWorkshopChanged()
    {
        OnPropertyChanged(nameof(HasSelectedWorkshop));
        OnPropertyChanged(nameof(SelectedWorkshopTitle));
        OnPropertyChanged(nameof(SelectedWorkshopTypeLine));
        OnPropertyChanged(nameof(SelectedWorkshopFormat));
        OnPropertyChanged(nameof(SelectedWorkshopSize));
        OnPropertyChanged(nameof(SelectedWorkshopDimensions));
        OnPropertyChanged(nameof(SelectedWorkshopDuration));
        OnPropertyChanged(nameof(SelectedWorkshopFilename));
        OnPropertyChanged(nameof(SelectedWorkshopPublished));
        OnPropertyChanged(nameof(SelectedWorkshopTags));
        OnPropertyChanged(nameof(SelectedWorkshopChannel));
        OnPropertyChanged(nameof(SelectedWorkshopCaption));
        OnPropertyChanged(nameof(SelectedWorkshopDownloadLabel));
        OnPropertyChanged(nameof(SelectedWorkshopDownloadStatus));
        OnPropertyChanged(nameof(HasSelectedWorkshopDownloadStatus));
    }

    private void NotifyWorkshopState()
    {
        OnPropertyChanged(nameof(HasWorkshopItems));
        OnPropertyChanged(nameof(ShowWorkshopMessage));
        OnPropertyChanged(nameof(ShowWorkshopRetry));
        OnPropertyChanged(nameof(ShowWorkshopLoadMore));
        OnPropertyChanged(nameof(WorkshopCountText));
        OnPropertyChanged(nameof(WorkshopMessageTitle));
        OnPropertyChanged(nameof(WorkshopMessageBody));
        OnPropertyChanged(nameof(ItemCountText));
    }

    public void SelectWorkshopItem(WorkshopItem item) => SelectedWorkshopItem = item;

    private void OnWorkshopCategoryEntered()
    {
        OnPropertyChanged(nameof(IsWorkshopView));
        OnPropertyChanged(nameof(IsWorkshopDetailsVisible));
        OnPropertyChanged(nameof(IsLocalDetailsVisible));
        SelectedWorkshopItem = null;
        var query = _searchText.Trim();
        if (!_workshopLoaded || _workshopErrorMessage is not null ||
            !string.Equals(_workshopQuery, query, StringComparison.OrdinalIgnoreCase))
            _ = LoadWorkshopAsync(reset: true);
        else
            NotifyWorkshopState();
    }

    private void EnsureWorkshopLoaded()
    {
        if (_workshopLoading) return;
        if (!_workshopLoaded || _workshopErrorMessage is not null)
            _ = LoadWorkshopAsync(reset: true);
    }

    private async Task LoadWorkshopAsync(bool reset, bool forceRefresh = false)
    {
        var page = reset ? 0 : _workshopNextPage;
        var query = _category == LibraryCategory.Workshop ? _searchText.Trim() : _workshopQuery;
        var version = ++_workshopRequestVersion;
        _workshopLoading = true;
        _workshopQuery = query;
        _workshopErrorMessage = null;
        if (reset)
        {
            _workshopItems.Clear();
            SelectedWorkshopItem = null;
        }
        SetWorkshopMessage();
        NotifyWorkshopState();

        try
        {
            var result = await _workshopService.GetPageAsync(page, WorkshopPageSize, query, forceRefresh);
            if (version != _workshopRequestVersion) return;
            var known = new HashSet<string>(_workshopItems.Select(item => item.Id), StringComparer.Ordinal);
            foreach (var item in result.Items)
            {
                if (!known.Add(item.Id)) continue;
                _workshopItems.Add(item);
                _ = LoadWorkshopThumbnailAsync(item);
            }
            _workshopHasMore = result.HasMore;
            _workshopTotal = result.Total;
            _workshopNextPage = page + 1;
            _workshopLoaded = true;
            _workshopVersion = result.Version;

            if (result.Status is { Configured: false } && _workshopItems.Count == 0)
                _workshopErrorMessage = "The Workshop backend is not configured. Start the backend and configure its Telegram credentials.";
            else if (result.Status?.LastError is { Length: > 0 } backendError &&
                     _workshopItems.Count == 0 && result.Total == 0)
                _workshopErrorMessage = backendError;

            if (_workshopErrorMessage is null)
                StatusText = $"Workshop loaded: {_workshopTotal} wallpaper{(_workshopTotal == 1 ? "" : "s")}.";
        }
        catch (Exception ex)
        {
            if (version != _workshopRequestVersion) return;
            _workshopErrorMessage = MapWorkshopError(ex);
            StatusText = $"Workshop could not be loaded: {_workshopErrorMessage}";
            AppLog.Warn($"Workshop catalog could not be loaded: {ex.Message}", ex);
        }
        finally
        {
            if (version == _workshopRequestVersion)
            {
                _workshopLoading = false;
                SetWorkshopMessage();
                NotifyWorkshopState();
                RefreshCounts();
            }
        }
    }

    private void SetWorkshopMessage()
    {
        if (_workshopLoading && _workshopItems.Count == 0)
        {
            WorkshopMessageTitle = "Loading Workshop…";
            WorkshopMessageBody = string.Empty;
        }
        else if (_workshopErrorMessage is not null && _workshopItems.Count == 0)
        {
            WorkshopMessageTitle = "Workshop unavailable";
            WorkshopMessageBody = _workshopErrorMessage;
        }
        else if (_workshopItems.Count == 0)
        {
            if (_searchText.Trim().Length > 0)
            {
                WorkshopMessageTitle = "No wallpapers match your search";
                WorkshopMessageBody = "Try a different search term.";
            }
            else
            {
                WorkshopMessageTitle = "Workshop is empty";
                WorkshopMessageBody = "New Telegram wallpapers from the channel will appear here. Nothing is downloaded until you choose a wallpaper.";
            }
        }
    }

    private async Task LoadWorkshopThumbnailAsync(WorkshopItem item)
    {
        if (item.Thumbnail is not null) return;
        try
        {
            var path = await _workshopService.EnsureThumbnailAsync(item);
            if (path is null) return;
            var bitmap = await Task.Run(() =>
            {
                try { return new Bitmap(path); }
                catch (Exception) { return null; }
            });
            if (bitmap is null || !_workshopItems.Contains(item)) return;
            item.Thumbnail = bitmap;
            if (ReferenceEquals(item, _selectedWorkshopItem))
            {
                OnPropertyChanged(nameof(SelectedWorkshopItem));
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Workshop thumbnail could not be loaded for '{item.Title}'.", ex);
        }
    }

    private async Task RefreshWorkshopAsync()
    {
        if (_workshopLoading) return;
        StatusText = "Updating the Workshop catalog…";
        try
        {
            await _workshopService.RequestRefreshAsync();
            await Task.Delay(600);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Workshop refresh request failed: {ex.Message}", ex);
        }
        if (_category == LibraryCategory.Workshop)
            await LoadWorkshopAsync(reset: true, forceRefresh: true);
    }

    private async Task DownloadSelectedWorkshopAsync()
    {
        if (_selectedWorkshopItem is not { } item || item.IsDownloading) return;
        item.IsDownloading = true;
        item.DownloadProgress = 0;
        NotifySelectedWorkshopChanged();
        StatusText = $"Downloading “{item.Title}”…";
        var progress = new Progress<WorkshopDownloadProgress>(update =>
        {
            item.DownloadProgress = update.Fraction > 0
                ? update.Fraction
                : update.TotalBytes > 0 ? (double)update.BytesReceived / update.TotalBytes : 0;
            if (ReferenceEquals(item, _selectedWorkshopItem)) NotifySelectedWorkshopChanged();
        });
        try
        {
            var path = await _workshopService.DownloadAsync(item, null, progress);
            if (!_importService.IsSupported(path))
                throw new WorkshopException($"Unsupported wallpaper format: {Path.GetExtension(path)}", "unsupported_format");

            var local = Wallpapers.FirstOrDefault(existing => SamePath(existing.FilePath, path));
            if (local is null)
            {
                local = _importService.CreateItem(path);
                local.Title = string.IsNullOrWhiteSpace(item.Title) ? local.Title : item.Title;
                Wallpapers.Add(local);
                SaveLibrary();
            }
            item.IsDownloaded = true;
            item.LocalPath = path;
            await LoadThumbnailAsync(local);

            SetCategory(local.Type == WallpaperType.Image ? LibraryCategory.Images : LibraryCategory.Videos);
            SelectedWallpaper = local;
            RefreshCounts();
            StatusText = $"Downloaded “{item.Title}” and added it to your library.";
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Workshop download failed for '{item.Title}': {ex.Message}", ex);
            StatusText = $"Could not download “{item.Title}”: {MapWorkshopError(ex)}";
        }
        finally
        {
            item.IsDownloading = false;
            if (ReferenceEquals(item, _selectedWorkshopItem)) NotifySelectedWorkshopChanged();
        }
    }

    private static string MapWorkshopError(Exception exception)
    {
        var code = exception is WorkshopException workshop ? workshop.Code : string.Empty;
        return code switch
        {
            "telegram_not_configured" or "not_configured" =>
                "The Workshop backend is not configured. Start the backend and configure its Telegram credentials.",
            "server_unreachable" =>
                "The Workshop server is not reachable. Start the backend or check the server URL in Settings.",
            "timeout" => "The Workshop server took too long to answer. Try again.",
            "gone" or "not_found" => "This wallpaper was deleted from the Telegram channel.",
            "invalid_response" => "The Workshop server returned an invalid response.",
            _ => "The Workshop request failed. Check the backend and try again."
        };
    }
}
