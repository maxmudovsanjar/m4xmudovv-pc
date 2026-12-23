using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using m4xmudovv.Models;
using m4xmudovv.Services;
using m4xmudovv.Views;

namespace m4xmudovv;

/// <summary>
/// Page navigation plus the "collections" features: Favorites, Playlists and the wallpaper card menu
/// (Add to Favorites / Add to Playlist / Delete). Everything is stored through the existing
/// <see cref="Services.WallpaperLibraryStore"/> (library.json), never in a second storage.
/// </summary>
public partial class MainWindow
{
    private enum AppPage { Wallpapers, Favorites, Playlists, Settings, About }

    private readonly ObservableCollection<Playlist> _playlists = new();
    private readonly ObservableCollection<WallpaperItem> _favorites = new();           // live view of IsFavorite items (library order)
    private readonly ObservableCollection<WallpaperItem> _playlistWallpapers = new();  // wallpapers of the opened playlist
    private AppPage _page = AppPage.Wallpapers;
    private Playlist? _openPlaylist;
    private bool _favoritesDirty = true;   // _favorites must be rebuilt before it is shown
    private WallpaperItem? _draggedPlaylistItem;
    private Point _playlistDragStart;

    private static Visibility Vis(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    private static string Count(int count, string oneKey, string manyKey) =>
        count == 1 ? LocalizationService.T(oneKey) : LocalizationService.F(manyKey, count);
    private static bool SamePath(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // ======================================================================================
    //  Navigation (every destination has its own page and its own active state)
    // ======================================================================================

    private void NavWallpapers_OnClick(object sender, RoutedEventArgs e) => ShowPage(AppPage.Wallpapers);
    private void NavFavorites_OnClick(object sender, RoutedEventArgs e) => ShowPage(AppPage.Favorites);

    private void NavPlaylists_OnClick(object sender, RoutedEventArgs e)
    {
        _openPlaylist = null;   // the sidebar entry always lands on the list of playlists
        ShowPage(AppPage.Playlists);
    }


    private void NavSettings_OnClick(object sender, RoutedEventArgs e) => ShowPage(AppPage.Settings);
    private void NavAbout_OnClick(object sender, RoutedEventArgs e) => ShowPage(AppPage.About);
    private void BrowseWallpapers_OnClick(object sender, RoutedEventArgs e) => ShowPage(AppPage.Wallpapers);

    private void ShowLibraryPage() => ShowPage(AppPage.Wallpapers);
    private void ShowSettingsPage() => ShowPage(AppPage.Settings);

    private void ShowPage(AppPage page)
    {
        StopHoverPreview();
        _page = page;
        var wide = page is AppPage.Settings or AppPage.About;

        LibraryPage.Visibility = Vis(page == AppPage.Wallpapers);
        FavoritesPage.Visibility = Vis(page == AppPage.Favorites);
        PlaylistsPage.Visibility = Vis(page == AppPage.Playlists);
        SettingsPage.Visibility = Vis(page == AppPage.Settings);
        AboutPage.Visibility = Vis(page == AppPage.About);
        DetailsPage.Visibility = Vis(!wide);
        StatusBarPanel.Visibility = Vis(!wide);

        SetActive(NavWallpapersButton, page == AppPage.Wallpapers);
        SetActive(NavFavoritesButton, page == AppPage.Favorites);
        SetActive(NavPlaylistsButton, page == AppPage.Playlists);
        SetActive(NavSettingsButton, page == AppPage.Settings);
        SetActive(NavAboutButton, page == AppPage.About);
        UpdateDetailsPanelVisibility();

        switch (page)
        {
            case AppPage.Favorites: RefreshFavoritesView(); break;
            case AppPage.Playlists: RefreshPlaylistsView(); break;
            case AppPage.Settings: _settingsVm.Refresh(); RefreshMonitorRows(); break;
        }
        UpdateItemCountText();
    }


    private void UpdateItemCountText()
    {
        if (ItemCountText is null) return;
        ItemCountText.Text = _page switch
        {
            AppPage.Favorites => Count(_wallpapers.Count(w => w.IsFavorite), "noun.favorite.one", "noun.favorite.many"),
            AppPage.Playlists => _openPlaylist is null
                ? Count(_playlists.Count, "noun.playlist.one", "noun.playlist.many")
                : Count(_playlistWallpapers.Count, "noun.wallpaper.one", "noun.wallpaper.many"),
            _ when _category == LibraryCategory.Workshop => _workshopTotal > 0
                ? LocalizationService.F("count.workshop", _workshopItems.Count, _workshopTotal)
                : LocalizationService.T("count.zeroWallpapers"),
            _ => Count(WallpaperItems?.Items.Count ?? _wallpapers.Count, "noun.wallpaper.one", "noun.wallpaper.many")
        };
    }

    private void SaveLibrary()
    {
        if (!_libraryStore.Save(_wallpapers, _playlists))
            SetStatus("status.librarySaveFailed");
    }

    /// <summary>Loads the playlists that were saved next to the wallpapers (called from LoadLibrary).</summary>
    private void LoadPlaylists(IEnumerable<Playlist> saved)
    {
        foreach (var playlist in saved)
        {
            if (string.IsNullOrWhiteSpace(playlist.Name)) continue;
            playlist.Items = playlist.Items.Distinct(StringComparer.OrdinalIgnoreCase).ToList();   // never keep duplicates
            if (_settings.PlaylistOrders.TryGetValue(playlist.Id, out var savedOrder) && savedOrder.Count > 0)
            {
                var current = playlist.Items.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var ordered = savedOrder.Where(current.Contains).ToList();
                ordered.AddRange(playlist.Items.Where(path => !savedOrder.Contains(path, StringComparer.OrdinalIgnoreCase)));
                playlist.Items = ordered;
            }
            _playlists.Add(playlist);
        }
    }

    // ======================================================================================
    //  Favorites
    // ======================================================================================

    private void ToggleFavorite(WallpaperItem item)
    {
        item.IsFavorite = !item.IsFavorite;

        if (!_favoritesDirty)
        {
            if (!item.IsFavorite) _favorites.Remove(item);
            else if (!_favorites.Contains(item))
            {
                // keep library order: insert after the favorites that precede it in the library
                var index = 0;
                foreach (var wallpaper in _wallpapers)
                {
                    if (ReferenceEquals(wallpaper, item)) break;
                    if (wallpaper.IsFavorite) index++;
                }
                _favorites.Insert(Math.Min(index, _favorites.Count), item);
            }
        }

        SaveLibrary();
        UpdateFavoritesPageState();
        UpdateDetailsFavoriteGlyph();
        UpdateItemCountText();
        SetStatus(item.IsFavorite ? "status.favAdded" : "status.favRemoved", item.Title);
    }

    private void RefreshFavoritesView()
    {
        if (_favoritesDirty)
        {
            _favorites.Clear();
            foreach (var wallpaper in _wallpapers.Where(w => w.IsFavorite)) _favorites.Add(wallpaper);
            _favoritesDirty = false;
        }
        if (!ReferenceEquals(FavoriteItems.ItemsSource, _favorites)) FavoriteItems.ItemsSource = _favorites;
        UpdateFavoritesPageState();
    }

    private void UpdateFavoritesPageState()
    {
        if (FavoritesPage is null || _favoritesDirty) return;
        FavoritesEmptyPanel.Visibility = Vis(_favorites.Count == 0);
        FavoritesSubtitleText.Text = _favorites.Count == 0
            ? LocalizationService.T("favorites.subtitle")
            : LocalizationService.F("status.favoritesSubtitleCount", _favorites.Count);
    }

    private void UpdateDetailsFavoriteGlyph()
    {
        if (DetailsFavoriteButton is null) return;
        // EB52 = filled heart, EB51 = outline heart
        DetailsFavoriteButton.Content = _selectedWallpaper?.IsFavorite == true ? "\uEB52" : "\uEB51";
    }

    private void DetailsFavorite_OnClick(object sender, RoutedEventArgs e)
    {
        if (_selectedWallpaper is null)
        {
            SetStatus("status.selectFirst");
            return;
        }
        ToggleFavorite(_selectedWallpaper);
    }

    private void DetailsMore_OnClick(object sender, RoutedEventArgs e)
    {
        if (_selectedWallpaper is null)
        {
            SetStatus("status.selectFirst");
            return;
        }
        ShowWallpaperMenu(_selectedWallpaper, DetailsMoreButton);
    }

    // ======================================================================================
    //  Wallpaper card menu: Add to Favorites / Add to Playlist / Delete
    // ======================================================================================

    private void CardMenu_OnClick(object sender, RoutedEventArgs e)
    {
        // Each card's button has that card's wallpaper as its DataContext, so every menu acts on the right item.
        if (sender is Button { DataContext: WallpaperItem item } button) ShowWallpaperMenu(item, button);
    }

    private void ShowWallpaperMenu(WallpaperItem item, FrameworkElement target)
    {
        StopHoverPreview();
        var menu = NewMenu(target);
        menu.Items.Add(NewMenuItem(LocalizationService.T("common.rename"), "\uE70F", () => RenameWallpaper(item)));
        menu.Items.Add(NewMenuItem(LocalizationService.T(item.IsFavorite ? "menu.removeFavorite" : "menu.addFavorite"),
                                   item.IsFavorite ? "\uEB52" : "\uEB51", () => ToggleFavorite(item)));
        menu.Items.Add(NewMenuItem(LocalizationService.T("menu.addPlaylist"), "\uE710", () => AddToPlaylist(item)));
        if (_openPlaylist?.Contains(item.FilePath) == true)
        {
            var index = _openPlaylist.Items.FindIndex(path => SamePath(path, item.FilePath));
            var up = NewMenuItem(LocalizationService.T("menu.moveUp"), "\uE74A", () => MovePlaylistItem(item, -1));
            var down = NewMenuItem(LocalizationService.T("menu.moveDown"), "\uE74B", () => MovePlaylistItem(item, 1));
            up.IsEnabled = index > 0;
            down.IsEnabled = index >= 0 && index < _openPlaylist.Items.Count - 1;
            menu.Items.Add(up);
            menu.Items.Add(down);
        }
        menu.Items.Add(NewMenuItem(LocalizationService.T("common.delete"), "\uE74D", () => DeleteWallpaper(item), danger: true));
        menu.IsOpen = true;
    }

    private void RenameWallpaper(WallpaperItem item)
    {
        var name = AppDialogWindow.Prompt(this, LocalizationService.T("dialog.renameWallpaper.title"),
            LocalizationService.T("dialog.renameWallpaper.message"), item.Title, LocalizationService.T("common.rename"), _ => null);
        if (name is null || name == item.Title) return;
        item.Title = name;
        if (ReferenceEquals(item, _selectedWallpaper)) SelectedTitleText.Text = name;
        SaveLibrary();
        SetStatus("status.renamed", name);
    }

    private ContextMenu NewMenu(FrameworkElement target) => new()
    {
        Style = (Style)FindResource("CardContextMenu"),
        PlacementTarget = target,
        Placement = PlacementMode.Bottom,
        HorizontalOffset = target.ActualWidth - 218,   // right-align the menu under the three-dot button
        StaysOpen = false                              // closes on a click outside, on Esc, or after an action
    };

    private MenuItem NewMenuItem(string header, string glyph, Action action, bool danger = false)
    {
        var entry = new MenuItem
        {
            Header = header,
            Style = (Style)FindResource("CardMenuItem"),
            Icon = new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 15 }
        };
        if (danger) entry.Tag = "Danger";
        // Run after the menu has closed so a dialog never opens on top of a closing popup.
        entry.Click += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(action));
        return entry;
    }

    // ---------------- Add to Playlist ----------------

    private void AddToPlaylist(WallpaperItem item)
    {
        var choices = new ObservableCollection<DialogChoice>(_playlists.Select(playlist => new DialogChoice
        {
            Name = playlist.Name,
            Detail = playlist.CountText,
            Tag = playlist,
            IsChecked = playlist.Contains(item.FilePath)
        }));
        var message = _playlists.Count == 0
            ? LocalizationService.F("dialog.addPlaylist.empty", item.Title)
            : LocalizationService.F("dialog.addPlaylist.message", item.Title);

        var saved = AppDialogWindow.Choose(this, LocalizationService.T("dialog.addPlaylist.title"), message, choices,
            owner => CreatePlaylistChoice(owner, choices), LocalizationService.T("common.save"));
        if (!saved) return;

        int added = 0, removed = 0;
        foreach (var choice in choices)
        {
            var playlist = choice.Tag as Playlist;
            if (choice.IsNew)
            {
                if (!choice.IsChecked) continue;   // created in the dialog but left off: do not create it
                playlist = new Playlist { Name = choice.Name };
                _playlists.Add(playlist);
            }
            if (playlist is null) continue;

            var contains = playlist.Contains(item.FilePath);
            if (choice.IsChecked && !contains)       // never a duplicate entry in the same playlist
            {
                playlist.Items.Add(item.FilePath);
                added++;
            }
            else if (!choice.IsChecked && contains)
            {
                playlist.Items.RemoveAll(path => SamePath(path, item.FilePath));
                removed++;
            }
            playlist.RaiseContentChanged();
        }

        SaveLibrary();
        AfterPlaylistsChanged();
        switch (added, removed)
        {
            case (0, 0): SetStatus("status.playlistNoChanges"); break;
            case (_, 0): SetStatusLiteral(LocalizationService.F("status.playlistAdded",
                item.Title, Count(added, "noun.playlist.one", "noun.playlist.many"))); break;
            case (0, _): SetStatusLiteral(LocalizationService.F("status.playlistRemoved",
                item.Title, Count(removed, "noun.playlist.one", "noun.playlist.many"))); break;
            default: SetStatus("status.playlistUpdated", item.Title); break;
        }
    }

    private DialogChoice? CreatePlaylistChoice(Window owner, ObservableCollection<DialogChoice> choices)
    {
        var name = AppDialogWindow.Prompt(owner, LocalizationService.T("dialog.newPlaylist.title"),
            LocalizationService.T("dialog.newPlaylist.message"), string.Empty, LocalizationService.T("common.create"),
            text => ValidatePlaylistName(text, null, choices.Select(c => c.Name)));
        return name is null ? null : new DialogChoice { Name = name, Detail = LocalizationService.T("dialog.newPlaylist.title") };
    }

    // ---------------- Delete ----------------

    private void DeleteWallpaper(WallpaperItem item)
    {
        var inPlaylists = _playlists.Count(playlist => playlist.Contains(item.FilePath));
        var parts = new List<string>();
        if (item.IsFavorite) parts.Add(LocalizationService.T("dialog.deleteWallpaper.favoriteScope"));
        if (inPlaylists > 0) parts.Add(LocalizationService.T("dialog.deleteWallpaper.playlistScope"));
        var scope = parts.Count == 0
            ? string.Empty
            : " " + string.Join(LocalizationService.T("dialog.deleteWallpaper.scopeJoin"), parts);
        var message = LocalizationService.F("dialog.deleteWallpaper.message", item.Title, scope);
        if (!AppDialogWindow.Confirm(this, LocalizationService.T("dialog.deleteWallpaper.title"), message,
            LocalizationService.T("common.delete"))) return;

        StopHoverPreview();
        var wasSelected = ReferenceEquals(_selectedWallpaper, item);

        _wallpapers.Remove(item);
        _favorites.Remove(item);
        _playlistWallpapers.Remove(item);
        if (ReferenceEquals(_activeItem, item)) _activeItem = null;
        foreach (var playlist in _playlists)
        {
            if (playlist.Items.RemoveAll(path => SamePath(path, item.FilePath)) > 0) playlist.RaiseContentChanged();
        }
        if (wasSelected) ClearSelection();
        if (SamePath(_settings.LastSelectedPath ?? string.Empty, item.FilePath))
        {
            _settings.LastSelectedPath = null;
            _settingsService.ScheduleSave();
        }

        SaveLibrary();                 // persisted immediately: a deleted wallpaper must not come back after a restart
        RefreshLibraryView();          // also refreshes a filtered / searched grid and the empty state
        UpdateFavoritesPageState();
        AfterPlaylistsChanged();
        UpdateItemCountText();
        SetStatus("status.removedLibrary", item.Title);
    }

    /// <summary>Back to the "nothing selected" state of the details panel.</summary>
    private void ClearSelection()
    {
        _selectedWallpaper = null;
        _resumeWhenUnsuspended = false;
        SetActiveWallpaper(null);
        StopPreview(true);
        try { PreviewMedia.Close(); } catch (InvalidOperationException) { }
        PreviewMedia.Source = null;
        PreviewImage.Source = null;
        PreviewMedia.Visibility = Visibility.Collapsed;
        PreviewImage.Visibility = Visibility.Collapsed;
        PreviewControls.Visibility = Visibility.Collapsed;
        PreviewEmptyText.Text = LocalizationService.T("details.previewEmpty");
        PreviewEmptyText.Visibility = Visibility.Visible;
        SelectedTitleText.Text = LocalizationService.T("details.noSelection");
        SelectedTypeText.Text = LocalizationService.T("details.importToBegin");
        SelectedPathText.Text = "—";
        ResolutionText.Text = "—";
        DurationText.Text = "—";
        FileSizeText.Text = "—";
        UpdateDetailsFavoriteGlyph();
        UpdateDetailsPanelVisibility();
    }

    // ======================================================================================
    //  Playlists page
    // ======================================================================================

    private void RefreshPlaylistsView()
    {
        if (_openPlaylist is not null && !_playlists.Contains(_openPlaylist)) _openPlaylist = null;
        if (!ReferenceEquals(PlaylistItems.ItemsSource, _playlists)) PlaylistItems.ItemsSource = _playlists;
        UpdatePlaylistCovers();

        var detail = _openPlaylist is not null;
        PlaylistListHeader.Visibility = Vis(!detail);
        PlaylistDetailHeader.Visibility = Vis(detail);
        PlaylistDetailActions.Visibility = Vis(detail);
        NewPlaylistButton.Visibility = Vis(!detail);
        PlaylistListView.Visibility = Vis(!detail);
        PlaylistDetailView.Visibility = Vis(detail);

        if (detail)
        {
            RebuildOpenPlaylist();
            PlaylistTitleText.Text = _openPlaylist!.Name;
            PlaylistDetailSubtitleText.Text = _openPlaylist.CountText;
            PlaylistDetailEmptyPanel.Visibility = Vis(_playlistWallpapers.Count == 0);
        }
        else
        {
            PlaylistsEmptyPanel.Visibility = Vis(_playlists.Count == 0);
            PlaylistsSubtitleText.Text = _playlists.Count == 0
                ? LocalizationService.T("playlists.subtitle")
                : LocalizationService.F("status.playlistsSubtitleCount", _playlists.Count);
        }
        UpdateItemCountText();
    }

    private void RebuildOpenPlaylist()
    {
        if (_openPlaylist is null) return;
        var byPath = new Dictionary<string, WallpaperItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var wallpaper in _wallpapers) byPath[wallpaper.FilePath] = wallpaper;
        _playlistWallpapers.Clear();
        foreach (var path in _openPlaylist.Items)
            if (byPath.TryGetValue(path, out var wallpaper)) _playlistWallpapers.Add(wallpaper);
        if (!ReferenceEquals(PlaylistWallpaperItems.ItemsSource, _playlistWallpapers)) PlaylistWallpaperItems.ItemsSource = _playlistWallpapers;
    }

    private void MovePlaylistItem(WallpaperItem item, int offset)
    {
        if (_openPlaylist is null) return;
        var from = _openPlaylist.Items.FindIndex(path => SamePath(path, item.FilePath));
        var to = from + offset;
        if (from < 0 || to < 0 || to >= _openPlaylist.Items.Count) return;
        (_openPlaylist.Items[from], _openPlaylist.Items[to]) = (_openPlaylist.Items[to], _openPlaylist.Items[from]);
        _openPlaylist.RaiseContentChanged();
        SavePlaylistOrder(_openPlaylist);
        SaveLibrary();
        RebuildOpenPlaylist();
        SetStatus(offset < 0 ? "status.movedUp" : "status.movedDown", item.Title);
    }

    private static T? FindDataContext<T>(DependencyObject? source) where T : class
    {
        while (source is not null)
        {
            if (source is FrameworkElement element && element.DataContext is T value) return value;
            source = VisualTreeHelper.GetParent(source);
        }
        return null;
    }

    private void PlaylistItem_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_openPlaylist is null) return;
        var item = FindDataContext<WallpaperItem>(e.OriginalSource as DependencyObject);
        if (item is null || !_openPlaylist.Contains(item.FilePath)) return;
        _draggedPlaylistItem = item;
        _playlistDragStart = e.GetPosition(PlaylistDetailScroll);
    }

    private void PlaylistItem_OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_draggedPlaylistItem is null || e.LeftButton != MouseButtonState.Pressed) return;
        var current = e.GetPosition(PlaylistDetailScroll);
        if (Math.Abs(current.X - _playlistDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - _playlistDragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var dragged = _draggedPlaylistItem;
        _draggedPlaylistItem = null;
        DragDrop.DoDragDrop(PlaylistDetailScroll, new DataObject(typeof(WallpaperItem), dragged), DragDropEffects.Move);
    }

    private void PlaylistItem_OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = FindDataContext<WallpaperItem>(e.OriginalSource as DependencyObject) is not null
            ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void PlaylistItem_OnDrop(object sender, DragEventArgs e)
    {
        if (_openPlaylist is null || !e.Data.GetDataPresent(typeof(WallpaperItem))) return;
        var source = e.Data.GetData(typeof(WallpaperItem)) as WallpaperItem;
        var target = FindDataContext<WallpaperItem>(e.OriginalSource as DependencyObject);
        if (source is null || target is null || SamePath(source.FilePath, target.FilePath)) return;
        var from = _openPlaylist.Items.FindIndex(path => SamePath(path, source.FilePath));
        var to = _openPlaylist.Items.FindIndex(path => SamePath(path, target.FilePath));
        if (from < 0 || to < 0) return;
        var path = _openPlaylist.Items[from];
        _openPlaylist.Items.RemoveAt(from);
        if (from < to) to--;
        _openPlaylist.Items.Insert(to, path);
        _openPlaylist.RaiseContentChanged();
        SavePlaylistOrder(_openPlaylist);
        SaveLibrary();
        RebuildOpenPlaylist();
        SetStatus("status.movedInPlaylist", source.Title);
        e.Handled = true;
    }

    private void SavePlaylistOrder(Playlist playlist)
    {
        _settings.PlaylistOrders[playlist.Id] = playlist.Items.ToList();
        _settingsService.ScheduleSave();
    }

    private void UpdatePlaylistCovers()
    {
        foreach (var playlist in _playlists)
        {
            ImageSource? cover = null;
            foreach (var path in playlist.Items)
            {
                var wallpaper = _wallpapers.FirstOrDefault(w => SamePath(w.FilePath, path));
                if (wallpaper?.Thumbnail is { } thumbnail)
                {
                    cover = thumbnail as ImageSource;
                    break;
                }
            }
            playlist.Cover = cover;
        }
    }

    /// <summary>Refreshes whatever shows playlists after they (or their contents) changed.</summary>
    private void AfterPlaylistsChanged()
    {
        UpdatePlaylistCovers();
        if (_page == AppPage.Playlists) RefreshPlaylistsView();
    }

    private void OpenPlaylist(Playlist playlist)
    {
        _openPlaylist = playlist;
        RefreshPlaylistsView();
    }

    private void PlaylistCard_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: Playlist playlist }) OpenPlaylist(playlist);
    }

    private void PlaylistBack_OnClick(object sender, RoutedEventArgs e)
    {
        StopHoverPreview();
        _openPlaylist = null;
        RefreshPlaylistsView();
    }

    private void PlaylistMenu_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Playlist playlist } button) return;
        var menu = NewMenu(button);
        menu.Items.Add(NewMenuItem(LocalizationService.T("playlists.open"), "\uE8A7", () => OpenPlaylist(playlist)));
        menu.Items.Add(NewMenuItem(LocalizationService.T("common.rename"), "\uE70F", () => RenamePlaylist(playlist)));
        menu.Items.Add(NewMenuItem(LocalizationService.T("common.delete"), "\uE74D", () => DeletePlaylist(playlist), danger: true));
        menu.IsOpen = true;
    }

    private void NewPlaylist_OnClick(object sender, RoutedEventArgs e)
    {
        var name = AppDialogWindow.Prompt(this, LocalizationService.T("dialog.newPlaylist.title"),
            LocalizationService.T("dialog.newPlaylist.message"), string.Empty, LocalizationService.T("common.create"),
            text => ValidatePlaylistName(text, null, Enumerable.Empty<string>()));
        if (name is null) return;
        var playlist = new Playlist { Name = name };
        _playlists.Add(playlist);
        SaveLibrary();
        if (_page != AppPage.Playlists) ShowPage(AppPage.Playlists); else RefreshPlaylistsView();
        SetStatus("status.playlistCreated", name);
    }

    private void PlaylistRename_OnClick(object sender, RoutedEventArgs e)
    {
        if (_openPlaylist is not null) RenamePlaylist(_openPlaylist);
    }

    private void PlaylistDelete_OnClick(object sender, RoutedEventArgs e)
    {
        if (_openPlaylist is not null) DeletePlaylist(_openPlaylist);
    }

    private void RenamePlaylist(Playlist playlist)
    {
        var name = AppDialogWindow.Prompt(this, LocalizationService.T("dialog.renamePlaylist.title"),
            LocalizationService.T("dialog.renamePlaylist.message"), playlist.Name, LocalizationService.T("common.rename"),
            text => ValidatePlaylistName(text, playlist, Enumerable.Empty<string>()));
        if (name is null || name == playlist.Name) return;
        playlist.Name = name;
        SaveLibrary();
        if (_page == AppPage.Playlists) RefreshPlaylistsView();
        SetStatus("status.playlistRenamed", name);
    }

    private void DeletePlaylist(Playlist playlist)
    {
        var message = LocalizationService.F("dialog.deletePlaylist.message", playlist.Name);
        if (!AppDialogWindow.Confirm(this, LocalizationService.T("dialog.deletePlaylist.title"), message,
            LocalizationService.T("common.delete"))) return;
        _playlists.Remove(playlist);
        if (ReferenceEquals(_openPlaylist, playlist)) _openPlaylist = null;
        SaveLibrary();
        if (_page == AppPage.Playlists) RefreshPlaylistsView();
        SetStatus("status.playlistDeleted", playlist.Name);
    }

    /// <summary>Returns an error message, or null when the name is acceptable.</summary>
    private string? ValidatePlaylistName(string name, Playlist? ignore, IEnumerable<string> pendingNames)
    {
        if (name.Length > 60) return LocalizationService.T("dialog.validation.tooLong");
        var taken = _playlists.Where(p => !ReferenceEquals(p, ignore)).Select(p => p.Name).Concat(pendingNames);
        return taken.Any(existing => string.Equals(existing, name, StringComparison.OrdinalIgnoreCase))
            ? LocalizationService.T("dialog.validation.duplicate")
            : null;
    }
}
