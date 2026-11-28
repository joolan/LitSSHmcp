using System.IO;
using LitSSHmcp.App.Services.TerminalAi;
using LitSSHmcp.App.ViewModels;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Security;
using LitSSHmcp.Core.Services.Storage;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>终端 AI 第二批：L2 接续提示、L3 独立 SSH 查询、L4 跨会话 jobId 持久化。</summary>
public class TerminalJobContinuityTests
{
    [Fact]
    public void Job_store_survives_new_instance_and_exposes_resume_facts()
    {
        var root = TempRoot();
        try
        {
            var store = new TerminalJobStore("s1-term", root);
            store.UpsertStart("j-persist", "make -j4 build", DateTime.UtcNow);
            store.UpdateState("j-persist", "COMPLETED");

            var reloaded = new TerminalJobStore("s1-term", root);
            var record = Assert.Single(reloaded.ListRecent());
            Assert.Equal("j-persist", record.JobId);
            Assert.Equal("COMPLETED", record.LastState);

            var facts = reloaded.BuildResumeFactsJson();
            Assert.Contains("j-persist", facts, StringComparison.Ordinal);
            Assert.Contains("terminal_job(action=list)", facts, StringComparison.Ordinal);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void Job_store_keys_are_isolated_per_terminal_layout()
    {
        var root = TempRoot();
        try
        {
            new TerminalJobStore("s1-term", root).UpsertStart("j-a", "build-a", DateTime.UtcNow);
            new TerminalJobStore("s1-term-2", root).UpsertStart("j-b", "build-b", DateTime.UtcNow);

            Assert.Equal("j-a", Assert.Single(new TerminalJobStore("s1-term", root).ListRecent()).JobId);
            Assert.Equal("j-b", Assert.Single(new TerminalJobStore("s1-term-2", root).ListRecent()).JobId);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public async Task Job_status_and_log_use_independent_ssh_connection_not_pty()
    {
        var root = TempRoot();
        var ssh = new FakeSshService
        {
            OutputResolver = _ => "STATUS:COMPLETED\nEXIT:0\n---LOG---\nBUILD-OK"
        };
        var terminal = new TerminalSessionViewModel(
            new SshServerConfig { Id = "s-l3", Name = "web-01", Host = "127.0.0.1" }, ssh);
        try
        {
            var tool = CreateTool(terminal, root);
            var status = await tool.InvokeAsync(
                new Dictionary<string, object?> { ["action"] = "status", ["jobId"] = "j-l3" },
                CancellationToken.None);
            var log = await tool.InvokeAsync(
                new Dictionary<string, object?> { ["action"] = "log", ["jobId"] = "j-l3" },
                CancellationToken.None);

            var statusJson = status?.ToString() ?? string.Empty;
            var logJson = log?.ToString() ?? string.Empty;
            Assert.Contains("\"via\":\"ssh\"", statusJson, StringComparison.Ordinal);
            Assert.Contains("\"state\":\"COMPLETED\"", statusJson, StringComparison.Ordinal);
            Assert.DoesNotContain("\"busy\":true", statusJson, StringComparison.Ordinal);
            Assert.Contains("\"via\":\"ssh\"", logJson, StringComparison.Ordinal);
            Assert.Contains(ssh.CommandLines, c => c.Contains("STATUS:COMPLETED", StringComparison.Ordinal));
            Assert.Contains(ssh.CommandLines, c => c.Contains("tail -n 200", StringComparison.Ordinal));
        }
        finally
        {
            await terminal.DisposeAsync();
            Cleanup(root);
        }
    }

    [Fact]
    public async Task Job_list_merges_local_job_handles_with_remote_pid_list()
    {
        var root = TempRoot();
        var ssh = new FakeSshService { OutputResolver = _ => "j-l3\nj-other" };
        var terminal = new TerminalSessionViewModel(
            new SshServerConfig { Id = "s-l3", Name = "web-01", Host = "127.0.0.1" }, ssh);
        try
        {
            var store = new TerminalJobStore("s-l3-term", root);
            store.UpsertStart("j-l3", "TOKEN=sk-abcdefghijklmnop make build", DateTime.UtcNow);
            var tool = CreateTool(terminal, root, store);

            var result = await tool.InvokeAsync(
                new Dictionary<string, object?> { ["action"] = "list" }, CancellationToken.None);
            var json = result?.ToString() ?? string.Empty;

            Assert.Contains("j-l3", json, StringComparison.Ordinal);
            Assert.Contains("j-other", json, StringComparison.Ordinal);
            Assert.Contains("\"lastState\":\"RUNNING\"", json, StringComparison.Ordinal);
            Assert.DoesNotContain("sk-abcdefghijklmnop", json, StringComparison.Ordinal);
        }
        finally
        {
            await terminal.DisposeAsync();
            Cleanup(root);
        }
    }

    [Fact]
    public void Resume_guidance_points_to_job_list_instead_of_restarting()
    {
        var guidance = TerminalAiViewModel.ResumeGuidance();
        Assert.Contains("terminal_job(action=list)", guidance, StringComparison.Ordinal);
        Assert.Contains("不要重新启动同一任务", guidance, StringComparison.Ordinal);
    }

    private static TerminalJobTool CreateTool(TerminalSessionViewModel terminal, string root,
        TerminalJobStore? store = null) =>
        new(terminal, new TerminalCommandRunner(),
            new CommandFilterService(new SecurityOptionsProvider()),
            new AuditLogService(),
            (_, _, _, _, _) => Task.FromResult(new TerminalAiApprovalResult(true, false)),
            () => true,
            store ?? new TerminalJobStore("s-l3-term", root));

    private static string TempRoot()
        => Path.Combine(Path.GetTempPath(), "litssh-jobstore-" + Guid.NewGuid().ToString("N"));

    private static void Cleanup(string root)
    {
        try
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
            // 临时目录清理失败不影响测试结论。
        }
    }
}
