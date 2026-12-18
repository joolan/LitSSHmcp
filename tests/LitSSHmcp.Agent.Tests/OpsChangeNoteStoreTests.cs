using LitSSHmcp.Core.Models;
using Microsoft.Extensions.AI;
using Xunit;

namespace LitSSHmcp.Agent.Tests;

public class OpsChangeNoteStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "litssh-change-note-" + Guid.NewGuid().ToString("N"));
    private readonly OpsChangeNoteStore _store;

    public OpsChangeNoteStoreTests()
    {
        _store = new OpsChangeNoteStore(_root,
            textRedactor: text => text.Replace("SERVER_SECRET", "******", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Note_is_appended_with_server_and_terminal_sections()
    {
        var path = await _store.AppendAsync("web01", "生产网关", "web01-term-2",
            "重启 nginx 加载新配置", "upstream 变更需重载", "cp api.conf.bak api.conf && systemctl reload nginx", "nginx / 80/tcp");

        Assert.NotNull(path);
        Assert.True(File.Exists(path));
        Assert.Equal(_store.GetDailyPath(DateTime.Now), path);
        var text = await File.ReadAllTextAsync(path!);
        Assert.Contains("生产网关 (serverId=web01)", text);
        Assert.Contains("终端 web01-term-2", text);
        Assert.Contains("变更摘要: 重启 nginx 加载新配置", text);
        Assert.Contains("决策理由: upstream 变更需重载", text);
        Assert.Contains("回滚方案: cp api.conf.bak api.conf", text);
        Assert.Contains("关联资产: nginx / 80/tcp", text);
        Assert.Contains($"worklogs/{DateTime.Now:yyyy}/{DateTime.Now:yyyy-MM-dd}.md", text);
    }

    [Fact]
    public async Task Multiple_servers_and_terminals_are_distinguished()
    {
        await _store.AppendAsync("web01", "生产网关", "web01-term", "变更一", null, null, null);
        await _store.AppendAsync("web01", "生产网关", "web01-term-2", "变更二", null, null, null);
        await _store.AppendAsync("db01", "数据库", "db01-term", "变更三", null, null, null);

        var text = await File.ReadAllTextAsync(_store.GetDailyPath(DateTime.Now));
        Assert.Contains("web01-term-2", text);
        Assert.Contains("serverId=db01", text);
        Assert.Contains("变更一", text);
        Assert.Contains("变更二", text);
        Assert.Contains("变更三", text);
    }

    [Fact]
    public async Task Fields_are_flattened_redacted_and_clipped()
    {
        var longReason = new string('长', 700);
        await _store.AppendAsync("web01", "生产网关", "web01-term",
            "摘要\n第二行", "SERVER_SECRET\n" + longReason, null, null);

        var text = await File.ReadAllTextAsync(_store.GetDailyPath(DateTime.Now));
        Assert.DoesNotContain("SERVER_SECRET", text);
        Assert.Contains("******", text);
        Assert.DoesNotContain("\n第二行", text);           // 单换行被折叠，避免碎行
        Assert.Contains("…", text);                         // 超长字段被截断
    }

    [Fact]
    public async Task Empty_summary_is_rejected_without_creating_file()
    {
        var path = await _store.AppendAsync("web01", "生产网关", "web01-term", "   ", null, null, null);

        Assert.Null(path);
        Assert.False(File.Exists(_store.GetDailyPath(DateTime.Now)));
    }

    [Fact]
    public void Tool_schema_has_no_path_parameter_and_is_local()
    {
        var tool = OpsChangeNoteTool.Create(_store, "web01", "生产网关", "web01-term-2");

        Assert.Equal(OpsChangeNoteTool.ToolName, tool.Name);
        Assert.True(tool.IsLocal);
        Assert.False(tool.ReadOnly);
        Assert.False(tool.Destructive);
        var schema = ((AIFunction)tool.Tool).JsonSchema.GetRawText();
        Assert.DoesNotContain("\"path\"", schema);
        Assert.Contains("\"summary\"", schema);
        Assert.Contains("\"rollback\"", schema);
    }

    [Fact]
    public async Task Tool_invoke_writes_note_and_missing_summary_returns_error()
    {
        var tool = OpsChangeNoteTool.Create(_store, "web01", "生产网关", "web01-term-2");

        var bad = await tool.InvokeAsync(new Dictionary<string, object?> { ["summary"] = "" }, default);
        Assert.Contains("必填", bad!.ToString());

        var ok = await tool.InvokeAsync(new Dictionary<string, object?>
        {
            ["summary"] = "调整超时",
            ["reason"] = "接口偶发慢",
            ["rollback"] = "恢复原超时值",
            ["asset"] = "api 服务"
        }, default);
        Assert.Contains("已归档", ok!.ToString());
        Assert.Contains("变更摘要: 调整超时", await File.ReadAllTextAsync(_store.GetDailyPath(DateTime.Now)));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* ignore */ }
    }
}
