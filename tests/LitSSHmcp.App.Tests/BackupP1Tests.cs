using System.IO;
using LitSSHmcp.App.Services.Backup;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Security;
using Xunit;

namespace LitSSHmcp.App.Tests;

public class BackupP1Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "litssh-backup-p1-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Backup_target_policy_rejects_inside_same_and_containing_data_directory()
    {
        var dataDir = Path.Combine(_root, "data");
        Assert.True(BackupTargetPolicy.TryValidate(dataDir, Path.Combine(_root, "backups"), out _));
        Assert.True(BackupTargetPolicy.TryValidate(dataDir, Path.Combine(_root, "data-backups"), out _));

        Assert.False(BackupTargetPolicy.TryValidate(dataDir, Path.Combine(dataDir, "backups"), out var inside));
        Assert.Contains("不能位于数据目录内部", inside);

        Assert.False(BackupTargetPolicy.TryValidate(dataDir, dataDir, out var same));
        Assert.Contains("不能与数据目录相同", same);

        Assert.False(BackupTargetPolicy.TryValidate(dataDir, _root, out var containing));
        Assert.Contains("不能包含当前数据目录", containing);
    }

    [Fact]
    public async Task Backup_service_refuses_target_inside_data_directory()
    {
        var dataDir = Path.Combine(_root, "data");
        Directory.CreateDirectory(dataDir);
        File.WriteAllText(Path.Combine(dataDir, "config.json"), "{}");
        var plan = new BackupPlanConfig
        {
            Name = "bad-data",
            TargetDirectory = Path.Combine(dataDir, "backups"),
            Items = new[] { "config" }
        };
        var service = new BackupService(new NoopUploader(), new DpapiSecretProtector(), dataDir);

        var result = await service.RunAsync(plan, new AppConfig());

        Assert.False(result.Success);
        Assert.Contains("不能位于数据目录内部", result.Message);
        Assert.False(Directory.Exists(Path.Combine(dataDir, "backups")));
    }

    [Fact]
    public async Task Restoring_config_from_old_backup_normalizes_override_fields()
    {
        var dataDir = Path.Combine(_root, "data");
        var target = Path.Combine(_root, "backups");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(target);
        var configPath = Path.Combine(dataDir, "config.json");
        File.WriteAllText(configPath, """
        {
          "schemaVersion": 9,
          "agent": {
            "workspaceDir": "D:\\old\\workspace",
            "skillsDir": "D:\\old\\skills",
            "spillDir": "D:\\old\\spills",
            "workLog": { "dir": "D:\\old\\worklogs" }
          },
          "web": { "jobsRoot": "D:\\old\\jobs" }
        }
        """);
        var plan = new BackupPlanConfig
        {
            Name = "old-config",
            TargetDirectory = target,
            Items = new[] { "config" }
        };
        var service = new BackupService(new NoopUploader(), new DpapiSecretProtector(), dataDir);
        var backup = await service.RunAsync(plan, new AppConfig());
        Assert.True(backup.Success, backup.Message);

        File.WriteAllText(configPath, """{ "schemaVersion": 9 }""");
        var restore = new BackupRestoreService();
        using var archive = await restore.OpenAsync(backup.LocalPath!, null);

        var result = await restore.RestoreToDataDirectoryAsync(archive, new AppConfig(), dataDir,
            new[] { "config" });

        Assert.True(result.Success, result.Message);
        Assert.Contains("置空旧配置的目录覆盖字段", result.Message);
        var restored = File.ReadAllText(configPath);
        foreach (var field in new[] { "workspaceDir", "skillsDir", "spillDir" })
        {
            Assert.Contains($"\"{field}\": \"\"", restored);
        }
        Assert.Contains("\"workLog\": {", restored);
        Assert.Contains("\"jobsRoot\": \"\"", restored);
        Assert.DoesNotContain("D:\\\\old", restored);
        Assert.Contains("\"schemaVersion\": 9", restored);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }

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
            string objectKey, string localPath, CancellationToken ct = default) => Task.CompletedTask;
    }
}
