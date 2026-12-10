using System;
using System.IO;
using LitSSHmcp.App.ViewModels;
using LitSSHmcp.Core.Models;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>明文配置导出/导入的数据边界：剔除导出机的应用锁、导入时保留本机解锁密码。</summary>
public class ConfigTransferPlaintextTests
{
    [Fact]
    public void Export_removes_app_lock_hash_and_salt_but_keeps_secrets()
    {
        var config = new AppConfig
        {
            AppLock = new AppLockConfig
            {
                Enabled = true,
                PasswordHash = "export-machine-hash",
                Salt = "export-machine-salt"
            },
            Servers = new[] { new SshServerConfig { Password = "ssh-secret" } }
        };

        var exported = ConfigTransferViewModel.PreparePlaintextExport(config);

        Assert.False(exported.AppLock.Enabled);
        Assert.Null(exported.AppLock.PasswordHash);
        Assert.Null(exported.AppLock.Salt);
        Assert.Equal("ssh-secret", Assert.Single(exported.Servers).Password);
    }

    [Fact]
    public void Export_does_not_mutate_source_config()
    {
        var config = new AppConfig
        {
            AppLock = new AppLockConfig { Enabled = true, PasswordHash = "hash", Salt = "salt" },
            Servers = new[] { new SshServerConfig { Password = "secret" } }
        };

        var exported = ConfigTransferViewModel.PreparePlaintextExport(config);
        exported.Servers[0].Password = "changed";

        Assert.Equal("hash", config.AppLock.PasswordHash);
        Assert.Equal("secret", Assert.Single(config.Servers).Password);
    }

    [Fact]
    public void Import_preserves_local_unlock_password()
    {
        var imported = new AppConfig
        {
            AppLock = new AppLockConfig { Enabled = true, PasswordHash = "foreign", Salt = "foreign-salt" },
            Servers = new[] { new SshServerConfig { Host = "new.example.com" } }
        };
        var current = new AppConfig
        {
            AppLock = new AppLockConfig { Enabled = true, PasswordHash = "local", Salt = "local-salt" }
        };

        var result = ConfigTransferViewModel.PreparePlaintextImport(imported, current);

        Assert.Equal("local", result.AppLock.PasswordHash);
        Assert.Equal("local-salt", result.AppLock.Salt);
        Assert.Equal("new.example.com", Assert.Single(result.Servers).Host);
    }

    [Fact]
    public void Config_transfer_ui_exposes_both_plaintext_entries_and_gate_status()
    {
        var root = FindRepoRoot();
        var xaml = File.ReadAllText(Path.Combine(root,
            "src", "LitSSHmcp.App", "Views", "ConfigTransferView.xaml"));
        var vm = File.ReadAllText(Path.Combine(root,
            "src", "LitSSHmcp.App", "ViewModels", "ConfigTransferViewModel.cs"));

        Assert.Contains("导出明文配置…", xaml);
        Assert.Contains("导入明文配置…", xaml);
        Assert.Contains("Command=\"{Binding ExportPlaintextCommand}\"", xaml);
        Assert.Contains("Command=\"{Binding ImportPlaintextCommand}\"", xaml);
        Assert.Contains("Text=\"{Binding PlaintextGateText}\"", xaml);
        Assert.Contains("LoadStrictAsync", vm);
        Assert.Contains("AppLockService.IsConfigured", vm);
        Assert.Contains("_appLock.VerifyAsync", vm);
        Assert.Contains("_plaintextGate.RecordFailure()", vm);
        Assert.Contains("_plaintextGate.Authorize()", vm);
    }

    [Fact]
    public void Plaintext_import_backup_path_is_next_to_config_and_timestamped()
    {
        var path = ConfigTransferViewModel.BuildPlaintextImportBackupPath(
            @"C:\Users\amin\AppData\config.json", new DateTime(2026, 12, 4, 20, 31, 5));

        Assert.Equal(
            @"C:\Users\amin\AppData\config.json.plaintext-import-backup-20261204-203105.json",
            path);
    }

    [Fact]
    public void Plaintext_import_reports_backup_path_and_never_hides_it_on_success()
    {
        var root = FindRepoRoot();
        var vm = File.ReadAllText(Path.Combine(root,
            "src", "LitSSHmcp.App", "ViewModels", "ConfigTransferViewModel.cs"));
        var xaml = File.ReadAllText(Path.Combine(root,
            "src", "LitSSHmcp.App", "Views", "ConfigTransferView.xaml"));

        Assert.Contains("BuildPlaintextImportBackupPath", vm);
        Assert.Contains("File.Copy(source, backupPath, overwrite: false)", vm);
        Assert.Contains("backupPath is not null", vm);
        Assert.Contains("备份: {backupPath}", vm);
        Assert.Contains("备份已保留: {backupPath}", vm);
        Assert.Contains("_dialogs.Info", vm);
        Assert.Contains("ToolTip=\"{Binding StatusMessage}\"", xaml);
    }

    [Fact]
    public void Plaintext_password_prompt_reports_result_and_does_not_export_on_cancel()
    {
        var root = FindRepoRoot();
        var vm = File.ReadAllText(Path.Combine(root,
            "src", "LitSSHmcp.App", "ViewModels", "ConfigTransferViewModel.cs"));
        var dialog = File.ReadAllText(Path.Combine(root,
            "src", "LitSSHmcp.App", "Views", "AppLockPasswordDialog.xaml.cs"));

        // 取消必须返回 null，VM 收到 null 后直接中止；不能落到保存文件对话框。
        Assert.Contains("if (password is null)", vm);
        Assert.Contains("return;", vm.Substring(vm.IndexOf("if (password is null)", StringComparison.Ordinal), 120));

        // 验证成功必须明确反馈；失败/RemainingAttempts 仍走闸门计数。
        Assert.Contains("解锁密码验证成功", vm);
        Assert.Contains("_dialogs.Warn", vm);
        Assert.Contains("_plaintextGate.RecordFailure()", vm);
        Assert.Contains("_plaintextGate.Authorize()", vm);

        // 成功路径主动关闭时不能被 busy 守卫拦下，否则 _success 残留导致取消也放行。
        Assert.Contains("private bool _accepted", dialog);
        Assert.Contains("if (_busy && !_accepted) e.Cancel = true;", dialog);
        Assert.Contains("_accepted = true;", dialog);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "LitSSHmcp.App")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("找不到仓库根目录");
    }
}
