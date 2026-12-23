using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using SteamBuildIdManager.Core.Models;
using Windows.UI;

namespace SteamBuildIdManager.Models;

/// <summary>Display state for one appmanifest row. All mutations happen on the UI thread.</summary>
public sealed class ManifestRow : INotifyPropertyChanged
{
    private static readonly SolidColorBrush UpToDateBrush = new(Color.FromArgb(255, 16, 124, 65));
    private static readonly SolidColorBrush UpdateBrush = new(Color.FromArgb(255, 202, 80, 16));
    private static readonly SolidColorBrush ErrorBrush = new(Color.FromArgb(255, 196, 43, 28));
    private static readonly SolidColorBrush UnknownBrush = new(Color.FromArgb(255, 128, 128, 128));
    private static readonly SolidColorBrush StaleBrush = new(Color.FromArgb(255, 176, 124, 0));

    public ManifestRow(AcfManifest manifest)
    {
        Manifest = manifest;
    }

    public AcfManifest Manifest { get; private set; }
    public string? LatestBuildId { get; private set; }
    public IReadOnlyDictionary<string, string>? LatestDepotManifests { get; private set; }
    public string Source { get; private set; } = "";
    public BuildIdState State { get; private set; } = BuildIdState.Unknown;
    public string Message { get; private set; } = "尚未检测";

    public string Name => string.IsNullOrWhiteSpace(Manifest.Name) ? "未命名配置" : Manifest.Name;
    public string AppId => Manifest.AppId;
    public string BuildId => Manifest.BuildIdDisplay;
    public string LatestBuildIdDisplay => string.IsNullOrWhiteSpace(LatestBuildId) ? "—" : LatestBuildId;
    public string InstallDirectory => Manifest.InstallDirectory;
    public string Subtitle => string.IsNullOrWhiteSpace(Manifest.InstallDirectory)
        ? Manifest.LibraryPath
        : $"{Manifest.InstallDirectory}  ·  {Path.GetFileName(Manifest.LibraryPath)}";

    public string StatusText => State switch
    {
        BuildIdState.UpToDate => "已是最新",
        BuildIdState.UpdateAvailable => "发现更新",
        BuildIdState.Error => "检测失败",
        BuildIdState.SourceStale => "来源滞后",
        _ => "未检测",
    };

    public string StatusGlyph => State switch
    {
        BuildIdState.UpToDate => "\uE73E",
        BuildIdState.UpdateAvailable => "\uE895",
        BuildIdState.Error => "\uE7BA",
        BuildIdState.SourceStale => "\uE7BA",
        _ => "\uE946",
    };

    public SolidColorBrush StatusBrush => State switch
    {
        BuildIdState.UpToDate => UpToDateBrush,
        BuildIdState.UpdateAvailable => UpdateBrush,
        BuildIdState.Error => ErrorBrush,
        BuildIdState.SourceStale => StaleBrush,
        _ => UnknownBrush,
    };

    public bool CanUpdate => State == BuildIdState.UpdateAvailable
        && !string.IsNullOrWhiteSpace(LatestBuildId);

    /// <summary>True when download folders or an abnormal ACF download state exist for this AppID.</summary>
    public bool HasDownloadResidue { get; private set; }

    public bool CanCleanup => HasDownloadResidue || Manifest.NeedsStateRepair;

    public Visibility CleanupVisibility => CanCleanup ? Visibility.Visible : Visibility.Collapsed;

    public string ToolTip
    {
        get
        {
            var text = $"{Name}（{AppId}）\nACF：{Manifest.FilePath}\n状态：{Message}";
            if (!string.IsNullOrWhiteSpace(Message) && Message != StatusText) text += $"\n{Message}";
            return text;
        }
    }

    public void Apply(BuildIdCheckResult result)
    {
        Manifest = result.Manifest;
        LatestBuildId = result.LatestBuildId;
        LatestDepotManifests = result.LatestDepotManifests;
        Source = result.Source;
        State = result.State;
        Message = result.Message;
        RaiseAll();
    }

    public void MarkUpdated(AcfManifest manifest, string latestBuildId)
    {
        Manifest = manifest;
        LatestBuildId = latestBuildId;
        LatestDepotManifests = null;
        Source = "";
        State = BuildIdState.UpToDate;
        Message = $"已更新到 {latestBuildId}";
        RaiseAll();
    }

    public void SetHasDownloadResidue(bool value)
    {
        if (HasDownloadResidue == value) return;
        HasDownloadResidue = value;
        RaiseAll();
    }

    public void MarkUnknown()
    {
        State = BuildIdState.Unknown;
        LatestBuildId = null;
        LatestDepotManifests = null;
        Source = "";
        Message = "尚未检测";
        RaiseAll();
    }

    /// <summary>Keep a completed check when a refresh reads the same ACF BuildID.</summary>
    public void CopyStateFrom(ManifestRow other)
    {
        LatestBuildId = other.LatestBuildId;
        LatestDepotManifests = other.LatestDepotManifests;
        Source = other.Source;
        State = other.State;
        Message = other.Message;
        RaiseAll();
    }

    private void RaiseAll()
    {
        foreach (var name in new[]
                 {
                     nameof(Manifest), nameof(LatestBuildId), nameof(State), nameof(Message), nameof(Source),
                     nameof(BuildId), nameof(LatestBuildIdDisplay), nameof(StatusText),
                     nameof(StatusGlyph), nameof(StatusBrush), nameof(CanUpdate), nameof(ToolTip),
                     nameof(HasDownloadResidue), nameof(CanCleanup), nameof(CleanupVisibility),
                 })
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}