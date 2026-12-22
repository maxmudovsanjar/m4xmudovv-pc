using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using m4xmudovv.Linux.ViewModels;
using m4xmudovv.Models;
using m4xmudovv.Services;

namespace m4xmudovv.Linux.Views;

public partial class MainWindow : Window
{
    private WallpaperItem? _dragItem;
    private Point _dragOrigin;
    private bool _dragging;
    private bool _orderDirty;
    private bool _initialized;

    public MainWindow()
    {
        InitializeComponent();
        Opened += async (_, _) =>
        {
            RestoreBounds();

            // Opening the window from the tray raises Opened again. Restoring metadata and the last wallpaper
            // must only happen once, otherwise every reopen restarts the live wallpaper helper.
            if (_initialized) return;
            _initialized = true;

            if (DataContext is MainViewModel viewModel)
            {
                try { await viewModel.InitializeAsync(); }
                catch (Exception ex) { AppLog.Error("Initialising the main window failed.", ex); }
            }
        };
        Closing += (_, _) => PersistBounds();
    }

    /// <summary>Writes the current bounds immediately; used before the settings flush on application shutdown.</summary>
    public void SaveBoundsNow() => PersistBounds();

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    // ======================================================================================
    //  Window chrome
    // ======================================================================================

    private void RestoreBounds()
    {
        if (ViewModel is not { } viewModel || !viewModel.Settings.RememberWindowBounds) return;
        var settings = viewModel.Settings;
        var savedSize = settings.WindowWidth > 0 && settings.WindowHeight > 0;
        if (savedSize)
        {
            Width = settings.WindowWidth;
            Height = settings.WindowHeight;
            // Sanitize() turns the "never saved" NaN sentinel into 0, so only trust the position when a real
            // size was saved too; otherwise WindowStartupLocation="CenterScreen" is overridden with (0,0).
            Position = new PixelPoint((int)settings.WindowLeft, (int)settings.WindowTop);
        }
        if (settings.WindowMaximized) WindowState = WindowState.Maximized;
    }

    private void PersistBounds()
    {
        if (ViewModel is not { } viewModel) return;
        viewModel.SaveWindowState(Width, Height, Position.X, Position.Y, WindowState == WindowState.Maximized);
    }

    private void TitleBar_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            e.Handled = true;
            return;
        }
        BeginMoveDrag(e);
    }

    private void Minimize_OnClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_OnClick(object? sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize() => WindowState = WindowState == WindowState.Maximized
        ? WindowState.Normal
        : WindowState.Maximized;

    private void Close_OnClick(object? sender, RoutedEventArgs e) => Close();

    // ======================================================================================
    //  Import
    // ======================================================================================

    private async void AddFiles_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel) return;
        try
        {
            var options = new FilePickerOpenOptions
            {
                Title = "Add wallpapers",
                AllowMultiple = true,
                FileTypeFilter =
                [
                    new FilePickerFileType("Wallpapers")
                    {
                        // GTK matches patterns case-sensitively, so uppercase extensions are listed too.
                        Patterns =
                        [
                            "*.jpg", "*.jpeg", "*.png", "*.bmp", "*.gif",
                            "*.JPG", "*.JPEG", "*.PNG", "*.BMP", "*.GIF",
                            "*.mp4", "*.webm", "*.mkv", "*.mov", "*.wmv",
                            "*.MP4", "*.WEBM", "*.MKV", "*.MOV", "*.WMV",
                            "*.html", "*.htm", "*.HTML", "*.HTM"
                        ]
                    },
                    new FilePickerFileType("All files") { Patterns = ["*"] }
                ]
            };

            try { options.SuggestedStartLocation = await StorageProvider.TryGetWellKnownFolderAsync(WellKnownFolder.Pictures); }
            catch (Exception) { /* no picture folder on this desktop; the picker uses its own default */ }

            var files = await StorageProvider.OpenFilePickerAsync(options);

            var paths = files.Select(file => file.Path.LocalPath).ToArray();
            if (paths.Length == 0) return;
            await viewModel.AddFilesAsync(paths);
        }
        catch (Exception ex)
        {
            AppLog.Error("Adding wallpapers failed.", ex);
        }
    }

    // ======================================================================================
    //  Cards
    // ======================================================================================

    private void WallpaperCard_OnTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel is not { } viewModel) return;
        if (FindDataContext<WallpaperItem>(e.Source) is { } item) viewModel.SelectedWallpaper = item;
    }

    private void WorkshopCard_OnTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel is not { } viewModel) return;
        if (FindDataContext<WorkshopItem>(e.Source) is { } item) viewModel.SelectWorkshopItem(item);
    }

    private void PlaylistCard_OnTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel is not { } viewModel) return;
        if (FindDataContext<Playlist>(e.Source) is { } playlist) viewModel.OpenPlaylist(playlist);
    }

    private void CardMenu_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: WallpaperItem item } button) ShowWallpaperMenu(item, button);
    }

    private void DetailsMore_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel) return;
        if (viewModel.SelectedWallpaper is not { } item)
        {
            viewModel.StatusText = "Select a wallpaper first.";
            return;
        }
        if (sender is Button button) ShowWallpaperMenu(item, button);
    }

    private void ShowWallpaperMenu(WallpaperItem item, Control target)
    {
        if (ViewModel is not { } viewModel) return;
        viewModel.SelectedWallpaper = item;

        var menu = new MenuFlyout();
        menu.Items.Add(NewMenuItem("Rename…", () => RenameWallpaperAsync(item)));
        menu.Items.Add(NewMenuItem(item.IsFavorite ? "Remove from Favorites" : "Add to Favorites",
            () => viewModel.ToggleFavorite(item)));
        menu.Items.Add(BuildPlaylistMenu(item));

        if (viewModel.HasOpenPlaylist)
        {
            var index = viewModel.PlaylistWallpapers.IndexOf(item);
            var up = NewMenuItem("Move Up", () => viewModel.MovePlaylistItem(item, -1));
            var down = NewMenuItem("Move Down", () => viewModel.MovePlaylistItem(item, 1));
            up.IsEnabled = index > 0;
            down.IsEnabled = index >= 0 && index < viewModel.PlaylistWallpapers.Count - 1;
            menu.Items.Add(up);
            menu.Items.Add(down);
        }

        var delete = NewMenuItem("Delete", () => DeleteWallpaperAsync(item));
        delete.Classes.Add("danger");
        menu.Items.Add(delete);
        menu.ShowAt(target);
    }

    private MenuItem BuildPlaylistMenu(WallpaperItem item)
    {
        var viewModel = ViewModel!;
        var add = new MenuItem { Header = "Add to Playlist" };
        foreach (var playlist in viewModel.Playlists)
        {
            var entry = new MenuItem
            {
                Header = playlist.Name,
                ToggleType = MenuItemToggleType.CheckBox,
                IsChecked = playlist.Contains(item.FilePath)
            };
            entry.Click += (_, _) => viewModel.SetPlaylistMembership(item, playlist, entry.IsChecked);
            add.Items.Add(entry);
        }

        if (viewModel.Playlists.Count > 0) add.Items.Add(new MenuItem { Header = "-" });
        add.Items.Add(NewMenuItem("New playlist…", async () =>
        {
            if (await PromptForPlaylistNameAsync("New playlist",
                    "Group wallpapers into a playlist. You can add wallpapers from their ⋮ menu.",
                    "New playlist") is { } name)
            {
                var playlist = viewModel.CreatePlaylist(name);
                if (playlist is not null) viewModel.SetPlaylistMembership(item, playlist, true);
            }
        }));
        return add;
    }

    private void PlaylistMenu_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Playlist playlist } button || ViewModel is not { } viewModel) return;
        var menu = new MenuFlyout();
        menu.Items.Add(NewMenuItem("Open", () => viewModel.OpenPlaylist(playlist)));
        menu.Items.Add(NewMenuItem("Rename…", () => RenamePlaylistAsync(playlist)));
        var delete = NewMenuItem("Delete", () => DeletePlaylistAsync(playlist));
        delete.Classes.Add("danger");
        menu.Items.Add(delete);
        menu.ShowAt(button);
    }

    private static MenuItem NewMenuItem(string header, Action action)
    {
        var entry = new MenuItem { Header = header };
        entry.Click += (_, _) => action();
        return entry;
    }

    private static MenuItem NewMenuItem(string header, Func<Task> action)
    {
        var entry = new MenuItem { Header = header };
        entry.Click += async (_, _) =>
        {
            try { await action(); }
            catch (Exception ex) { AppLog.Error($"Menu action “{header}” failed.", ex); }
        };
        return entry;
    }

    // ======================================================================================
    //  Rename / delete
    // ======================================================================================

    private async Task RenameWallpaperAsync(WallpaperItem item)
    {
        if (ViewModel is not { } viewModel) return;
        var name = await PromptWindow.AskAsync(this, "Rename wallpaper",
            "Enter a new name. The file itself is not changed.", item.Title, "Rename");
        if (name is null || string.IsNullOrWhiteSpace(name) || name == item.Title) return;
        viewModel.RenameWallpaper(item, name);
    }

    private async Task DeleteWallpaperAsync(WallpaperItem item)
    {
        if (ViewModel is not { } viewModel) return;
        var confirmed = await PromptWindow.ConfirmAsync(this, "Remove wallpaper",
            $"Remove “{item.Title}” from the library? The file stays on disk.", "Remove");
        if (confirmed) viewModel.DeleteWallpaper(item);
    }

    private async Task<string?> PromptForPlaylistNameAsync(
        string title,
        string message,
        string confirmText,
        string initial = "",
        Playlist? ignore = null)
    {
        while (true)
        {
            var name = await PromptWindow.AskAsync(this, title, message, initial, confirmText);
            if (name is null) return null;
            if (ViewModel?.ValidatePlaylistName(name, ignore) is { } error)
            {
                message = error;
                initial = name;
                continue;
            }
            return name;
        }
    }

    private async void NewPlaylist_OnClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (ViewModel is not { } viewModel) return;
            if (await PromptForPlaylistNameAsync("New playlist",
                    "Group wallpapers into a playlist. You can add wallpapers from their ⋮ menu.",
                    "Create") is { } name)
                viewModel.CreatePlaylist(name);
        }
        catch (Exception ex) { AppLog.Error("Creating the playlist failed.", ex); }
    }

    private async void PlaylistRename_OnClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (ViewModel?.SelectedPlaylist is { } playlist) await RenamePlaylistAsync(playlist);
        }
        catch (Exception ex) { AppLog.Error("Renaming the playlist failed.", ex); }
    }

    private async void PlaylistDelete_OnClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (ViewModel?.SelectedPlaylist is { } playlist) await DeletePlaylistAsync(playlist);
        }
        catch (Exception ex) { AppLog.Error("Deleting the playlist failed.", ex); }
    }

    private async Task RenamePlaylistAsync(Playlist playlist)
    {
        if (ViewModel is not { } viewModel) return;
        var name = await PromptForPlaylistNameAsync("Rename playlist", "Enter a new name.",
            "Rename", playlist.Name, playlist);
        if (name is null || name == playlist.Name) return;
        viewModel.RenamePlaylist(playlist, name);
    }

    private async Task DeletePlaylistAsync(Playlist playlist)
    {
        if (ViewModel is not { } viewModel) return;
        if (await PromptWindow.ConfirmAsync(this, "Delete playlist",
                $"Delete “{playlist.Name}”? The wallpapers stay in your library.", "Delete"))
            viewModel.DeletePlaylist(playlist);
    }

    private void PlaylistBack_OnClick(object? sender, RoutedEventArgs e) => ViewModel?.ClosePlaylist();

    // ======================================================================================
    //  Playlist reordering by drag
    // ======================================================================================

    private void PlaylistItems_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewModel?.HasOpenPlaylist != true) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _dragItem = FindDataContext<WallpaperItem>(e.Source);
        _dragOrigin = e.GetPosition(this);
        _dragging = false;
    }

    private void PlaylistItems_OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragItem is null || ViewModel is not { } viewModel) return;
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
        {
            ResetDrag();
            return;
        }

        if (!_dragging)
        {
            var delta = e.GetPosition(this) - _dragOrigin;
            if (Math.Abs(delta.X) < 10 && Math.Abs(delta.Y) < 10) return;
            _dragging = true;
        }

        if (FindDataContext<WallpaperItem>(e.Source) is not { } target) target = _dragItem;
        if (!ReferenceEquals(target, _dragItem))
        {
            viewModel.MovePlaylistItemTo(_dragItem, target, persist: false);
            _dragItem = target;
            _orderDirty = true;
        }
    }

    private void PlaylistItems_OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        try
        {
            // Reordering during the drag only updates the in-memory list; one save happens here.
            if (_orderDirty) ViewModel?.CommitPlaylistOrder();
        }
        catch (Exception ex) { AppLog.Error("Saving the playlist order failed.", ex); }
        finally { ResetDrag(); }
    }

    private void ResetDrag()
    {
        _dragItem = null;
        _dragging = false;
        _orderDirty = false;
    }

    // ======================================================================================
    //  Helpers
    // ======================================================================================

    private static T? FindDataContext<T>(object? source) where T : class
    {
        var current = source as Visual;
        while (current is not null)
        {
            if (current is StyledElement { DataContext: T value }) return value;
            current = current.GetVisualParent();
        }
        return null;
    }
}
