using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using m4xmudovv.Models;
using m4xmudovv.Services;

namespace m4xmudovv;

/// <summary>
/// Workshop: a Wallpaper Engine-style Telegram catalog served by the secure backend.
/// Browsing fetches paged metadata and small cached thumbnails; originals are downloaded only for
/// the selected wallpaper and then become normal library items using the existing apply flow.
/// </summary>
public partial class MainWindow
{
    private const int WorkshopPageSize = 24;
    private readonly WorkshopService _workshopService;
    private readonly ObservableCollection<WorkshopItem> _workshopItems = new();
    private readonly DispatcherTimer _workshopTimer = new();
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
    private DateTimeOffset _workshopLastLoadedAt = DateTimeOffset.MinValue;

    private void InitializeWorkshop()
    {
        WorkshopItems.ItemsSource = _workshopItems;
        _workshopTimer.Interval = TimeSpan.FromMinutes(2);
        _workshopTimer.Tick += async (_, _) => await AutoRefreshWorkshopAsync();
        _workshopTimer.Start();
        UpdateDetailsPanelVisibility();
    }

    private void CleanupWorkshop()
    {
        _workshopTimer.Stop();
        _workshopService.Dispose();
    }

    private void ResetWorkshopState()
    {
        _workshopRequestVersion++;
        _workshopItems.Clear();
        _selectedWorkshopItem = null;
        _workshopLoaded = false;
        _workshopLoading = false;
        _workshopHasMore = false;
        _workshopTotal = 0;
        _workshopNextPage = 0;
        _workshopQuery = string.Empty;
        _workshopErrorMessage = null;
        _workshopVersion = null;
        _workshopLastLoadedAt = DateTimeOffset.MinValue;
        UpdateWorkshopSelectionVisuals();
        UpdateWorkshopButtons();
        UpdateWorkshopMessageState();
        UpdateDetailsPanelVisibility();
        UpdateItemCountText();
    }

    private void OnSearchDebounced()
    {
        if (_category == LibraryCategory.Workshop)
            _ = LoadWorkshopAsync(reset: true);
        else
            RefreshLibraryView();
    }

    private void OnWorkshopCategoryEntered()
    {
        _selectedWorkshopItem = null;
        UpdateWorkshopSelectionVisuals();
        if (_selectedWallpaper is not null) ClearSelection();
        else UpdateDetailsPanelVisibility();
        RefreshLibraryView();
        UpdateItemCountText();
        var query = (SearchBox?.Text ?? string.Empty).Trim();
        if (!_workshopLoaded || _workshopErrorMessage is not null ||
            !string.Equals(_workshopQuery, query, StringComparison.OrdinalIgnoreCase))
            _ = LoadWorkshopAsync(reset: true);
        else
            UpdateWorkshopMessageState();
    }

    // ======================================================================================
    //  Catalog loading / searching / paging
    // ======================================================================================

    private async Task LoadWorkshopAsync(bool reset, bool forceRefresh = false)
    {
        var page = reset ? 0 : _workshopNextPage;
        var query = _category == LibraryCategory.Workshop
            ? (SearchBox?.Text ?? string.Empty).Trim()
            : _workshopQuery;
        var version = ++_workshopRequestVersion;
        _workshopLoading = true;
        _workshopQuery = query;
        _workshopErrorMessage = null;
        if (reset)
        {
            _workshopItems.Clear();
            _selectedWorkshopItem = null;
            UpdateWorkshopSelectionVisuals();
        }
        UpdateWorkshopButtons();
        UpdateWorkshopMessageState();

        try
        {
            var result = await _workshopService.GetPageAsync(page, WorkshopPageSize, query, forceRefresh, _lifetime.Token);
            if (version != _workshopRequestVersion || _lifetime.IsCancellationRequested) return;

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
            _workshopLastLoadedAt = DateTimeOffset.UtcNow;

            if (result.Status is { Configured: false } && _workshopItems.Count == 0)
                _workshopErrorMessage = LocalizationService.T("workshop.error.notConfigured");
            else if (result.Status?.LastError is { Length: > 0 } backendError &&
                     _workshopItems.Count == 0 && result.Total == 0)
                _workshopErrorMessage = MapBackendStatusError(backendError);

            if (_workshopErrorMessage is null)
                SetStatus("status.workshopLoaded", _workshopTotal);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            if (version != _workshopRequestVersion) return;
            _workshopErrorMessage = MapWorkshopError(ex);
            AppLog.Warn($"Workshop catalog could not be loaded: {ex.Message}", ex);
            SetStatus("status.workshopFailed", _workshopErrorMessage);
        }
        finally
        {
            if (version == _workshopRequestVersion)
            {
                _workshopLoading = false;
                UpdateWorkshopButtons();
                UpdateWorkshopMessageState();
                UpdateDetailsPanelVisibility();
                UpdateItemCountText();
            }
        }
    }

    private async Task LoadWorkshopThumbnailAsync(WorkshopItem item)
    {
        if (item.Thumbnail is not null) return;
        try
        {
            var path = await _workshopService.EnsureThumbnailAsync(item, _lifetime.Token);
            if (path is null || _lifetime.IsCancellationRequested) return;
            var image = await LoadWorkshopImageAsync(path, _lifetime.Token);
            if (image is null || _lifetime.IsCancellationRequested) return;
            if (!_workshopItems.Contains(item)) return;
            item.Thumbnail = image;
            if (ReferenceEquals(item, _selectedWorkshopItem)) PopulateWorkshopDetails();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Warn($"Workshop thumbnail could not be loaded for '{item.Title}'.", ex);
        }
    }

    private static async Task<ImageSource?> LoadWorkshopImageAsync(string path, CancellationToken cancellationToken)
    {
        return await Task.Run(() =>
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.DecodePixelWidth = 640;
                image.UriSource = new Uri(path, UriKind.Absolute);
                image.EndInit();
                image.Freeze();
                return (ImageSource?)image;
            }
            catch (Exception)
            {
                return null;
            }
        }, cancellationToken);
    }

    private void UpdateWorkshopButtons()
    {
        if (WorkshopLoadMoreButton is null || WorkshopRefreshButton is null) return;
        WorkshopLoadMoreButton.Visibility = _workshopHasMore && !_workshopLoading ? Visibility.Visible : Visibility.Collapsed;
        WorkshopRefreshButton.IsEnabled = !_workshopLoading;
    }

    private void UpdateWorkshopMessageState()
    {
        if (WorkshopMessagePanel is null) return;
        if (_workshopLoading && _workshopItems.Count == 0)
        {
            ShowWorkshopMessage("workshop.loading", string.Empty, retry: false);
            return;
        }
        if (_workshopErrorMessage is not null && _workshopItems.Count == 0)
        {
            ShowWorkshopMessage("workshop.error.title", _workshopErrorMessage, retry: true);
            return;
        }
        if (_workshopItems.Count == 0)
        {
            var query = (SearchBox?.Text ?? string.Empty).Trim();
            if (query.Length > 0)
                ShowWorkshopMessage("library.noResults.title", LocalizationService.T("library.noResults.body"), retry: false);
            else
                ShowWorkshopMessage("workshop.empty.title", LocalizationService.T("workshop.empty.body"), retry: false);
            return;
        }
        WorkshopMessagePanel.Visibility = Visibility.Collapsed;
    }

    private void ShowWorkshopMessage(string titleKey, string body, bool retry)
    {
        WorkshopMessageTitleText.Text = LocalizationService.T(titleKey);
        WorkshopMessageBodyText.Text = body;
        WorkshopMessageBodyText.Visibility = string.IsNullOrWhiteSpace(body) ? Visibility.Collapsed : Visibility.Visible;
        WorkshopRetryButton.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
        WorkshopMessagePanel.Visibility = Visibility.Visible;
    }

    private async void WorkshopLoadMore_OnClick(object sender, RoutedEventArgs e)
    {
        if (_workshopLoading || !_workshopHasMore) return;
        await LoadWorkshopAsync(reset: false);
    }

    private async void WorkshopRefresh_OnClick(object sender, RoutedEventArgs e)
    {
        if (_workshopLoading) return;
        SetStatus("status.workshopRefreshStarted");
        try
        {
            await _workshopService.RequestRefreshAsync(full: false, _lifetime.Token);
            await Task.Delay(600, _lifetime.Token);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            AppLog.Warn($"Workshop refresh request failed: {ex.Message}", ex);
        }
        if (_category == LibraryCategory.Workshop)
            await LoadWorkshopAsync(reset: true, forceRefresh: true);
    }

    private async void WorkshopRetry_OnClick(object sender, RoutedEventArgs e)
    {
        if (_workshopLoading) return;
        await LoadWorkshopAsync(reset: true, forceRefresh: true);
    }

    private async Task AutoRefreshWorkshopAsync()
    {
        if (_category != LibraryCategory.Workshop || _workshopLoading || !IsVisible ||
            WindowState == WindowState.Minimized) return;
        if (DateTimeOffset.UtcNow - _workshopLastLoadedAt < TimeSpan.FromMinutes(2)) return;
        if ((SearchBox?.Text ?? string.Empty).Trim().Length > 0) return;
        try
        {
            var page = await _workshopService.GetPageAsync(0, WorkshopPageSize, string.Empty, forceRefresh: true, _lifetime.Token);
            if (_category != LibraryCategory.Workshop || _workshopLoading) return;
            if (string.Equals(page.Version, _workshopVersion, StringComparison.Ordinal) && _workshopErrorMessage is null)
            {
                _workshopLastLoadedAt = DateTimeOffset.UtcNow;
                return;
            }
            await LoadWorkshopAsync(reset: true, forceRefresh: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Warn($"Automatic Workshop refresh failed: {ex.Message}", ex);
            _workshopLastLoadedAt = DateTimeOffset.UtcNow;
        }
    }

    // ======================================================================================
    //  Workshop cards + details panel
    // ======================================================================================

    private void WorkshopCard_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: WorkshopItem item }) SelectWorkshopItem(item);
    }

    private void SelectWorkshopItem(WorkshopItem item)
    {
        _selectedWorkshopItem = item;
        UpdateWorkshopSelectionVisuals();
        UpdateDetailsPanelVisibility();
        if (item.Thumbnail is null) _ = LoadWorkshopThumbnailAsync(item);
    }

    private void UpdateWorkshopSelectionVisuals()
    {
        foreach (var entry in _workshopItems)
            entry.IsSelected = ReferenceEquals(entry, _selectedWorkshopItem);
    }

    private void UpdateDetailsPanelVisibility()
    {
        if (LocalDetailsPanel is null || WorkshopDetailsPanel is null) return;
        var showWorkshop = _page == AppPage.Wallpapers && _category == LibraryCategory.Workshop;
        LocalDetailsPanel.Visibility = showWorkshop ? Visibility.Collapsed : Visibility.Visible;
        WorkshopDetailsPanel.Visibility = showWorkshop ? Visibility.Visible : Visibility.Collapsed;
        if (showWorkshop) PopulateWorkshopDetails();
    }

    private void PopulateWorkshopDetails()
    {
        if (WorkshopTitleText is null) return;
        var item = _selectedWorkshopItem;
        if (item is null)
        {
            WorkshopTitleText.Text = string.Empty;
            WorkshopTypeText.Text = LocalizationService.T("workshop.selectHint");
            WorkshopPreviewImage.Source = null;
            WorkshopPreviewImage.Visibility = Visibility.Collapsed;
            WorkshopPreviewPlaceholder.Text = LocalizationService.T("workshop.selectHint");
            WorkshopPreviewPlaceholder.Visibility = Visibility.Visible;
            WorkshopPreviewBadge.Visibility = Visibility.Collapsed;
            WorkshopDownloadButton.Visibility = Visibility.Collapsed;
            WorkshopDownloadStatusText.Visibility = Visibility.Collapsed;
            WorkshopFormatText.Text = "—";
            WorkshopSizeText.Text = "—";
            WorkshopDimensionsText.Text = "—";
            WorkshopDurationText.Text = "—";
            WorkshopFilenameText.Text = "—";
            WorkshopPublishedText.Text = "—";
            WorkshopTagsText.Text = "—";
            WorkshopChannelText.Text = "—";
            WorkshopCaptionText.Text = "—";
            return;
        }

        WorkshopTitleText.Text = item.Title;
        WorkshopTypeText.Text = $"{LocalizationService.T("details.type.workshop")} · {item.FormatSizeLabel}";
        if (item.Thumbnail is ImageSource image)
        {
            WorkshopPreviewImage.Source = image;
            WorkshopPreviewImage.Visibility = Visibility.Visible;
            WorkshopPreviewPlaceholder.Visibility = Visibility.Collapsed;
        }
        else
        {
            WorkshopPreviewImage.Source = null;
            WorkshopPreviewImage.Visibility = Visibility.Collapsed;
            WorkshopPreviewPlaceholder.Text = item.TypeLabel;
            WorkshopPreviewPlaceholder.Visibility = Visibility.Visible;
        }
        WorkshopPreviewBadgeText.Text = $"{item.TypeLabel} · {item.FormatSizeLabel}";
        WorkshopPreviewBadge.Visibility = Visibility.Visible;
        WorkshopFormatText.Text = item.FormatLabel;
        WorkshopSizeText.Text = item.SizeLabel;
        WorkshopDimensionsText.Text = item.DimensionsLabel;
        WorkshopDurationText.Text = item.DurationLabel;
        WorkshopFilenameText.Text = string.IsNullOrWhiteSpace(item.Filename) ? "—" : item.Filename;
        WorkshopPublishedText.Text = string.IsNullOrWhiteSpace(item.PublishedLabel) ? "—" : item.PublishedLabel;
        WorkshopTagsText.Text = string.IsNullOrWhiteSpace(item.TagsLabel) ? "—" : item.TagsLabel;
        var channel = string.IsNullOrWhiteSpace(item.Channel) ? AppLinks.TelegramChannelUsername : item.Channel;
        WorkshopChannelText.Text = "@" + channel;
        WorkshopCaptionText.Text = string.IsNullOrWhiteSpace(item.Caption) ? "—" : item.Caption;

        WorkshopDownloadButton.Visibility = Visibility.Visible;
        WorkshopDownloadButton.IsEnabled = !item.IsDownloading;
        WorkshopDownloadLabel.Text = LocalizationService.T(
            item.IsDownloading ? "workshop.downloading" : item.IsDownloaded ? "workshop.downloaded" : "workshop.download");
        UpdateWorkshopDownloadProgressText(item);
    }

    private void UpdateWorkshopDownloadProgressText(WorkshopItem item)
    {
        if (WorkshopDownloadStatusText is null) return;
        if (item.IsDownloading)
        {
            WorkshopDownloadStatusText.Text = $"{LocalizationService.T("workshop.downloading")} {item.DownloadProgressText}".Trim();
            WorkshopDownloadStatusText.Visibility = Visibility.Visible;
        }
        else if (item.IsDownloaded)
        {
            WorkshopDownloadStatusText.Text = LocalizationService.T("workshop.downloaded");
            WorkshopDownloadStatusText.Visibility = Visibility.Visible;
        }
        else
        {
            WorkshopDownloadStatusText.Visibility = Visibility.Collapsed;
        }
    }

    // ======================================================================================
    //  Selected wallpaper download -> normal library item
    // ======================================================================================

    private async void WorkshopDownload_OnClick(object sender, RoutedEventArgs e)
    {
        if (_selectedWorkshopItem is null)
        {
            SetStatus("status.workshopSelectFirst");
            return;
        }
        await DownloadWorkshopItemAsync(_selectedWorkshopItem);
    }

    private async void WorkshopCardDownload_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: WorkshopItem item }) return;
        SelectWorkshopItem(item);
        await DownloadWorkshopItemAsync(item);
    }

    private async Task DownloadWorkshopItemAsync(WorkshopItem item)
    {
        if (item.IsDownloading) return;
        item.IsDownloading = true;
        item.DownloadProgress = 0;
        if (ReferenceEquals(item, _selectedWorkshopItem)) PopulateWorkshopDetails();
        SetStatus("status.workshopDownloading", item.Title);
        var progress = new Progress<WorkshopDownloadProgress>(update =>
        {
            item.DownloadProgress = update.Fraction > 0
                ? update.Fraction
                : update.TotalBytes > 0 ? (double)update.BytesReceived / update.TotalBytes : 0;
            if (ReferenceEquals(item, _selectedWorkshopItem)) UpdateWorkshopDownloadProgressText(item);
        });

        try
        {
            var path = await _workshopService.DownloadAsync(item, null, progress, _lifetime.Token);
            if (_lifetime.IsCancellationRequested) return;
            if (!_importService.IsSupported(path))
                throw new WorkshopException($"Unsupported wallpaper format: {Path.GetExtension(path)}", "unsupported_format");

            var local = _wallpapers.FirstOrDefault(existing => SamePath(existing.FilePath, path));
            if (local is null)
            {
                local = _importService.CreateItem(path);
                local.Title = string.IsNullOrWhiteSpace(item.Title) ? local.Title : item.Title;
                _wallpapers.Add(local);
                SaveLibrary();
            }
            else if (!string.IsNullOrWhiteSpace(item.Title))
            {
                local.Title = item.Title;
                SaveLibrary();
            }

            item.IsDownloaded = true;
            item.LocalPath = path;
            await EnsureThumbnailAsync(local, _lifetime.Token);

            // Return to the normal library section so the existing Set as Wallpaper / preview controls apply.
            var targetCategory = local.Type == WallpaperType.Image ? LibraryCategory.Images : LibraryCategory.Videos;
            _category = targetCategory;
            UpdateCategoryChips();
            if (_settings.RememberLastCategory)
            {
                _settings.LastCategory = targetCategory;
                _settingsService.ScheduleSave();
            }
            _selectedWorkshopItem = null;
            UpdateWorkshopSelectionVisuals();
            RefreshLibraryView();
            SelectWallpaper(local);
            UpdateCount();
            SetStatus("status.workshopDownloaded", item.Title);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Warn($"Workshop download failed for '{item.Title}': {ex.Message}", ex);
            SetStatus("status.workshopDownloadFailed", item.Title, MapWorkshopError(ex));
        }
        finally
        {
            item.IsDownloading = false;
            if (ReferenceEquals(item, _selectedWorkshopItem)) PopulateWorkshopDetails();
        }
    }

    private static string MapWorkshopError(Exception exception)
    {
        var code = exception is WorkshopException workshop ? workshop.Code : string.Empty;
        return code switch
        {
            "telegram_not_configured" or "not_configured" => LocalizationService.T("workshop.error.notConfigured"),
            "server_unreachable" => LocalizationService.T("workshop.error.server_unreachable"),
            "timeout" => LocalizationService.T("workshop.error.timeout"),
            "gone" or "not_found" => LocalizationService.T("workshop.error.gone"),
            "invalid_response" => LocalizationService.T("workshop.error.invalid_response"),
            _ => LocalizationService.T("workshop.error.default")
        };
    }

    private static string MapBackendStatusError(string message)
    {
        if (message.Contains("not configured", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("missing TELEGRAM_", StringComparison.OrdinalIgnoreCase))
            return LocalizationService.T("workshop.error.notConfigured");
        if (message.Contains("not authorized", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("session", StringComparison.OrdinalIgnoreCase))
            return LocalizationService.T("workshop.error.auth");
        return message;
    }
}
