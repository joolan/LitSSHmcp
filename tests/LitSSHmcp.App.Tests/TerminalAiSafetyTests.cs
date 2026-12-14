using System.IO;
using LitSSHmcp.Agent;
using LitSSHmcp.App.Services.TerminalAi;
using LitSSHmcp.App.ViewModels;
using LitSSHmcp.Core.Models;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>终端 AI 第一批安全修复：提权旁路、回喂模型输出脱敏、job 状态提示词契约。</summary>
public class TerminalAiSafetyTests
{
    [Theory]
    [InlineData("sudo apt install -y nginx", true)]
    [InlineData("/usr/bin/sudo apt install -y nginx", true)]
    [InlineData("/bin/su -", true)]
    [InlineData("env -i sudo apt install nginx", true)]
    [InlineData("command sudo apt install nginx", true)]
    [InlineData("nohup sudo ./install.sh", true)]
    [InlineData("sh -c 'sudo systemctl restart nginx'", true)]
    [InlineData("uptime && df -h", false)]
    [InlineData("persudo check", false)]
    [InlineData("sudoers", false)]
    [InlineData("cat /etc/hosts", false)]
    public void MentionsSudo_covers_absolute_paths_and_wrappers(string command, bool expected)
        => Assert.Equal(expected, TerminalCommandSafety.MentionsSudo(command));

    [Fact]
    public void Redact_masks_known_server_credentials_and_common_secret_patterns()
    {
        var server = new SshServerConfig
        {
            Password = "server-secret-1234",
            SudoPassword = "sudo-secret-5678",
            KeyFilePassphrase = "key-secret-9012"
        };
        var output = "TOKEN=abc123def456\n" +
                     "password=hunter2\n" +
                     "Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.payload.signature\n" +
                     "server-secret-1234 sudo-secret-5678 key-secret-9012";

        var safe = TerminalCommandSafety.Redact(output, server);

        Assert.DoesNotContain("server-secret-1234", safe);
        Assert.DoesNotContain("sudo-secret-5678", safe);
        Assert.DoesNotContain("key-secret-9012", safe);
        Assert.DoesNotContain("hunter2", safe);
        Assert.DoesNotContain("abc123def456", safe);
        Assert.Contains("******", safe);
    }

    [Fact]
    public void Job_status_guidance_matches_actual_terminal_job_states()
    {
        var guidance = TerminalAiViewModel.JobStatusGuidance();

        Assert.DoesNotContain("STATUS:STOPPED", guidance, StringComparison.Ordinal);
        Assert.Contains("UNKNOWN", guidance, StringComparison.Ordinal);
        Assert.Contains("BUSY", guidance, StringComparison.Ordinal);
        Assert.Equal("UNKNOWN", TerminalJobTool.ReadState("STATUS:STOPPED"));
        Assert.Equal("COMPLETED", TerminalJobTool.ReadState("STATUS:COMPLETED\nLITSSH_JOB_DONE:0"));
    }

    /// <summary>源码守门：终端 AI 提示词必须保留"网络变更可能切断自身 SSH 会话"的约束。</summary>
    [Fact]
    public void System_prompt_warns_about_network_changes_that_can_cut_the_ssh_session()
    {
        var root = FindRepoRoot();
        var source = File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.App", "ViewModels", "TerminalAiViewModel.cs"));

        Assert.Contains("网络/连通性高危变更", source);
        Assert.Contains("即使系统没有弹出确认也不要直接执行", source);
        Assert.Contains("带外恢复通道", source);
        Assert.Contains("回滚命令必须能独立执行", source);
    }

    /// <summary>源码守门：终端 AI 的 spill 预算与提示词必须复用共享实现，避免两端口径漂移。</summary>
    [Fact]
    public void Terminal_ai_reuses_shared_spill_budget_and_guidance()
    {
        Assert.Contains("spill(action=\"read\", handle=", SpillTools.PromptGuidance);
        Assert.Contains("下次 offset=", SpillTools.PromptGuidance);
        Assert.Contains("action=\"json\"", SpillTools.PromptGuidance);
        Assert.Contains("column", SpillTools.PromptGuidance);

        var root = FindRepoRoot();
        var source = File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.App", "ViewModels", "TerminalAiViewModel.cs"));
        Assert.Contains("ToolResultBudget.ResolveSpillRead", source);
        Assert.Contains("SpillTools.PromptGuidance", source);
        Assert.Contains("不算终端轮次", source);
        // P0-1：只注入新增行，且注入文案明确此前输出已在历史/工具结果中
        Assert.Contains("ComputeContextDelta(context, _lastInjectedContext)", source);
        Assert.Contains("不要重复叙述或重复执行命令", source);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "LitSSHmcp.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("未找到仓库根目录(含 LitSSHmcp.slnx)");
    }
}
