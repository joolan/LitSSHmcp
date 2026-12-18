using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using LitSSHmcp.Core.Services.Storage;
using Microsoft.Data.Sqlite;

namespace LitSSHmcp.App.Services.Backup;

public sealed class BackupArchive : IDisposable
{
    private readonly bool _ownsZip;
    internal BackupArchive(string zipPath, bool ownsZip, BackupManifest manifest, int entryCount)
    {
        ZipPath = zipPath;
        _ownsZip = ownsZip;
        Manifest = manifest;
        EntryCount = entryCount;
    }

    public string ZipPath { get; }
    public BackupManifest Manifest { get; }
    public int EntryCount { get; }

    public void Dispose()
    {
        if (!_ownsZip)
            return;
        try { File.Delete(ZipPath); } catch { /* ignore */ }
    }
}

public sealed record BackupVerifyResult(bool Success, string Message, string? Sha256 = null, int EntryCount = 0);

public sealed record BackupRestoreResult(bool Success, string Message, int RestoredFiles = 0, string? SafetyDirectory = null);

public sealed class BackupRestoreService
{
    /// <summary>SQLite 的临时日志/共享内存伴生文件后缀：恢复时若残留在目标目录，会被重放到刚恢复的库上。</summary>
    private static readonly string[] SqliteTransientSuffixes = { "-wal", "-shm", "-journal" };

    public async Task<BackupArchive> OpenAsync(string path, string? password,
        CancellationToken ct = default)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException("备份文件不存在。", path);
        var encrypted = BackupCrypto.IsEncrypted(path);
        var zipPath = path;
        var ownsZip = false;
        if (encrypted)
        {
            if (string.IsNullOrEmpty(password))
                throw new InvalidOperationException("该备份已加密，请输入备份密码。");
            zipPath = Path.Combine(Path.GetTempPath(),
                "litssh-restore-" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                await Task.Run(() => BackupCrypto.DecryptFile(path, zipPath, password, ct), ct);
            }
            catch (Exception ex) when (ex is CryptographicException or InvalidDataException)
            {
                try { File.Delete(zipPath); } catch { /* ignore */ }
                throw new InvalidOperationException("备份密码错误或文件损坏。", ex);
            }
            ownsZip = true;
        }

        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            var entry = archive.GetEntry("manifest.json")
                ?? throw new InvalidDataException("备份缺少 manifest.json。");
            await using var stream = entry.Open();
            var manifest = await JsonSerializer.DeserializeAsync<BackupManifest>(stream, cancellationToken: ct)
                ?? throw new InvalidDataException("manifest.json 无法解析。");
            return new BackupArchive(zipPath, ownsZip, manifest, archive.Entries.Count);
        }
        catch
        {
            if (ownsZip)
            {
                try { File.Delete(zipPath); } catch { /* ignore */ }
            }
            throw;
        }
    }

    public async Task<int> RestoreToDirectoryAsync(BackupArchive archive, string targetDirectory,
        IReadOnlyCollection<string> itemIds, IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var targetRoot = Path.GetFullPath(targetDirectory);
        Directory.CreateDirectory(targetRoot);
        using var zip = ZipFile.OpenRead(archive.ZipPath);
        var restored = 0;
        foreach (var item in archive.Manifest.Items.Where(item => itemIds.Contains(item.Id)))
        {
            ct.ThrowIfCancellationRequested();
            var prefix = "items/" + item.Id + "/";
            var entries = zip.Entries
                .Where(entry => entry.FullName == "items/" + item.Id ||
                                entry.FullName.StartsWith(prefix, StringComparison.Ordinal))
                .ToArray();
            if (entries.Length == 0)
                continue;

            progress?.Report("正在恢复：" + item.Name);
            foreach (var entry in entries)
            {
                if (entry.FullName.EndsWith('/'))
                    continue;
                var relative = entry.FullName["items/".Length..];
                var destination = Path.GetFullPath(Path.Combine(targetRoot, relative));
                if (!IsInside(destination, targetRoot))
                    continue;
                var directory = Path.GetDirectoryName(destination);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);
                entry.ExtractToFile(destination, overwrite: true);
                restored++;
            }
        }
        await Task.CompletedTask;
        return restored;
    }

    public async Task<BackupRestoreResult> RestoreToDataDirectoryAsync(BackupArchive archive,
        LitSSHmcp.Core.Models.AppConfig config, string dataDir,
        IReadOnlyCollection<string> itemIds, IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var staging = Path.Combine(Path.GetTempPath(),
            "litssh-restore-items-" + Guid.NewGuid().ToString("N"));
        var safety = Path.Combine(dataDir, "restore-safety-" + DateTime.Now.ToString("yyyyMMddHHmmss"));
        var processed = new List<(BackupItemInfo Item, bool Existed)>();
        try
        {
            Directory.CreateDirectory(staging);
            await RestoreToDirectoryAsync(archive, staging, itemIds, progress, ct);
            var items = BackupItemCatalog.Build(config, dataDir, itemIds);
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                var staged = item.Descriptor.Kind == BackupItemKind.Directory
                    ? Path.Combine(staging, item.Id)
                    : Path.Combine(staging, item.Id, Path.GetFileName(item.Path));
                if (!File.Exists(staged) && !Directory.Exists(staged))
                    continue;

                if (item.Descriptor.Kind == BackupItemKind.SqliteDatabase)
                {
                    // SQLite 库需连同 .key / -wal/-shm 一并处理：否则旧 WAL 帧重放会让恢复不生效或破坏审计哈希链。
                    CopySqliteBundle(item.Path, Path.Combine(safety, item.Id));
                    processed.Add((item, File.Exists(item.Path)));
                    ReplaceSqliteItem(staging, item);
                    progress?.Report("已恢复：" + item.Name);
                    continue;
                }

                var existed = File.Exists(item.Path) || Directory.Exists(item.Path);
                if (existed)
                {
                    var safetyPath = Path.Combine(safety, item.Id);
                    CopyPath(item.Path, safetyPath);
                }
                processed.Add((item, existed));
                ReplacePath(staged, item.Path, item.Descriptor.Kind == BackupItemKind.Directory);
                progress?.Report("已恢复：" + item.Name);
            }
            var configRestored = processed.Any(p => string.Equals(p.Item.Id, "config", StringComparison.Ordinal));
            var normalizedNote = configRestored ? NormalizeRestoredConfigOverrides(dataDir) : null;
            return new BackupRestoreResult(true,
                "恢复完成，请重启 App 使数据库和配置生效。" + (normalizedNote ?? string.Empty),
                processed.Count, Directory.Exists(safety) ? safety : null);
        }
        catch (Exception ex)
        {
            foreach (var (item, existed) in processed.AsEnumerable().Reverse())
            {
                try
                {
                    if (item.Descriptor.Kind == BackupItemKind.SqliteDatabase)
                    {
                        RestoreSqliteBundleFromSafety(Path.Combine(safety, item.Id), item.Path);
                        continue;
                    }
                    DeletePath(item.Path);
                    if (existed)
                    {
                        var safetyPath = Path.Combine(safety, item.Id);
                        if (File.Exists(safetyPath) || Directory.Exists(safetyPath))
                            CopyPath(safetyPath, item.Path);
                    }
                }
                catch { /* 回滚失败时保留安全目录供人工处理 */ }
            }
            return new BackupRestoreResult(false, "恢复失败：" + ex.Message +
                (Directory.Exists(safety) ? "；安全备份位于 " + safety : string.Empty));
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { /* ignore */ }
        }
    }

    /// <summary>
    /// 旧备份恢复的 config.json 归一化（P1）：置空 5 个旧目录覆盖字段（workspaceDir/skillsDir/spillDir/
    /// workLog.dir/jobsRoot），跟随当前数据目录默认布局，避免恢复后把数据重新引到数据目录外部。
    /// </summary>
    private static string? NormalizeRestoredConfigOverrides(string dataDir)
    {
        try
        {
            var configPath = Path.Combine(dataDir, "config.json");
            if (!File.Exists(configPath))
                return null;
            var cleared = ConfigPathRewriter.ClearOverrideFields(configPath);
            if (cleared.Count == 0)
                return null;
            return "；已置空旧配置的目录覆盖字段（" + string.Join("、", cleared.Keys) +
                   "），分别跟随当前数据目录的 workspace / skills / spills / jobs 默认位置。";
        }
        catch (Exception ex)
        {
            return "；归一化恢复的旧配置目录字段失败：" + ex.Message;
        }
    }

    public async Task<BackupVerifyResult> VerifyAsync(string path, string? password,
        CancellationToken ct = default)
    {
        try
        {
            using var archive = await OpenAsync(path, password, ct);
            using var zip = ZipFile.OpenRead(archive.ZipPath);
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                await using var stream = entry.Open();
                var buffer = new byte[81920];
                while (await stream.ReadAsync(buffer, ct) > 0)
                {
                }
            }
            var hash = await Task.Run(() => ComputeSha256(path), ct);
            return new BackupVerifyResult(true, "完整性校验通过。", hash, archive.EntryCount);
        }
        catch (Exception ex)
        {
            return new BackupVerifyResult(false, ex.Message);
        }
    }

    /// <summary>备份目标 SQLite 库及伴随文件（-wal/-shm/-journal/.key）到安全目录，供失败回滚。</summary>
    private static void CopySqliteBundle(string dbPath, string safetyDir)
    {
        var fileName = Path.GetFileName(dbPath);
        CopyIfExists(dbPath, Path.Combine(safetyDir, fileName), safetyDir);
        foreach (var suffix in SqliteTransientSuffixes)
            CopyIfExists(dbPath + suffix, Path.Combine(safetyDir, fileName + suffix), safetyDir);
        CopyIfExists(dbPath + ".key", Path.Combine(safetyDir, fileName + ".key"), safetyDir);
    }

    private static void CopyIfExists(string source, string destination, string directory)
    {
        if (!File.Exists(source))
            return;
        Directory.CreateDirectory(directory);
        File.Copy(source, destination, overwrite: true);
    }

    /// <summary>
    /// 用暂存区里的备份文件替换活动 SQLite 库：
    /// 先清空进程内连接池并删除目标残留的 -wal/-shm/-journal（否则旧 WAL 帧会在下次打开时重放到刚恢复的库上，
    /// 导致恢复不生效或新旧页混合、审计哈希链校验失败），再复制库文件；备份包含签名密钥（.key）时一并恢复，
    /// 旧备份不含密钥时保留现有密钥文件不动。
    /// </summary>
    private static void ReplaceSqliteItem(string stagingRoot, BackupItemInfo item)
    {
        SqliteConnection.ClearAllPools();
        var stagedDir = Path.Combine(stagingRoot, item.Id);
        var fileName = Path.GetFileName(item.Path);
        var stagedDb = Path.Combine(stagedDir, fileName);
        if (!File.Exists(stagedDb))
            return;

        foreach (var suffix in SqliteTransientSuffixes)
            DeleteFileIfExists(item.Path + suffix);

        var parent = Path.GetDirectoryName(item.Path);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        File.Copy(stagedDb, item.Path, overwrite: true);

        var stagedKey = Path.Combine(stagedDir, fileName + ".key");
        if (File.Exists(stagedKey))
            File.Copy(stagedKey, item.Path + ".key", overwrite: true);
    }

    /// <summary>回滚 SQLite 库：删除已恢复的库与残留日志文件，再按安全副本还原库与 .key（原本不存在则删除）。</summary>
    private static void RestoreSqliteBundleFromSafety(string safetyDir, string dbPath)
    {
        SqliteConnection.ClearAllPools();
        var fileName = Path.GetFileName(dbPath);
        DeleteFileIfExists(dbPath);
        foreach (var suffix in SqliteTransientSuffixes)
            DeleteFileIfExists(dbPath + suffix);
        DeleteFileIfExists(dbPath + ".key");

        if (!Directory.Exists(safetyDir))
            return;
        CopyIfExists(Path.Combine(safetyDir, fileName), dbPath, Path.GetDirectoryName(dbPath)!);
        foreach (var suffix in SqliteTransientSuffixes)
            CopyIfExists(Path.Combine(safetyDir, fileName + suffix), dbPath + suffix, Path.GetDirectoryName(dbPath)!);
        CopyIfExists(Path.Combine(safetyDir, fileName + ".key"), dbPath + ".key", Path.GetDirectoryName(dbPath)!);
    }

    private static void DeleteFileIfExists(string path)
    {
        if (File.Exists(path))
            File.Delete(path);
    }

    private static void ReplacePath(string source, string destination, bool directory)
    {
        var parent = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        if (!directory)
        {
            File.Copy(source, destination, overwrite: true);
            return;
        }

        DeletePath(destination);
        try { Directory.Move(source, destination); }
        catch
        {
            CopyPath(source, destination);
        }
    }

    private static void CopyPath(string source, string destination)
    {
        if (File.Exists(source))
        {
            var parent = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);
            File.Copy(source, destination, overwrite: true);
            return;
        }
        if (!Directory.Exists(source))
            return;
        Directory.CreateDirectory(destination);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true
        };
        foreach (var file in Directory.EnumerateFiles(source, "*", options))
        {
            var relative = Path.GetRelativePath(source, file);
            var target = Path.Combine(destination, relative);
            var parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static void DeletePath(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
            else if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch
        {
            // 文件可能被占用；由调用方决定是否回滚
            throw;
        }
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    }

    private static bool IsInside(string path, string root)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
    }
}
