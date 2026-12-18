using LitSSHmcp.Agent;
using LitSSHmcp.Core.Models;
using Xunit;

namespace LitSSHmcp.Agent.Tests;

public class WorkLogStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "litssh-worklog-" + Guid.NewGuid().ToString("N"));
    private readonly string _workspace;

    public WorkLogStoreTests()
    {
        _workspace = Path.Combine(_root, "ws");
        Directory.CreateDirectory(_workspace);
    }

    private WorkLogStore CreateStore(Action<AgentWorkLogConfig>? configure = null)
    {
        var config = new AgentWorkLogConfig { Enabled = true, Dir = Path.Combine(_root, "logs") };
        configure?.Invoke(config);
        return WorkLogStore.TryCreate(config, _workspace, null, scopeByOwner: false)!;
    }

    private static WorkLogTurn Turn(bool succeeded = true, params WorkLogToolCall[] calls)
    {
        var turn = new WorkLogTurn(null, "重启 nginx 并验证", DateTime.Now)
        {
            Succeeded = succeeded,
            AssistantText = "已完成"
        };
        turn.Calls.AddRange(calls);
        return turn;
    }

    private static WorkLogToolCall Call(string name, bool ok = true, bool readOnly = false,
        bool destructive = true, string? result = "ok")
        => new(name,
            new Dictionary<string, object?>
            {
                ["serverId"] = "web01",
                ["command"] = "systemctl restart nginx"
            },
            ok, readOnly, destructive, 1200, result);

    [Fact]
    public async Task Successful_mutating_turn_is_appended_to_local_date_file()
    {
        var store = CreateStore();

        var path = await store.AppendTurnAsync(Turn(calls: Call("ssh_execute_command")));

        Assert.NotNull(path);
        Assert.True(File.Exists(path));
        Assert.Equal(store.GetDailyPath(DateTime.Now), path);
        var text = await File.ReadAllTextAsync(path!);
        Assert.Contains("# " + DateTime.Now.ToString("yyyy-MM-dd"), text);
        Assert.Contains("请求: 重启 nginx 并验证", text);
        Assert.Contains("ssh_execute_command", text);
        Assert.Contains("ssh:web01", text);
        Assert.Contains("systemctl restart nginx", text);
        Assert.Contains("成功", text);
    }

    [Fact]
    public async Task Read_only_turn_is_skipped_by_default_and_can_be_enabled()
    {
        var skipped = CreateStore();
        Assert.Null(await skipped.AppendTurnAsync(
            Turn(calls: Call("ssh_snapshot_get", readOnly: true, destructive: false))));

        var enabled = CreateStore(c => c.IncludeReadOnly = true);
        var path = await enabled.AppendTurnAsync(
            Turn(calls: Call("ssh_snapshot_get", readOnly: true, destructive: false)));

        Assert.NotNull(path);
        Assert.Contains("调查", await File.ReadAllTextAsync(path!));
    }

    [Fact]
    public async Task Failed_turn_is_skipped_unless_include_failures()
    {
        var skipped = CreateStore(c => c.IncludeFailures = false);
        Assert.Null(await skipped.AppendTurnAsync(
            Turn(succeeded: false, calls: Call("ssh_execute_command", ok: false, result: "rejected"))));

        var enabled = CreateStore(c => c.IncludeFailures = true);
        var path = await enabled.AppendTurnAsync(
            Turn(succeeded: false, calls: Call("ssh_execute_command", ok: false, result: "rejected")));

        Assert.NotNull(path);
        var text = await File.ReadAllTextAsync(path!);
        Assert.Contains("失败", text);
        Assert.Contains("rejected", text);
    }

    [Fact]
    public async Task Error_kind_and_token_usage_are_persisted()
    {
        var store = CreateStore(c => c.IncludeFailures = true);
        var turn = Turn(succeeded: false, calls: Call("ssh_execute_command", ok: false, result: "timeout"));
        turn.Error = "请求超时：检查网络/端点，或调大超时";
        turn.ErrorKind = AgentErrorKind.Timeout;
        turn.InputTokens = 1234;
        turn.OutputTokens = 56;

        var path = await store.AppendTurnAsync(turn);

        Assert.NotNull(path);
        var text = await File.ReadAllTextAsync(path!);
        Assert.Contains("- 错误类型: Timeout", text);
        Assert.Contains("- Token: in=1234, out=56", text);
    }

    [Fact]
    public async Task Secrets_are_redacted_before_write()
    {
        var store = CreateStore();
        var call = new WorkLogToolCall("ssh_execute_command",
            new Dictionary<string, object?>
            {
                ["serverId"] = "web01",
                ["command"] = "mysql --password=FAKE_PASSWORD_FOR_TEST -e 'select 1'"
            },
            true, false, true, 5, "ok");

        var path = await store.AppendTurnAsync(Turn(calls: call));
        var text = await File.ReadAllTextAsync(path!);

        Assert.DoesNotContain("FAKE_PASSWORD_FOR_TEST", text);
        Assert.Contains("******", text);
    }

    [Fact]
    public async Task Compaction_marker_only_written_when_mutating_tools_present()
    {
        var store = CreateStore();

        await store.AppendCompactionAsync("agent-1", 2, 10, new[] { "重启 nginx" }, Array.Empty<string>());
        Assert.False(File.Exists(store.GetDailyPath(DateTime.Now)));

        await store.AppendCompactionAsync("agent-1", 2, 10, new[] { "重启 nginx" },
            new[] { "ssh_execute_command" });
        Assert.True(File.Exists(store.GetDailyPath(DateTime.Now)));
    }

    [Fact]
    public async Task Ops_doc_write_allows_worklog_append_but_blocks_overwrite()
    {
        var tools = WorkspaceTools.Create(_workspace);
        var write = tools.Single(t => t.Name == "ops_doc_write");
        var read = tools.Single(t => t.Name == "ops_doc_read");
        var date = DateTime.Now;
        var relative = $"worklogs/{date:yyyy}/{date:yyyy-MM-dd}.md";
        var full = Path.Combine(_workspace, "worklogs", date.ToString("yyyy"), date.ToString("yyyy-MM-dd") + ".md");

        var appended = await write.InvokeAsync(new Dictionary<string, object?>
        {
            ["mode"] = "append",
            ["path"] = relative,
            ["content"] = "## 复盘\n- 目标：重启 nginx\n- 结果：通过"
        }, default);
        Assert.Contains("已追加", appended!.ToString());
        var text = await File.ReadAllTextAsync(full);
        Assert.Contains("# " + date.ToString("yyyy-MM-dd"), text);
        Assert.Contains("结果：通过", text);

        var overwritten = await write.InvokeAsync(new Dictionary<string, object?>
        {
            ["mode"] = "overwrite",
            ["path"] = relative,
            ["content"] = "tampered"
        }, default);
        Assert.Contains("宿主维护", overwritten!.ToString());
        Assert.Contains("结果：通过", await File.ReadAllTextAsync(full));

        var listed = await read.InvokeAsync(new Dictionary<string, object?>
        {
            ["action"] = "list",
            ["path"] = "worklogs"
        }, default);
        Assert.Contains(relative, listed!.ToString());
    }

    [Fact]
    public async Task Ops_doc_write_redacts_worklog_content()
    {
        var tools = WorkspaceTools.Create(_workspace);
        var write = tools.Single(t => t.Name == "ops_doc_write");
        var date = DateTime.Now;
        var relative = $"worklogs/{date:yyyy}/{date:yyyy-MM-dd}.md";

        await write.InvokeAsync(new Dictionary<string, object?>
        {
            ["mode"] = "append",
            ["path"] = relative,
            ["content"] = "password=FAKE_PASSWORD_FOR_TEST"
        }, default);

        var text = await File.ReadAllTextAsync(Path.Combine(_workspace, "worklogs", date.ToString("yyyy"), date.ToString("yyyy-MM-dd") + ".md"));
        Assert.DoesNotContain("FAKE_PASSWORD_FOR_TEST", text);
        Assert.Contains("******", text);
    }

    [Fact]
    public void Disabled_config_returns_null()
    {
        var config = new AgentWorkLogConfig { Enabled = false };
        Assert.Null(WorkLogStore.TryCreate(config, _workspace, null, scopeByOwner: false));
    }

    [Fact]
    public void Default_dir_is_workspace_worklogs()
    {
        var store = WorkLogStore.TryCreate(new AgentWorkLogConfig { Enabled = true }, _workspace, null, false)!;
        Assert.Equal(Path.Combine(Path.GetFullPath(_workspace), WorkLogStore.DirName), store.RootDir);
    }

    [Fact]
    public async Task Terminal_scope_label_and_session_id_are_persisted()
    {
        var config = new AgentWorkLogConfig { Enabled = true, Dir = Path.Combine(_root, "terminal-logs") };
        var store = WorkLogStore.TryCreate(config, _workspace, null, scopeByOwner: false,
            scopeLabel: "ssh:web01/生产网关", fixedSessionId: "terminal-web01-term-2")!;

        var turn = store.BeginTurn("重启 nginx");
        turn.Succeeded = true;
        turn.Calls.Add(Call("terminal_exec"));
        var path = await store.AppendTurnAsync(turn);
        var text = await File.ReadAllTextAsync(path!);

        Assert.Contains("ssh:web01/生产网关", text);
        Assert.Contains("terminal-web01-term-2", text);
        // 首行标题包含服务器标签，便于多机/同机多终端区分
        Assert.StartsWith("# ", text);
        Assert.Contains($"## {DateTime.Now:HH:mm:ss} · ssh:web01/生产网关", text);
    }

    [Fact]
    public async Task Custom_text_redactor_is_applied_after_secret_redactor()
    {
        var config = new AgentWorkLogConfig { Enabled = true, Dir = Path.Combine(_root, "redactor-logs") };
        var store = WorkLogStore.TryCreate(config, _workspace, null, scopeByOwner: false,
            textRedactor: text => text.Replace("SERVER_SECRET", "******", StringComparison.Ordinal))!;
        var call = new WorkLogToolCall("terminal_exec",
            new Dictionary<string, object?> { ["command"] = "echo SERVER_SECRET" },
            true, false, true, 10, "ok");

        var path = await store.AppendTurnAsync(Turn(calls: call));
        var text = await File.ReadAllTextAsync(path!);

        Assert.DoesNotContain("SERVER_SECRET", text);
        Assert.Contains("******", text);
    }

    [Fact]
    public void Legacy_create_call_is_unchanged_without_new_params()
    {
        var config = new AgentWorkLogConfig { Enabled = true, Dir = Path.Combine(_root, "legacy-logs") };
        var store = WorkLogStore.TryCreate(config, _workspace, null, scopeByOwner: false)!;
        var turn = store.BeginTurn("legacy");
        // 未传 fixedSessionId 时保持原有 AmbientSessionId 归因（可能为 null）
        Assert.Equal(LitSSHmcp.Core.Services.Storage.LocalAudit.AmbientSessionId, turn.SessionId);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }
}
