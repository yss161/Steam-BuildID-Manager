using SteamBuildIdManager.Core.Models;

namespace SteamBuildIdManager.Core.Services;

/// <summary>One leftover entry inside steamapps\downloading or steamapps\temp.</summary>
public sealed record DownloadResidue(
    string LibraryRoot,
    string Kind,
    string AppId,
    string Path,
    long Bytes,
    int FileCount,
    DateTimeOffset LastWriteTime,
    string GameName = "")
{
    public string DisplayName => !string.IsNullOrWhiteSpace(GameName)
        ? $"{GameName}（{AppId}）"
        : string.IsNullOrWhiteSpace(AppId)
            ? System.IO.Path.GetFileName(Path)
            : $"AppID {AppId}";
}

public sealed record DownloadCleanupScanResult(
    IReadOnlyList<DownloadResidue> Residues,
    IReadOnlyList<string> Errors)
{
    public long TotalBytes => Residues.Sum(residue => residue.Bytes);
}

public sealed record DownloadCleanupResult(int DeletedCount, long FreedBytes, IReadOnlyList<string> Failures)
{
    public bool HasFailures => Failures.Count > 0;
}

public sealed record ManifestRepairResult(AcfManifest UpdatedManifest, ManifestWriteResult Write);

/// <summary>
/// Finds and removes leftover Steam download directories. Only the whitelisted
/// <c>steamapps\downloading</c> and <c>steamapps\temp</c> folders are ever touched; real game
/// files under <c>steamapps\common</c> are out of scope by construction.
/// </summary>
public sealed class SteamDownloadCleanupService
{
    public const string DownloadingKind = "downloading";
    public const string TempKind = "temp";
    private static readonly string[] Kinds = [DownloadingKind, TempKind];

    private readonly ManifestFileService _files;
    private readonly Func<bool> _isSteamRunning;

    public SteamDownloadCleanupService(ManifestFileService? fileService = null, Func<bool>? isSteamRunning = null)
    {
        _files = fileService ?? new ManifestFileService();
        _isSteamRunning = isSteamRunning ?? SteamProcess.IsRunning;
    }

    public DownloadCleanupScanResult Scan(IEnumerable<string> libraryRoots,
        IReadOnlyDictionary<string, string>? gameNames = null,
        IReadOnlySet<string>? onlyAppIds = null)
    {
        ArgumentNullException.ThrowIfNull(libraryRoots);
        var residues = new List<DownloadResidue>();
        var errors = new List<string>();

        foreach (var rawRoot in libraryRoots
                     .Where(root => !string.IsNullOrWhiteSpace(root))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string root;
            try
            {
                if (!SteamLocator.IsLibraryRoot(rawRoot)) continue;
                root = SteamLocator.NormalizeLibraryRoot(rawRoot);
            }
            catch (Exception ex)
            {
                errors.Add($"{rawRoot}：路径无效（{ex.Message}）");
                continue;
            }

            foreach (var kind in Kinds)
            {
                var directory = Path.Combine(root, "steamapps", kind);
                if (!Directory.Exists(directory)) continue;

                List<string> entries;
                try
                {
                    entries = Directory.EnumerateFileSystemEntries(directory).ToList();
                }
                catch (Exception ex)
                {
                    errors.Add($"{directory}：无法读取（{ex.Message}）");
                    continue;
                }

                foreach (var entry in entries)
                {
                    try
                    {
                        var attributes = File.GetAttributes(entry);
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            errors.Add($"已跳过链接项：{entry}");
                            continue;
                        }

                        var isDirectory = (attributes & FileAttributes.Directory) != 0;
                        var name = Path.GetFileName(entry);
                        var appId = isDirectory && name.Length > 0 && name.All(char.IsAsciiDigit) ? name : "";
                        if (onlyAppIds != null && (appId.Length == 0 || !onlyAppIds.Contains(appId)))
                            continue;

                        long bytes;
                        int fileCount;
                        DateTimeOffset lastWrite;
                        if (isDirectory)
                        {
                            (bytes, fileCount, lastWrite) = MeasureDirectory(entry);
                        }
                        else
                        {
                            var info = new FileInfo(entry);
                            bytes = info.Length;
                            fileCount = 1;
                            lastWrite = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
                        }

                        var gameName = appId.Length > 0 && gameNames != null
                                       && gameNames.TryGetValue(appId, out var known) ? known ?? "" : "";
                        residues.Add(new DownloadResidue(root, kind, appId, entry, bytes, fileCount, lastWrite,
                            gameName));
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"{entry}：{ex.Message}");
                    }
                }
            }
        }

        return new DownloadCleanupScanResult(
            residues.OrderBy(r => r.Kind, StringComparer.Ordinal)
                .ThenBy(r => r.AppId, StringComparer.Ordinal)
                .ThenBy(r => r.Path, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            errors);
    }

    public async Task<DownloadCleanupResult> DeleteAsync(IReadOnlyList<DownloadResidue> residues,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(residues);
        if (_isSteamRunning())
            throw new InvalidOperationException("Steam 正在运行，请先完全退出 Steam 后再清理下载残留。");

        var deleted = 0;
        var freedBytes = 0L;
        var failures = new List<string>();
        foreach (var residue in residues)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsAllowedCleanupPath(residue, out var error))
            {
                failures.Add($"{residue.Path}：{error}");
                continue;
            }

            try
            {
                await Task.Run(() => DeleteEntry(residue.Path), cancellationToken).ConfigureAwait(false);
                deleted++;
                freedBytes += residue.Bytes;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failures.Add($"{residue.Path}：{ex.Message}");
            }
        }

        return new DownloadCleanupResult(deleted, freedBytes, failures);
    }

    /// <summary>
    /// Rewrite the ACF as a healthy install (StateFlags=4, no queued target or download counters)
    /// while keeping the current BuildID. The previous ACF is backed up first.
    /// </summary>
    public async Task<ManifestRepairResult> RepairManifestStateAsync(AcfManifest manifest,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (_isSteamRunning())
            throw new InvalidOperationException("Steam 正在运行，请先完全退出 Steam 后再复位下载状态。");
        if (!File.Exists(manifest.FilePath))
            throw new FileNotFoundException("ACF 文件不存在，可能已被删除，请刷新列表。", manifest.FilePath);

        var content = await File.ReadAllTextAsync(manifest.FilePath, cancellationToken).ConfigureAwait(false);
        var current = AcfDocument.Parse(manifest.FilePath, manifest.LibraryPath, content);
        BuildIdUpdateService.EnsureUnchangedSinceScan(manifest, content);
        if (!string.Equals(current.AppId, manifest.AppId, StringComparison.Ordinal)
            || !string.Equals(current.BuildId, manifest.BuildId, StringComparison.Ordinal))
            throw new InvalidOperationException("ACF 已被其他程序修改，请刷新列表后重试。");

        var updatedContent = AcfDocument.ResetUpdateState(content);
        var write = await _files.WriteWithBackupAsync(manifest.FilePath, updatedContent, manifest.AppId,
            manifest.BuildId, manifest.BuildId, cancellationToken).ConfigureAwait(false);

        var persisted = await File.ReadAllTextAsync(manifest.FilePath, cancellationToken).ConfigureAwait(false);
        var updated = AcfDocument.Parse(manifest.FilePath, manifest.LibraryPath, persisted);
        return new ManifestRepairResult(updated, write);
    }

    public static bool HasResidueForAppId(IEnumerable<DownloadResidue> residues, string appId) =>
        !string.IsNullOrWhiteSpace(appId)
        && residues.Any(residue => string.Equals(residue.AppId, appId, StringComparison.Ordinal));

    public static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024d * 1024 * 1024):0.##} GB";
        if (bytes >= 1024L * 1024) return $"{bytes / (1024d * 1024):0.##} MB";
        if (bytes >= 1024L) return $"{bytes / 1024d:0.##} KB";
        return $"{bytes} B";
    }

    public static bool IsAllowedCleanupPath(DownloadResidue residue, out string error)
    {
        error = "";
        if (residue.Kind is not (DownloadingKind or TempKind))
        {
            error = "不在允许清理的目录类型中。";
            return false;
        }

        if (string.IsNullOrWhiteSpace(residue.LibraryRoot) || string.IsNullOrWhiteSpace(residue.Path))
        {
            error = "路径为空。";
            return false;
        }

        try
        {
            var root = Path.GetFullPath(Path.Combine(
                SteamLocator.NormalizeLibraryRoot(residue.LibraryRoot), "steamapps", residue.Kind));
            var path = Path.GetFullPath(residue.Path);
            if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
            {
                error = "不能删除目录本身。";
                return false;
            }

            var prefix = root + Path.DirectorySeparatorChar;
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                error = "路径不在允许清理的目录内。";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static (long Bytes, int FileCount, DateTimeOffset LastWrite) MeasureDirectory(string directory)
    {
        var bytes = 0L;
        var fileCount = 0;
        var lastWrite = Directory.GetLastWriteTimeUtc(directory);
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var file in Directory.EnumerateFiles(current))
            {
                var info = new FileInfo(file);
                bytes += info.Length;
                fileCount++;
                if (info.LastWriteTimeUtc > lastWrite) lastWrite = info.LastWriteTimeUtc;
            }

            foreach (var child in Directory.EnumerateDirectories(current))
            {
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                pending.Push(child);
            }
        }

        return (bytes, fileCount, new DateTimeOffset(lastWrite, TimeSpan.Zero));
    }

    private static void DeleteEntry(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return;

        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("链接项已跳过。");

        if ((attributes & FileAttributes.Directory) == 0)
        {
            if ((attributes & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            File.Delete(path);
            return;
        }

        if (ContainsReparsePoint(path))
            throw new InvalidOperationException("目录中包含链接项，已跳过。");

        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            var fileAttributes = File.GetAttributes(file);
            if ((fileAttributes & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(file, fileAttributes & ~FileAttributes.ReadOnly);
        }

        Directory.Delete(path, recursive: true);
    }

    private static bool ContainsReparsePoint(string directory)
    {
        foreach (var child in Directory.EnumerateDirectories(directory, "*", SearchOption.AllDirectories))
        {
            if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) return true;
        }

        return false;
    }
}