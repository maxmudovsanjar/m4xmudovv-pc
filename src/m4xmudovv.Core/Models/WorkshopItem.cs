using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace m4xmudovv.Models;

/// <summary>
/// One wallpaper in the Telegram Workshop catalog. The item is metadata + runtime UI state only;
/// the original file is downloaded on demand and then becomes a normal <see cref="WallpaperItem"/>.
/// </summary>
public sealed class WorkshopItem : INotifyPropertyChanged
{
    private string _title = string.Empty;
    private object? _thumbnail;
    private bool _isSelected;
    private bool _isDownloading;
    private double _downloadProgress;
    private bool _isDownloaded;
    private string _localPath = string.Empty;

    public string Id { get; set; } = string.Empty;
    public long MessageId { get; set; }
    public string Title
    {
        get => _title;
        set
        {
            if (_title == value) return;
            _title = value;
            OnPropertyChanged();
        }
    }

    public string Caption { get; set; } = string.Empty;
    public string Filename { get; set; } = string.Empty;
    public string Format { get; set; } = string.Empty;
    public string MimeType { get; set; } = string.Empty;
    public string MediaType { get; set; } = "image";
    public long FileSize { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public double? DurationSeconds { get; set; }
    public string PublishedAt { get; set; } = string.Empty;
    public List<string> Tags { get; set; } = new();
    public string Channel { get; set; } = string.Empty;
    public string ThumbnailUrl { get; set; } = string.Empty;
    public string DownloadUrl { get; set; } = string.Empty;
    public bool PreviewAvailable { get; set; }

    [JsonIgnore]
    public WallpaperType Type => IsVideo ? WallpaperType.Video : WallpaperType.Image;

    [JsonIgnore]
    public bool IsVideo => string.Equals(MediaType, "video", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public string TypeLabel => IsVideo ? "VIDEO" : "IMAGE";

    [JsonIgnore]
    public string FormatLabel => string.IsNullOrWhiteSpace(Format) ? string.Empty : Format.ToUpperInvariant();

    [JsonIgnore]
    public string SizeLabel => FormatBytes(FileSize);

    [JsonIgnore]
    public string FormatSizeLabel => string.IsNullOrWhiteSpace(FormatLabel)
        ? SizeLabel
        : $"{FormatLabel} · {SizeLabel}";

    [JsonIgnore]
    public string DimensionsLabel => Width > 0 && Height > 0 ? $"{Width} × {Height}" : "—";

    [JsonIgnore]
    public string DurationLabel => DurationSeconds is > 0
        ? TimeSpan.FromSeconds(DurationSeconds.Value).ToString(DurationSeconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss")
        : "—";

    [JsonIgnore]
    public string TagsLabel => Tags.Count == 0 ? string.Empty : string.Join(" ", Tags.Select(tag => "#" + tag));

    [JsonIgnore]
    public string PublishedLabel
    {
        get
        {
            if (DateTimeOffset.TryParse(PublishedAt, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
                return parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            return PublishedAt;
        }
    }

    /// <summary>Decoded thumbnail for the current UI shell (WPF BitmapSource / Avalonia Bitmap). Runtime only.</summary>
    [JsonIgnore]
    public object? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (ReferenceEquals(_thumbnail, value)) return;
            _thumbnail = value;
            OnPropertyChanged();
        }
    }

    [JsonIgnore]
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            OnPropertyChanged();
        }
    }

    [JsonIgnore]
    public bool IsDownloading
    {
        get => _isDownloading;
        set
        {
            if (_isDownloading == value) return;
            _isDownloading = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanDownload));
        }
    }

    [JsonIgnore]
    public bool CanDownload => !IsDownloading;

    [JsonIgnore]
    public double DownloadProgress
    {
        get => _downloadProgress;
        set
        {
            if (Math.Abs(_downloadProgress - value) < 0.0001) return;
            _downloadProgress = Math.Clamp(value, 0, 1);
            OnPropertyChanged();
            OnPropertyChanged(nameof(DownloadProgressText));
        }
    }

    [JsonIgnore]
    public string DownloadProgressText => $"{Math.Round(DownloadProgress * 100)}%";

    [JsonIgnore]
    public bool IsDownloaded
    {
        get => _isDownloaded;
        set
        {
            if (_isDownloaded == value) return;
            _isDownloaded = value;
            OnPropertyChanged();
        }
    }

    [JsonIgnore]
    public string LocalPath
    {
        get => _localPath;
        set
        {
            if (_localPath == value) return;
            _localPath = value;
            OnPropertyChanged();
        }
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "—";
        string[] units = ["B", "KB", "MB", "GB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0
            ? $"{bytes} B"
            : $"{value.ToString(value >= 100 ? "0" : "0.#", CultureInfo.InvariantCulture)} {units[unit]}";
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class WorkshopStatus
{
    public bool Configured { get; set; }
    public string Channel { get; set; } = string.Empty;
    public bool Syncing { get; set; }
    public int Total { get; set; }
    public string? Version { get; set; }
    public string? UpdatedAt { get; set; }
    public string? LastSyncAt { get; set; }
    public string? LastError { get; set; }
}

public sealed class WorkshopCatalogPage
{
    public List<WorkshopItem> Items { get; set; } = new();
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int Total { get; set; }
    public bool HasMore { get; set; }
    public string? Version { get; set; }
    public string? UpdatedAt { get; set; }
    public string Channel { get; set; } = string.Empty;
    public bool Syncing { get; set; }
    public WorkshopStatus? Status { get; set; }
}

public readonly record struct WorkshopDownloadProgress(long BytesReceived, long TotalBytes, double Fraction);

public sealed class WorkshopException : Exception
{
    public string Code { get; }
    public int StatusCode { get; }

    public WorkshopException(string message, string code = "workshop_error", int statusCode = 0,
        Exception? inner = null) : base(message, inner)
    {
        Code = code;
        StatusCode = statusCode;
    }
}
