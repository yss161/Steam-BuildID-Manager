using System.Collections.ObjectModel;
using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using SteamBuildIdManager.Core.Models;
using SteamBuildIdManager.Core.Services;
using SteamBuildIdManager.Models;
using SteamBuildIdManager.Views.Dialogs;
using Windows.ApplicationModel.DataTransfer;

namespace SteamBuildIdManager.Views.Pages;

public sealed partial class LibraryPage : Page
{
    private readonly SettingsService _settingsService = new();
    private readonly SteamDownloadCleanupService _cleanupService = new();
    private BuildIdUpdateService _updateService = new(new SteamBuildIdProvider());
    private readonly ObservableCollection<ManifestRow> _rows = new();
    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();
    private readonly List<LogEntry> _logEntries = new();

    private AppSettings _settings = new();
    private IReadOnlyList<AcfManifest> _manifests = Array.Empty<AcfManifest>();
    private IReadOnlyList<DownloadResidue> _residues = Array.Empty<DownloadResidue>();
    private bool _busy;
    private bool _suppressToggle;
    private bool _suppressRestartToggle;

    public LibraryPage()
    {
        InitializeComponent();
        ManifestList.ItemsSource = _rows;
        AppLog.EntryAdded += OnLogEntryAdded;
        Unloaded += (_, _) => AppLog.EntryAdded -= OnLogEntryAdded;

        foreach (var entry in AppLog.Snapshot()) _logEntries.Add(entry);
        RenderLog();
    }

    private void OnLogEntryAdded(object? sender, LogEntry entry)
    {
        // Services log from background threads; marshal before touching UI collections.
        if (!_dispatcher.TryEnqueue(() =>
            {
                _logEntries.Add(entry);
                if (_logEntries.Count > 200) _logEntries.RemoveRange(0, _logEntries.Count - 200);
                RenderLog(scrollToEnd: true);
            }))
        {
            return;
        }
    }

    private void RenderLog(bool scrollToEnd = false)
    {
        LogText.Text = _logEntries.Count == 0
            ? "暂无日志。"
            : string.Join(Environment.NewLine, _logEntries.Select(entry => entry.DisplayText));
        LogHintText.Text = $"{_logEntries.Count} 条 · 同时写入 {Path.Combine(AppPaths.LogDirectory, "app.log")}";
        if (scrollToEnd) LogScroll.ChangeView(null, LogScroll.ScrollableHeight, null);
    }

    private void ClearLog_Click(object sender, RoutedEventArgs e)
    {
        AppLog.Clear();
        _logEntries.Clear();
        RenderLog();
        AppLog.Info("日志已清空。");
    }

    private void OpenLogFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogDirectory);
            Process.Start(new ProcessStartInfo
            {
                FileName = AppPaths.LogDirectory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            ShowInfo("无法打开日志目录", ex.Message, InfoBarSeverity.Warning);
        }
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await RefreshAsync(autoCheck: true);
    }

    private async Task RefreshAsync(bool autoCheck)
    {
        if (_busy) return;

        _settings = _settingsService.Load();
        _updateService = CreateUpdateService(_settings);
        _suppressToggle = true;
        ShowAllToggle.IsOn = _settings.ShowAllSteamGames;
        _suppressToggle = false;
        _suppressRestartToggle = true;
        AutoRestartToggle.IsOn = _settings.AutoRestartSteamAfterWrite;
        _suppressRestartToggle = false;

        var roots = ResolveLibraryRoots(_settings);
        if (roots.Count == 0)
        {
            _manifests = Array.Empty<AcfManifest>();
            _residues = Array.Empty<DownloadResidue>();
            RebuildRows();
            ShowInfo("未找到 Steam 库",
                "没有检测到包含 steamapps 的 Steam 库文件夹。请在设置中填写 Steam 安装路径，或手动添加库文件夹。",
                InfoBarSeverity.Warning);
            return;
        }

        SetBusy(true, "正在扫描 ACF…");
        AppLog.Info($"开始扫描 Steam 库：{string.Join("；", roots)}");
        try
        {
            var scan = await Task.Run(() => _updateService.Scan(roots));
            _manifests = scan.Manifests;

            var (names, addedAppIds) = AddedGameLookup();
            try
            {
                var cleanupScan = await Task.Run(() => _cleanupService.Scan(roots, names, addedAppIds));
                _residues = cleanupScan.Residues;
                foreach (var error in cleanupScan.Errors.Take(3))
                    AppLog.Warning($"下载残留扫描：{error}");
            }
            catch (Exception ex)
            {
                _residues = Array.Empty<DownloadResidue>();
                AppLog.Warning("扫描下载残留失败：" + ex.Message);
            }

            RebuildRows();
            AppLog.Success($"扫描完成：找到 {_manifests.Count} 个 ACF，显示 {_rows.Count} 个配置。" +
                           (_residues.Count > 0 ? $"发现 {_residues.Count} 项下载残留。" : ""));

            if (scan.Errors.Count > 0)
            {
                foreach (var error in scan.Errors.Take(3)) AppLog.Warning($"ACF 读取失败：{error}");
                ShowInfo("部分 ACF 无法读取",
                    string.Join("\n", scan.Errors.Take(3)) + (scan.Errors.Count > 3 ? $"\n…另有 {scan.Errors.Count - 3} 个错误" : ""),
                    InfoBarSeverity.Warning);
            }
            else if (_rows.Count > 0)
            {
                PageInfoBar.IsOpen = false;
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("扫描 Steam 库失败", ex);
            ShowInfo("扫描失败", ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            SetBusy(false);
        }

        UpdateSummary();
        if (autoCheck && _rows.Count > 0 && _rows.Any(row => row.State == BuildIdState.Unknown))
            await RunCheckAsync(forceRefresh: false, onlyUnknown: true);
    }

    /// <summary>
    /// Compose the provider chain from settings. The local Steam cache and the direct Steam query are
    /// preferred because they reflect what Steam itself knows; the third-party mirror and SteamCMD
    /// remain as fallbacks. A source that is unavailable is simply skipped.
    /// </summary>
    private static BuildIdUpdateService CreateUpdateService(AppSettings settings)
    {
        var mode = DataSourceModes.Normalize(settings.DataSource);
        var api = new SteamBuildIdProvider();
        if (mode == DataSourceModes.ApiOnly) return new BuildIdUpdateService(api);

        var cachePath = SteamAppCacheReader.FindCachePath(settings.SteamInstallPath);
        var cache = cachePath == null ? null : new SteamAppCacheBuildIdProvider(cachePath);
        var live = new SteamLiveBuildIdProvider();

        var steamCmdPath = SteamCmdLocator.ResolveOrDeploy(settings.SteamCmdPath, settings.SteamInstallPath);
        var steamCmd = steamCmdPath == null
            ? null
            : new SteamCmdBuildIdProvider(new SteamCmdService(steamCmdPath));

        var sources = new List<(string Name, IBuildIdProvider Provider)>();

        if (mode == DataSourceModes.SteamCmdOnly)
        {
            if (steamCmd == null)
            {
                AppLog.Warning("已选择仅 SteamCMD，但未找到 steamcmd.exe，本次回退到在线接口。");
                return new BuildIdUpdateService(api);
            }
            return new BuildIdUpdateService(new CompositeBuildIdProvider(new[] { ("SteamCMD", (IBuildIdProvider)steamCmd) }));
        }

        // Local cache first (instant, offline), then the direct Steam query, then the mirror.
        if (cache != null) sources.Add(("本机 Steam 缓存", (IBuildIdProvider)cache));
        sources.Add(("Steam 直连", (IBuildIdProvider)live));
        if (steamCmd != null) sources.Add(("SteamCMD", (IBuildIdProvider)steamCmd));
        sources.Add(("api.steamcmd.net", (IBuildIdProvider)api));

        if (mode == DataSourceModes.ApiFirst)
        {
            sources = sources
                .OrderBy(pair => pair.Name == "api.steamcmd.net" ? 0 : pair.Name == "SteamCMD" ? 1 : 2)
                .ToList();
        }

        AppLog.Info("数据源顺序：" + string.Join(" → ", sources.Select(pair => pair.Name)) +
                    (cachePath == null ? "（本机缓存未找到）" : $"（缓存：{cachePath}）"));

        return new BuildIdUpdateService(new CompositeBuildIdProvider(sources));
    }

    private IReadOnlyList<string> ResolveLibraryRoots(AppSettings settings)
    {
        var configured = (settings.SteamLibraryPaths ?? new List<string>())
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Where(SteamLocator.IsLibraryRoot)
            .Select(SteamLocator.NormalizeLibraryRoot)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (configured.Count > 0) return configured;

        var installPath = ResolveSteamInstallPath(settings);
        return SteamLocator.DetectLibraryPaths(installPath);
    }

    private static string ResolveSteamInstallPath(AppSettings settings) =>
        string.IsNullOrWhiteSpace(settings.SteamInstallPath)
            ? SteamLocator.DetectSteamInstallPath() ?? ""
            : settings.SteamInstallPath;

    private SteamRestartService CreateSteamService() =>
        new(ResolveSteamInstallPath(_settings));

    private void RebuildRows()
    {
        var previous = _rows.ToDictionary(row => row.AppId, StringComparer.Ordinal);
        _rows.Clear();

        foreach (var manifest in AddedManifests())
        {
            var row = new ManifestRow(manifest);
            if (previous.TryGetValue(manifest.AppId, out var old) && old.Manifest.BuildId == manifest.BuildId)
                row.CopyStateFrom(old);
            row.SetHasDownloadResidue(SteamDownloadCleanupService.HasResidueForAppId(_residues, manifest.AppId));
            _rows.Add(row);
        }

        EmptyState.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyStateTitle.Text = _settings.ShowAllSteamGames ? "Steam 库中没有 appmanifest" : "没有找到占位配置";
        EmptyStateMessage.Text = _settings.ShowAllSteamGames
            ? "请确认 Steam 库路径；也可以点击“添加游戏”创建占位配置。"
            : "仅显示 SizeOnDisk 为 0 的占位配置。可开启“显示全部 Steam 游戏”，或点击“添加游戏”。";
        UpdateSummary();
    }

    private async Task RunCheckAsync(bool forceRefresh, bool onlyUnknown)
    {
        if (_busy) return;
        var targets = _rows
            .Where(row => !onlyUnknown || row.State == BuildIdState.Unknown)
            .Select(row => row.Manifest)
            .ToList();
        if (targets.Count == 0)
        {
            if (!onlyUnknown) ShowInfo("无需检测", "当前没有可检测的配置。", InfoBarSeverity.Informational);
            return;
        }

        SetBusy(true, $"正在检测 {targets.Count} 个配置…");
        AppLog.Info($"开始检测 {targets.Count} 个配置的 BuildID。");
        try
        {
            var progress = new Progress<BuildIdCheckResult>(result =>
            {
                var row = _rows.FirstOrDefault(item => item.AppId == result.Manifest.AppId);
                row?.Apply(result);
                UpdateSummary();
            });

            var results = await _updateService.CheckAsync(targets, forceRefresh, progress);
            var errors = results.Count(result => result.State == BuildIdState.Error);
            var updates = results.Count(result => result.State == BuildIdState.UpdateAvailable);
            var stale = results.Count(result => result.State == BuildIdState.SourceStale);
            foreach (var result in results.Where(r => r.State == BuildIdState.UpdateAvailable))
                AppLog.Warning($"{result.Manifest.Name}（{result.Manifest.AppId}）需同步：{result.Message}" +
                               SourceSuffix(result));
            foreach (var result in results.Where(r => r.State == BuildIdState.SourceStale))
                AppLog.Warning($"{result.Manifest.Name}（{result.Manifest.AppId}）来源滞后，已跳过：{result.Message}" +
                               SourceSuffix(result));
            foreach (var result in results.Where(r => r.State == BuildIdState.Error))
                AppLog.Warning($"{result.Manifest.Name}（{result.Manifest.AppId}）检测失败：{result.Message}");
            AppLog.Info($"检测完成：{results.Count} 个，{updates} 个可更新，{stale} 个来源滞后，{errors} 个失败。");
            ShowInfo("检测完成",
                errors == 0 && stale == 0
                    ? $"{results.Count} 个配置完成检测，{updates} 个发现 BuildID 更新。"
                    : $"{results.Count} 个配置完成检测，{updates} 个可更新" +
                      (stale > 0 ? $"，{stale} 个来源滞后已跳过" : "") +
                      (errors > 0 ? $"，{errors} 个获取失败。请检查网络或 AppID。" : "。"),
                errors == 0 && stale == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            ShowInfo("检测失败", ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            SetBusy(false);
            UpdateSummary();
        }
    }

    // ── Steam session helpers ─────────────────────────────────────────────

    /// <summary>
    /// Steam keeps appmanifest state in memory and only re-reads it on startup, so every write
    /// closes a running Steam first and relaunches it afterwards (when configured or to restore the
    /// user's original running state).
    /// </summary>
    private async Task<(bool Ok, bool WasRunning)> StopSteamForWriteAsync(SteamRestartService steam)
    {
        if (!steam.IsRunning()) return (true, false);

        SetBusy(true, "正在退出 Steam…");
        AppLog.Info("检测到 Steam 正在运行，先请求 Steam 退出，配置写入后会自动重启…");
        var stop = await steam.ShutdownAsync();
        if (!stop.Success)
        {
            AppLog.Warning(stop.Message);
            ShowInfo("无法退出 Steam", stop.Message, InfoBarSeverity.Warning);
            SetBusy(false);
            return (false, true);
        }

        AppLog.Success("Steam 已退出，开始写入配置。");
        return (true, true);
    }

    /// <summary>Returns the launch message, or null when no launch was attempted.</summary>
    private async Task<string?> RestartSteamAfterWriteAsync(SteamRestartService steam, bool wasRunning)
    {
        if (!wasRunning && !_settings.AutoRestartSteamAfterWrite) return null;
        if (!steam.HasSteamExecutable)
        {
            AppLog.Warning("找不到 steam.exe，未能自动启动 Steam。");
            return "找不到 steam.exe，未能自动启动 Steam。";
        }

        SetBusy(true, "正在启动 Steam…");
        var start = await steam.StartAsync();
        if (start.Success) AppLog.Success(start.Message);
        else AppLog.Warning(start.Message);
        return start.Message;
    }

    /// <summary>Append the Steam restart outcome to the current InfoBar, or offer a one-click restart.</summary>
    private void AttachRestartHint(string? restartMessage)
    {
        if (!PageInfoBar.IsOpen) return;
        if (!string.IsNullOrWhiteSpace(restartMessage))
        {
            PageInfoBar.Message += "\n" + restartMessage;
            return;
        }

        PageInfoBar.Message += "\n配置已变更，需要重启 Steam 后才能生效。";
        if (PageInfoBar.ActionButton != null) return;
        var button = new Button { Content = "立即重启 Steam" };
        button.Click += async (_, _) => await RestartSteamNowAsync();
        PageInfoBar.ActionButton = button;
    }

    private async Task RestartSteamNowAsync()
    {
        if (_busy) return;
        _settings = _settingsService.Load();
        var steam = CreateSteamService();
        SetBusy(true, "正在重启 Steam…");
        try
        {
            if (!steam.HasSteamExecutable)
            {
                ShowInfo("无法重启 Steam", "找不到 steam.exe，请先在设置中配置正确的 Steam 安装路径。",
                    InfoBarSeverity.Warning);
                return;
            }

            AppLog.Info("正在重启 Steam…");
            var result = await steam.RestartAsync();
            AppLog.Info(result.Message);
            ShowInfo(result.Success ? "Steam 已重启" : "重启 Steam 失败", result.Message,
                result.Success ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            AppLog.Error("重启 Steam 失败", ex);
            ShowInfo("重启 Steam 失败", ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    // ── Update flow ───────────────────────────────────────────────────────

    private async Task UpdateRowsAsync(IReadOnlyList<ManifestRow> rows)
    {
        if (_busy) return;
        var targets = rows.Where(row => row.CanUpdate && !string.IsNullOrWhiteSpace(row.LatestBuildId)).ToList();
        if (targets.Count == 0)
        {
            ShowInfo("没有可更新的项", "请先检测 BuildID 更新。", InfoBarSeverity.Informational);
            return;
        }

        _settings = _settingsService.Load();
        var steam = CreateSteamService();
        var steamRunning = steam.IsRunning();
        if (!await ConfirmUpdateAsync(targets, steamRunning)) return;

        var stopped = await StopSteamForWriteAsync(steam);
        if (!stopped.Ok) return;

        SetBusy(true, $"正在同步 {targets.Count} 个配置…");
        AppLog.Info($"开始同步 {targets.Count} 个配置（BuildID + Depot Manifest + StateFlags）。");
        try
        {
            var checks = targets.Select(row => new BuildIdCheckResult(
                row.Manifest, row.LatestBuildId, BuildIdState.UpdateAvailable, "待更新")
            {
                LatestDepotManifests = row.LatestDepotManifests,
            }).ToList();
            var progress = new Progress<string>(message => BusyText.Text = message);
            var result = await _updateService.UpdateAllAsync(checks, progress);

            var manifests = _manifests.ToList();
            foreach (var updated in result.Updated)
            {
                var row = _rows.FirstOrDefault(item => item.AppId == updated.UpdatedManifest.AppId);
                row?.MarkUpdated(updated.UpdatedManifest, updated.Write.NewBuildId);
                var manifestIndex = manifests.FindIndex(item => item.AppId == updated.UpdatedManifest.AppId);
                if (manifestIndex >= 0) manifests[manifestIndex] = updated.UpdatedManifest;
                AppLog.Success($"{updated.UpdatedManifest.Name}（{updated.UpdatedManifest.AppId}）已同步为 BuildID {updated.Write.NewBuildId}，" +
                               $"StateFlags {updated.UpdatedManifest.StateFlags}" +
                               (updated.Write.BackupPath == null ? "" : $"，备份：{updated.Write.BackupPath}"));
            }
            foreach (var failure in result.Failures) AppLog.Error($"更新失败：{failure}");
            _manifests = manifests;

            if (result.HasFailures)
            {
                ShowInfo("部分配置更新失败",
                    $"成功 {result.UpdatedCount} 个，失败 {result.Failures.Count} 个。\n" +
                    string.Join("\n", result.Failures.Take(3)),
                    InfoBarSeverity.Warning);
            }
            else
            {
                var backups = result.Updated.Count(item => item.Write.BackupPath != null);
                ShowInfo("BuildID 更新完成",
                    $"已更新 {result.UpdatedCount} 个配置；{backups} 份原 ACF 已备份到：\n{AppPaths.DefaultBackupRoot}",
                    InfoBarSeverity.Success);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("更新 BuildID 失败", ex);
            ShowInfo("更新失败", ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            SetBusy(false);
            UpdateSummary();
        }

        var restartMessage = await RestartSteamAfterWriteAsync(steam, stopped.WasRunning);
        AttachRestartHint(restartMessage);
        SetBusy(false);
    }

    /// <summary>Append the data source and timestamp so stale-source rows are explainable.</summary>
    private static string SourceSuffix(BuildIdCheckResult result) =>
        string.IsNullOrWhiteSpace(result.Source) ? "" : $"（来源：{result.Source}）";

    private async Task<bool> ConfirmUpdateAsync(IReadOnlyList<ManifestRow> targets, bool steamRunning)
    {
        var message = $"将同步 {targets.Count} 个配置到公开分支：\n" +
                      string.Join("\n", targets.Take(6).Select(row =>
                          $"· {row.Name}（{row.AppId}）→ BuildID {row.LatestBuildId}")) +
                      (targets.Count > 6 ? $"\n…另有 {targets.Count - 6} 个" : "") +
                      "\n\n会一并完成：BuildID 同步、Depot Manifest 更新、清除 StateFlags 的“需要更新”标记。" +
                      "\n更新前会自动备份原 ACF。";
        if (steamRunning)
            message += "\n\n检测到 Steam 正在运行：开始更新前会先退出 Steam，更新完成后" +
                       (_settings.AutoRestartSteamAfterWrite ? "自动重启" : "重新启动") +
                       " Steam 使新配置生效。";
        else if (_settings.AutoRestartSteamAfterWrite)
            message += "\n\n更新完成后将自动启动 Steam 使新配置生效。";
        else
            message += "\n\n更新完成后需要重启 Steam 才能生效（可在更新完成后的提示条中一键重启）。";

        var dialog = new ContentDialog
        {
            Title = steamRunning ? "Steam 正在运行，将退出后更新" : "确认同步 Steam 配置",
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = "开始更新",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    // ── Per-row actions ───────────────────────────────────────────────────

    private void OpenLocationRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ManifestRow row }) return;
        var path = row.Manifest.FilePath;
        try
        {
            if (!File.Exists(path))
            {
                ShowInfo("文件不存在", "该 ACF 文件已不存在，请刷新列表。", InfoBarSeverity.Warning);
                return;
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{path}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            ShowInfo("无法打开文件位置", ex.Message, InfoBarSeverity.Warning);
        }
    }

    private async void DeleteRow_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (sender is not FrameworkElement { DataContext: ManifestRow row }) return;
        _settings = _settingsService.Load();
        var manifest = row.Manifest;
        var isPlaceholder = manifest.LooksLikePlaceholder;
        var steam = CreateSteamService();
        var steamRunning = steam.IsRunning();

        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(new TextBlock
        {
            Text = $"将删除 {manifest.Name}（AppID {manifest.AppId}）的 Steam 配置：\n{manifest.FilePath}",
            TextWrapping = TextWrapping.Wrap,
        });

        var backupCheck = new CheckBox
        {
            Content = "删除前备份原 ACF 到本地备份目录",
            IsChecked = true,
        };
        stack.Children.Add(backupCheck);

        var placeholderCheck = new CheckBox
        {
            Content = "同时删除 0 字节占位文件与空游戏目录",
            IsChecked = true,
            Visibility = isPlaceholder ? Visibility.Visible : Visibility.Collapsed,
        };
        stack.Children.Add(placeholderCheck);

        if (isPlaceholder)
        {
            stack.Children.Add(new TextBlock
            {
                Text = $"仅当 steamapps\\common\\{manifest.InstallDirectory} 中所有文件都是 0 字节时，才会删除占位文件和空目录。",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
            });
        }
        else
        {
            stack.Children.Add(new TextBlock
            {
                Text = $"警告：这是真实安装的游戏（{manifest.SizeOnDiskDisplay}）。只会删除 ACF 配置，不会删除游戏文件；" +
                       "删除后 Steam 会视为未安装，可通过验证完整性重新识别。",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        if (steamRunning)
        {
            stack.Children.Add(new TextBlock
            {
                Text = "Steam 正在运行：删除前会先退出 Steam，删除完成后会自动重新启动。",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        var dialog = new ContentDialog
        {
            Title = "删除 Steam 配置",
            Content = stack,
            PrimaryButtonText = "删除配置",
            CloseButtonText = "取消",
            DefaultButton = isPlaceholder && !steamRunning ? ContentDialogButton.Primary : ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var stopped = await StopSteamForWriteAsync(steam);
        if (!stopped.Ok) return;

        SetBusy(true, "正在删除配置…");
        ConfigDeleteResult? result = null;
        string? errorMessage = null;
        var options = new ConfigDeleteOptions(
            DeletePlaceholderFiles: placeholderCheck.IsChecked == true,
            CreateBackup: backupCheck.IsChecked == true);
        try
        {
            result = await new GameConfigDeletionService().DeleteAsync(manifest, options);
            AppLog.Success($"已删除配置：{manifest.Name}（{manifest.AppId}）" +
                           (result.BackupPath == null ? "（未备份）" : $"，备份：{result.BackupPath}"));
            foreach (var message in result.Messages) AppLog.Warning($"删除 {manifest.AppId}：{message}");
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            AppLog.Error($"删除 {manifest.AppId} 失败", ex);
        }
        finally
        {
            SetBusy(false);
        }

        if (errorMessage != null)
        {
            ShowInfo("删除失败", errorMessage, InfoBarSeverity.Error);
        }
        else if (result != null)
        {
            await RefreshAsync(autoCheck: false);
            var details = new List<string> { $"已删除 ACF：{manifest.FilePath}" };
            details.Add(result.BackupPath == null ? "未创建备份。" : $"ACF 备份：{result.BackupPath}");
            if (result.PlaceholderFilesDeleted) details.Add("已删除 0 字节占位文件。");
            if (result.GameDirectoryRemoved) details.Add("已删除空的游戏目录。");
            details.AddRange(result.Messages);
            ShowInfo("配置已删除", string.Join("\n", details),
                result.Messages.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
        }

        var restartMessage = await RestartSteamAfterWriteAsync(steam, stopped.WasRunning);
        AttachRestartHint(restartMessage);
        SetBusy(false);
    }

    private async void RebuildRow_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (sender is not FrameworkElement { DataContext: ManifestRow row }) return;
        _settings = _settingsService.Load();
        var roots = ResolveLibraryRoots(_settings);
        if (roots.Count == 0)
        {
            await ShowSetupRequiredAsync();
            return;
        }

        if (!row.Manifest.LooksLikePlaceholder)
        {
            var warning = new ContentDialog
            {
                Title = "重建真实安装的配置？",
                Content = new TextBlock
                {
                    Text = $"AppID {row.Manifest.AppId} 是真实安装的游戏配置（{row.Manifest.SizeOnDiskDisplay}）。" +
                           "重建会覆盖它的 appmanifest，可能导致 Steam 无法识别已安装的游戏文件。\n\n" +
                           "覆盖前会自动备份原 ACF，但请确认这是你想要的操作。",
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = "继续重建",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot,
            };
            if (await warning.ShowAsync() != ContentDialogResult.Primary) return;
        }

        var dialog = new GameConfigDialog(_settings, roots, row.Manifest) { XamlRoot = XamlRoot };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && dialog.Request is { } request)
            await WriteConfigAsync(request);
    }

    private async void Add_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _settings = _settingsService.Load();
        if (string.IsNullOrWhiteSpace(_settings.SteamInstallPath))
            _settings.SteamInstallPath = SteamLocator.DetectSteamInstallPath() ?? "";
        var roots = ResolveLibraryRoots(_settings);
        var hasSteamExe = !string.IsNullOrWhiteSpace(_settings.SteamInstallPath)
                          && File.Exists(Path.Combine(_settings.SteamInstallPath, "steam.exe"));
        if (roots.Count > 0 && hasSteamExe) TryAutoFillSteamId(_settings);
        if (roots.Count == 0 || string.IsNullOrWhiteSpace(_settings.SteamId) || !hasSteamExe)
        {
            await ShowSetupRequiredAsync();
            return;
        }

        var dialog = new GameConfigDialog(_settings, roots) { XamlRoot = XamlRoot };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && dialog.Request is { } request)
            await WriteConfigAsync(request);
    }

    private void TryAutoFillSteamId(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.SteamId) || string.IsNullOrWhiteSpace(settings.SteamInstallPath)) return;
        try
        {
            var user = new SteamLoginUsersService().Read(settings.SteamInstallPath).FirstOrDefault();
            if (user == null || string.IsNullOrWhiteSpace(user.SteamId64)) return;
            settings.SteamId = user.SteamId64;
            _settingsService.Update(current => current.SteamId = user.SteamId64);
            AppLog.Info($"已从本地 Steam 账号自动填充 SteamID64（{user.DisplayName}）。");
        }
        catch (Exception ex)
        {
            AppLog.Warning("自动读取 SteamID64 失败：" + ex.Message);
        }
    }

    /// <summary>Write one validated config request using the shared Steam session flow.</summary>
    private async Task WriteConfigAsync(GameConfigRequest request)
    {
        _settings = _settingsService.Load();
        var steam = CreateSteamService();
        var stopped = await StopSteamForWriteAsync(steam);
        if (!stopped.Ok) return;

        SetBusy(true, "正在写入 ACF…");
        GameConfigWriteResult? saved = null;
        string? errorMessage = null;
        try
        {
            saved = await new GameConfigService().WriteAsync(request);
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            AppLog.Error($"写入 AppID {request.AppId} 的配置失败", ex);
        }
        finally
        {
            SetBusy(false);
        }

        if (errorMessage != null)
            ShowInfo("创建失败", errorMessage, InfoBarSeverity.Error);
        else if (saved != null)
            await OnConfigSavedAsync(saved);

        var restartMessage = await RestartSteamAfterWriteAsync(steam, stopped.WasRunning);
        AttachRestartHint(restartMessage);
        SetBusy(false);
    }

    private async Task OnConfigSavedAsync(GameConfigWriteResult saved)
    {
        var copied = TryCopyToClipboard(saved.LaunchCommand);
        AppLog.Success($"已写入 Steam 配置：{saved.AcfPath}");
        AppLog.Info($"占位文件：{saved.PlaceholderExePath}" +
                    (copied ? "；启动命令已复制到剪贴板。" : ""));
        await RefreshAsync(autoCheck: false);
        ShowInfo("Steam 配置已写入",
            $"ACF：{saved.AcfPath}\n占位文件：{saved.PlaceholderExePath}\n" +
            (string.IsNullOrWhiteSpace(saved.LaunchCommand)
                ? "如需让 Steam 启动真实游戏，请把真实游戏 EXE 的启动命令粘贴到 Steam 启动选项。"
                : copied
                    ? "启动命令已复制到剪贴板，请粘贴到 Steam 库 → 右键游戏 → 属性 → 启动选项。"
                    : $"启动命令：{saved.LaunchCommand}"),
            InfoBarSeverity.Success);
    }

    private static bool TryCopyToClipboard(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // ── Download residue cleanup ──────────────────────────────────────────

    private async void Cleanup_Click(object sender, RoutedEventArgs e) => await OpenCleanupDialogAsync(null);

    private async void CleanupRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ManifestRow row }) return;
        await OpenCleanupDialogAsync(row.AppId);
    }

    private async Task OpenCleanupDialogAsync(string? onlyAppId)
    {
        if (_busy) return;
        _settings = _settingsService.Load();
        var roots = ResolveLibraryRoots(_settings);
        if (roots.Count == 0)
        {
            await ShowSetupRequiredAsync();
            return;
        }

        // Refresh the scan so the dialog works from current on-disk state.
        // Only residues belonging to games already added in this app are ever listed or deleted.
        var (names, addedAppIds) = AddedGameLookup();
        SetBusy(true, "正在扫描下载残留…");
        DownloadCleanupScanResult scan;
        try
        {
            scan = await Task.Run(() => _cleanupService.Scan(roots, names, addedAppIds));
        }
        catch (Exception ex)
        {
            AppLog.Error("扫描下载残留失败", ex);
            ShowInfo("扫描下载残留失败", ex.Message, InfoBarSeverity.Error);
            return;
        }
        finally
        {
            SetBusy(false);
        }

        _residues = scan.Residues;
        foreach (var row in _rows)
            row.SetHasDownloadResidue(SteamDownloadCleanupService.HasResidueForAppId(_residues, row.AppId));

        var residues = string.IsNullOrWhiteSpace(onlyAppId)
            ? scan.Residues
            : scan.Residues.Where(residue => string.Equals(residue.AppId, onlyAppId, StringComparison.Ordinal)).ToList();
        var repairCandidates = _manifests
            .Where(manifest => addedAppIds.Contains(manifest.AppId)
                               && manifest.NeedsStateRepair
                               && (string.IsNullOrWhiteSpace(onlyAppId)
                                   || string.Equals(manifest.AppId, onlyAppId, StringComparison.Ordinal)))
            .ToList();

        if (residues.Count == 0 && repairCandidates.Count == 0)
        {
            var targetName = string.IsNullOrWhiteSpace(onlyAppId)
                ? null
                : _manifests.FirstOrDefault(manifest => manifest.AppId == onlyAppId)?.Name;
            ShowInfo("没有下载残留",
                string.IsNullOrWhiteSpace(onlyAppId)
                    ? "已添加到本软件的游戏没有 steamapps\\downloading 或 steamapps\\temp 下载缓存残留，ACF 下载状态也正常。"
                    : $"{(string.IsNullOrWhiteSpace(targetName) ? $"AppID {onlyAppId}" : $"{targetName}（{onlyAppId}）")} 没有下载缓存残留，ACF 下载状态也正常。",
                InfoBarSeverity.Informational);
            return;
        }

        var steam = CreateSteamService();
        var steamRunning = steam.IsRunning();
        var dialog = new DownloadCleanupDialog(residues, repairCandidates, steamRunning) { XamlRoot = XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || !dialog.Confirmed) return;

        var stopped = await StopSteamForWriteAsync(steam);
        if (!stopped.Ok) return;

        SetBusy(true, "正在清理下载残留…");
        DownloadCleanupResult? cleanup = null;
        var repaired = new List<string>();
        var failures = new List<string>();
        string? errorMessage = null;
        try
        {
            if (dialog.SelectedResidues.Count > 0)
            {
                cleanup = await _cleanupService.DeleteAsync(dialog.SelectedResidues);
                failures.AddRange(cleanup.Failures);
                AppLog.Success($"下载残留清理完成：删除 {cleanup.DeletedCount} 项，释放 " +
                               $"{SteamDownloadCleanupService.FormatBytes(cleanup.FreedBytes)}" +
                               (cleanup.HasFailures ? $"，{cleanup.Failures.Count} 项失败。" : "。"));
                foreach (var failure in cleanup.Failures)
                    AppLog.Warning($"清理失败：{failure}");
            }

            foreach (var manifest in dialog.RepairTargets)
            {
                try
                {
                    var repair = await _cleanupService.RepairManifestStateAsync(manifest);
                    repaired.Add(string.IsNullOrWhiteSpace(manifest.Name)
                        ? $"AppID {manifest.AppId}"
                        : $"{manifest.Name}（{manifest.AppId}）");
                    AppLog.Success($"已复位 {manifest.Name}（{manifest.AppId}）的 ACF 下载状态，保留 BuildID {repair.UpdatedManifest.BuildId}" +
                                   (repair.Write.BackupPath == null ? "。" : $"，备份：{repair.Write.BackupPath}"));
                }
                catch (Exception ex)
                {
                    failures.Add($"{manifest.Name}（{manifest.AppId}）：{ex.Message}");
                    AppLog.Warning($"复位 {manifest.AppId} 的下载状态失败：{ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            AppLog.Error("清理下载残留失败", ex);
        }
        finally
        {
            SetBusy(false);
        }

        if (errorMessage != null)
        {
            ShowInfo("清理失败", errorMessage, InfoBarSeverity.Error);
        }
        else
        {
            await RefreshAsync(autoCheck: false);
            var lines = new List<string>();
            if (cleanup != null)
                lines.Add($"已删除 {cleanup.DeletedCount} 项下载残留，释放 {SteamDownloadCleanupService.FormatBytes(cleanup.FreedBytes)}。");
            if (repaired.Count > 0)
                lines.Add("已复位 ACF 下载状态：" + string.Join("、", repaired));
            if (failures.Count > 0)
            {
                lines.Add($"{failures.Count} 项失败：");
                lines.AddRange(failures.Take(4));
                lines.Add("如提示拒绝访问，可在设置中开启“以管理员身份启动”后重试。");
            }

            ShowInfo(failures.Count > 0 ? "清理完成（部分失败）" : "清理完成",
                lines.Count > 0 ? string.Join("\n", lines) : "没有需要处理的项目。",
                failures.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
        }

        var restartMessage = await RestartSteamAfterWriteAsync(steam, stopped.WasRunning);
        AttachRestartHint(restartMessage);
        SetBusy(false);
    }

    private void SetBusy(bool busy, string? text = null)
    {
        _busy = busy;
        BusyRing.IsActive = busy;
        BusyText.Text = busy ? text ?? "" : "";
        CheckButton.IsEnabled = !busy;
        AddButton.IsEnabled = !busy;
        CleanupButton.IsEnabled = !busy;
        InfoButton.IsEnabled = !busy;
        SettingsButton.IsEnabled = !busy;
        ShowAllToggle.IsEnabled = !busy;
        AutoRestartToggle.IsEnabled = !busy;
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        var updates = _rows.Count(row => row.CanUpdate);
        var errors = _rows.Count(row => row.State == BuildIdState.Error);
        SummaryText.Text = $"共 {_rows.Count} 个配置 · {updates} 个待更新" + (errors > 0 ? $" · {errors} 个失败" : "");
        if (!_busy) UpdateAllButton.IsEnabled = updates > 0;
        var gamesWithResidue = _residues
            .Where(residue => !string.IsNullOrWhiteSpace(residue.AppId))
            .Select(residue => residue.AppId)
            .Distinct(StringComparer.Ordinal)
            .Count();
        CleanupButton.Content = gamesWithResidue > 0
            ? $"清理下载缓存（{gamesWithResidue} 个游戏）"
            : "清理下载缓存";
    }

    /// <summary>Manifests that are currently part of the software list (respecting the ShowAll filter).</summary>
    private List<AcfManifest> AddedManifests() =>
        _manifests.Where(manifest => _settings.ShowAllSteamGames || manifest.LooksLikePlaceholder).ToList();

    private (Dictionary<string, string> Names, HashSet<string> AppIds) AddedGameLookup()
    {
        var added = AddedManifests();
        var names = added
            .Where(manifest => !string.IsNullOrWhiteSpace(manifest.Name))
            .GroupBy(manifest => manifest.AppId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Name, StringComparer.Ordinal);
        var appIds = added
            .Select(manifest => manifest.AppId)
            .Where(appId => !string.IsNullOrWhiteSpace(appId))
            .ToHashSet(StringComparer.Ordinal);
        return (names, appIds);
    }

    private void ShowInfo(string title, string message, InfoBarSeverity severity)
    {
        PageInfoBar.ActionButton = null;
        PageInfoBar.Title = title;
        PageInfoBar.Message = message;
        PageInfoBar.Severity = severity;
        PageInfoBar.IsOpen = true;
    }

    private void OpenSettings()
    {
        if (App.MainWindow is MainWindow window) window.NavigateToSettings();
    }

    private async Task ShowSetupRequiredAsync()
    {
        var dialog = new ContentDialog
        {
            Title = "需要先配置 Steam",
            Content = new TextBlock
            {
                Text = "请先在设置中填写 Steam 安装路径、Steam 库文件夹和 SteamID64，再添加配置。",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "打开设置",
            CloseButtonText = "取消",
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) OpenSettings();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync(autoCheck: false);

    private async void Check_Click(object sender, RoutedEventArgs e) => await RunCheckAsync(forceRefresh: true, onlyUnknown: false);

    private async void UpdateAll_Click(object sender, RoutedEventArgs e) =>
        await UpdateRowsAsync(_rows.Where(row => row.CanUpdate).ToList());

    private async void UpdateRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ManifestRow row }) return;
        await UpdateRowsAsync(new[] { row });
    }

    private void Settings_Click(object sender, RoutedEventArgs e) => OpenSettings();

    private async void GameInfo_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new GameInfoDialog { XamlRoot = XamlRoot };
        await dialog.ShowAsync();
        if (dialog.CreatePreset is { } preset) await CreateConfigFromPresetAsync(preset);
    }

    /// <summary>
    /// Turn a lookup result into an appmanifest. With a single library the write happens straight
    /// away; with several the prefilled dialog lets the user pick the target library.
    /// </summary>
    private async Task CreateConfigFromPresetAsync(SteamGameSummary preset)
    {
        _settings = _settingsService.Load();
        if (string.IsNullOrWhiteSpace(_settings.SteamInstallPath))
            _settings.SteamInstallPath = SteamLocator.DetectSteamInstallPath() ?? "";
        var roots = ResolveLibraryRoots(_settings);
        var hasSteamExe = !string.IsNullOrWhiteSpace(_settings.SteamInstallPath)
                          && File.Exists(Path.Combine(_settings.SteamInstallPath, "steam.exe"));
        if (roots.Count > 0 && hasSteamExe) TryAutoFillSteamId(_settings);

        if (roots.Count == 0 || string.IsNullOrWhiteSpace(_settings.SteamId) || !hasSteamExe)
        {
            await ShowSetupRequiredAsync();
            return;
        }

        if (roots.Count > 1)
        {
            var picker = new GameConfigDialog(_settings, roots, existing: null, preset: preset) { XamlRoot = XamlRoot };
            if (await picker.ShowAsync() == ContentDialogResult.Primary && picker.Request is { } picked)
                await WriteConfigAsync(picked);
            return;
        }

        var existing = GameConfigService.FindExistingConfig(preset.AppId, roots);
        if (existing is { LooksLikePlaceholder: false })
        {
            ShowInfo("已有真实安装配置",
                $"AppID {preset.AppId} 已存在真实安装的游戏配置（{existing.FilePath}），不能用添加流程覆盖。" +
                "请在列表中开启“显示全部 Steam 游戏”后使用该行的“重建”。",
                InfoBarSeverity.Warning);
            return;
        }

        var request = new GameConfigRequest(
            AppId: preset.AppId,
            DisplayName: preset.DisplayName,
            InstallDirectory: preset.InstallDirectory,
            PlaceholderExeName: preset.PlaceholderExeName,
            BuildId: preset.BuildId,
            SteamId: _settings.SteamId,
            Depots: preset.Depots.Select(candidate => new SteamDepotConfig
            {
                DepotId = candidate.Depot.Id,
                ManifestId = candidate.Manifest,
                Size = "0",
            }).ToList(),
            LibraryPath: roots[0],
            SteamInstallPath: _settings.SteamInstallPath,
            RealGameExePath: "",
            LaunchArguments: "");

        var error = GameConfigService.Validate(request, out _, out _, out _);
        if (error != null)
        {
            AppLog.Warning($"无法自动创建 AppID {preset.AppId}：{error}");
            ShowInfo("无法自动创建配置", error, InfoBarSeverity.Error);
            return;
        }

        AppLog.Info($"正在根据查询结果自动创建 AppID {preset.AppId} 的配置。");
        await WriteConfigAsync(request);
    }

    private async void ShowAll_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressToggle) return;
        var showAll = ShowAllToggle.IsOn;
        _settingsService.Update(settings => settings.ShowAllSteamGames = showAll);
        _settings.ShowAllSteamGames = showAll;
        RebuildRows();
        if (showAll && _rows.Any(row => row.State == BuildIdState.Unknown))
            await RunCheckAsync(forceRefresh: false, onlyUnknown: true);
    }

    private void AutoRestart_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressRestartToggle) return;
        var enabled = AutoRestartToggle.IsOn;
        _settingsService.Update(settings => settings.AutoRestartSteamAfterWrite = enabled);
        _settings.AutoRestartSteamAfterWrite = enabled;
        AppLog.Info(enabled
            ? "已开启：写入配置后自动重启 Steam。"
            : "已关闭：写入配置后不自动重启 Steam（可随时点击提示条或设置页中的“立即重启 Steam”）。");
    }
}