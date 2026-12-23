using System.Text;
using SteamBuildIdManager.Core.Models;

namespace SteamBuildIdManager.Core.Services;

/// <summary>Compares, backs up and atomically replaces appmanifest files.</summary>
public sealed class ManifestFileService
{
    private readonly string _backupRoot;
    private readonly ManifestBackupOptions _options;
    private readonly Func<DateTimeOffset> _utcNow;

    public ManifestFileService(string? backupRoot = null, ManifestBackupOptions? options = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        _backupRoot = string.IsNullOrWhiteSpace(backupRoot) ? AppPaths.DefaultBackupRoot : backupRoot;
        _options = options ?? ManifestBackupOptions.Default;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        if (_options.MaximumCount < 0) throw new ArgumentOutOfRangeException(nameof(options));
        if (_options.MaximumAge < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options));
    }

    public string BackupRoot => _backupRoot;

    public async Task<ManifestWriteResult> WriteWithBackupAsync(
        string targetPath,
        string content,
        string appId,
        string previousBuildId,
        string newBuildId = "",
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(content);
        if (!SteamAppInfoService.TryNormalizeAppId(appId, out var normalizedAppId))
            throw new ArgumentException("AppID 必须为有效的正整数。", nameof(appId));

        var targetDirectory = Path.GetDirectoryName(targetPath)
            ?? throw new ArgumentException("配置文件路径缺少目录。", nameof(targetPath));
        Directory.CreateDirectory(targetDirectory);

        if (File.Exists(targetPath))
        {
            var current = await File.ReadAllTextAsync(targetPath, cancellationToken).ConfigureAwait(false);
            if (string.Equals(current, content, StringComparison.Ordinal))
            {
                // Identical content creates no backup, but still applies the retention policy.
                var removed = CleanupBackups(normalizedAppId);
                return new(false, null, removed, previousBuildId, newBuildId);
            }
        }

        string? backupPath = null;
        var now = _utcNow();
        if (File.Exists(targetPath))
        {
            var backupDirectory = Path.Combine(_backupRoot, normalizedAppId);
            Directory.CreateDirectory(backupDirectory);
            var build = ulong.TryParse(previousBuildId, out _) ? previousBuildId : "unknown";
            var baseName = $"appmanifest_{normalizedAppId}_build{build}_{now:yyyyMMdd-HHmmssfff}";
            backupPath = Path.Combine(backupDirectory, baseName + ".acf");
            for (var suffix = 1; File.Exists(backupPath); suffix++)
                backupPath = Path.Combine(backupDirectory, $"{baseName}-{suffix}.acf");
            File.Copy(targetPath, backupPath, overwrite: false);
            File.SetCreationTimeUtc(backupPath, now.UtcDateTime);
            File.SetLastWriteTimeUtc(backupPath, now.UtcDateTime);
        }

        var temporaryPath = Path.Combine(targetDirectory,
            $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            // The temporary file lives in the target directory so the final move is atomic.
            await File.WriteAllTextAsync(temporaryPath, content, new UTF8Encoding(false), cancellationToken)
                .ConfigureAwait(false);
            File.Move(temporaryPath, targetPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); } catch { }
        }

        return new(true, backupPath, CleanupBackups(normalizedAppId), previousBuildId, newBuildId);
    }

    /// <summary>
    /// Optionally back up an appmanifest and then delete it. The backup is written first, so a
    /// failed backup never loses the configuration.
    /// </summary>
    public async Task<ManifestDeleteResult> BackupAndDeleteAsync(
        string targetPath,
        string appId,
        string previousBuildId = "",
        bool createBackup = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        if (!SteamAppInfoService.TryNormalizeAppId(appId, out var normalizedAppId))
            throw new ArgumentException("AppID 必须为有效的正整数。", nameof(appId));

        ValidateAppManifestPath(targetPath, normalizedAppId);
        if (!File.Exists(targetPath))
            throw new FileNotFoundException("ACF 文件不存在，可能已被删除，请刷新列表。", targetPath);

        string? backupPath = null;
        if (createBackup)
        {
            var now = _utcNow();
            var backupDirectory = Path.Combine(_backupRoot, normalizedAppId);
            Directory.CreateDirectory(backupDirectory);
            var baseName = $"appmanifest_{normalizedAppId}_deleted_{now:yyyyMMdd-HHmmssfff}";
            backupPath = Path.Combine(backupDirectory, baseName + ".acf");
            for (var suffix = 1; File.Exists(backupPath); suffix++)
                backupPath = Path.Combine(backupDirectory, $"{baseName}-{suffix}.acf");
            File.Copy(targetPath, backupPath, overwrite: false);
            File.SetCreationTimeUtc(backupPath, now.UtcDateTime);
            File.SetLastWriteTimeUtc(backupPath, now.UtcDateTime);
            CleanupBackups(normalizedAppId);
        }

        await Task.Run(() => File.Delete(targetPath), cancellationToken).ConfigureAwait(false);
        return new ManifestDeleteResult(true, backupPath, !createBackup);
    }

    /// <summary>All backup files under the backup root, newest first.</summary>
    public IReadOnlyList<ManifestBackupInfo> ListBackups()
    {
        if (!Directory.Exists(_backupRoot)) return Array.Empty<ManifestBackupInfo>();
        var result = new List<ManifestBackupInfo>();
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(_backupRoot))
            {
                var appId = Path.GetFileName(directory);
                if (!SteamAppInfoService.TryNormalizeAppId(appId, out var normalizedAppId)) continue;
                foreach (var file in Directory.EnumerateFiles(directory, "*.acf"))
                {
                    try
                    {
                        var info = new FileInfo(file);
                        result.Add(new ManifestBackupInfo(
                            normalizedAppId,
                            info.FullName,
                            info.Name,
                            new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
                            info.Length,
                            info.Name.Contains("_deleted_", StringComparison.OrdinalIgnoreCase)));
                    }
                    catch
                    {
                        // A file that vanished between enumeration and reading is simply skipped.
                    }
                }
            }
        }
        catch
        {
            return result;
        }

        return result
            .OrderByDescending(item => item.CreatedAt)
            .ThenByDescending(item => item.FileName, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Restore a backup over the current appmanifest (the current file is backed up first).</summary>
    public async Task<ManifestWriteResult> RestoreBackupAsync(ManifestBackupInfo backup, string targetPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backup);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        if (!File.Exists(backup.FilePath))
            throw new FileNotFoundException("备份文件不存在。", backup.FilePath);
        if (!SteamAppInfoService.TryNormalizeAppId(backup.AppId, out var normalizedAppId))
            throw new ArgumentException("备份的 AppID 无效。", nameof(backup));

        var content = await File.ReadAllTextAsync(backup.FilePath, cancellationToken).ConfigureAwait(false);
        var restored = AcfDocument.Parse(backup.FilePath, Path.GetDirectoryName(Path.GetDirectoryName(targetPath)) ?? "",
            content);
        if (!string.Equals(restored.AppId, normalizedAppId, StringComparison.Ordinal))
            throw new InvalidOperationException("备份内容与 AppID 不一致，无法还原。");

        var previousBuildId = "";
        if (File.Exists(targetPath))
        {
            try
            {
                previousBuildId = AcfDocument.ReadString(
                    await File.ReadAllTextAsync(targetPath, cancellationToken).ConfigureAwait(false), "buildid") ?? "";
            }
            catch
            {
                previousBuildId = "";
            }
        }

        return await WriteWithBackupAsync(targetPath, content, normalizedAppId, previousBuildId, restored.BuildId,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Remove every backup file and empty AppID folder. Returns the number of deleted files.</summary>
    public int DeleteAllBackups()
    {
        if (!Directory.Exists(_backupRoot)) return 0;
        var removed = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(_backupRoot, "*", SearchOption.AllDirectories))
                if (TryDelete(new FileInfo(file))) removed++;
            foreach (var directory in Directory.EnumerateDirectories(_backupRoot)
                         .OrderByDescending(path => path.Length))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
                }
                catch
                {
                    // Non-empty or locked folders remain.
                }
            }
        }
        catch
        {
            // Best-effort cleanup: the deleted count still reflects what succeeded.
        }

        return removed;
    }

    public string BackupDirectoryFor(string appId) => Path.Combine(_backupRoot, appId);

    private static void ValidateAppManifestPath(string targetPath, string normalizedAppId)
    {
        var fullPath = Path.GetFullPath(targetPath);
        var fileName = Path.GetFileName(fullPath);
        if (!string.Equals(fileName, $"appmanifest_{normalizedAppId}.acf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("目标文件不是该 AppID 的 appmanifest 文件。");
        var directoryName = Path.GetFileName(Path.GetDirectoryName(fullPath) ?? "");
        if (!string.Equals(directoryName, "steamapps", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("目标文件不在 Steam 库的 steamapps 目录中。");
    }

    public int CleanupBackups(string appId)
    {
        var directory = Path.Combine(_backupRoot, appId);
        if (!Directory.Exists(directory)) return 0;

        var removed = 0;
        var cutoff = _utcNow().UtcDateTime - _options.MaximumAge;
        var files = Directory.EnumerateFiles(directory, $"appmanifest_{appId}_*.acf")
            .Select(path => new FileInfo(path)).ToList();
        foreach (var file in files.Where(file => file.LastWriteTimeUtc < cutoff))
            if (TryDelete(file)) removed++;

        files = Directory.EnumerateFiles(directory, $"appmanifest_{appId}_*.acf")
            .Select(path => new FileInfo(path))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ThenByDescending(file => file.Name, StringComparer.Ordinal)
            .ToList();
        foreach (var file in files.Skip(_options.MaximumCount))
            if (TryDelete(file)) removed++;
        return removed;
    }

    private static bool TryDelete(FileInfo file)
    {
        try { file.Delete(); return true; }
        catch { return false; }
    }
}