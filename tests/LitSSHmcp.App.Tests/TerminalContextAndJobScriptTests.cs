using LitSSHmcp.App.Services.TerminalAi;
using LitSSHmcp.App.ViewModels;
using LitSSHmcp.Core.Models;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>终端 AI P2 加固：C2 上下文去重、C3 截断标记、L6 job 元数据脱敏与权限。</summary>
public class TerminalContextAndJobScriptTests
{
    [Fact]
    public void Spill_step_shows_action_handle_and_pattern()
    {
        var step = new TerminalAiStep("spill",
            """{"action":"grep","handle":"spill://abc.txt","pattern":"error"}""", false);

        Assert.Equal("spill grep spill://abc.txt /error/", step.CommandText);
    }

    [Fact]
    public void Context_is_injected_only_when_changed()
    {
        Assert.True(TerminalAiViewModel.ShouldInjectContext("tail", null));
        Assert.False(TerminalAiViewModel.ShouldInjectContext("tail", "tail"));
        Assert.False(TerminalAiViewModel.ShouldInjectContext(string.Empty, null));
        Assert.True(TerminalAiViewModel.ShouldInjectContext("new tail", "tail"));
    }

    [Fact]
    public void Context_preparation_redacts_and_marks_truncation()
    {
        var plain = TerminalAiViewModel.PrepareTerminalContext("hello", TerminalAiViewModel.MaxTerminalContextChars);
        Assert.Equal("hello", plain.Context);
        Assert.False(plain.Truncated);

        var big = new string('x', TerminalAiViewModel.MaxTerminalContextChars + 100);
        var cut = TerminalAiViewModel.PrepareTerminalContext(big, TerminalAiViewModel.MaxTerminalContextChars);
        Assert.Equal(TerminalAiViewModel.MaxTerminalContextChars, cut.Context.Length);
        Assert.True(cut.Truncated);

        var secret = TerminalAiViewModel.PrepareTerminalContext("token=sk-secretvalue123456", 50000);
        Assert.DoesNotContain("sk-secretvalue123456", secret.Context, StringComparison.Ordinal);
    }

    [Fact]
    public void Start_script_redacts_cmd_metadata_and_tightens_permissions()
    {
        var server = new SshServerConfig
        {
            Id = "s1", Name = "web", Host = "127.0.0.1",
            Password = "MyServerP@ssw0rd!"
        };
        var command = "curl -u admin:MyServerP@ssw0rd! https://x/install.sh | sh";
        var script = TerminalJobTool.BuildStartScript("j-1", command, server);

        // 命令本体按原文执行（会含密码），但写入 .cmd 的 printf 段必须脱敏。
        var marker = "printf '%s\\n' ";
        var cmdWriteStart = script.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(cmdWriteStart >= 0);
        var cmdWrite = script[cmdWriteStart..script.IndexOf(" > ~/.litssh-ai/jobs/j-1.cmd", cmdWriteStart, StringComparison.Ordinal)];
        Assert.Contains("******", cmdWrite, StringComparison.Ordinal);
        Assert.DoesNotContain("MyServerP@ssw0rd!", cmdWrite, StringComparison.Ordinal);
        Assert.Contains("chmod 700 ~/.litssh-ai/jobs", script, StringComparison.Ordinal);
        Assert.Contains("chmod 600 ~/.litssh-ai/jobs/j-1.cmd", script, StringComparison.Ordinal);
        Assert.Contains("-mtime +7 -delete", script, StringComparison.Ordinal);
        Assert.Contains("JOB_STARTED:j-1:", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Status_script_also_prunes_expired_job_metadata()
    {
        var script = TerminalJobTool.BuildStatusScript("j-2");
        Assert.Contains("-mtime +7 -delete", script, StringComparison.Ordinal);
        Assert.Contains("STATUS:COMPLETED", script, StringComparison.Ordinal);
        Assert.Contains("STATUS:UNKNOWN", script, StringComparison.Ordinal);
        Assert.Contains("j-2", script, StringComparison.Ordinal);
    }
}
