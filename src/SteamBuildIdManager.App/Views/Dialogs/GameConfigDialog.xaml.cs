using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SteamBuildIdManager.Core.Models;
using SteamBuildIdManager.Core.Services;
using SteamBuildIdManager.Services;
using Windows.System;

namespace SteamBuildIdManager.Views.Dialogs;

public sealed partial class GameConfigDialog : ContentDialog
{
    private readonly SteamGameLookupService _lookup = new();
    private readonly SteamStoreSearchService _storeSearch = new();
    private readonly AppSettings _settings;
    private readonly IReadOnlyList<string> _libraryRoots;
    private readonly bool _isRebuild;

    private IReadOnlyList<SteamDepotCandidate> _depots = Array.Empty<SteamDepotCandidate>();
    private string? _fetchedAppId;
    private string? _activeFetchAppId;
    private CancellationTokenSource? _fetchCts;
    private CancellationTokenSource? _searchCts;
    private int _fetchSeq;
    private int _searchSeq;
    private bool _busy;
    private bool _searching;

    public GameConfigDialog(AppSettings settings, IReadOnlyList<string> libraryRoots, AcfManifest? existing = null,
        SteamGameSummary? preset = null)
    {
        InitializeComponent();
        _settings = settings;
        _libraryRoots = libraryRoots;
        _isRebuild = existing != null;

        LibraryCombo.ItemsSource = libraryRoots;
        if (libraryRoots.Count > 0) LibraryCombo.SelectedIndex = 0;

        if (existing != null)
        {
            Title = "重建 Steam 配置";
            AppIdBox.Text = existing.AppId;
            AppIdBox.IsReadOnly = true;
            AppIdBox.IsEnabled = false;
            NameBox.Text = existing.Name;
            InstallDirBox.Text = existing.InstallDirectory;
            BuildIdBox.Text = existing.BuildId;
            SearchBox.Visibility = Visibility.Collapsed;
            SearchButton.Visibility = Visibility.Collapsed;
            var selectedLibrary = libraryRoots.FirstOrDefault(path =>
                string.Equals(SteamLocator.NormalizeLibraryRoot(path),
                    SteamLocator.NormalizeLibraryRoot(existing.LibraryPath), StringComparison.OrdinalIgnoreCase));
            if (selectedLibrary != null) LibraryCombo.SelectedItem = selectedLibrary;
        }
        else if (preset != null)
        {
            ApplyPreset(preset);
        }

        UpdateSteamHint();
        Closed += (_, _) =>
        {
            CancelFetch();
            CancelSearch();
        };
    }

    /// <summary>Validated request ready to be written by the caller once the dialog closes.</summary>
    public GameConfigRequest? Request { get; private set; }

    private void UpdateSteamHint()
    {
        try
        {
            var steam = new SteamRestartService(_settings.SteamInstallPath);
            if (!steam.IsRunning()) return;
            SteamHintText.Text = _settings.AutoRestartSteamAfterWrite
                ? "Steam 正在运行：保存时会先退出 Steam 写入配置，写入完成后自动重启 Steam 使其生效。"
                : "Steam 正在运行：保存时会先退出 Steam 写入配置，写入完成后会重新启动 Steam 以恢复运行状态。";
            SteamHintText.Visibility = Visibility.Visible;
        }
        catch
        {
            // The hint is advisory only.
        }
    }

    /// <summary>Fill every field from an already fetched lookup so the user only has to confirm.</summary>
    private void ApplyPreset(SteamGameSummary preset)
    {
        AppIdBox.Text = preset.AppId;
        NameBox.Text = preset.DisplayName;
        InstallDirBox.Text = preset.InstallDirectory;
        BuildIdBox.Text = preset.BuildId;
        ExeBox.Text = preset.PlaceholderExeName;
        _fetchedAppId = preset.AppId;
        _depots = preset.Depots;

        ExecutableCombo.ItemsSource = preset.Executables;
        ExecutableCombo.Visibility = preset.Executables.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (preset.Executables.Count > 0) ExecutableCombo.SelectedItem = preset.Executables[0];

        DepotsText.Text = FormatDepots(preset.Depots);
        UpdateConflictHint();
        ShowStatus("已填入游戏信息", "可直接点击“保存并写入 ACF”，或修改后保存。", InfoBarSeverity.Success);
        AppLog.Info($"已用 AppID {preset.AppId} 的查询结果预填添加游戏对话框。");
    }

    /// <summary>Entering a valid AppID and leaving the box fetches the metadata without pressing the button.</summary>
    private async void AppIdBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!SteamAppIdInput.TryParse(AppIdBox.Text, out var appId)) return;
        if (string.Equals(_fetchedAppId, appId, StringComparison.Ordinal)) return;
        if (_busy && _activeFetchAppId == appId) return;
        await FetchAsync(appId);
    }

    private async void Fetch_Click(object sender, RoutedEventArgs e)
    {
        if (!SteamAppIdInput.TryParse(AppIdBox.Text, out var appId))
        {
            ShowStatus("AppID 无效", "请输入 1 到 4294967295 之间的 AppID，或粘贴 Steam 商店 / steam:// 链接。",
                InfoBarSeverity.Error);
            return;
        }

        if (!string.Equals(AppIdBox.Text.Trim(), appId, StringComparison.Ordinal)) AppIdBox.Text = appId;
        await FetchAsync(appId);
    }

    private async void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        await RunSearchAsync();
    }

    private async void Search_Click(object sender, RoutedEventArgs e) => await RunSearchAsync();

    private async Task RunSearchAsync()
    {
        if (_searching) return;
        var text = SearchBox.Text.Trim();
        if (text.Length == 0) return;

        if (SteamAppIdInput.TryParse(text, out var parsedAppId))
        {
            SearchResultsBorder.Visibility = Visibility.Collapsed;
            AppIdBox.Text = parsedAppId;
            await FetchAsync(parsedAppId);
            return;
        }

        CancelSearch();
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        var seq = ++_searchSeq;
        _searching = true;
        SearchButton.IsEnabled = false;
        SearchButton.Content = "搜索中…";
        ShowStatus("正在搜索", $"正在 Steam 商店搜索“{text}”…", InfoBarSeverity.Informational);
        try
        {
            var results = await _storeSearch.SearchAsync(text, cts.Token);
            if (seq != _searchSeq || cts.IsCancellationRequested) return;

            SearchResultsList.ItemsSource = results;
            SearchResultsBorder.Visibility = results.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (results.Count == 0)
                ShowStatus("未找到游戏", "没有找到匹配的游戏，请尝试其他名称，或直接填写 AppID。", InfoBarSeverity.Warning);
            else
                ShowStatus("请选择游戏", $"找到 {results.Count} 个候选，点击一项即可自动获取该 AppID 的配置信息。",
                    InfoBarSeverity.Informational);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer search.
        }
        catch (Exception ex)
        {
            if (seq == _searchSeq)
            {
                AppLog.Warning("Steam 商店搜索失败：" + ex.Message);
                ShowStatus("搜索失败", ex.Message, InfoBarSeverity.Warning);
            }
        }
        finally
        {
            if (seq == _searchSeq)
            {
                _searching = false;
                SearchButton.IsEnabled = !_busy;
                SearchButton.Content = "搜索";
            }
        }
    }

    private async void SearchResult_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not SteamStoreSearchItem item) return;
        SearchResultsBorder.Visibility = Visibility.Collapsed;
        AppIdBox.Text = item.AppId;
        await FetchAsync(item.AppId);
    }

    private async Task FetchAsync(string appId)
    {
        if (_busy && _activeFetchAppId == appId) return;

        CancelFetch();
        var cts = new CancellationTokenSource();
        _fetchCts = cts;
        var seq = ++_fetchSeq;
        _activeFetchAppId = appId;
        _depots = Array.Empty<SteamDepotCandidate>();
        _fetchedAppId = null;
        ExecutableCombo.ItemsSource = null;
        ExecutableCombo.Visibility = Visibility.Collapsed;
        DepotsText.Text = "正在读取 Depot…";
        ConflictBar.IsOpen = false;
        SetBusy(true, $"正在获取 AppID {appId} 的游戏信息…");
        AppLog.Info($"AppID {appId}：开始获取游戏信息。");

        try
        {
            var summary = await _lookup.LookupAsync(appId, SteamGameLookupService.DefaultOptions(), cts.Token);
            if (seq != _fetchSeq || cts.IsCancellationRequested) return;

            // Discard a late response when the user has already moved to another AppID.
            if (!SteamAppIdInput.TryParse(AppIdBox.Text, out var currentId)
                || !string.Equals(currentId, appId, StringComparison.Ordinal))
                return;

            ApplySummary(appId, summary);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer fetch or the dialog closing.
        }
        catch (Exception ex)
        {
            if (seq != _fetchSeq) return;
            AppLog.Error($"获取 AppID {appId} 失败", ex);
            ShowStatus("获取失败", ex.Message + "\n可手动填写下方字段后保存。", InfoBarSeverity.Error);
        }
        finally
        {
            if (seq == _fetchSeq)
            {
                _activeFetchAppId = null;
                SetBusy(false);
            }
        }
    }

    private void ApplySummary(string appId, SteamGameSummary summary)
    {
        _depots = summary.Depots;
        _fetchedAppId = appId;

        if (!string.IsNullOrWhiteSpace(summary.DisplayName)) NameBox.Text = summary.DisplayName;
        if (!string.IsNullOrWhiteSpace(summary.InstallDirectory)) InstallDirBox.Text = summary.InstallDirectory;
        if (!string.IsNullOrWhiteSpace(summary.BuildId)) BuildIdBox.Text = summary.BuildId;

        ExecutableCombo.ItemsSource = summary.Executables;
        ExecutableCombo.Visibility = summary.Executables.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (summary.Executables.Count > 0) ExecutableCombo.SelectedItem = summary.Executables[0];

        var placeholder = summary.PlaceholderExeName;
        if (string.IsNullOrWhiteSpace(placeholder) && summary.Executables.Count > 0)
            placeholder = summary.Executables[0].Path;
        if (!string.IsNullOrWhiteSpace(placeholder)) ExeBox.Text = placeholder;

        DepotsText.Text = FormatDepots(summary.Depots);
        UpdateConflictHint();

        var warnings = summary.Warnings
            .Where(message => !string.IsNullOrWhiteSpace(message))
            .ToList();
        if (string.IsNullOrWhiteSpace(ExeBox.Text)) warnings.Add("没有获取到 Steam 占位文件名。");

        AppLog.Success($"已获取 AppID {appId}：{summary.DisplayName} · BuildID {summary.BuildId} · " +
                       $"{summary.Depots.Count} 个 Depot · 占位文件 {ExeBox.Text}");

        if (warnings.Count > 0)
            ShowStatus("信息不完整", string.Join("\n", warnings) + "\n请核对后手动填写缺失字段。",
                InfoBarSeverity.Warning);
        else
            ShowStatus("已获取 Steam 信息",
                $"BuildID {summary.BuildId} · {summary.Depots.Count} 个 Depot · 占位文件 {ExeBox.Text}。",
                InfoBarSeverity.Success);
    }

    private void UpdateConflictHint()
    {
        ConflictBar.IsOpen = false;
        if (_isRebuild) return;
        if (!SteamAppInfoService.TryNormalizeAppId(AppIdBox.Text, out var appId)) return;

        var existing = GameConfigService.FindExistingConfig(appId, _libraryRoots);
        if (existing == null) return;

        if (existing.LooksLikePlaceholder)
        {
            ConflictBar.Severity = InfoBarSeverity.Informational;
            ConflictBar.Title = "已存在该 AppID 的占位配置";
            ConflictBar.Message = $"位于 {existing.FilePath}。继续保存会覆盖它，覆盖前会自动备份原 ACF。";
        }
        else
        {
            ConflictBar.Severity = InfoBarSeverity.Error;
            ConflictBar.Title = "该 AppID 已存在真实安装的游戏配置";
            ConflictBar.Message = $"位于 {existing.FilePath}。为避免破坏真实安装，添加流程不会覆盖它；" +
                                  "如确需重建，请在列表中开启“显示全部 Steam 游戏”后使用该行的“重建”。";
        }

        ConflictBar.IsOpen = true;
    }

    private static string FormatDepots(IReadOnlyList<SteamDepotCandidate> depots) =>
        depots.Count == 0
            ? "没有找到带有 public Manifest 的兼容 Depot。"
            : string.Join("\n", depots.Select(candidate => $"{candidate.Depot.Id} · Manifest {candidate.Manifest}"));

    private void CancelFetch()
    {
        _fetchCts?.Cancel();
        _fetchCts?.Dispose();
        _fetchCts = null;
    }

    private void CancelSearch()
    {
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;
    }

    private void ExecutableCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ExecutableCombo.SelectedItem is SteamExecutableCandidate candidate)
            ExeBox.Text = candidate.Path;
    }

    private async void BrowseRealExe_Click(object sender, RoutedEventArgs e)
    {
        var path = await PickerHelper.PickExecutableAsync();
        if (!string.IsNullOrWhiteSpace(path)) RealExeBox.Text = path;
    }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_busy)
        {
            args.Cancel = true;
            return;
        }

        var request = BuildRequest(out var error);
        if (request == null)
        {
            args.Cancel = true;
            ShowStatus("无法保存", error ?? "请检查输入。", InfoBarSeverity.Error);
            return;
        }

        Request = request;
    }

    private GameConfigRequest? BuildRequest(out string? error)
    {
        error = null;
        if (!SteamAppIdInput.TryParse(AppIdBox.Text, out var appId))
        {
            error = "AppID 必须是 1 到 4294967295 之间的整数。";
            return null;
        }

        if (!string.Equals(_fetchedAppId, appId, StringComparison.Ordinal))
        {
            error = "请先点击“获取 Steam 信息”，确认 Depot 与当前 AppID 匹配。";
            return null;
        }

        if (!_isRebuild)
        {
            var existing = GameConfigService.FindExistingConfig(appId, _libraryRoots);
            if (existing is { LooksLikePlaceholder: false })
            {
                error = "该 AppID 已存在真实安装的游戏配置，不能用添加流程覆盖。" +
                        "请开启“显示全部 Steam 游戏”后使用该行的“重建”。";
                return null;
            }
        }

        var library = LibraryCombo.SelectedItem as string;
        if (string.IsNullOrWhiteSpace(library))
        {
            error = "请选择写入的 Steam 库。";
            return null;
        }

        var request = new GameConfigRequest(
            AppId: appId,
            DisplayName: NameBox.Text.Trim(),
            InstallDirectory: InstallDirBox.Text.Trim(),
            PlaceholderExeName: ExeBox.Text.Trim(),
            BuildId: BuildIdBox.Text.Trim(),
            SteamId: _settings.SteamId,
            Depots: _depots.Select(candidate => new SteamDepotConfig
            {
                DepotId = candidate.Depot.Id,
                ManifestId = candidate.Manifest,
                Size = "0",
            }).ToList(),
            LibraryPath: library,
            SteamInstallPath: _settings.SteamInstallPath,
            RealGameExePath: RealExeBox.Text.Trim(),
            LaunchArguments: ArgumentsBox.Text.Trim());

        error = GameConfigService.Validate(request, out _, out _, out _);
        return error == null ? request : null;
    }

    private void SetBusy(bool busy, string? message = null)
    {
        _busy = busy;
        FetchButton.IsEnabled = !busy;
        FetchButton.Content = busy ? "处理中…" : "获取 Steam 信息";
        SearchButton.IsEnabled = !busy && !_searching;
        IsPrimaryButtonEnabled = !busy;
        if (busy && message != null) ShowStatus("请稍候", message, InfoBarSeverity.Informational);
    }

    private void ShowStatus(string title, string message, InfoBarSeverity severity)
    {
        StatusBar.Title = title;
        StatusBar.Message = message;
        StatusBar.Severity = severity;
        StatusBar.IsOpen = true;
    }
}