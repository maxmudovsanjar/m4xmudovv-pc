using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LibVLCSharp.Shared;

namespace m4xmudovv.Services;

/// <summary>Creates and owns one video window per monitor. Must be used from the WPF UI thread.</summary>
internal sealed class VideoWallpaperHost
{
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan SettleTime = TimeSpan.FromMilliseconds(800);
    private readonly List<VideoWallpaperWindow> _windows = new();

    public bool IsRunning => _windows.Count > 0;

    public async Task<WallpaperApplyResult> StartAsync(string path, string title, WallpaperApplyOptions options, CancellationToken cancellationToken)
    {
        Stop();
        AppLog.Info($"=== Video wallpaper requested: '{title}' path='{path}' fit={options.FitMode} speed={options.SpeedRatio}x volume={options.Volume}");
        WallpaperDiagnostics.LogEnvironment();

        var fileProblem = WallpaperDiagnostics.PreflightFile(path);
        if (fileProblem is not null)
            return WallpaperApplyResult.FailWithLog(LocalizationService.F("host.video.cannotUse", title, fileProblem));

        // The WorkerW layer is created on request; retry briefly in case the shell is slow to create it.
        var layout = NativeMethods.DiscoverShell();
        for (var attempt = 2; !layout.IsValid && attempt <= 5; attempt++)
        {
            AppLog.Warn($"Shell discovery attempt {attempt - 1} failed: {layout.Error}. Retrying…");
            await Task.Delay(300, cancellationToken);
            layout = NativeMethods.DiscoverShell();
        }
        foreach (var line in NativeMethods.DescribeShell()) AppLog.Info("Shell: " + line);

        if (!layout.IsValid)
            return WallpaperApplyResult.FailWithLog(LocalizationService.F("host.video.startFailed", layout.Error));
        AppLog.Info($"Shell layout: {layout.Kind}; WorkerW: {NativeMethods.DescribeWindow(layout.WorkerW)}");

        var detectedMonitors = DesktopWallpaperApi.GetMonitors();
        var monitors = options.MonitorIds is { Count: > 0 }
            ? detectedMonitors.Where(m => options.MonitorIds.Contains(m.Id, StringComparer.OrdinalIgnoreCase)).ToList()
            : detectedMonitors.ToList();
        if (monitors.Count == 0)
            return WallpaperApplyResult.FailWithLog(LocalizationService.T("host.video.noMonitors"));
        AppLog.Info($"Video target selection: mode={options.MonitorMode}, selected={monitors.Count}/{detectedMonitors.Count}, ids={string.Join(",", monitors.Select(m => m.Id))}");
        if (options.MonitorMode == MultiMonitorMode.Individual && options.MonitorWallpaperPaths is not null)
        {
            foreach (var monitor in monitors)
            {
                if (!options.MonitorWallpaperPaths.TryGetValue(monitor.Id, out var assigned) || !File.Exists(assigned)) continue;
                var extension = Path.GetExtension(assigned).ToLowerInvariant();
                if (extension is not (".mp4" or ".webm" or ".wmv" or ".mov" or ".mkv"))
                    AppLog.Warn($"Ignoring non-video Individual assignment for monitor {monitor.Id}: '{assigned}'");
                else
                    AppLog.Info($"Individual video assignment: monitor={monitor.Id}, path='{assigned}'");
            }
        }
        var renderMonitors = options.MonitorMode == MultiMonitorMode.Span
            ? new[] { new MonitorInfo("virtual-desktop", monitors.Min(m => m.Left), monitors.Min(m => m.Top), monitors.Max(m => m.Right), monitors.Max(m => m.Bottom), monitors.Any(m => m.IsPrimary)) }
            : monitors.ToArray();

        var targets = layout.IsRaisedDesktop && layout.ShellDefView != IntPtr.Zero
            ? new List<AttachTarget> { new(layout.Progman, layout.ShellDefView, LocalizationService.T("attach.target.raisedDesktop"), UseLayeredParenting: true) }
            : new List<AttachTarget> { new(layout.WorkerW, IntPtr.Zero, LocalizationService.T("attach.target.workerw")) };

        if (layout.IsProgmanChild && !layout.IsRaisedDesktop)
            targets.Add(new AttachTarget(layout.Progman, NativeMethods.HWND_BOTTOM, LocalizationService.T("attach.target.progmanBottom")));

        // Hardware decoding is preferred, but some GPU/driver combinations report Playing while
        // leaving the decoded clock at 0 ms. A clean software-engine restart handles that case.
        var attempts = new[] { true, false };
        var errors = new List<string>();
        foreach (var useHardwareDecoding in attempts)
        {
            var result = await StartWithEngineAsync(path, title, options, layout, renderMonitors, targets, useHardwareDecoding, cancellationToken);
            if (result.Success) return result;
            errors.Add(result.Message);
            if (!useHardwareDecoding)
                break;

            AppLog.Warn($"Hardware-first playback failed for '{title}'. Retrying with software decoding.");
            Stop();
            DesktopWallpaperApi.ReapplyCurrent();
        }

        var summary = string.Join("\n", errors.Where(error => !string.IsNullOrWhiteSpace(error)).Select(error => "• " + error));
        return WallpaperApplyResult.FailWithLog(LocalizationService.F("host.video.allDecodersFailed", summary));
    }

    private async Task<WallpaperApplyResult> StartWithEngineAsync(
        string path,
        string title,
        WallpaperApplyOptions options,
        ShellLayout layout,
        IReadOnlyList<MonitorInfo> monitors,
        IReadOnlyList<AttachTarget> targets,
        bool useHardwareDecoding,
        CancellationToken cancellationToken)
    {
        var mode = useHardwareDecoding ? "hardware-first" : "software";
        AppLog.Info($"Starting video engine mode={mode} monitors={monitors.Count} file='{path}'");
        try
        {
            var engine = VideoWallpaperWindow.GetEngine(useHardwareDecoding);
            // Keep this attempt's windows in a local list: the shared _windows list may be cleared by Stop while
            // the ready/game-health awaits are in flight, and results must stay aligned with their windows.
            var attemptWindows = new List<VideoWallpaperWindow>();
            foreach (var monitor in monitors)
            {
                var monitorPath = path;
                if (options.MonitorMode == MultiMonitorMode.Individual && options.MonitorWallpaperPaths is not null &&
                    options.MonitorWallpaperPaths.TryGetValue(monitor.Id, out var assigned) && File.Exists(assigned) &&
                    Path.GetExtension(assigned).ToLowerInvariant() is ".mp4" or ".webm" or ".wmv" or ".mov" or ".mkv")
                    monitorPath = assigned;
                var window = new VideoWallpaperWindow(monitorPath, monitor, targets, options, engine);
                attemptWindows.Add(window);
                _windows.Add(window);
                window.Show();
            }

            if (layout.IsRaisedDesktop)
                EnsureWorkerWZOrder(layout);

            var all = Task.WhenAll(attemptWindows.Select(window => window.Ready));
            var finished = await Task.WhenAny(all, Task.Delay(OpenTimeout, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            if (!ReferenceEquals(finished, all))
            {
                Stop();
                DesktopWallpaperApi.ReapplyCurrent();
                return WallpaperApplyResult.FailWithLog(LocalizationService.F("host.video.openTimeout", OpenTimeout.TotalSeconds.ToString("0"), title, mode));
            }

            var results = await all;
            var failures = new List<string>();
            var survivors = new List<VideoWallpaperWindow>();
            for (var i = 0; i < attemptWindows.Count; i++)
            {
                if (results[i] is null) survivors.Add(attemptWindows[i]);
                else
                {
                    failures.Add(LocalizationService.F("host.video.monitorFailed", attemptWindows[i].Monitor.Id, results[i]));
                    attemptWindows[i].Stop();
                }
            }
            _windows.Clear();
            _windows.AddRange(survivors);

            if (_windows.Count == 0)
            {
                DesktopWallpaperApi.ReapplyCurrent();
                var detail = failures.Count > 0 ? failures[0] : LocalizationService.T("host.video.allMonitorsFailed");
                return WallpaperApplyResult.FailWithLog(LocalizationService.F("host.video.decoderFailed", mode, detail));
            }

            // "Opened" is not enough: confirm the output is attached and the decoded clock advances.
            await Task.Delay(SettleTime, cancellationToken);
            var healthy = new List<VideoWallpaperWindow>();
            foreach (var window in _windows)
            {
                AppLog.Info("Check: " + window.DescribeState());
                if (!window.IsStillAttachedAndVisible())
                {
                    failures.Add(LocalizationService.F("host.video.monitorFailed", window.Monitor.Id, LocalizationService.T("host.video.windowGone")));
                    window.Stop();
                }
                else if (!window.IsPlaybackProgressing())
                {
                    failures.Add(LocalizationService.F("host.video.monitorFailed", window.Monitor.Id, LocalizationService.F("host.video.decoderStalled", mode)));
                    window.Stop();
                }
                else healthy.Add(window);
            }
            _windows.Clear();
            _windows.AddRange(healthy);

            if (_windows.Count == 0)
            {
                DesktopWallpaperApi.ReapplyCurrent();
                var detail = failures.Count > 0 ? failures[0] : LocalizationService.T("host.video.healthCheckFailed");
                return WallpaperApplyResult.FailWithLog(LocalizationService.F("host.video.decoderFailed", mode, detail));
            }

            var attached = string.Join(", ", _windows.Select(window => window.AttachedTo).Distinct());
            var message = LocalizationService.F("host.video.success", title, _windows.Count, monitors.Count, options.FitMode, options.SpeedRatio.ToString("0.##"), mode, attached);
            if (failures.Count > 0) message += LocalizationService.F("host.problems", string.Join("; ", failures));
            AppLog.Info("=== Video wallpaper OK: " + message);
            return WallpaperApplyResult.Ok(message);
        }
        catch (OperationCanceledException)
        {
            Stop();
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Error($"Video wallpaper start failed in {mode} mode.", ex);
            Stop();
            DesktopWallpaperApi.ReapplyCurrent();
            return WallpaperApplyResult.FailWithLog(LocalizationService.F("host.video.decoderFailed", mode, ex.Message));
        }
    }

    public void UpdateOptions(WallpaperApplyOptions options)
    {
        foreach (var window in _windows) window.ApplyOptions(options);
    }

    public void Pause()
    {
        foreach (var window in _windows) window.PauseVideo();
    }

    public void Resume()
    {
        foreach (var window in _windows) window.ResumeVideo();
    }

    public void Stop()
    {
        if (_windows.Count == 0) return;
        AppLog.Info($"Stopping {_windows.Count} video wallpaper window(s).");
        foreach (var window in _windows) window.Stop();
        _windows.Clear();
    }

    private static void EnsureWorkerWZOrder(ShellLayout layout)
    {
        if (!layout.IsRaisedDesktop || layout.WorkerW == IntPtr.Zero || layout.Progman == IntPtr.Zero) return;
        if (NativeMethods.GetLastChildWindow(layout.Progman) == layout.WorkerW) return;

        AppLog.Warn("Raised desktop WorkerW was not the last Progman child; restoring it to HWND_BOTTOM.");
        NativeMethods.SetWindowPos(layout.WorkerW, NativeMethods.HWND_BOTTOM, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }
}
