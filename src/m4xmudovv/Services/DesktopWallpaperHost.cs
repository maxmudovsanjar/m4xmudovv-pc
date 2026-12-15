using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using m4xmudovv.Models;

namespace m4xmudovv.Services;

/// <summary>
/// Applies library items to the real Windows desktop.
/// Images use the Windows wallpaper API (per monitor, with fit mode) and are verified by asking Windows
/// what it now reports. Videos are hosted by <see cref="VideoWallpaperHost"/> in the shell's wallpaper
/// layer behind the desktop icons. Every step is logged (see <see cref="AppLog"/>).
/// Must be used from the WPF UI thread.
/// </summary>
public sealed class DesktopWallpaperHost : IWallpaperHost
{
    // Formats the Windows wallpaper API accepts reliably. Everything else (e.g. GIF) is converted to PNG first.
    private static readonly string[] NativeImageExtensions = [".jpg", ".jpeg", ".png", ".bmp"];

    private readonly VideoWallpaperHost _video = new();
    private readonly HtmlWallpaperHost _html = new();
    // Playlist rotation, "restore last wallpaper" and the Apply button can all request an apply at once. Serialising
    // them prevents one attempt from clearing/rebuilding the renderer windows of another one.
    private readonly SemaphoreSlim _applyGate = new(1, 1);
    private readonly string _convertedDirectory = Path.Combine(
        AppPaths.DataRoot,
        "wallpapers");

    public bool IsVideoWallpaperRunning => _video.IsRunning || _html.IsRunning;

    public async Task<WallpaperApplyResult> ApplyAsync(WallpaperItem wallpaper, WallpaperApplyOptions options, CancellationToken cancellationToken = default)
    {
        await _applyGate.WaitAsync(cancellationToken);
        try
        {
            AppLog.Info($"ApplyAsync: title='{wallpaper.Title}' type={wallpaper.Type} path='{wallpaper.FilePath}'");
            if (string.IsNullOrWhiteSpace(wallpaper.FilePath))
                return WallpaperApplyResult.FailWithLog(LocalizationService.F("service.imageNoPath", wallpaper.Title));

            if (wallpaper.Type == WallpaperType.Video)
            {
                _html.Stop();
                return await _video.StartAsync(wallpaper.FilePath, wallpaper.Title, options, cancellationToken);
            }
            if (wallpaper.Type == WallpaperType.Html)
            {
                _video.Stop();
                return await _html.StartAsync(wallpaper.FilePath, wallpaper.Title, cancellationToken);
            }
            return await ApplyImageAsync(wallpaper, options, cancellationToken);
        }
        finally
        {
            _applyGate.Release();
        }
    }

    public async Task<WallpaperApplyResult> ApplyIndividualImagesAsync(IReadOnlyDictionary<string, string> paths, WallpaperApplyOptions options, CancellationToken cancellationToken = default)
    {
        await _applyGate.WaitAsync(cancellationToken);
        try
        {
            var monitors = DesktopWallpaperApi.GetMonitors();
            if (monitors.Count == 0) return WallpaperApplyResult.FailWithLog(LocalizationService.T("host.video.noMonitors"));
            var assignments = new List<(MonitorInfo Monitor, string Path)>();
            foreach (var monitor in monitors)
            {
                if (!paths.TryGetValue(monitor.Id, out var source) || string.IsNullOrWhiteSpace(source))
                    return WallpaperApplyResult.FailWithLog(LocalizationService.F("monitor.assignmentMissing", monitor.Id));
                var problem = WallpaperDiagnostics.PreflightFile(source);
                if (problem is not null) return WallpaperApplyResult.FailWithLog(LocalizationService.F("service.imageCannotUse", source, problem));
                assignments.Add((monitor, await PrepareImageFileAsync(source, cancellationToken)));
            }

            _video.Stop();
            _html.Stop();
            DesktopWallpaperApi.SetImages(assignments, options.FitMode);
            var summary = LocalizationService.F("monitor.individualSuccess", monitors.Count);
            AppLog.Info($"Individual static wallpapers applied on {monitors.Count} monitor(s).");
            return WallpaperApplyResult.Ok(summary);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Error("Individual monitor wallpaper apply failed.", ex);
            return WallpaperApplyResult.FailWithLog(ex.Message);
        }
        finally { _applyGate.Release(); }
    }

    private async Task<WallpaperApplyResult> ApplyImageAsync(WallpaperItem wallpaper, WallpaperApplyOptions options, CancellationToken cancellationToken)
    {
        AppLog.Info($"=== Image wallpaper requested: '{wallpaper.Title}' fit={options.FitMode}");
        WallpaperDiagnostics.LogEnvironment();

        var policy = WallpaperDiagnostics.DetectPolicyBlock();
        if (policy is not null) return WallpaperApplyResult.FailWithLog(policy);

        var fileProblem = WallpaperDiagnostics.PreflightFile(wallpaper.FilePath);
        if (fileProblem is not null)
            return WallpaperApplyResult.FailWithLog(LocalizationService.F("service.imageCannotUse", wallpaper.Title, fileProblem));

        string file;
        try { file = await PrepareImageFileAsync(wallpaper.FilePath, cancellationToken); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Error("Preparing the image failed.", ex);
            return WallpaperApplyResult.FailWithLog(LocalizationService.F("service.imageDecodeFailed", wallpaper.Title, ex.Message));
        }
        AppLog.Info($"Wallpaper file to apply: '{file}'");

        // A static wallpaper replaces any running video wallpaper.
        var hadWallpaper = _video.IsRunning || _html.IsRunning;
        _video.Stop();
        _html.Stop();

        var attempts = new List<string>();

        // Attempt 1: IDesktopWallpaper (per monitor, supports Fill / Fit / Stretch).
        try
        {
            var detectedMonitors = DesktopWallpaperApi.GetMonitors();
            var targets = options.MonitorIds is { Count: > 0 }
                ? detectedMonitors.Where(m => options.MonitorIds.Contains(m.Id, StringComparer.OrdinalIgnoreCase)).ToList()
                : detectedMonitors.ToList();
            if (targets.Count == 0) return WallpaperApplyResult.FailWithLog(LocalizationService.T("host.video.noMonitors"));
            if (options.MonitorIds is { Count: > 0 })
                DesktopWallpaperApi.SetImages(targets.Select(m => (m, file)).ToList(), options.FitMode == WallpaperFitMode.Span ? WallpaperFitMode.Fill : options.FitMode);
            else
                DesktopWallpaperApi.SetImage(file, options.FitMode);
            AppLog.Info("IDesktopWallpaper.SetPosition + SetWallpaper(all monitors) returned S_OK.");
            var verification = DesktopWallpaperApi.Verify(file, options.FitMode);
            AppLog.Info($"IDesktopWallpaper verification: available={verification.Available} matches={verification.Matches} ({verification.Details})");
            if (verification.Matches) return Success(wallpaper, options, "IDesktopWallpaper", verification.Details);
            attempts.Add(LocalizationService.F(verification.Available ? "diag.iDesktop.different" : "diag.iDesktop.unconfirmed", verification.Details));
        }
        catch (Exception ex)
        {
            AppLog.Error("IDesktopWallpaper failed.", ex);
            attempts.Add(LocalizationService.F("diag.engine", "IDesktopWallpaper", Describe(ex)));
        }

        // Attempt 2: classic registry + SystemParametersInfo.
        try
        {
            DesktopWallpaperApi.SetImageLegacy(file, options.FitMode);
            AppLog.Info("SystemParametersInfo(SPI_SETDESKWALLPAPER) returned TRUE.");
            var verification = DesktopWallpaperApi.Verify(file, options.FitMode);
            AppLog.Info($"Post-SPI verification: available={verification.Available} matches={verification.Matches} ({verification.Details})");
            if (verification.Matches) return Success(wallpaper, options, "SystemParametersInfo", verification.Details);

            if (!verification.Available)
            {
                // IDesktopWallpaper cannot be queried on this system. SPI_SETDESKWALLPAPER returning TRUE is
                // not enough on its own, so confirm the path through the independent SPI_GETDESKWALLPAPER API.
                var reported = NativeMethods.GetCurrentWallpaperViaSpi();
                AppLog.Info($"SPI_GETDESKWALLPAPER reports '{reported}'");
                if (PathsEqual(reported, file))
                    return Success(wallpaper, options, "SystemParametersInfo", "Windows confirmed the wallpaper path via SPI_GETDESKWALLPAPER");

                attempts.Add(LocalizationService.F("diag.spi.reported", reported ?? string.Empty, file));
            }
            attempts.Add(LocalizationService.F("diag.spi.different", verification.Details));
        }
        catch (Exception ex)
        {
            AppLog.Error("SystemParametersInfo failed.", ex);
            attempts.Add(LocalizationService.F("diag.engine", "SystemParametersInfo", Describe(ex)));
        }

        if (hadWallpaper) DesktopWallpaperApi.ReapplyCurrent();
        return WallpaperApplyResult.FailWithLog(
            LocalizationService.F("service.notApplied", wallpaper.Title, string.Join("\n", attempts.Select(a => "• " + a))));
    }

    private static WallpaperApplyResult Success(WallpaperItem wallpaper, WallpaperApplyOptions options, string method, string detail)
    {
        var monitorCount = DesktopWallpaperApi.GetMonitors().Count;
        var message = LocalizationService.F("host.image.success", wallpaper.Title, monitorCount, options.FitMode);
        AppLog.Info($"=== Image wallpaper OK via {method}: {message} [{detail}]");
        return WallpaperApplyResult.Ok(message);
    }

    private static string Describe(Exception ex) => (ex is COMException or InvalidCastException or UnauthorizedAccessException)
        ? $"{ex.Message} (HRESULT 0x{ex.HResult:X8})"
        : ex.Message;

    private static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Returns a file the Windows wallpaper API can read, converting unusual formats to a cached PNG.</summary>
    private async Task<string> PrepareImageFileAsync(string path, CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (NativeImageExtensions.Contains(extension)) return path;

        var info = new FileInfo(path);
        var identity = $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
        var target = Path.Combine(_convertedDirectory, hash + ".png");
        if (File.Exists(target) && new FileInfo(target).Length > 0) return target;

        AppLog.Info($"Converting '{path}' ({extension}) to PNG '{target}'");
        await Task.Run(() =>
        {
            Directory.CreateDirectory(_convertedDirectory);
            var decoder = BitmapDecoder.Create(new Uri(path, UriKind.Absolute), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(decoder.Frames[0]));
            var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = File.Create(temp)) encoder.Save(stream);
                File.Move(temp, target, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
            }
        }, cancellationToken);
        return target;
    }

    /// <summary>Applies a changed Fit mode / speed to a running video wallpaper.</summary>
    public void UpdateVideoOptions(WallpaperApplyOptions options) => _video.UpdateOptions(options);

    public Task PauseAsync(CancellationToken cancellationToken = default)
    {
        _video.Pause();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops video decoding while the Windows session is locked (nobody can see the screen) and reports whether
    /// there was a running video wallpaper to resume. HTML wallpapers are left alone: they are browser content,
    /// not a decoder, and stopping them would reload the page on every unlock.
    /// </summary>
    public bool PauseVideoForSessionLock()
    {
        if (!_video.IsRunning) return false;
        _video.Pause();
        return true;
    }

    /// <summary>Resumes a video wallpaper paused by <see cref="PauseVideoForSessionLock"/>.</summary>
    public void ResumeVideoForSessionUnlock() => _video.Resume();

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        Shutdown();
        return Task.CompletedTask;
    }

    /// <summary>Removes a running video wallpaper and repaints the static wallpaper. Safe to call repeatedly.</summary>
    public void Shutdown()
    {
        if (!_video.IsRunning && !_html.IsRunning) return;
        _video.Stop();
        _html.Stop();
        DesktopWallpaperApi.ReapplyCurrent();
    }
}
