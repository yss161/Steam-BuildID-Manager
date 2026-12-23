using SteamBuildIdManager.Core.Models;

namespace SteamBuildIdManager.Core.Services;

public sealed record ConfigDeleteOptions(bool DeletePlaceholderFiles = true, bool CreateBackup = true);

public sealed record ConfigDeleteResult(
    bool AcfDeleted,
    string? BackupPath,
    bool PlaceholderFilesDeleted,
    bool GameDirectoryRemoved,
    IReadOnlyList<string> Messages);

/// <summary>
/// Deletes one appmanifest after an optional backup. Placeholder files are only removed when the
/// whole game folder consists of zero-byte files, so real game installations are never touched.
/// </summary>
public sealed class GameConfigDeletionService
{
    private readonly ManifestFileService _files;
    private readonly Func<bool> _isSteamRunning;

    public GameConfigDeletionService(ManifestFileService? fileService = null, Func<bool>? isSteamRunning = null)
    {
        _files = fileService ?? new ManifestFileService();
        _isSteamRunning = isSteamRunning ?? SteamProcess.IsRunning;
    }

    public async Task<ConfigDeleteResult> DeleteAsync(AcfManifest manifest, ConfigDeleteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        options ??= new ConfigDeleteOptions();

        if (_isSteamRunning())
            throw new InvalidOperationException("Steam 正在运行，请先完全退出 Steam 后再删除配置。");

        if (!File.Exists(manifest.FilePath))
            throw new FileNotFoundException("ACF 文件不存在，可能已被删除，请刷新列表。", manifest.FilePath);

        var content = await File.ReadAllTextAsync(manifest.FilePath, cancellationToken).ConfigureAwait(false);
        var current = AcfDocument.Parse(manifest.FilePath, manifest.LibraryPath, content);
        BuildIdUpdateService.EnsureUnchangedSinceScan(manifest, content);
        if (!string.Equals(current.AppId, manifest.AppId, StringComparison.Ordinal)
            || !string.Equals(current.BuildId, manifest.BuildId, StringComparison.Ordinal))
            throw new InvalidOperationException("ACF 已被其他程序修改，请刷新列表后重试。");

        var delete = await _files.BackupAndDeleteAsync(
            manifest.FilePath, manifest.AppId, manifest.BuildId, options.CreateBackup, cancellationToken)
            .ConfigureAwait(false);

        var messages = new List<string>();
        var placeholderDeleted = false;
        var directoryRemoved = false;
        if (manifest.LooksLikePlaceholder && options.DeletePlaceholderFiles)
            CleanupPlaceholder(manifest, messages, ref placeholderDeleted, ref directoryRemoved);

        return new ConfigDeleteResult(delete.Deleted, delete.BackupPath, placeholderDeleted, directoryRemoved,
            messages);
    }

    private static void CleanupPlaceholder(AcfManifest manifest, List<string> messages,
        ref bool filesDeleted, ref bool directoryRemoved)
    {
        if (string.IsNullOrWhiteSpace(manifest.InstallDirectory)) return;
        if (!SteamPathValidator.TryValidate(manifest.InstallDirectory, out var error))
        {
            messages.Add("安装目录名无效，已保留占位文件：" + error);
            return;
        }

        try
        {
            var commonRoot = Path.GetFullPath(Path.Combine(manifest.LibraryPath, "steamapps", "common"));
            var gameDir = Path.GetFullPath(Path.Combine(commonRoot, manifest.InstallDirectory));
            if (!gameDir.StartsWith(commonRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                messages.Add("游戏目录不在 steamapps\\common 下，已保留占位文件。");
                return;
            }

            if (!Directory.Exists(gameDir)) return;

            if ((File.GetAttributes(gameDir) & FileAttributes.ReparsePoint) != 0)
            {
                messages.Add("游戏目录是链接目录，已保留占位文件。");
                return;
            }

            var directories = Directory.EnumerateDirectories(gameDir, "*", SearchOption.AllDirectories)
                .OrderByDescending(path => path.Length)
                .ToList();
            if (directories.Any(path => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0))
            {
                messages.Add("游戏目录包含链接目录，已保留占位文件。");
                return;
            }

            var files = Directory.EnumerateFiles(gameDir, "*", SearchOption.AllDirectories).ToList();
            var nonEmpty = files.FirstOrDefault(file => new FileInfo(file).Length > 0);
            if (nonEmpty != null)
            {
                messages.Add("游戏目录中存在非空文件，已保留目录：" + nonEmpty);
                return;
            }

            foreach (var file in files) File.Delete(file);
            filesDeleted = files.Count > 0;

            foreach (var directory in directories)
            {
                if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
            }

            if (!Directory.EnumerateFileSystemEntries(gameDir).Any())
            {
                Directory.Delete(gameDir);
                directoryRemoved = true;
            }
            else
            {
                messages.Add("游戏目录中仍有无法删除的内容，已保留目录。");
            }
        }
        catch (Exception ex)
        {
            messages.Add("清理占位文件失败：" + ex.Message);
        }
    }
}