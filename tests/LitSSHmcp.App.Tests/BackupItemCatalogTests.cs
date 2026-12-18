using System.IO;
using LitSSHmcp.Agent;
using LitSSHmcp.App.Services.Backup;
using LitSSHmcp.Core.Models;
using Xunit;

namespace LitSSHmcp.App.Tests;

public class BackupItemCatalogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "litssh-backup-catalog-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Pet_assets_are_available_for_backup()
    {
        var petAssets = Path.Combine(_root, "pet-assets");
        Directory.CreateDirectory(Path.Combine(petAssets, "sample"));
        File.WriteAllText(Path.Combine(petAssets, "sample", "pet.json"), "{}");

        var item = Assert.Single(BackupItemCatalog.Build(new AppConfig(), _root),
            candidate => candidate.Id == "pet-assets");

        Assert.True(item.Exists);
        Assert.Equal(petAssets, item.Path);
        Assert.True(item.Size > 0);
        Assert.Contains("桌面宠物", item.Name);
    }

    [Fact]
    public void Terminal_logs_are_available_for_backup()
    {
        var terminalLogs = Path.Combine(_root, "terminal-logs");
        Directory.CreateDirectory(terminalLogs);
        File.WriteAllText(Path.Combine(terminalLogs, "session.cast"), "{}");

        var item = Assert.Single(BackupItemCatalog.Build(new AppConfig(), _root),
            candidate => candidate.Id == "terminal-logs");

        Assert.True(item.Exists);
        Assert.Equal(terminalLogs, item.Path);
        Assert.True(item.Size > 0);
        Assert.Contains("terminal-logs", item.Name);
    }

    private AppConfig ConfigWithWorkspace() => new()
    {
        Agent = new AgentConfig { WorkspaceDir = Path.Combine(_root, "workspace") }
    };

    [Fact]
    public void Ops_documents_are_available_for_backup()
    {
        var config = ConfigWithWorkspace();
        var worklogs = Path.Combine(config.Agent.WorkspaceDir, "worklogs", "2026", "2026-12-16.md");
        var changes = Path.Combine(config.Agent.WorkspaceDir, "ops-changes", "2026-12-16.md");
        Directory.CreateDirectory(Path.GetDirectoryName(worklogs)!);
        Directory.CreateDirectory(Path.GetDirectoryName(changes)!);
        File.WriteAllText(worklogs, "# 工作日志");
        File.WriteAllText(changes, "# 变更说明");

        var all = BackupItemCatalog.Build(config, _root);

        var logItem = Assert.Single(all, c => c.Id == "worklogs");
        Assert.True(logItem.Exists);
        Assert.Equal(Path.Combine(config.Agent.WorkspaceDir, "worklogs"), logItem.Path);
        Assert.True(logItem.Size > 0);

        var changeItem = Assert.Single(all, c => c.Id == "ops-changes");
        Assert.True(changeItem.Exists);
        Assert.Equal(Path.Combine(config.Agent.WorkspaceDir, "ops-changes"), changeItem.Path);
        Assert.True(changeItem.Size > 0);
    }

    [Fact]
    public void Worklogs_path_follows_custom_dir_but_changes_stay_in_workspace()
    {
        var config = ConfigWithWorkspace();
        config.Agent.WorkLog = new AgentWorkLogConfig { Dir = Path.Combine(_root, "custom-logs") };

        Assert.Equal(Path.GetFullPath(Path.Combine(_root, "custom-logs")),
            BackupItemCatalog.ResolveOpsDocDir(config, WorkLogStore.DirName));
        Assert.Equal(Path.Combine(config.Agent.WorkspaceDir, "ops-changes"),
            BackupItemCatalog.ResolveOpsDocDir(config, OpsChangeNoteStore.DirName));
    }

    [Fact]
    public void Workspace_root_is_available_and_excludes_independent_items()
    {
        var config = ConfigWithWorkspace();
        var ws = config.Agent.WorkspaceDir;
        Directory.CreateDirectory(Path.Combine(ws, "scripts"));
        Directory.CreateDirectory(Path.Combine(ws, "shared"));
        Directory.CreateDirectory(Path.Combine(ws, "jobs", "u1", "s1"));
        Directory.CreateDirectory(Path.Combine(ws, "worklogs", "2026"));
        Directory.CreateDirectory(Path.Combine(ws, "ops-changes"));
        File.WriteAllText(Path.Combine(ws, "OPS_ASSETS.md"), "12345");
        File.WriteAllText(Path.Combine(ws, "scripts", "a.ps1"), "1234567");
        File.WriteAllText(Path.Combine(ws, "shared", "x.md"), "123");
        File.WriteAllText(Path.Combine(ws, "jobs", "u1", "s1", "job.md"), new string('J', 100));
        File.WriteAllText(Path.Combine(ws, "worklogs", "2026", "a.md"), new string('W', 200));
        File.WriteAllText(Path.Combine(ws, "ops-changes", "a.md"), new string('O', 300));

        var all = BackupItemCatalog.Build(config, _root);
        var rootItem = Assert.Single(all, item => item.Id == "workspace-root");

        Assert.True(rootItem.Exists);
        Assert.Equal(ws, rootItem.Path);
        Assert.Equal(5 + 7 + 3, rootItem.Size); // 排除 jobs / worklogs / ops-changes
        Assert.Contains("jobs", rootItem.Descriptor.ExcludedSubdirectories);
        Assert.Contains("worklogs", rootItem.Descriptor.ExcludedSubdirectories);
        Assert.Contains("ops-changes", rootItem.Descriptor.ExcludedSubdirectories);
        Assert.Contains("共享工作区", rootItem.Name);

        // 旧 workspace 项语义不变：仍指向 <workspace>\jobs
        var jobsItem = Assert.Single(all, item => item.Id == "workspace");
        Assert.Equal(Path.Combine(ws, "jobs"), jobsItem.Path);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }
}
