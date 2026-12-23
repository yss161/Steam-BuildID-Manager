using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SteamBuildIdManager.Core.Models;
using SteamBuildIdManager.Core.Services;
using SteamBuildIdManager.Models;

namespace SteamBuildIdManager.Views.Dialogs;

public sealed partial class DownloadCleanupDialog : ContentDialog
{
    private readonly List<DownloadResidueRow> _rows;
    private readonly IReadOnlyList<AcfManifest> _repairCandidates;

    public IReadOnlyList<DownloadResidue> SelectedResidues { get; private set; } = Array.Empty<DownloadResidue>();
    public bool RepairManifestStates { get; private set; }
    public bool Confirmed { get; private set; }
    public IReadOnlyList<AcfManifest> RepairTargets =>
        RepairManifestStates ? _repairCandidates : Array.Empty<AcfManifest>();

    public DownloadCleanupDialog(
        IReadOnlyList<DownloadResidue> residues,
        IReadOnlyList<AcfManifest> repairCandidates,
        bool steamRunning)
    {
        InitializeComponent();
        _rows = residues.Select(residue => new DownloadResidueRow(residue)).ToList();
        foreach (var row in _rows) row.PropertyChanged += (_, _) => UpdateSummary();
        _repairCandidates = repairCandidates;
        ResidueList.ItemsSource = _rows;

        SteamWarningBar.IsOpen = steamRunning;
        EmptyText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_rows.Count == 0) PrimaryButtonText = "仅复位状态";

        if (_repairCandidates.Count > 0)
        {
            RepairCheck.IsChecked = true;
            RepairDetailText.Text = "将复位：" + string.Join("、",
                _repairCandidates.Select(manifest =>
                    string.IsNullOrWhiteSpace(manifest.Name) ? $"AppID {manifest.AppId}" : $"{manifest.Name}（{manifest.AppId}）"));
        }
        else
        {
            RepairCheck.IsChecked = false;
            RepairCheck.IsEnabled = false;
            RepairDetailText.Text = "当前所选范围内没有需要复位下载状态的 ACF。";
        }

        UpdateSummary();
    }

    private void OnSecondaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        var checkAll = _rows.Any(row => !row.IsChecked);
        foreach (var row in _rows) row.IsChecked = checkAll;
        UpdateSummary();
    }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var selected = _rows.Where(row => row.IsChecked).Select(row => row.Residue).ToList();
        var repair = RepairCheck.IsChecked == true && _repairCandidates.Count > 0;
        if (selected.Count == 0 && !repair)
        {
            args.Cancel = true;
            ValidationBar.Severity = InfoBarSeverity.Warning;
            ValidationBar.Title = "没有选中任何项目";
            ValidationBar.Message = "请至少勾选一项下载残留，或勾选“同时复位对应 ACF 的下载状态”。";
            ValidationBar.IsOpen = true;
            return;
        }

        SelectedResidues = selected;
        RepairManifestStates = repair;
        Confirmed = true;
    }

    private void UpdateSummary()
    {
        var selected = _rows.Where(row => row.IsChecked).ToList();
        var bytes = selected.Sum(row => row.Residue.Bytes);
        SummaryText.Text = _rows.Count == 0
            ? "没有可勾选的下载残留。"
            : $"共 {_rows.Count} 项残留，已选 {selected.Count} 项，预计释放 {SteamDownloadCleanupService.FormatBytes(bytes)}。";
    }
}