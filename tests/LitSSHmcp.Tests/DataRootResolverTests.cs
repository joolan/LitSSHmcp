using System.IO;
using LitSSHmcp.Core.Services.Storage;
using Xunit;

namespace LitSSHmcp.Tests;

public class DataRootResolverTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "litssh-root-" + Guid.NewGuid().ToString("N"));
    private readonly DataRootStore _store;

    public DataRootResolverTests()
    {
        Directory.CreateDirectory(_root);
        _store = new DataRootStore(Path.Combine(_root, "appdata", "LitSSH", "data-root.json"));
    }

    private string MakeDataDir(string name, bool withConfig = true)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        if (withConfig)
            File.WriteAllText(Path.Combine(dir, "config.json"), "{}");
        return dir;
    }

    [Fact]
    public void Env_override_wins_over_anchor_and_default()
    {
        var anchorDir = MakeDataDir("anchor-data");
        _store.Save(new DataRootAnchor { DataDir = anchorDir });
        var envDir = MakeDataDir("env-data", withConfig: false);

        var result = DataRootResolver.Resolve(envDir, _store);

        Assert.Equal(DataRootStartupStatus.Ok, result.Status);
        Assert.Equal(DataRootSource.Environment, result.Source);
        Assert.Equal(Path.GetFullPath(envDir), result.DataDir);
    }

    [Fact]
    public void Missing_anchor_resolves_default_directory()
    {
        var result = DataRootResolver.Resolve(null, _store);

        Assert.Equal(DataRootStartupStatus.Ok, result.Status);
        Assert.Equal(DataRootSource.Default, result.Source);
        Assert.Equal(_store.AnchorDir, result.DataDir);
        Assert.False(result.AnchorExists);
    }

    [Fact]
    public void Anchor_points_to_valid_directory()
    {
        var dataDir = MakeDataDir("moved-data");
        _store.Save(new DataRootAnchor { DataDir = dataDir, Raw = @"..\moved-data", AppBase = _root });

        var result = DataRootResolver.Resolve(null, _store);

        Assert.Equal(DataRootStartupStatus.Ok, result.Status);
        Assert.Equal(DataRootSource.Anchor, result.Source);
        Assert.Equal(Path.GetFullPath(dataDir), result.DataDir);
        Assert.Equal(@"..\moved-data", result.Anchor?.Raw);
    }

    [Fact]
    public void Corrupt_anchor_reports_error_and_does_not_fall_back_silently()
    {
        Directory.CreateDirectory(_store.AnchorDir);
        File.WriteAllText(_store.AnchorPath, "{ not valid json");

        var result = DataRootResolver.Resolve(null, _store);

        Assert.Equal(DataRootStartupStatus.Error, result.Status);
        Assert.Contains("损坏", result.ErrorMessage);
        Assert.Equal(_store.AnchorDir, result.DataDir);
    }

    [Fact]
    public void Anchor_missing_config_reports_error()
    {
        var dataDir = MakeDataDir("no-config", withConfig: false);
        _store.Save(new DataRootAnchor { DataDir = dataDir });

        var result = DataRootResolver.Resolve(null, _store);

        Assert.Equal(DataRootStartupStatus.Error, result.Status);
        Assert.Contains("config.json", result.ErrorMessage);
        Assert.Contains(Path.GetFullPath(dataDir), result.ErrorMessage);
    }

    [Fact]
    public void Anchor_missing_directory_reports_error()
    {
        var missing = Path.Combine(_root, "does-not-exist");
        _store.Save(new DataRootAnchor { DataDir = missing });

        var result = DataRootResolver.Resolve(null, _store);

        Assert.Equal(DataRootStartupStatus.Error, result.Status);
        Assert.Contains("不存在", result.ErrorMessage);
    }

    [Fact]
    public void Relative_data_dir_in_anchor_is_rejected()
    {
        Directory.CreateDirectory(_store.AnchorDir);
        File.WriteAllText(_store.AnchorPath,
            "{\"version\":1,\"dataDir\":\"relative\\\\data\"}");

        var result = DataRootResolver.Resolve(null, _store);

        Assert.Equal(DataRootStartupStatus.Error, result.Status);
        Assert.Contains("绝对路径", result.ErrorMessage);
    }

    [Fact]
    public void Pending_migration_returns_pending_status_with_old_directory()
    {
        var oldDir = MakeDataDir("old-data");
        var target = Path.Combine(_root, "new-data");
        _store.Save(new DataRootAnchor
        {
            DataDir = oldDir,
            Pending = new PendingDataRootMigration
            {
                Target = target,
                RequestedAt = DateTimeOffset.Now.ToString("O"),
                MigrationId = "m1"
            }
        });

        var result = DataRootResolver.Resolve(null, _store);

        Assert.Equal(DataRootStartupStatus.PendingMigration, result.Status);
        Assert.Equal(Path.GetFullPath(oldDir), result.DataDir);
        Assert.Equal(Path.GetFullPath(target), result.Pending?.Target);
    }

    [Fact]
    public void Anchor_pointing_to_default_directory_without_config_is_allowed()
    {
        _store.Save(new DataRootAnchor { DataDir = _store.AnchorDir });

        var result = DataRootResolver.Resolve(null, _store);

        Assert.Equal(DataRootStartupStatus.Ok, result.Status);
        Assert.Equal(DataRootSource.Anchor, result.Source);
    }

    [Fact]
    public void Startup_guard_builds_actionable_messages()
    {
        var pending = new DataRootResolution
        {
            DataDir = _root,
            DefaultDir = _store.AnchorDir,
            AnchorPath = _store.AnchorPath,
            Status = DataRootStartupStatus.PendingMigration,
            Pending = new PendingDataRootMigration { Target = Path.Combine(_root, "target") }
        };
        var pendingMessage = DataRootStartupGuard.BuildBlockingMessage(pending);
        Assert.Contains("LitSSHmcp 桌面端", pendingMessage);
        Assert.Contains("target", pendingMessage);
        Assert.Throws<DataDirectoryException>(() => DataRootStartupGuard.EnsureReady(pending));

        var error = pending with
        {
            Status = DataRootStartupStatus.Error,
            Pending = null,
            ErrorMessage = "锚点损坏"
        };
        var errorMessage = DataRootStartupGuard.BuildBlockingMessage(error);
        Assert.Contains("锚点损坏", errorMessage);
        Assert.Contains("LITSSH_DATA_DIR", errorMessage);

        Assert.Null(DataRootStartupGuard.TryGetHeadlessBlockExitCode(
            pending with { Status = DataRootStartupStatus.Ok, Pending = null }, "--run-backup", out _));

        var pendingExit = DataRootStartupGuard.TryGetHeadlessBlockExitCode(pending, "--run-backup", out var pendingLog);
        Assert.Equal(0, pendingExit);
        Assert.Contains("--run-backup", pendingLog);
        Assert.Contains("待完成", pendingLog);

        var errorExit = DataRootStartupGuard.TryGetHeadlessBlockExitCode(error, "--run-ai-task", out var errorLog);
        Assert.Equal(1, errorExit);
        Assert.Contains("--run-ai-task", errorLog);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }
}

public class DataRootStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "litssh-anchor-" + Guid.NewGuid().ToString("N"));
    private readonly DataRootStore _store;

    public DataRootStoreTests()
    {
        Directory.CreateDirectory(_root);
        _store = new DataRootStore(Path.Combine(_root, "LitSSH", "data-root.json"));
    }

    [Fact]
    public void Save_and_load_roundtrip_with_backup()
    {
        var first = Path.Combine(_root, "data1");
        var second = Path.Combine(_root, "data2");
        _store.Save(new DataRootAnchor { DataDir = first, Raw = "data1", AppBase = _root });

        var loaded = _store.TryLoad();
        Assert.True(loaded.Exists);
        Assert.Null(loaded.Error);
        Assert.Equal(first, loaded.Anchor?.DataDir);
        Assert.Equal("data1", loaded.Anchor?.Raw);

        _store.Save(new DataRootAnchor { DataDir = second });
        Assert.True(File.Exists(_store.BackupPath));
        Assert.Empty(Directory.GetFiles(_store.AnchorDir, "*.tmp"));

        var loadedAgain = _store.TryLoad();
        Assert.Equal(second, loadedAgain.Anchor?.DataDir);
    }

    [Fact]
    public void Restore_backup_recovers_previous_anchor()
    {
        var first = Path.Combine(_root, "data1");
        var second = Path.Combine(_root, "data2");
        _store.Save(new DataRootAnchor { DataDir = first });
        _store.Save(new DataRootAnchor { DataDir = second });
        File.WriteAllText(_store.AnchorPath, "{broken");

        var error = _store.TryRestoreBackup();

        Assert.Null(error);
        var loaded = _store.TryLoad();
        Assert.Null(loaded.Error);
        Assert.Equal(first, loaded.Anchor?.DataDir);
    }

    [Fact]
    public void Corrupt_anchor_reset_moves_bad_file_aside()
    {
        Directory.CreateDirectory(_store.AnchorDir);
        File.WriteAllText(_store.AnchorPath, "{broken");

        _store.BackupAndResetToDefault();

        var loaded = _store.TryLoad();
        Assert.Null(loaded.Error);
        Assert.Null(loaded.Anchor?.DataDir);
        Assert.NotEmpty(Directory.GetFiles(_store.AnchorDir, "data-root.json.corrupt-*"));
    }

    [Fact]
    public void Internal_anchor_files_are_recognized()
    {
        Assert.True(DataRootStore.IsInternalAnchorFileName("data-root.json"));
        Assert.True(DataRootStore.IsInternalAnchorFileName("data-root.json.bak"));
        Assert.True(DataRootStore.IsInternalAnchorFileName("data-root.json.abc.tmp"));
        Assert.True(DataRootStore.IsInternalAnchorFileName("data-root.migrating.lock"));
        Assert.False(DataRootStore.IsInternalAnchorFileName("config.json"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }
}
