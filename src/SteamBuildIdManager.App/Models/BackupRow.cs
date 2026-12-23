using System.ComponentModel;
using SteamBuildIdManager.Core.Models;
using SteamBuildIdManager.Core.Services;

namespace SteamBuildIdManager.Models;

/// <summary>Checkbox row shown in the download cleanup dialog.</summary>
public sealed class DownloadResidueRow : INotifyPropertyChanged
{
    private bool _isChecked = true;

    public DownloadResidueRow(DownloadResidue residue, bool isChecked = true)
    {
        Residue = residue;
        _isChecked = isChecked;
    }

    public DownloadResidue Residue { get; }

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value) return;
            _isChecked = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
        }
    }

    public string DisplayName => Residue.DisplayName;
    public string Kind => Residue.Kind;
    public string PathText => Residue.Path;
    public string SizeText =>
        $"{SteamDownloadCleanupService.FormatBytes(Residue.Bytes)} · {Residue.FileCount} 个文件";
    public string TimeText => Residue.LastWriteTime.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>One backup file listed on the settings page.</summary>
public sealed class BackupRow
{
    public BackupRow(ManifestBackupInfo backup, string? targetPath)
    {
        Backup = backup;
        TargetPath = targetPath;
    }

    public ManifestBackupInfo Backup { get; }
    public string? TargetPath { get; }
    public bool CanRestore => !string.IsNullOrWhiteSpace(TargetPath);
    public string AppId => Backup.AppId;
    public string TimeText => Backup.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public string SizeText => $"{Backup.Size / 1024d:0.#} KB";
    public string KindText => Backup.IsDeletionBackup ? "删除前备份" : "写入前备份";
    public string FileName => Backup.FileName;
    public string RestoreToolTip => CanRestore
        ? $"还原到 {TargetPath}"
        : "未在任何已配置的 Steam 库中找到该 AppID 的 ACF，无法还原";
}