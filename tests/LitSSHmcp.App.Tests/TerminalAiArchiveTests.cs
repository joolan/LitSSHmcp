using System.IO;
using LitSSHmcp.Agent;
using LitSSHmcp.App.Services.TerminalAi;
using LitSSHmcp.App.ViewModels;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Storage;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>终端 AI 助手变更归档（C+B）的装配契约：注入、归属、脱敏、开关与提示词单一来源。</summary>
public class TerminalAiArchiveTests
{
    private static TerminalAiViewModel BuildVm(string serverId = "web01", string name = "生产网关", int ordinal = 1)
    {
        var terminal = new TerminalSessionViewModel(
            new SshServerConfig
            {
                Id = serverId, Name = name, Host = "127.0.0.1", Username = "ops",
                Password = "SERVER_PASSWORD_SECRET"
            },
            new FakeSshService(), ordinal: ordinal);
        return new TerminalAiViewModel(
            terminal,
            new ConfigService(),
            new AuditLogService(),
            (_, _, _, _, _) => Task.FromResult(new TerminalAiApprovalResult(true, false)));
    }

    private static AgentConfig Config(string workspace, bool changeNotes = true) => new()
    {
        WorkspaceDir = workspace,
        WorkLog = new AgentWorkLogConfig
        {
            Enabled = true,
            Dir = Path.Combine(workspace, "worklogs"),
            TerminalChangeNotes = changeNotes
        }
    };

    [Fact]
    public async Task Work_log_is_injected_with_server_scope_and_terminal_layout_key()
    {
        var workspace = Path.Combine(Path.GetTempPath(), "term-archive-" + Guid.NewGuid().ToString("N"));
        var vm = BuildVm();
        try
        {
            var store = vm.CreateTerminalWorkLog(Config(workspace));
            Assert.NotNull(store);

            var turn = store!.BeginTurn("重启 nginx");
            turn.Calls.Add(new WorkLogToolCall("terminal_sudo",
                new Dictionary<string, object?> { ["command"] = "systemctl restart nginx" },
                true, false, true, 100, "ok"));
            turn.Succeeded = true;
            var path = await store.AppendTurnAsync(turn);

            Assert.NotNull(path);
            var text = await File.ReadAllTextAsync(path!);
            Assert.Contains("ssh:web01/生产网关", text);
            Assert.Contains("terminal-web01-term", text);
        }
        finally
        {
            await vm.DisposeAsync();
            try { Directory.Delete(workspace, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task Same_server_different_terminals_get_distinct_session_ids()
    {
        var workspace = Path.Combine(Path.GetTempPath(), "term-multi-" + Guid.NewGuid().ToString("N"));
        var first = BuildVm(ordinal: 1);
        var second = BuildVm(ordinal: 2);
        try
        {
            var cfg = Config(workspace);
            var id1 = first.CreateTerminalWorkLog(cfg)!.BeginTurn("x").SessionId;
            var id2 = second.CreateTerminalWorkLog(cfg)!.BeginTurn("y").SessionId;

            Assert.Equal("terminal-web01-term", id1);
            Assert.Equal("terminal-web01-term-2", id2);
            Assert.NotEqual(id1, id2);
        }
        finally
        {
            await first.DisposeAsync();
            await second.DisposeAsync();
            try { Directory.Delete(workspace, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task Server_password_is_redacted_in_work_log()
    {
        var workspace = Path.Combine(Path.GetTempPath(), "term-secret-" + Guid.NewGuid().ToString("N"));
        var vm = BuildVm();
        try
        {
            var store = vm.CreateTerminalWorkLog(Config(workspace))!;
            var turn = store.BeginTurn("配置密钥");
            turn.Calls.Add(new WorkLogToolCall("terminal_exec",
                new Dictionary<string, object?> { ["command"] = "echo SERVER_PASSWORD_SECRET" },
                true, false, true, 10, "SERVER_PASSWORD_SECRET"));
            turn.Succeeded = true;

            var path = await store.AppendTurnAsync(turn);
            var text = await File.ReadAllTextAsync(path!);
            Assert.DoesNotContain("SERVER_PASSWORD_SECRET", text);
            Assert.Contains("******", text);
        }
        finally
        {
            await vm.DisposeAsync();
            try { Directory.Delete(workspace, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task Change_note_tool_is_registered_only_when_enabled_with_work_log()
    {
        var workspace = Path.Combine(Path.GetTempPath(), "term-tool-" + Guid.NewGuid().ToString("N"));
        var vm = BuildVm();
        try
        {
            var store = vm.CreateTerminalWorkLog(Config(workspace));
            Assert.NotNull(store);

            var enabled = vm.CreateChangeNoteTool(Config(workspace), store);
            Assert.NotNull(enabled);
            Assert.Equal(OpsChangeNoteTool.ToolName, enabled!.Name);
            Assert.True(enabled.IsLocal); // 不计入终端 12 轮上限

            var disabled = vm.CreateChangeNoteTool(Config(workspace, changeNotes: false), store);
            Assert.Null(disabled);
            Assert.Null(vm.CreateChangeNoteTool(Config(workspace), null));
        }
        finally
        {
            await vm.DisposeAsync();
            try { Directory.Delete(workspace, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void Prompt_guidance_advertises_change_note_only_when_enabled()
    {
        var withTool = TerminalAiViewModel.ChangeArchiveGuidance(changeNoteEnabled: true);
        Assert.Contains("归档到运维工作日志", withTool);
        Assert.Contains("ops_change_note", withTool);
        Assert.Contains("一轮最多一次", withTool);

        var withoutTool = TerminalAiViewModel.ChangeArchiveGuidance(changeNoteEnabled: false);
        Assert.Contains("归档到运维工作日志", withoutTool);
        Assert.DoesNotContain("ops_change_note", withoutTool);
    }

    [Fact]
    public async Task Invalid_workspace_returns_null_without_throwing()
    {
        var vm = BuildVm();
        try
        {
            var cfg = new AgentConfig
            {
                WorkspaceDir = Path.Combine(Path.GetTempPath(), "no-such-root-" + Guid.NewGuid().ToString("N")),
                WorkLog = new AgentWorkLogConfig { Enabled = true, Dir = "\0invalid" }
            };
            // TryCreate 内部吞掉异常返回 null，不应阻断终端会话装配
            var store = vm.CreateTerminalWorkLog(cfg);
            Assert.Null(store);
        }
        finally
        {
            await vm.DisposeAsync();
        }
    }
}
