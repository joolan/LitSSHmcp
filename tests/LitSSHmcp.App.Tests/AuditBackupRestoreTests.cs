using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using LitSSHmcp.App.Services.Backup;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Security;
using LitSSHmcp.Core.Services.Storage;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>
/// 审计库备份/恢复：备份必须包含签名密钥 audit.db.key；恢复必须清理目标残留 WAL/SHM 与连接池，
/// 否则旧 WAL 帧重放会导致“恢复不生效 / 哈希链校验失败”。
/// </summary>
public class AuditBackupRestoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "litssh-audit-backup-" + Guid.NewGuid().ToString("N"));
    private readonly string _dataDir;
    private readonly string _backupDir;
    private readonly string _auditPath;

    public AuditBackupRestoreTests()
    {
        _dataDir = Path.Combine(_root, "data");
        _backupDir = Path.Combine(_root, "backups");
        _auditPath = Path.Combine(_dataDir, "audit.db");
        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_backupDir);
    }

    private static CommandAuditLog Command(string text) => new()
    {
        ServerId = "s1",
        ServerName = "server-1",
        Command = text,
        Status = CommandStatus.Executed,
        Timestamp = DateTime.UtcNow
    };

    private async Task<string> BackupAuditAsync()
    {
        var plan = new BackupPlanConfig
        {
            Name = "audit",
            TargetDirectory = _backupDir,
            Items = new[] { "audit-db" }
        };
        var service = new BackupService(new NoopUploader(), new DpapiSecretProtector(), _dataDir);
        var run = await service.RunAsync(plan, new AppConfig());
        Assert.True(run.Success, run.Message);
        return run.LocalPath!;
    }

    [Fact]
    public async Task Audit_backup_includes_signing_key_and_restore_recovers_verified_chain()
    {
        var writer = new AuditLogService(null, _auditPath);
        await writer.InitializeAsync();
        await writer.LogCommandAsync(Command("before-1"));
        await writer.LogCommandAsync(Command("before-2"));

        var backupPath = await BackupAuditAsync();

        using (var zip = ZipFile.OpenRead(backupPath))
        {
            Assert.Contains(zip.Entries, e => e.FullName == "items/audit-db/audit.db");
            Assert.Contains(zip.Entries, e => e.FullName == "items/audit-db/audit.db.key");
        }

        // 备份后再写 2 条（可能仍在 WAL 中），并把当前密钥换成另一个，模拟恢复前状态已漂移。
        await writer.LogCommandAsync(Command("after-1"));
        await writer.LogCommandAsync(Command("after-2"));
        var protector = new DpapiSecretProtector();
        File.WriteAllText(_auditPath + ".key",
            protector.Protect(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)))!);
        var rotated = new AuditLogService(null, _auditPath);
        await rotated.LogCommandAsync(Command("after-3"));

        var restore = new BackupRestoreService();
        using var archive = await restore.OpenAsync(backupPath, null);
        var result = await restore.RestoreToDataDirectoryAsync(archive, new AppConfig(), _dataDir,
            new[] { "audit-db" });
        Assert.True(result.Success, result.Message);

        // 恢复后：备份时的密钥被还原、HMAC 链校验通过、内容回到备份时的 2 条，备份后写入不再残留。
        var verifier = new AuditLogService(null, _auditPath);
        var verify = await verifier.VerifyChainAsync();
        Assert.True(verify.Ok, verify.Message);
        Assert.Equal(2, verify.Checked);
        Assert.Equal(0, verify.WeakUnkeyed);
        Assert.False(verify.MissingKey);

        var logs = await verifier.GetLogsAsync(null, 100);
        Assert.Equal(2, logs.Length);
        Assert.DoesNotContain(logs, l => l.Command.StartsWith("after-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restore_from_legacy_backup_without_key_keeps_existing_key_file()
    {
        var writer = new AuditLogService(null, _auditPath);
        await writer.InitializeAsync();
        await writer.LogCommandAsync(Command("legacy-1"));

        var backupPath = await BackupAuditAsync();

        // 模拟不含 audit.db.key 的旧备份：去掉 .key 条目另存一份 zip。
        var legacyZip = Path.Combine(_backupDir, "legacy.zip");
        using (var source = ZipFile.OpenRead(backupPath))
        using (var target = ZipFile.Open(legacyZip, ZipArchiveMode.Create))
        {
            foreach (var entry in source.Entries)
            {
                if (entry.FullName.EndsWith(".key", StringComparison.OrdinalIgnoreCase))
                    continue;
                var copy = target.CreateEntry(entry.FullName);
                using var input = entry.Open();
                using var output = copy.Open();
                input.CopyTo(output);
            }
        }

        var restore = new BackupRestoreService();
        using var archive = await restore.OpenAsync(legacyZip, null);
        var result = await restore.RestoreToDataDirectoryAsync(archive, new AppConfig(), _dataDir,
            new[] { "audit-db" });
        Assert.True(result.Success, result.Message);

        // 旧备份没有密钥文件时保留目标现有 audit.db.key（不能删成空），链仍可校验。
        Assert.True(File.Exists(_auditPath + ".key"));
        var verifier = new AuditLogService(null, _auditPath);
        var verify = await verifier.VerifyChainAsync();
        Assert.True(verify.Ok, verify.Message);
        Assert.Equal(1, verify.Checked);
    }

    public void Dispose()
    {
        SqliteConnectionPoolReset();
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }

    private static void SqliteConnectionPoolReset() => Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

    private sealed class NoopUploader : IBackupUploader
    {
        public Task UploadAsync(BackupOssConfig config, string accessKeySecret, string localPath,
            string objectKey, CancellationToken ct = default) => Task.CompletedTask;

        public Task TestAsync(BackupOssConfig config, string accessKeySecret, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<OssBackupItem>> ListAsync(BackupOssConfig config,
            string accessKeySecret, string prefix, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<OssBackupItem>>(Array.Empty<OssBackupItem>());

        public Task DownloadAsync(BackupOssConfig config, string accessKeySecret,
            string objectKey, string localPath, CancellationToken ct = default)
            => Task.CompletedTask;
    }
}
