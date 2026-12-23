using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using m4xmudovv.Models;

namespace m4xmudovv.Services;

/// <summary>
/// Client for the server-side Workshop backend. It never stores Telegram credentials: the backend
/// owns the MTProto session and exposes only catalog metadata, small thumbnails and on-demand
/// original downloads. Metadata and thumbnails are cached under the app data folder so browsing is
/// fast and repeated requests are avoided.
/// </summary>
public sealed class WorkshopService : IDisposable
{
    public const string DefaultBaseUrl = "http://127.0.0.1:8787";
    public const string EnvironmentBaseUrlVariable = "M4XMUDOVV_WORKSHOP_URL";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static readonly TimeSpan MetadataTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _cacheRoot;
    private readonly string _metadataFile;
    private readonly string _thumbnailsDirectory;
    private readonly string _downloadsDirectory;
    private readonly SemaphoreSlim _thumbnailGate = new(3, 3);
    private readonly object _cacheLock = new();
    private string _baseUrl;

    public WorkshopService(string? baseUrl = null, HttpClient? httpClient = null, string? cacheRoot = null)
    {
        var envUrl = Environment.GetEnvironmentVariable(EnvironmentBaseUrlVariable);
        _baseUrl = NormalizeBaseUrl(baseUrl ?? envUrl ?? DefaultBaseUrl);
        if (httpClient is null)
        {
            _http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            _ownsHttp = true;
        }
        else
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        if (_http.DefaultRequestHeaders.UserAgent.Count == 0)
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("m4xmudovv-workshop/1.0");

        _cacheRoot = cacheRoot ?? Path.Combine(AppPaths.DataRoot, "workshop");
        _metadataFile = Path.Combine(_cacheRoot, "catalog-cache.json");
        _thumbnailsDirectory = Path.Combine(_cacheRoot, "thumbnails");
        _downloadsDirectory = Path.Combine(_cacheRoot, "downloads");
    }

    /// <summary>Base URL of the server-side Workshop backend (no credentials or tokens live in the app).</summary>
    public string BaseUrl
    {
        get => _baseUrl;
        set => _baseUrl = NormalizeBaseUrl(value);
    }

    public string DownloadsDirectory => _downloadsDirectory;

    public static string NormalizeBaseUrl(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        if (text.Length == 0) return DefaultBaseUrl;
        if (!text.Contains("://", StringComparison.Ordinal)) text = "http://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return DefaultBaseUrl;
        return text.TrimEnd('/');
    }

    // ======================================================================================
    //  Catalog browsing (paged metadata)
    // ======================================================================================

    public async Task<WorkshopCatalogPage> GetPageAsync(int page, int pageSize, string? query = null,
        bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        page = Math.Max(0, page);
        pageSize = Math.Clamp(pageSize, 1, 60);
        var search = (query ?? string.Empty).Trim();
        var baseUrl = _baseUrl;

        if (page == 0 && search.Length == 0 && !forceRefresh)
        {
            var fresh = TryLoadCache(baseUrl, requireFresh: true);
            if (fresh is not null && fresh.Items.Count > 0)
                return ToCachedPage(fresh, pageSize);
        }

        var url = $"{baseUrl}/api/workshop?page={page}&pageSize={pageSize}";
        if (search.Length > 0) url += "&q=" + Uri.EscapeDataString(search);

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw await CreateResponseExceptionAsync(response, timeout.Token).ConfigureAwait(false);

            var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            var result = JsonSerializer.Deserialize<WorkshopCatalogPage>(json, JsonOptions)
                         ?? new WorkshopCatalogPage();
            result.Items ??= new();
            foreach (var item in result.Items)
                if (item.Tags is null) item.Tags = new();
            result.Page = page;
            result.PageSize = pageSize;
            UpdateCache(baseUrl, page, result);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (ex is WorkshopException) throw;
            if (page == 0 && search.Length == 0)
            {
                var cached = TryLoadCache(baseUrl, requireFresh: false);
                if (cached is not null && cached.Items.Count > 0)
                    return ToCachedPage(cached, pageSize);
            }
            throw WrapException(ex);
        }
    }

    public async Task<WorkshopStatus?> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);
            using var response = await _http.GetAsync($"{_baseUrl}/api/workshop/status",
                HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw await CreateResponseExceptionAsync(response, timeout.Token).ConfigureAwait(false);
            var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            return JsonSerializer.Deserialize<WorkshopStatus>(json, JsonOptions);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw WrapException(ex);
        }
    }

    public async Task<WorkshopStatus?> RequestRefreshAsync(bool full = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);
            var url = $"{_baseUrl}/api/workshop/refresh" + (full ? "?full=true" : string.Empty);
            using var content = new StringContent(string.Empty);
            using var response = await _http.PostAsync(url, content, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw await CreateResponseExceptionAsync(response, timeout.Token).ConfigureAwait(false);
            var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            return JsonSerializer.Deserialize<WorkshopStatus>(json, JsonOptions);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw WrapException(ex);
        }
    }

    // ======================================================================================
    //  Thumbnail cache (small preview images only, never the original file)
    // ======================================================================================

    public string? TryGetCachedThumbnailPath(WorkshopItem item)
    {
        var path = ThumbnailPath(item);
        return path is not null && File.Exists(path) && new FileInfo(path).Length > 0 ? path : null;
    }

    public async Task<string?> EnsureThumbnailAsync(WorkshopItem item, CancellationToken cancellationToken = default)
    {
        var path = ThumbnailPath(item);
        if (path is null) return null;
        if (File.Exists(path) && new FileInfo(path).Length > 0) return path;

        await _thumbnailGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length > 0) return path;
            var url = ResolveUrl(item, item.ThumbnailUrl, $"/api/workshop/{item.Id}/thumbnail");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            var data = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
            if (!IsProbablyImage(data)) return null;
            Directory.CreateDirectory(_thumbnailsDirectory);
            WriteAtomically(path, data);
            return path;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            _thumbnailGate.Release();
        }
    }

    private string? ThumbnailPath(WorkshopItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Id)) return null;
        var identity = $"{_baseUrl}|{item.Id}|{item.ThumbnailUrl}|{item.FileSize}";
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
        return Path.Combine(_thumbnailsDirectory, hash + ".img");
    }

    private static bool IsProbablyImage(byte[] data)
    {
        if (data.Length < 12) return false;
        if (data[0] == (byte)'<' || data[0] == (byte)'{' || data[0] == (byte)'[') return false;
        return true;
    }

    // ======================================================================================
    //  Selected wallpaper download
    // ======================================================================================

    public async Task<string> DownloadAsync(WorkshopItem item, string? destinationDirectory = null,
        IProgress<WorkshopDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var directory = string.IsNullOrWhiteSpace(destinationDirectory) ? _downloadsDirectory : destinationDirectory;
        Directory.CreateDirectory(directory);
        var fileName = BuildSafeFileName(item);
        var finalPath = Path.Combine(directory, fileName);
        if (File.Exists(finalPath))
        {
            if (item.FileSize > 0 && new FileInfo(finalPath).Length == item.FileSize)
                return finalPath;
            var stem = Path.GetFileNameWithoutExtension(fileName);
            var extension = Path.GetExtension(fileName);
            finalPath = Path.Combine(directory, $"{stem}-{item.Id}{extension}");
            if (File.Exists(finalPath) && item.FileSize > 0 && new FileInfo(finalPath).Length == item.FileSize)
                return finalPath;
        }

        var url = ResolveUrl(item, item.DownloadUrl, $"/api/workshop/{item.Id}/download");
        var temporary = finalPath + "." + Guid.NewGuid().ToString("N") + ".part";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        var token = timeout.Token;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw await CreateResponseExceptionAsync(response, token).ConfigureAwait(false);

            var total = response.Content.Headers.ContentLength ?? item.FileSize;
            var declaredLength = response.Content.Headers.ContentLength;
            await using (var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[81920];
                long received = 0;
                int read;
                while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), token)
                           .ConfigureAwait(false)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    received += read;
                    progress?.Report(new WorkshopDownloadProgress(
                        received,
                        total,
                        total > 0 ? Math.Clamp((double)received / total, 0, 1) : 0));
                }
                await file.FlushAsync(token).ConfigureAwait(false);
                if (received == 0)
                    throw new IOException("The Workshop server returned an empty file.");
                if (declaredLength is > 0 && received != declaredLength.Value)
                    throw new IOException("The download was incomplete.");
            }

            File.Move(temporary, finalPath, overwrite: true);
            progress?.Report(new WorkshopDownloadProgress(total, total, 1));
            return finalPath;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryDelete(temporary);
            throw;
        }
        catch (OperationCanceledException)
        {
            TryDelete(temporary);
            throw new WorkshopException("The download timed out. Check the connection and try again.",
                "timeout");
        }
        catch (Exception ex)
        {
            TryDelete(temporary);
            if (ex is WorkshopException) throw;
            throw new WorkshopException("The wallpaper could not be downloaded. Check the connection and try again.",
                "download_failed", 0, ex);
        }
    }

    public static string BuildSafeFileName(WorkshopItem item)
    {
        var source = (item.Filename ?? string.Empty).Trim();
        if (source.Length == 0) source = (item.Title ?? string.Empty).Trim();
        source = source.Replace('\\', '/').Split('/').Last();
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(source.Length);
        foreach (var character in source)
            builder.Append(invalid.Contains(character) || char.IsControl(character) ? '_' : character);
        var clean = builder.ToString().Trim().Trim('.', ' ');
        if (clean.Length == 0) clean = $"wallpaper-{item.Id}";
        if (clean.Length > 140) clean = clean[^140..];
        var format = (item.Format ?? string.Empty).Trim().TrimStart('.');
        if (format.Length > 0 && !clean.EndsWith("." + format, StringComparison.OrdinalIgnoreCase))
            clean += "." + format;
        return clean;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception)
        {
            // A stale .part file is harmless.
        }
    }

    // ======================================================================================
    //  Metadata cache
    // ======================================================================================

    private sealed class MetadataCache
    {
        public string BaseUrl { get; set; } = string.Empty;
        public DateTimeOffset? CachedAt { get; set; }
        public List<WorkshopItem> Items { get; set; } = new();
        public string? Version { get; set; }
        public string? UpdatedAt { get; set; }
        public int Total { get; set; }
        public bool HasMore { get; set; }
        public string Channel { get; set; } = string.Empty;
        public bool Syncing { get; set; }
    }

    private MetadataCache? TryLoadCache(string baseUrl, bool requireFresh)
    {
        lock (_cacheLock)
        {
            try
            {
                if (!File.Exists(_metadataFile)) return null;
                var cache = JsonSerializer.Deserialize<MetadataCache>(File.ReadAllText(_metadataFile), JsonOptions);
                if (cache is null || cache.Items is null || cache.Items.Count == 0) return null;
                if (!string.Equals(NormalizeBaseUrl(cache.BaseUrl), baseUrl, StringComparison.OrdinalIgnoreCase))
                    return null;
                if (requireFresh && cache.CachedAt is { } cachedAt &&
                    DateTimeOffset.UtcNow - cachedAt > MetadataTtl)
                    return null;
                return cache;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    private static WorkshopCatalogPage ToCachedPage(MetadataCache cache, int pageSize)
    {
        var items = cache.Items.Take(pageSize).ToList();
        return new WorkshopCatalogPage
        {
            Items = items,
            Page = 0,
            PageSize = pageSize,
            Total = Math.Max(cache.Total, cache.Items.Count),
            HasMore = cache.HasMore || cache.Items.Count > items.Count,
            Version = cache.Version,
            UpdatedAt = cache.UpdatedAt,
            Channel = cache.Channel,
            Syncing = cache.Syncing
        };
    }

    private void UpdateCache(string baseUrl, int page, WorkshopCatalogPage result)
    {
        lock (_cacheLock)
        {
            try
            {
                MetadataCache cache;
                if (page == 0)
                {
                    cache = new MetadataCache
                    {
                        BaseUrl = baseUrl,
                        Items = result.Items.ToList()
                    };
                }
                else
                {
                    cache = JsonSerializer.Deserialize<MetadataCache>(
                        File.Exists(_metadataFile) ? File.ReadAllText(_metadataFile) : "{}", JsonOptions)
                        ?? new MetadataCache();
                    if (!string.Equals(NormalizeBaseUrl(cache.BaseUrl), baseUrl, StringComparison.OrdinalIgnoreCase))
                        cache = new MetadataCache { BaseUrl = baseUrl };
                    var known = new HashSet<string>(cache.Items.Select(item => item.Id), StringComparer.Ordinal);
                    foreach (var item in result.Items)
                        if (known.Add(item.Id)) cache.Items.Add(item);
                }
                cache.BaseUrl = baseUrl;
                cache.CachedAt = DateTimeOffset.UtcNow;
                cache.Version = result.Version;
                cache.UpdatedAt = result.UpdatedAt;
                cache.Total = result.Total;
                cache.HasMore = result.HasMore;
                cache.Channel = result.Channel;
                cache.Syncing = result.Syncing;
                Directory.CreateDirectory(_cacheRoot);
                WriteAtomically(_metadataFile, JsonSerializer.SerializeToUtf8Bytes(cache, JsonOptions));
            }
            catch (Exception)
            {
                // A cache write failure must never break browsing.
            }
        }
    }

    private static void WriteAtomically(string path, byte[] data)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, data);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            TryDelete(temporary);
        }
    }

    // ======================================================================================
    //  Errors and URL helpers
    // ======================================================================================

    private string ResolveUrl(WorkshopItem item, string? url, string fallbackPath)
    {
        var value = string.IsNullOrWhiteSpace(url) ? fallbackPath : url.Trim();
        if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return value;
        return _baseUrl + (value.StartsWith('/') ? value : "/" + value);
    }

    private static async Task<WorkshopException> CreateResponseExceptionAsync(HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        var code = "server_error";
        var message = $"The Workshop server answered with HTTP {status}.";
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (document.RootElement.TryGetProperty("error", out var errorElement) &&
                    errorElement.ValueKind == JsonValueKind.String)
                    code = errorElement.GetString() ?? code;
                if (document.RootElement.TryGetProperty("message", out var messageElement) &&
                    messageElement.ValueKind == JsonValueKind.String)
                    message = messageElement.GetString() ?? message;
            }
        }
        catch (Exception)
        {
            // Keep the generic status message when the body is not JSON.
        }
        return new WorkshopException(message, code, status);
    }

    private static WorkshopException WrapException(Exception exception)
    {
        return exception switch
        {
            WorkshopException workshop => workshop,
            TaskCanceledException or TimeoutException => new WorkshopException(
                "The Workshop server took too long to answer.", "timeout", 0, exception),
            HttpRequestException => new WorkshopException(
                "The Workshop server is not reachable. Make sure the backend is running and the server URL is correct.",
                "server_unreachable", 0, exception),
            JsonException => new WorkshopException(
                "The Workshop server returned an invalid response.", "invalid_response", 0, exception),
            _ => new WorkshopException(exception.Message, "workshop_error", 0, exception)
        };
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
        _thumbnailGate.Dispose();
    }
}
