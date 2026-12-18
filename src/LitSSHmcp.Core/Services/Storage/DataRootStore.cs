using System.Text.Json;
using System.Text.Json.Serialization;

namespace LitSSHmcp.Core.Services.Storage;

/// <summary>
/// 数据目录锚点文件读写：固定位于 <c>%APPDATA%\LitSSH\data-root.json</c>（只存指针，不放业务数据）。
/// 写入采用同目录临时文件 + 原子替换，并在覆盖前保留 <c>.bak</c> 供“恢复备份”。
/// </summary>
public sealed class DataRootStore
{
    public const int AnchorVersion = 1;
    public const string FileName = "data-root.json";
    public const string MigrationLockFileName = "data-root.migrating.lock";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string DefaultAnchorDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LitSSH");

    public static string DefaultAnchorPath => Path.Combine(DefaultAnchorDir, FileName);

    public static DataRootStore Default { get; } = new(DefaultAnchorPath);

    public DataRootStore(string? anchorPath = null)
    {
        AnchorPath = Path.GetFullPath(string.IsNullOrWhiteSpace(anchorPath) ? DefaultAnchorPath : anchorPath!);
        AnchorDir = Path.GetDirectoryName(AnchorPath) ?? DefaultAnchorDir;
        BackupPath = AnchorPath + ".bak";
        MigrationLockPath = Path.Combine(AnchorDir, MigrationLockFileName);
    }

    public string AnchorPath { get; }
    public string AnchorDir { get; }
    public string BackupPath { get; }
    public string MigrationLockPath { get; }

    /// <summary>锚点目录内的内部文件（指针/备份/迁移锁/临时文件），复制旧数据目录时必须跳过。</summary>
    public static bool IsInternalAnchorFileName(string fileName)
    {
        if (string.IsNullOrEmpty(fileName))
            return false;
        if (string.Equals(fileName, FileName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(fileName, MigrationLockFileName, StringComparison.OrdinalIgnoreCase))
            return true;
        return fileName.StartsWith(FileName + ".", StringComparison.OrdinalIgnoreCase) ||
               fileName.StartsWith(MigrationLockFileName + ".", StringComparison.OrdinalIgnoreCase);
    }

    public DataRootLoadResult TryLoad()
    {
        if (!File.Exists(AnchorPath))
            return new DataRootLoadResult(false, null, null);
        try
        {
            var json = File.ReadAllText(AnchorPath);
            return Parse(json);
        }
        catch (Exception ex)
        {
            return new DataRootLoadResult(true, null,
                $"无法读取数据目录锚点文件：{AnchorPath}（{ex.Message}）");
        }
    }

    public bool TryParseText(string json, out DataRootAnchor? anchor, out string? error)
    {
        var result = Parse(json);
        anchor = result.Anchor;
        error = result.Error;
        return result.Anchor is not null;
    }

    private DataRootLoadResult Parse(string json)
    {
        try
        {
            var anchor = JsonSerializer.Deserialize<DataRootAnchor>(json, JsonOptions);
            if (anchor is null)
                return new DataRootLoadResult(true, null,
                    $"数据目录锚点文件内容为空或格式无效：{AnchorPath}");

            var error = Validate(anchor);
            if (error is not null)
                return new DataRootLoadResult(true, null,
                    $"{error}（锚点文件：{AnchorPath}）");

            anchor.Migrations ??= new List<DataRootMigrationRecord>();
            anchor.CleanedDirs ??= new List<string>();
            return new DataRootLoadResult(true, anchor, null);
        }
        catch (Exception ex)
        {
            return new DataRootLoadResult(true, null,
                $"数据目录锚点文件损坏（JSON 解析失败）：{AnchorPath}（{ex.Message}）");
        }
    }

    private static string? Validate(DataRootAnchor anchor)
    {
        if (anchor.Version <= 0 || anchor.Version > AnchorVersion)
            return $"不支持的数据目录锚点版本 {anchor.Version}（当前支持 {AnchorVersion}）";

        if (!string.IsNullOrWhiteSpace(anchor.DataDir))
        {
            var dirError = ValidateAbsolutePath(anchor.DataDir, "dataDir");
            if (dirError is not null)
                return dirError;
        }

        if (anchor.Pending is not null)
        {
            if (string.IsNullOrWhiteSpace(anchor.Pending.Target))
                return "待迁移任务缺少目标目录（pending.target）";
            var targetError = ValidateAbsolutePath(anchor.Pending.Target, "pending.target");
            if (targetError is not null)
                return targetError;
        }

        foreach (var record in anchor.Migrations ?? new List<DataRootMigrationRecord>())
        {
            if (record is null)
                continue;
            if (!string.IsNullOrWhiteSpace(record.OldDataDir) &&
                ValidateAbsolutePath(record.OldDataDir, "migrations[].oldDataDir") is { } oldError)
                return oldError;
            if (!string.IsNullOrWhiteSpace(record.NewDataDir) &&
                ValidateAbsolutePath(record.NewDataDir, "migrations[].newDataDir") is { } newError)
                return newError;
            if (!string.IsNullOrWhiteSpace(record.ReplacedTargetBackupDir) &&
                ValidateAbsolutePath(record.ReplacedTargetBackupDir, "migrations[].replacedTargetBackupDir") is { } backupError)
                return backupError;
            foreach (var retained in record.RetainedDirs ?? Array.Empty<string>())
            {
                if (!string.IsNullOrWhiteSpace(retained) &&
                    ValidateAbsolutePath(retained, "migrations[].retainedDirs") is { } retainedError)
                    return retainedError;
            }
        }

        return null;
    }

    private static string? ValidateAbsolutePath(string value, string field)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0 || !Path.IsPathFullyQualified(trimmed))
            return $"数据目录锚点字段 {field} 不是合法的绝对路径：{value}";
        try
        {
            _ = Path.GetFullPath(trimmed);
            return null;
        }
        catch (Exception ex)
        {
            return $"数据目录锚点字段 {field} 路径无效：{value}（{ex.Message}）";
        }
    }

    public void Save(DataRootAnchor anchor)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        anchor.Version = AnchorVersion;
        anchor.Migrations ??= new List<DataRootMigrationRecord>();
        anchor.CleanedDirs ??= new List<string>();

        var error = Validate(anchor);
        if (error is not null)
            throw new InvalidOperationException(error);

        var json = JsonSerializer.Serialize(anchor, JsonOptions);
        WriteAtomic(json, updateBackup: true);
    }

    /// <summary>把损坏/指向无效目录的锚点移到 .corrupt-* 并重置为默认目录（保留备份以便排查）。</summary>
    public void BackupAndResetToDefault()
    {
        Directory.CreateDirectory(AnchorDir);
        if (File.Exists(AnchorPath))
        {
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
            var moved = AnchorPath + ".corrupt-" + stamp;
            var suffix = 1;
            while (File.Exists(moved))
                moved = AnchorPath + ".corrupt-" + stamp + "-" + (++suffix);
            File.Move(AnchorPath, moved);
        }

        Save(new DataRootAnchor());
    }

    /// <summary>尝试从 .bak 恢复锚点；成功返回 null，失败返回原因。</summary>
    public string? TryRestoreBackup()
    {
        if (!File.Exists(BackupPath))
            return $"未找到锚点备份文件：{BackupPath}";
        try
        {
            var json = File.ReadAllText(BackupPath);
            var parsed = Parse(json);
            if (parsed.Anchor is null)
                return parsed.Error ?? $"锚点备份文件无效：{BackupPath}";
            WriteAtomic(json, updateBackup: false);
            return null;
        }
        catch (Exception ex)
        {
            return $"恢复数据目录锚点备份失败：{ex.Message}";
        }
    }

    private void WriteAtomic(string json, bool updateBackup)
    {
        Directory.CreateDirectory(AnchorDir);
        var tmp = AnchorPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, json);
            if (updateBackup && File.Exists(AnchorPath))
            {
                // 只有当前锚点内容仍可解析时才覆盖 .bak，避免把损坏文件顶掉最后一个好备份。
                try
                {
                    var existing = TryLoad();
                    if (existing.Exists && existing.Error is null)
                        File.Copy(AnchorPath, BackupPath, overwrite: true);
                }
                catch
                {
                    // 备份失败不影响主写入
                }
            }

            File.Move(tmp, AnchorPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* ignore */ }
            throw;
        }
    }
}
