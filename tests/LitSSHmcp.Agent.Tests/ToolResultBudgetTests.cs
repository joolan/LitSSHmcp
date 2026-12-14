using LitSSHmcp.Agent;
using System.Text.Json;
using Xunit;

namespace LitSSHmcp.Agent.Tests;

public class ToolResultBudgetTests
{
    [Fact]
    public void Resolves_per_tool_budgets()
    {
        Assert.Equal(ToolResultBudget.SnapshotChars, ToolResultBudget.Resolve("ssh_snapshot_get", 4000));
        Assert.Equal(ToolResultBudget.LogChars, ToolResultBudget.Resolve("log_query", 4000));
        Assert.Equal(ToolResultBudget.FleetChars, ToolResultBudget.Resolve("fleet_query", 4000));
        Assert.Equal(4000, ToolResultBudget.Resolve("ssh_execute_command", 4000));
    }

    [Fact]
    public void Snapshot_summary_keeps_sections_not_raw_payload()
    {
        var json = """{"status":"ok","data":{"sections":{"resource":{"status":"ok","dataChars":12,"data":{"blob":"___"}},"portmap":{"status":"degraded","dataChars":34}}}}""";
        var summary = ToolResultSummaryBuilder.Build("ssh_snapshot_get", json, 500);

        Assert.Contains("快照摘要", summary);
        Assert.Contains("resource(ok,12)", summary);
        Assert.Contains("portmap(degraded,34)", summary);
        Assert.DoesNotContain("___", summary);
    }

    [Fact]
    public void Log_summary_prefers_tail()
    {
        var text = string.Join('\n', Enumerable.Range(1, 100).Select(i => "line" + i));
        var summary = ToolResultSummaryBuilder.Build("log_query", text, 500);

        Assert.Contains("最新", summary);
        Assert.Contains("line100", summary);
        Assert.DoesNotContain("line1\n", summary);
    }

    [Fact]
    public void Resolves_terminal_budget_above_global_preview()
    {
        Assert.Equal(ToolResultBudget.TerminalChars, ToolResultBudget.Resolve("terminal_exec", 4000));
        Assert.Equal(ToolResultBudget.TerminalChars, ToolResultBudget.Resolve("terminal_sudo", 4000));
        Assert.Equal(ToolResultBudget.TerminalChars, ToolResultBudget.Resolve("terminal_job", 4000));
        Assert.Equal(20000, ToolResultBudget.Resolve("terminal_exec", 20000));
        Assert.Equal(0, ToolResultBudget.Resolve("terminal_exec", 0));
    }

    [Fact]
    public void ResolveSpillRead_caps_single_page_below_terminal_preview_budget()
    {
        // spill 是「读取上限」，与终端预览预算（抬高下限）方向相反，不能共用一个值。
        Assert.True(ToolResultBudget.SpillReadChars < ToolResultBudget.TerminalChars);
        Assert.Equal(4000, ToolResultBudget.ResolveSpillRead(4000));          // 默认配置不变
        Assert.Equal(1000, ToolResultBudget.ResolveSpillRead(1000));          // 更小值仍尊重
        Assert.Equal(ToolResultBudget.SpillReadChars, ToolResultBudget.ResolveSpillRead(12000));
        Assert.Equal(ToolResultBudget.SpillReadChars, ToolResultBudget.ResolveSpillRead(20000));
        Assert.Equal(0, ToolResultBudget.ResolveSpillRead(0));                 // 0 = 不截断
    }

    [Fact]
    public void Terminal_summary_keeps_command_exit_and_head_tail()
    {
        var output = "FIRST-LINE\n" + new string('x', 9000) + "\nLAST-ERROR";
        var json = JsonSerializer.Serialize(new
        {
            ok = false,
            command = "dmesg",
            exitCode = 1,
            output
        });

        var summary = ToolResultSummaryBuilder.Build("terminal_exec", json, 2000);

        Assert.Contains("command=dmesg", summary);
        Assert.Contains("exit=1", summary);
        Assert.Contains("失败", summary);
        Assert.Contains("FIRST-LINE", summary);
        Assert.Contains("LAST-ERROR", summary);
        Assert.Contains("中间省略", summary);
        Assert.True(summary.Length <= 2000, $"摘要不应超过预算，实际 {summary.Length}");
    }
}
