namespace LitSSHmcp.Core.Services.Storage;

public sealed record DataRootRetainedEntry(
    string Path,
    string Kind,
    bool Exists,
    bool IsCurrent,
    bool CanSwitchBack,
    long SizeBytes);

public sealed record DataRootCleanupResult(
    bool Succeeded,
    int RemovedFiles,
    int RemovedDirectories,
    long RemovedBytes,
    IReadOnlyList<string> Errors);

public sealed record DataRootRevertResult(bool Succeeded, string? ErrorMessage);

/// <summary>
/// 旧目录维护（P0 D5）：迁移后的旧目录一律保留，按锚点迁移记录列出、支持二次确认后的手动清理与切回旧数据目录。
/// 清理只允许登记过的目录，且不得删除当前数据目录/锚点文件/包含它们的上级目录。
/// </summary>
public sealed class DataRootMaintenanceService
{
    private sealed class CleanupCounter
    {
        public int Files;
        public int Directories;
        public long Bytes;
        public List<string> Errors { get; } = new();
    }

    /// <summary>该目录是否为数据目录锚点文件所在目录（默认 <c>%APPDATA%\LitSSH</c>）；清理时需保留锚点/备份/锁文件。</summary>
    public static bool IsAnchorDirectory(string directory, DataRootStore? store = null)
    {
        var full = TryFullPath(directory);
        if (full is null)
            return false;
        var anchorFull = TryFullPath((store ?? DataRootStore.Default).AnchorDir);
        return anchorFull is not null && DataRootPathPolicy.PathEquals(full, anchorFull);
    }

    /// <summary>清理旧目录的二次确认文案：锚点目录保留内部锚点文件，其他目录整目录删除。</summary>
    public static string BuildCleanupConfirmMessage(string directory, DataRootStore? store = null)
    {
        if (IsAnchorDirectory(directory, store))
        {
            return "该目录是数据目录锚点所在目录，将永久删除其中除数据目录锚点文件" +
                   $"（{DataRootStore.FileName} 及其备份/迁移锁等）外的全部内容（不可恢复）：\n\n" +
                   $"{directory}\n\n确认清理？";
        }
        return $"将永久删除旧目录及其全部内容（不可恢复）：\n\n{directory}\n\n确认清理？";
    }

    public IReadOnlyList<DataRootRetainedEntry> ListRetained(DataRootAnchor anchor, string currentDataDir)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        var cleaned = new HashSet<string>(
            (anchor.CleanedDirs ?? new List<string>())
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(TryFullPath)
            .Where(path => path is not null)
            .Select(path => path!),
            StringComparer.OrdinalIgnoreCase);

        var ordered = new List<(string Path, string Kind)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? path, string kind)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;
            var full = TryFullPath(path);
            if (full is null || !seen.Add(full))
                return;
            if (cleaned.Contains(full))
                return;
            ordered.Add((full, kind));
        }

        foreach (var record in (anchor.Migrations ?? new List<DataRootMigrationRecord>()).AsEnumerable().Reverse())
        {
            Add(record.OldDataDir, "旧数据目录");
            Add(record.NewDataDir, "历史数据目录");
            Add(record.ReplacedTargetBackupDir, "覆盖前目标备份");
            foreach (var retained in record.RetainedDirs ?? Array.Empty<string>())
                Add(retained, "已收编的旧目录");
        }

        var list = new List<DataRootRetainedEntry>();
        foreach (var (path, kind) in ordered)
        {
            var exists = Directory.Exists(path);
            var isCurrent = DataRootPathPolicy.PathEquals(path, currentDataDir);
            if (isCurrent)
                continue;
            var canSwitch = exists && File.Exists(Path.Combine(path, "config.json"));
            list.Add(new DataRootRetainedEntry(path, kind, exists, false, canSwitch,
                exists ? DataRootPathPolicy.ComputeDirectorySize(path) : 0));
        }
        return list;
    }

    public DataRootCleanupResult Cleanup(DataRootStore store, DataRootAnchor anchor, string directory,
        string currentDataDir)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(anchor);
        var full = TryFullPath(directory);
        if (full is null)
            return CleanupFail("要清理的目录路径无效。");

        var isCurrent = DataRootPathPolicy.PathEquals(full, currentDataDir);
        if (isCurrent)
            return CleanupFail("不能清理当前正在使用的数据目录。");
        if (anchor.Pending is not null && DataRootPathPolicy.PathEquals(full, anchor.Pending.Target))
            return CleanupFail("不能清理待迁移任务的目标目录。");

        if (!IsRegisteredDirectory(anchor, full))
            return CleanupFail($"目录未登记在迁移记录中，拒绝清理：{full}");
        if (IsDangerousDirectory(full))
            return CleanupFail($"拒绝清理磁盘根目录或系统目录：{full}");

        var anchorDir = TryFullPath(store.AnchorDir);
        var isAnchorDir = anchorDir is not null && DataRootPathPolicy.PathEquals(full, anchorDir);
        if (!isAnchorDir && DataRootPathPolicy.IsSameOrUnder(store.AnchorPath, full))
            return CleanupFail($"目录包含数据目录锚点文件，拒绝整体清理：{full}");
        if (DataRootPathPolicy.IsSameOrUnder(currentDataDir, full))
            return CleanupFail($"目录包含当前数据目录或其上级目录，拒绝清理：{full}");

        var counter = new CleanupCounter();
        if (Directory.Exists(full))
        {
            if (isAnchorDir)
            {
                // 默认目录可能同时是锚点目录：清理旧业务数据但保留锚点/备份/迁移锁文件。
                foreach (var entry in SafeEnumerate(() => Directory.EnumerateFileSystemEntries(full).ToList()))
                {
                    var name = Path.GetFileName(entry);
                    if (DataRootStore.IsInternalAnchorFileName(name))
                        continue;
                    DeleteEntry(entry, counter);
                }
            }
            else
            {
                DeleteEntry(full, counter);
            }
        }

        if (counter.Errors.Count > 0)
        {
            return new DataRootCleanupResult(false, counter.Files, counter.Directories, counter.Bytes,
                counter.Errors.ToArray());
        }

        anchor.CleanedDirs ??= new List<string>();
        var normalizedTarget = full;
        if (!anchor.CleanedDirs.Any(existing => DataRootPathPolicy.PathEquals(existing, normalizedTarget)))
            anchor.CleanedDirs.Add(normalizedTarget);
        store.Save(anchor);
        return new DataRootCleanupResult(true, counter.Files, counter.Directories, counter.Bytes,
            Array.Empty<string>());
    }

    public DataRootRevertResult RevertTo(DataRootStore store, DataRootAnchor anchor, string oldDirectory,
        string currentDataDir)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(anchor);
        var full = TryFullPath(oldDirectory);
        if (full is null)
            return new DataRootRevertResult(false, "目标目录路径无效。");
        if (DataRootPathPolicy.PathEquals(full, currentDataDir))
            return new DataRootRevertResult(false, "目标目录已经是当前数据目录。");
        if (!Directory.Exists(full))
            return new DataRootRevertResult(false, $"旧数据目录不存在：{full}");
        if (!File.Exists(Path.Combine(full, "config.json")))
            return new DataRootRevertResult(false, $"旧数据目录中缺少 config.json，无法切回：{full}");
        if (!IsRegisteredDirectory(anchor, full))
            return new DataRootRevertResult(false, $"目录未登记在迁移记录中，拒绝切回：{full}");

        var updated = new DataRootAnchor
        {
            Version = DataRootStore.AnchorVersion,
            DataDir = full,
            Raw = null,
            AppBase = null,
            Pending = null,
            Migrations = (anchor.Migrations ?? new List<DataRootMigrationRecord>()).ToList(),
            CleanedDirs = (anchor.CleanedDirs ?? new List<string>()).ToList(),
            LegacyUpgradeDeferred = anchor.LegacyUpgradeDeferred
        };
        try
        {
            store.Save(updated);
            return new DataRootRevertResult(true, null);
        }
        catch (Exception ex)
        {
            return new DataRootRevertResult(false, $"切回旧数据目录失败：{ex.Message}");
        }
    }

    public DataRootRevertResult CancelPending(DataRootStore store, DataRootAnchor anchor)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(anchor);
        if (anchor.Pending is null)
            return new DataRootRevertResult(true, null);
        var updated = new DataRootAnchor
        {
            Version = DataRootStore.AnchorVersion,
            DataDir = anchor.DataDir,
            Raw = anchor.Raw,
            AppBase = anchor.AppBase,
            Pending = null,
            Migrations = (anchor.Migrations ?? new List<DataRootMigrationRecord>()).ToList(),
            CleanedDirs = (anchor.CleanedDirs ?? new List<string>()).ToList(),
            LegacyUpgradeDeferred = anchor.LegacyUpgradeDeferred
        };
        try
        {
            store.Save(updated);
            return new DataRootRevertResult(true, null);
        }
        catch (Exception ex)
        {
            return new DataRootRevertResult(false, $"取消待迁移失败：{ex.Message}");
        }
    }

    private static bool IsRegisteredDirectory(DataRootAnchor anchor, string fullPath)
    {
        foreach (var record in anchor.Migrations ?? new List<DataRootMigrationRecord>())
        {
            if (!string.IsNullOrWhiteSpace(record.OldDataDir) &&
                DataRootPathPolicy.PathEquals(record.OldDataDir, fullPath))
                return true;
            if (!string.IsNullOrWhiteSpace(record.NewDataDir) &&
                DataRootPathPolicy.PathEquals(record.NewDataDir, fullPath))
                return true;
            if (!string.IsNullOrWhiteSpace(record.ReplacedTargetBackupDir) &&
                DataRootPathPolicy.PathEquals(record.ReplacedTargetBackupDir, fullPath))
                return true;
            foreach (var retained in record.RetainedDirs ?? Array.Empty<string>())
            {
                if (!string.IsNullOrWhiteSpace(retained) &&
                    DataRootPathPolicy.PathEquals(retained, fullPath))
                    return true;
            }
        }
        return false;
    }

    private static bool IsDangerousDirectory(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        if (!string.IsNullOrEmpty(root) && DataRootPathPolicy.PathEquals(root, fullPath))
            return true;
        var systemDirs = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        foreach (var dir in systemDirs)
        {
            if (!string.IsNullOrWhiteSpace(dir) && DataRootPathPolicy.PathEquals(dir, fullPath))
                return true;
        }
        return false;
    }

    private static void DeleteEntry(string path, CleanupCounter counter)
    {
        try
        {
            FileAttributes attrs;
            try
            {
                attrs = File.GetAttributes(path);
            }
            catch
            {
                attrs = FileAttributes.Normal;
            }

            if ((attrs & FileAttributes.Directory) == 0)
            {
                var size = 0L;
                try { size = new FileInfo(path).Length; } catch { /* ignore */ }
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
                File.Delete(path);
                counter.Files++;
                counter.Bytes += size;
                return;
            }

            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                // 目录联接/符号链接只删除链接本身，不递归进目标。
                Directory.Delete(path, recursive: false);
                counter.Directories++;
                return;
            }

            foreach (var child in SafeEnumerate(() => Directory.EnumerateFileSystemEntries(path).ToList()))
                DeleteEntry(child, counter);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
            Directory.Delete(path, recursive: false);
            counter.Directories++;
        }
        catch (Exception ex)
        {
            counter.Errors.Add($"{path}: {ex.Message}");
        }
    }

    private static IEnumerable<string> SafeEnumerate(Func<List<string>> action)
    {
        try
        {
            return action();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static string? TryFullPath(string value)
    {
        try
        {
            return Path.GetFullPath(value.Trim());
        }
        catch
        {
            return null;
        }
    }

    private static DataRootCleanupResult CleanupFail(string error) =>
        new(false, 0, 0, 0, new[] { error });
}
