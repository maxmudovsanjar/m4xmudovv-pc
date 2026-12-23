using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace m4xmudovv.Services;

/// <summary>
/// Migrates the legacy "All" wallpaper section to the first of the new categories (Videos) without
/// losing the rest of settings.json, and reads old integer enum values safely.
/// </summary>
public sealed class LibraryCategoryJsonConverter : JsonConverter<LibraryCategory>
{
    public override LibraryCategory Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            var value = reader.GetString()?.Trim();
            if (string.Equals(value, "Workshop", StringComparison.OrdinalIgnoreCase)) return LibraryCategory.Workshop;
            if (string.Equals(value, "Images", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "Image", StringComparison.OrdinalIgnoreCase)) return LibraryCategory.Images;
            if (string.Equals(value, "Videos", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "Video", StringComparison.OrdinalIgnoreCase)) return LibraryCategory.Videos;
            return LibraryCategory.Videos;   // legacy "All" and unknown values
        }
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number))
        {
            // Old enum numeric order was All=0, Images=1, Videos=2.
            return number switch
            {
                1 => LibraryCategory.Images,
                2 => LibraryCategory.Videos,
                _ => LibraryCategory.Videos
            };
        }
        if (reader.TokenType == JsonTokenType.Null) return LibraryCategory.Videos;
        throw new JsonException("Unsupported LibraryCategory value.");
    }

    public override void Write(Utf8JsonWriter writer, LibraryCategory value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToString());
    }
}

/// <summary>
/// Reads and writes settings.json atomically. Platform-neutral: the UI shell adds debouncing
/// (<c>DispatcherTimer</c> on WPF, <c>DispatcherTimer</c> on Avalonia) on top of this store.
/// </summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new LibraryCategoryJsonConverter(), new JsonStringEnumConverter() }
    };

    private readonly string _file;

    public SettingsStore(string? filePath = null)
    {
        _file = filePath ?? Path.Combine(
            AppPaths.DataRoot,
            "settings.json");
        IsFirstRun = !File.Exists(_file);
    }

    public string FilePath => _file;

    /// <summary>
    /// True when there was no settings.json at all, i.e. this is a fresh install. Used to enable the safe
    /// General defaults once; an existing file is always loaded untouched, so saved preferences never change.
    /// </summary>
    public bool IsFirstRun { get; }

    public AppSettings Load()
    {
        AppSettings settings;
        try { settings = File.Exists(_file) ? LoadFromDisk() : new AppSettings(); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Both shells save settings on the next change or at exit; without a backup a single bad byte
            // would permanently discard every preference.
            AppLog.Warn("settings.json could not be read; defaults are used and the old file is kept as a backup.", ex);
            BackupUnreadableSettings();
            settings = new AppSettings();
        }
        settings.Sanitize();
        return settings;
    }

    private void BackupUnreadableSettings()
    {
        try
        {
            var backup = $"{_file}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Copy(_file, backup, overwrite: true);
            AppLog.Warn($"Unreadable settings backed up to '{backup}'.");
        }
        catch (Exception ex)
        {
            AppLog.Warn("Could not back up the unreadable settings.json.", ex);
        }
    }

    private AppSettings LoadFromDisk()
    {
        var json = File.ReadAllText(_file);
        return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
    }

    /// <summary>Saves immediately. Returns false if the file could not be written.</summary>
    public bool Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            // Unique temp name: two writers must not interleave on one scratch file.
            var temp = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonOptions));
                File.Move(temp, _file, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
            }
            return true;
        }
        catch (IOException ex)
        {
            AppLog.Warn("settings.json could not be written.", ex);
            return false;
        }
        catch (UnauthorizedAccessException ex)
        {
            AppLog.Warn("settings.json could not be written; access was denied.", ex);
            return false;
        }
        // A hand-edited value or a non-finite number must never crash the caller.
        catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException)
        {
            AppLog.Error("settings.json could not be serialized; settings were not saved.", ex);
            return false;
        }
    }
}
