using System.Diagnostics;

namespace SteamBuildIdManager.Core.Services;

/// <summary>Outcome of a Steam shutdown/start/restart sequence.</summary>
public sealed record SteamRestartResult(
    bool Success,
    bool WasRunning,
    bool Stopped,
    bool Started,
    string Message);

/// <summary>
/// Closes and relaunches the local Steam client. Steam only re-reads appmanifest files on
/// startup, and edits made while it runs can be overwritten by its in-memory state, so writes
/// are wrapped in EnsureStopped → write → Start. All process operations are injectable so the
/// timing logic can be tested without a real Steam installation.
/// </summary>
public sealed class SteamRestartService
{
    public static readonly TimeSpan DefaultStopTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultStartTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(500);
    public const string ShutdownArguments = "-shutdown";

    private readonly string _steamInstallPath;
    private readonly Func<bool> _isRunning;
    private readonly Func<string, Task> _requestShutdown;
    private readonly Func<string, bool> _startProcess;
    private readonly Func<TimeSpan, Task> _delay;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _stopTimeout;
    private readonly TimeSpan _startTimeout;

    public SteamRestartService(
        string? steamInstallPath,
        Func<bool>? isRunning = null,
        Func<string, Task>? requestShutdown = null,
        Func<string, bool>? startProcess = null,
        Func<TimeSpan, Task>? delay = null,
        TimeSpan? pollInterval = null,
        TimeSpan? stopTimeout = null,
        TimeSpan? startTimeout = null)
    {
        _steamInstallPath = (steamInstallPath ?? "").Trim();
        _isRunning = isRunning ?? SteamProcessIsRunning;
        _requestShutdown = requestShutdown ?? DefaultRequestShutdown;
        _startProcess = startProcess ?? DefaultStartProcess;
        _delay = delay ?? (interval => Task.Delay(interval));
        _pollInterval = pollInterval ?? DefaultPollInterval;
        if (_pollInterval <= TimeSpan.Zero) _pollInterval = DefaultPollInterval;
        _stopTimeout = stopTimeout ?? DefaultStopTimeout;
        _startTimeout = startTimeout ?? DefaultStartTimeout;
    }

    public string SteamExecutablePath => string.IsNullOrWhiteSpace(_steamInstallPath)
        ? ""
        : Path.Combine(_steamInstallPath, "steam.exe");

    public bool HasSteamExecutable => !string.IsNullOrWhiteSpace(SteamExecutablePath)
        && File.Exists(SteamExecutablePath);

    public bool IsRunning() => _isRunning();

    /// <summary>Ask a running Steam to exit with <c>steam.exe -shutdown</c> and wait for it to disappear.</summary>
    public async Task<SteamRestartResult> ShutdownAsync(CancellationToken cancellationToken = default)
    {
        if (!HasSteamExecutable)
            return new(false, false, false, false, "找不到 steam.exe，请先在设置中配置正确的 Steam 安装路径。");

        if (!_isRunning())
            return new(true, false, true, false, "Steam 未运行。");

        try
        {
            await _requestShutdown(SteamExecutablePath).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new(false, true, false, false, "请求 Steam 退出失败：" + ex.Message);
        }

        var maxAttempts = Math.Max(1, (int)Math.Ceiling(_stopTimeout / _pollInterval));
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_isRunning())
                return new(true, true, true, false, "Steam 已退出。");
            await _delay(_pollInterval).ConfigureAwait(false);
        }

        if (!_isRunning())
            return new(true, true, true, false, "Steam 已退出。");

        return new(false, true, false, false,
            $"Steam 未在 {Math.Max(1, (int)_stopTimeout.TotalSeconds)} 秒内退出，请手动完全退出 Steam（含托盘）后重试。");
    }

    /// <summary>Start steam.exe when it is not already running.</summary>
    public async Task<SteamRestartResult> StartAsync(CancellationToken cancellationToken = default)
    {
        if (!HasSteamExecutable)
            return new(false, false, false, false, "找不到 steam.exe，请先在设置中配置正确的 Steam 安装路径。");

        if (_isRunning())
            return new(true, true, true, false, "Steam 已在运行。");

        bool started;
        try
        {
            started = _startProcess(SteamExecutablePath);
        }
        catch (Exception ex)
        {
            return new(false, false, true, false, "启动 Steam 失败：" + ex.Message);
        }

        if (!started)
            return new(false, false, true, false, "启动 Steam 失败，请检查 Steam 安装是否完整。");

        var maxAttempts = Math.Max(1, (int)Math.Ceiling(_startTimeout / _pollInterval));
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_isRunning())
                return new(true, false, true, true, "Steam 已启动。");
            await _delay(_pollInterval).ConfigureAwait(false);
        }

        return new(true, false, true, true,
            $"已请求启动 Steam，但 {Math.Max(1, (int)_startTimeout.TotalSeconds)} 秒内未检测到进程，请查看任务栏。");
    }

    /// <summary>Stop (if running) and then start Steam again.</summary>
    public async Task<SteamRestartResult> RestartAsync(CancellationToken cancellationToken = default)
    {
        var stop = await ShutdownAsync(cancellationToken).ConfigureAwait(false);
        if (!stop.Success) return stop;

        var start = await StartAsync(cancellationToken).ConfigureAwait(false);
        var message = stop.WasRunning
            ? (start.Success ? "Steam 已重启，配置将在启动后生效。" : start.Message)
            : (start.Success ? "Steam 已启动，配置将在启动后生效。" : start.Message);
        return new(start.Success, stop.WasRunning, stop.Stopped, start.Started, message);
    }

    private static bool SteamProcessIsRunning() => SteamProcess.IsRunning();

    private static Task DefaultRequestShutdown(string steamExecutable)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = steamExecutable,
            Arguments = ShutdownArguments,
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        return Task.CompletedTask;
    }

    private bool DefaultStartProcess(string steamExecutable)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = steamExecutable,
            UseShellExecute = true,
        };
        if (!string.IsNullOrWhiteSpace(_steamInstallPath))
            startInfo.WorkingDirectory = _steamInstallPath;
        return Process.Start(startInfo) != null;
    }
}