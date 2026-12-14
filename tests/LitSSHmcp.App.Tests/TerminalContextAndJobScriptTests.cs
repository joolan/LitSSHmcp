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
    public void Context_delta_sends_only_new_lines_since_last_injection()
    {
        const string first = "[AI] $ df -h\nFilesystem  Size  Used\n/dev/sda1   50G   20G";
        // 首轮（无上次注入）全量注入
        Assert.Equal(first, TerminalAiViewModel.ComputeContextDelta(first, null));

        // 追加新行：只送新增部分，历史消息/工具结果里已有的不再重复
        var appended = first + "\n/dev/sda2  100G  30G\n[AI] $ uptime";
        Assert.Equal("/dev/sda2  100G  30G\n[AI] $ uptime",
            TerminalAiViewModel.ComputeContextDelta(appended, first));

        // 完全相同 → 不注入（ShouldInjectContext 也会跳过）
        Assert.Equal(string.Empty, TerminalAiViewModel.ComputeContextDelta(first, first));

        // 滚动窗口头部被截掉（尾部 12000 字符截断 / 40 行窗口滑动）
        Assert.Equal("/dev/sda2  100G  30G\n[AI] $ uptime",
            TerminalAiViewModel.ComputeContextDelta(
                "Filesystem  Size  Used\n/dev/sda1   50G   20G\n/dev/sda2  100G  30G\n[AI] $ uptime", first));
    }

    [Fact]
    public void Context_delta_falls_back_to_full_context_without_reliable_overlap()
    {
        // 新对话 / 用户手工编辑上下文 / [AI] 标记跳变：宁可多送也不丢终端状态
        Assert.Equal("x\ny", TerminalAiViewModel.ComputeContextDelta("x\ny", "a\nb"));
        // 只有 1 行重合不认定为同一窗口，避免巧合导致漏注入
        Assert.Equal("a\nnew", TerminalAiViewModel.ComputeContextDelta("a\nnew", "z\na"));
        Assert.Equal(string.Empty, TerminalAiViewModel.ComputeContextDelta(string.Empty, "a\nb"));
        // 当前窗口完全被历史覆盖
        Assert.Equal(string.Empty, TerminalAiViewModel.ComputeContextDelta("b\nc", "a\nb\nc"));
        // CRLF 归一化后仍能识别重叠（换行统一为 \n）
        Assert.Equal("c\nd", TerminalAiViewModel.ComputeContextDelta("a\r\nb\r\nc\r\nd", "a\nb"));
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
