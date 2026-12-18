using System.IO;
using LitSSHmcp.App.ViewModels;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Storage;
using Xunit;

namespace LitSSHmcp.App.Tests;

public class DataDirectorySettingsViewModelTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "litssh-datadir-vm-" + Guid.NewGuid().ToString("N"));
    private readonly string _appBase;
    private readonly string _currentDir;
    private readonly DataRootStore _store;

    public DataDirectorySettingsViewModelTests()
    {
        Directory.CreateDirectory(_root);
        _appBase = Path.Combine(_root, "app");
        _currentDir = Path.Combine(_root, "current-data");
        Directory.CreateDirectory(_appBase);
        Directory.CreateDirectory(_currentDir);
        File.WriteAllText(Path.Combine(_currentDir, "config.json"), "{}");
        File.WriteAllText(Path.Combine(_currentDir, "data.txt"), "abc");
        _store = new DataRootStore(Path.Combine(_root, "appdata", "LitSSH", "data-root.json"));
    }

    private DataDirectorySettingsViewModel CreateVm(string? dataDir = null, AppConfig? config = null) =>
        new(new FakeConfigService(config ?? new AppConfig()), dataDir ?? _currentDir, _store, _appBase);

    [Fact]
    public async Task Saves_relative_pending_target_and_cancels_it()
    {
        var vm = CreateVm();
        await vm.RefreshAsync();
        vm.BeginEdit();
        Assert.True(vm.IsEditing);
        vm.EditPath = @"..\new-data";

        var validation = await vm.ValidateAsync();

        Assert.True(validation.IsValid, string.Join("; ", validation.Errors));
        Assert.True(validation.IsRelative);
        Assert.Equal(Path.GetFullPath(Path.Combine(_root, "new-data")), validation.ResolvedTarget);
        Assert.Contains(validation.Warnings, w => w.Contains("相对路径"));
        Assert.True(await vm.SavePendingAsync(validation));

        var loaded = _store.TryLoad().Anchor;
        Assert.NotNull(loaded?.Pending);
        Assert.Equal(Path.GetFullPath(Path.Combine(_root, "new-data")), loaded!.Pending!.Target);
        Assert.Equal(@"..\new-data", loaded.Pending.Raw);
        Assert.Equal(_appBase, loaded.Pending.AppBase);
        Assert.True(vm.HasPending);
        Assert.Contains("重启", vm.PendingText);
        Assert.False(vm.IsEditing);

        Assert.True(await vm.CancelPendingAsync());
        Assert.Null(_store.TryLoad().Anchor?.Pending);
        Assert.False(vm.HasPending);
    }

    [Fact]
    public async Task Validation_rejects_same_child_parent_non_empty_and_bad_input()
    {
        var vm = CreateVm();
        await vm.RefreshAsync();

        vm.EditPath = _currentDir;
        var same = await vm.ValidateAsync();
        Assert.False(same.IsValid);
        Assert.Contains(same.Errors, e => e.Contains("相同"));

        vm.EditPath = Path.Combine(_currentDir, "child");
        var child = await vm.ValidateAsync();
        Assert.False(child.IsValid);
        Assert.Contains(child.Errors, e => e.Contains("之内"));

        vm.EditPath = _root;
        var parent = await vm.ValidateAsync();
        Assert.False(parent.IsValid);
        Assert.Contains(parent.Errors, e => e.Contains("父目录"));

        var nonEmpty = Path.Combine(_root, "non-empty");
        Directory.CreateDirectory(nonEmpty);
        File.WriteAllText(Path.Combine(nonEmpty, "x.txt"), "x");
        vm.EditPath = nonEmpty;
        var occupied = await vm.ValidateAsync();
        Assert.False(occupied.IsValid);
        Assert.Contains(occupied.Errors, e => e.Contains("非空"));

        vm.EditPath = " bad ";
        var bad = await vm.ValidateAsync();
        Assert.False(bad.IsValid);
        Assert.Contains(bad.Errors, e => e.Contains("空格") || e.Contains("无效"));
    }

    [Fact]
    public async Task Lists_retained_old_directory_and_cleans_it()
    {
        var oldDir = Path.Combine(_root, "old-data");
        Directory.CreateDirectory(oldDir);
        File.WriteAllText(Path.Combine(oldDir, "config.json"), "{}");
        File.WriteAllText(Path.Combine(oldDir, "old.txt"), "old");
        _store.Save(new DataRootAnchor
        {
            DataDir = _currentDir,
            Migrations = new List<DataRootMigrationRecord>
            {
                new()
                {
                    Id = "m1",
                    OldDataDir = oldDir,
                    NewDataDir = _currentDir,
                    RetainedDirs = new[] { oldDir }
                }
            }
        });
        var vm = CreateVm();
        await vm.RefreshAsync();

        var item = Assert.Single(vm.RetainedDirectories);
        Assert.Equal(oldDir, item.Path);
        Assert.True(item.CanSwitchBack);
        Assert.True(vm.HasRetainedDirectories);
        Assert.DoesNotContain(vm.RetainedDirectories, entry => entry.Path == _currentDir);

        Assert.True(await vm.CleanupRetainedAsync(oldDir));
        Assert.False(Directory.Exists(oldDir));
        Assert.Empty(vm.RetainedDirectories);
        Assert.Contains("已清理", vm.StatusMessage);
    }

    [Fact]
    public async Task Switch_back_updates_anchor_to_old_directory()
    {
        var oldDir = Path.Combine(_root, "old-data");
        Directory.CreateDirectory(oldDir);
        File.WriteAllText(Path.Combine(oldDir, "config.json"), "{}");
        _store.Save(new DataRootAnchor
        {
            DataDir = _currentDir,
            Migrations = new List<DataRootMigrationRecord>
            {
                new()
                {
                    Id = "m1",
                    OldDataDir = oldDir,
                    NewDataDir = _currentDir,
                    RetainedDirs = new[] { oldDir }
                }
            }
        });
        var vm = CreateVm();
        await vm.RefreshAsync();

        Assert.True(await vm.SwitchBackAsync(oldDir));
        Assert.Equal(Path.GetFullPath(oldDir), _store.TryLoad().Anchor?.DataDir);
        Assert.Contains("重启", vm.StatusMessage);
    }

    [Fact]
    public async Task Saves_relink_mode_for_non_empty_target_with_config()
    {
        var target = Path.Combine(_root, "copied-data");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "config.json"), "{}");
        File.WriteAllText(Path.Combine(target, "keep.txt"), "keep");
        var vm = CreateVm();
        await vm.RefreshAsync();
        vm.BeginEdit();
        vm.EditPath = target;

        var validation = await vm.ValidateAsync(allowNonEmptyTarget: true);
        Assert.True(validation.IsValid, string.Join("; ", validation.Errors));
        Assert.True(validation.TargetHasExistingContent);
        Assert.True(validation.TargetHasConfigFile);
        Assert.Contains("覆盖迁移", vm.ValidationMessage);
        Assert.Contains("仅切换指针", vm.ValidationMessage);
        Assert.True(vm.CanSave);

        Assert.True(await vm.SavePendingAsync(validation, DataRootMigrationMode.Relink));
        var pending = _store.TryLoad().Anchor?.Pending;
        Assert.NotNull(pending);
        Assert.Equal(DataRootMigrationMode.Relink, pending!.Mode);
        Assert.Contains("仅切换指针", vm.PendingText);

        // 默认复制模式对非空目标仍阻断
        var copyVm = CreateVm();
        await copyVm.RefreshAsync();
        copyVm.BeginEdit();
        copyVm.EditPath = target;
        var rejected = await copyVm.ValidateAsync();
        Assert.False(rejected.IsValid);
        Assert.Contains(rejected.Errors, e => e.Contains("非空"));
    }

    [Fact]
    public async Task Env_override_blocks_editing_and_validation()
    {
        var previous = Environment.GetEnvironmentVariable(DataRootResolver.EnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(DataRootResolver.EnvironmentVariable, _currentDir);
            var vm = CreateVm();
            await vm.RefreshAsync();
            Assert.True(vm.IsEnvOverride);
            vm.BeginEdit();
            Assert.False(vm.IsEditing);
            var validation = await vm.ValidateAsync();
            Assert.False(validation.IsValid);
            Assert.Contains(validation.Errors, e => e.Contains("LITSSH_DATA_DIR"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(DataRootResolver.EnvironmentVariable, previous);
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }

    private sealed class FakeConfigService(AppConfig config) : IConfigService
    {
        public Task<AppConfig> LoadConfigAsync() => Task.FromResult(config);
        public Task SaveConfigAsync(AppConfig value) => Task.CompletedTask;
        public string GetConfigPath() => "config.json";
    }
}

public class StorageSettingsXamlTests
{
    [Fact]
    public void Storage_settings_view_parses_xaml()
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                var view = new LitSSHmcp.App.Views.StorageSettingsView();
                _ = view;
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(captured);
    }
}
