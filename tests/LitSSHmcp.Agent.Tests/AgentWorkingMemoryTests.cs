using LitSSHmcp.Agent;
using Xunit;

namespace LitSSHmcp.Agent.Tests;

public class AgentWorkingMemoryTests
{
    [Fact]
    public void Builds_goal_plan_facts_and_open_items()
    {
        var memory = new AgentWorkingMemory();
        memory.SetGoal("巡检 web 服务器");
        memory.SetPlan(new[] { new PlanItem(false, "查磁盘"), new PlanItem(true, "查端口") });
        memory.RecordToolResult("ssh_snapshot_get", true,
            """{"status":"ok","data":{"sections":{"resource":{},"portmap":{}}}}""");
        memory.RecordToolResult("docker_query", false, "timeout");

        var text = memory.BuildContext();

        Assert.NotNull(text);
        Assert.Contains("巡检 web 服务器", text);
        Assert.Contains("[ ] 查磁盘", text);
        Assert.Contains("[x] 查端口", text);
        Assert.Contains("sections=resource,portmap", text);
        Assert.Contains("docker_query", text);
        Assert.Contains("未完成/阻塞", text);
    }

    [Fact]
    public void New_goal_clears_previous_task_facts_but_continuation_keeps_them()
    {
        var memory = new AgentWorkingMemory();
        memory.SetGoal("巡检 web 服务器");
        memory.RecordToolResult("ssh_snapshot_get", true, "{\"status\":\"ok\"}");

        memory.SetGoal("继续排查");
        Assert.Contains("已确认事实", memory.BuildContext());

        memory.SetGoal("换一台数据库服务器做慢查询分析");
        Assert.DoesNotContain("已确认事实", memory.BuildContext());
    }
    [Fact]
    public void Continuation_keyword_at_the_tail_keeps_previous_facts()
    {
        var memory = new AgentWorkingMemory();
        memory.SetGoal("巡检 web 服务器");
        memory.RecordToolResult("terminal_exec", true,
            """{"ok":true,"command":"df -h /","exitCode":0,"output":"/dev/sda1 40G 36G 2G 95% /"}""");

        memory.SetGoal(new string('x', 700) + "继续");

        Assert.Contains("df -h /", memory.BuildContext());
    }

    [Fact]
    public void Export_and_import_roundtrip()
    {
        var memory = new AgentWorkingMemory();
        memory.SetGoal("巡检");
        memory.SetPlan(new[] { new PlanItem(false, "查磁盘") });
        memory.RecordToolResult("ssh_snapshot_get", true, "{\"status\":\"ok\"}");

        var restored = new AgentWorkingMemory();
        restored.ImportJson(memory.ExportJson());

        var text = restored.BuildContext();
        Assert.Contains("巡检", text);
        Assert.Contains("查磁盘", text);
        Assert.Contains("ssh_snapshot_get", text);
    }

    [Fact]
    public void Terminal_exec_results_become_compact_facts()
    {
        var memory = new AgentWorkingMemory();
        memory.SetGoal("检查根分区使用率");
        memory.RecordToolResult("terminal_exec", true,
            """{"ok":true,"executed":true,"executedVia":"pty","command":"df -h /","exitCode":0,"output":"/dev/sda1 40G 36G 2G 95% /"}""");

        var text = memory.BuildContext();

        Assert.NotNull(text);
        Assert.Contains("df -h /", text);
        Assert.Contains("exit=0", text);
        Assert.Contains("95%", text);
    }

    [Fact]
    public void Terminal_failures_and_jobs_are_recallable()
    {
        var memory = new AgentWorkingMemory();
        memory.SetGoal("检查 nginx");
        memory.RecordToolResult("terminal_exec", true,
            """{"ok":false,"command":"systemctl status nginx","exitCode":3,"error":"Unit nginx.service could not be found."}""");
        memory.RecordToolResult("terminal_job", true,
            """{"ok":true,"jobId":"j-abc123","pid":"42","command":"./build.sh","message":"started"}""");

        var text = memory.BuildContext();

        Assert.NotNull(text);
        Assert.Contains("systemctl status nginx", text);
        Assert.Contains("失败", text);
        Assert.Contains("could not be found", text);
        Assert.Contains("jobId=j-abc123", text);
        Assert.Contains("./build.sh", text);
    }

    [Fact]
    public void Terminal_session_can_keep_facts_across_new_goals()
    {
        var memory = new AgentWorkingMemory { ResetFactsOnNewGoal = false };
        memory.SetGoal("查看磁盘");
        memory.RecordToolResult("terminal_exec", true,
            """{"ok":true,"command":"df -h /","exitCode":0,"output":"/dev/sda1 40G 36G 2G 95% /"}""");

        memory.SetGoal("再看看内存");

        Assert.Contains("df -h /", memory.BuildContext());
    }

    [Fact]
    public void Repeating_the_same_terminal_command_replaces_the_stale_fact()
    {
        var memory = new AgentWorkingMemory();
        memory.SetGoal("检查磁盘");
        memory.RecordToolResult("terminal_exec", true,
            """{"ok":true,"command":"df -h /","exitCode":0,"output":"/dev/sda1 40G 36G 2G 95% /"}""");
        memory.RecordToolResult("terminal_exec", true,
            """{"ok":true,"command":"df -h /","exitCode":0,"output":"/dev/sda1 40G 20G 18G 53% /"}""");

        var text = memory.BuildContext() ?? string.Empty;

        Assert.Contains("53%", text);
        Assert.DoesNotContain("95%", text);
        Assert.Equal(1, text.Split("df -h /", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void Oversized_goal_is_truncated_and_does_not_include_appended_terminal_context()
    {
        var memory = new AgentWorkingMemory();
        var goal = "检查磁盘" + new string('x', 60_000) + "继续";
        memory.SetGoal(goal);

        var text = memory.BuildContext();

        Assert.NotNull(text);
        Assert.Contains("检查磁盘", text);
        Assert.True(text.Length < 4000, $"工作记忆不应被超长上下文撑大，实际 {text.Length}");
    }

    [Fact]
    public void Truncation_keeps_the_newest_facts_and_open_items()
    {
        var memory = new AgentWorkingMemory();
        memory.SetGoal("长任务巡检");
        for (var i = 0; i < 12; i++)
        {
            var json = "{\"ok\":true,\"command\":\"echo cmd" + i +
                       "\",\"exitCode\":0,\"output\":\"" + new string('x', 200) + "\"}";
            memory.RecordToolResult("terminal_exec", true, json);
        }
        for (var i = 0; i < 6; i++)
            memory.RecordToolResult("terminal_exec", false, "failure-" + i + new string('y', 200));

        var text = memory.BuildContext();

        Assert.NotNull(text);
        Assert.True(text.Length <= 3200, $"工作记忆应受 3200 字符上限约束，实际 {text.Length}");
        Assert.Contains("cmd11", text);
        Assert.Contains("未完成/阻塞", text);
    }
}
