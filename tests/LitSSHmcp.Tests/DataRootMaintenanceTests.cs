using System.IO;
using LitSSHmcp.Core.Services.Storage;
using Xunit;

namespace LitSSHmcp.Tests;

public class DataRootMaintenanceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "litssh-maintenance-" + Guid.NewGuid().ToString("N"));
    private readonly DataRootStore _store;
    private readonly string _oldDir;
    private readonly string _newDir;
    private readonly DataRootMaintenanceService _service = new();

    public DataRootMaintenanceTests()
    {
        Directory.CreateDirectory(_root);
        _store = new DataRootStore(Path.Combine(_root, "appdata", "LitSSH", "data-root.json"));
        _oldDir = Path.Combine(_root, "old-data");
        _newDir = Path.Combine(_root, "new-data");
        Directory.CreateDirectory(_oldDir);
        Directory.CreateDirectory(_newDir);
        File.WriteAllText(Path.Combine(_oldDir, "config.json"), "{}");
        File.WriteAllText(Path.Combine(_oldDir, "data.txt"), "old");
        File.WriteAllText(Path.Combine(_newDir, "config.json"), "{}");
    }

    private DataRootAnchor CreateMigratedAnchor()
    {
        var anchor = new DataRootAnchor
        {
            DataDir = _newDir,
            Migrations = new List<DataRootMigrationRecord>
            {
                new()
                {
                    Id = "m1",
                    OldDataDir = _oldDir,
                    NewDataDir = _newDir,
                    CompletedAt = DateTimeOffset.Now.ToString("O"),
                    RetainedDirs = new[] { _oldDir }
                }
            }
        };
        _store.Save(anchor);
        return anchor;
    }

    [Fact]
    public void Lists_retained_old_directory_with_switch_back_option()
    {
        var anchor = CreateMigratedAnchor();

        var entries = _service.ListRetained(anchor, _newDir);

        var entry = Assert.Single(entries);
        Assert.Equal(Path.GetFullPath(_oldDir), entry.Path);
        Assert.Equal("旧数据目录", entry.Kind);
        Assert.True(entry.Exists);
        Assert.True(entry.CanSwitchBack);
        Assert.True(entry.SizeBytes > 0);
    }

    [Fact]
    public void Cleaned_directories_are_hidden_from_retained_list()
    {
        var anchor = CreateMigratedAnchor();
        anchor.CleanedDirs.Add(_oldDir);

        Assert.Empty(_service.ListRetained(anchor, _newDir));
    }

    [Fact]
    public void Cleanup_deletes_registered_directory_and_marks_cleaned()
    {
        var anchor = CreateMigratedAnchor();

        var result = _service.Cleanup(_store, anchor, _oldDir, _newDir);

        Assert.True(result.Succeeded, string.Join("; ", result.Errors));
        Assert.False(Directory.Exists(_oldDir));
        Assert.True(result.RemovedFiles >= 2);
        var loaded = _store.TryLoad();
        Assert.Contains(loaded.Anchor!.CleanedDirs,
            dir => DataRootPathPolicy.PathEquals(dir, _oldDir));
        Assert.Empty(_service.ListRetained(loaded.Anchor, _newDir));
    }

    [Fact]
    public void Cleanup_refuses_current_unregistered_and_anchor_enclosing_paths()
    {
        var anchor = CreateMigratedAnchor();

        var current = _service.Cleanup(_store, anchor, _newDir, _newDir);
        Assert.False(current.Succeeded);
        Assert.Contains("当前", current.Errors[0]);
        Assert.True(Directory.Exists(_newDir));

        var unregistered = Path.Combine(_root, "other");
        Directory.CreateDirectory(unregistered);
        var unregResult = _service.Cleanup(_store, anchor, unregistered, _newDir);
        Assert.False(unregResult.Succeeded);
        Assert.Contains("未登记", unregResult.Errors[0]);
        Assert.True(Directory.Exists(unregistered));

        var enclosing = new DataRootAnchor
        {
            DataDir = _newDir,
            Migrations = new List<DataRootMigrationRecord>
            {
                new() { Id = "m2", OldDataDir = _root, NewDataDir = _newDir, RetainedDirs = new[] { _root } }
            }
        };
        var enclosingResult = _service.Cleanup(_store, enclosing, _root, _newDir);
        Assert.False(enclosingResult.Succeeded);
        Assert.Contains("锚点", enclosingResult.Errors[0]);
        Assert.True(Directory.Exists(_oldDir));
    }

    [Fact]
    public void Cleanup_of_default_anchor_directory_preserves_anchor_and_lock_files()
    {
        var anchorDir = _store.AnchorDir;
        Directory.CreateDirectory(anchorDir);
        File.WriteAllText(Path.Combine(anchorDir, "config.json"), "{}");
        File.WriteAllText(Path.Combine(anchorDir, "business.txt"), "remove me");
        File.WriteAllText(_store.MigrationLockPath, "");
        var anchor = new DataRootAnchor
        {
            Migrations = new List<DataRootMigrationRecord>
            {
                new() { Id = "m3", OldDataDir = anchorDir, NewDataDir = _newDir, RetainedDirs = new[] { anchorDir } }
            }
        };
        _store.Save(anchor);

        var result = _service.Cleanup(_store, anchor, anchorDir, _newDir);

        Assert.True(result.Succeeded, string.Join("; ", result.Errors));
        Assert.True(File.Exists(_store.AnchorPath));
        Assert.True(File.Exists(_store.MigrationLockPath));
        Assert.False(File.Exists(Path.Combine(anchorDir, "config.json")));
        Assert.False(File.Exists(Path.Combine(anchorDir, "business.txt")));
        Assert.Null(_store.TryLoad().Error);
        Assert.Contains(_store.TryLoad().Anchor!.CleanedDirs,
            dir => DataRootPathPolicy.PathEquals(dir, anchorDir));
        Assert.True(Directory.Exists(anchorDir));
        var remaining = Directory.GetFileSystemEntries(anchorDir)
            .Select(Path.GetFileName)
            .ToArray();
        Assert.NotEmpty(remaining);
        Assert.All(remaining, name => Assert.True(DataRootStore.IsInternalAnchorFileName(name!), name));
    }

    [Fact]
    public void Cleanup_confirm_message_distinguishes_anchor_directory()
    {
        var anchorDir = _store.AnchorDir;

        Assert.True(DataRootMaintenanceService.IsAnchorDirectory(anchorDir, _store));
        Assert.False(DataRootMaintenanceService.IsAnchorDirectory(_oldDir, _store));

        var anchorMessage = DataRootMaintenanceService.BuildCleanupConfirmMessage(anchorDir, _store);
        Assert.Contains("锚点文件", anchorMessage);
        Assert.Contains(anchorDir, anchorMessage);
        Assert.Contains(DataRootStore.FileName, anchorMessage);

        var otherMessage = DataRootMaintenanceService.BuildCleanupConfirmMessage(_oldDir, _store);
        Assert.Contains("旧目录及其全部内容", otherMessage);
        Assert.Contains(_oldDir, otherMessage);
        Assert.DoesNotContain("锚点文件", otherMessage);
    }

    [Fact]
    public void Revert_switches_data_dir_back_and_validates_inputs()
    {
        var anchor = CreateMigratedAnchor();

        var result = _service.RevertTo(_store, anchor, _oldDir, _newDir);

        Assert.True(result.Succeeded, result.ErrorMessage);
        var loaded = _store.TryLoad();
        Assert.Equal(Path.GetFullPath(_oldDir), loaded.Anchor?.DataDir);
        Assert.Null(loaded.Anchor?.Raw);
        Assert.Null(loaded.Anchor?.Pending);
        Assert.Single(loaded.Anchor!.Migrations);

        var same = _service.RevertTo(_store, loaded.Anchor, _oldDir, _oldDir);
        Assert.False(same.Succeeded);
        Assert.Contains("当前", same.ErrorMessage);

        var unregistered = Path.Combine(_root, "external");
        Directory.CreateDirectory(unregistered);
        File.WriteAllText(Path.Combine(unregistered, "config.json"), "{}");
        var unreg = _service.RevertTo(_store, loaded.Anchor, unregistered, _oldDir);
        Assert.False(unreg.Succeeded);
        Assert.Contains("未登记", unreg.ErrorMessage);

        var missing = _service.RevertTo(_store, loaded.Anchor, Path.Combine(_root, "missing"), _oldDir);
        Assert.False(missing.Succeeded);
        Assert.Contains("不存在", missing.ErrorMessage);
    }

    [Fact]
    public void CancelPending_clears_pending_and_keeps_data_dir()
    {
        var anchor = new DataRootAnchor
        {
            DataDir = _oldDir,
            Pending = new PendingDataRootMigration { Target = _newDir, MigrationId = "m9" }
        };
        _store.Save(anchor);

        var result = _service.CancelPending(_store, anchor);

        Assert.True(result.Succeeded, result.ErrorMessage);
        var loaded = _store.TryLoad().Anchor;
        Assert.Equal(Path.GetFullPath(_oldDir), loaded?.DataDir);
        Assert.Null(loaded?.Pending);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }
}

public class ConfigServiceDataRootGuardTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "litssh-cfgguard-" + Guid.NewGuid().ToString("N"));

    public ConfigServiceDataRootGuardTests() => Directory.CreateDirectory(_root);

    [Theory]
    [InlineData(DataRootStartupStatus.Error)]
    [InlineData(DataRootStartupStatus.PendingMigration)]
    public async Task Invalid_data_root_blocks_config_creation_and_save(DataRootStartupStatus status)
    {
        var path = Path.Combine(_root, "config.json");
        var resolution = new DataRootResolution
        {
            DataDir = _root,
            DefaultDir = _root,
            AnchorPath = Path.Combine(_root, DataRootStore.FileName),
            Status = status,
            ErrorMessage = "锚点不可用",
            Pending = status == DataRootStartupStatus.PendingMigration
                ? new PendingDataRootMigration { Target = Path.Combine(_root, "new-data") }
                : null
        };
        var service = new ConfigService(path, new LitSSHmcp.Core.Services.Security.DpapiSecretProtector(),
            () => resolution);

        await Assert.ThrowsAsync<DataDirectoryException>(() => service.LoadConfigAsync());
        Assert.False(File.Exists(path));

        await Assert.ThrowsAsync<DataDirectoryException>(() => service.SaveConfigAsync(new LitSSHmcp.Core.Models.AppConfig()));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Ready_data_root_creates_default_config()
    {
        var path = Path.Combine(_root, "config.json");
        var resolution = new DataRootResolution
        {
            DataDir = _root,
            DefaultDir = _root,
            AnchorPath = Path.Combine(_root, DataRootStore.FileName),
            Status = DataRootStartupStatus.Ok
        };
        var service = new ConfigService(path, new LitSSHmcp.Core.Services.Security.DpapiSecretProtector(),
            () => resolution);

        var config = await service.LoadConfigAsync();

        Assert.Equal(Core.Models.AppConfig.CurrentSchemaVersion, config.SchemaVersion);
        Assert.True(File.Exists(path));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }
}
