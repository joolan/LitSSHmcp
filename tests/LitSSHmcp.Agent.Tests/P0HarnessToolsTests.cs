using LitSSHmcp.Agent;
using LitSSHmcp.Core.Models;
using Xunit;

namespace LitSSHmcp.Agent.Tests;

/// <summary>P0 本地 Harness 原语：检索、精确编辑、确定性 Hook、证据/幂等的守门测试。</summary>
public class P0HarnessToolsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "litssh-p0-" + Guid.NewGuid().ToString("N"));
    private readonly string _ws;

    public P0HarnessToolsTests()
    {
        _ws = Path.Combine(_root, "ws");
        Directory.CreateDirectory(_ws);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* 测试临时目录清理失败不影响断言 */ }
    }

    [Fact]
    public async Task Glob_and_grep_search_workspace_tree_with_path_guard()
    {
        await File.WriteAllTextAsync(Path.Combine(_ws, "a.cs"), "class A {}\n");
        Directory.CreateDirectory(Path.Combine(_ws, "sub"));
        await File.WriteAllTextAsync(Path.Combine(_ws, "sub", "b.cs"), "class B {}\nneedle here\n");

        var tools = SearchTools.Create(_ws, null);
        var glob = tools.Single(t => t.Name == "ops_glob");
        var grep = tools.Single(t => t.Name == "ops_grep");
        Assert.All(tools, t => Assert.True(t.ReadOnly));
        Assert.All(tools, t => Assert.True(t.IsLocal));

        var globText = Text(await glob.InvokeAsync(Args(("pattern", "**/*.cs")), default));
        Assert.Contains("a.cs", globText);
        Assert.Contains("sub/b.cs", globText);

        var grepText = Text(await grep.InvokeAsync(Args(("pattern", "needle"), ("context", 1)), default));
        Assert.Contains("sub/b.cs", grepText);
        Assert.Contains(":2: needle here", grepText);

        Assert.Contains("错误", Text(await glob.InvokeAsync(Args(("pattern", "**"), ("path", "..")), default)));
        Assert.Contains("错误", Text(await grep.InvokeAsync(Args(("pattern", "a"), ("path", "..")), default)));
    }

    [Fact]
    public async Task Doc_read_supports_line_numbers_and_range()
    {
        await File.WriteAllTextAsync(Path.Combine(_ws, "doc.md"), "line-0\nline-1\nline-2\n");
        var read = WorkspaceTools.Create(_ws).Single(t => t.Name == "ops_doc_read");
        var text = Text(await read.InvokeAsync(Args(
            ("path", "doc.md"), ("offset", 1), ("limit", 1), ("withLineNumbers", true)), default));

        Assert.Contains("2\tline-1", text);
        Assert.DoesNotContain("1\tline-0", text);
        Assert.Contains("offset=1", text);
    }

    [Fact]
    public async Task Edit_validates_expected_count_and_supports_dry_run()
    {
        var file = Path.Combine(_ws, "target.txt");
        await File.WriteAllTextAsync(file, "a\na\nb\n");
        var edit = EditTools.Create(_ws, null);
        var edits = "[{\"find\":\"a\",\"replace\":\"A\",\"expected\":2}]";

        var dry = Text(await edit.InvokeAsync(Args(("path", "target.txt"), ("edits", edits), ("dryRun", true)), default));
        Assert.Contains("DRY RUN", dry);
        Assert.Equal("a\na\nb\n", await File.ReadAllTextAsync(file));

        var bad = Text(await edit.InvokeAsync(Args(("path", "target.txt"),
            ("edits", "[{\"find\":\"a\",\"replace\":\"A\",\"expected\":3}]")), default));
        Assert.Contains("未修改", bad);
        Assert.Equal("a\na\nb\n", await File.ReadAllTextAsync(file));

        var applied = Text(await edit.InvokeAsync(Args(("path", "target.txt"), ("edits", edits)), default));
        Assert.Contains("已更新", applied);
        Assert.Equal("A\nA\nb\n", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task Edit_context_mismatch_leaves_file_untouched()
    {
        var file = Path.Combine(_ws, "ctx.txt");
        await File.WriteAllTextAsync(file, "head\nvalue\ntail\n");
        var edit = EditTools.Create(_ws, null);
        var edits = "[{\"find\":\"value\",\"replace\":\"CHANGED\",\"expected\":1,\"contextBefore\":\"WRONG\"}]";

        var text = Text(await edit.InvokeAsync(Args(("path", "ctx.txt"), ("edits", edits)), default));
        Assert.Contains("上下文校验失败", text);
        Assert.Equal("head\nvalue\ntail\n", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task Hooks_deny_blocks_and_unknown_action_fails_closed()
    {
        var policy = AgentHookPolicy.FromJson("""
            {"version":1,"rules":[
              {"id":"r1","tool":"ops_doc_write","event":"pre","action":"deny","message":"禁止写文档"}
            ]}
            """);
        var engine = new AgentHookEngine(policy);
        var tool = WorkspaceTools.Create(_ws).Single(t => t.Name == "ops_doc_write");

        var denied = engine.EvaluatePre("ops_doc_write", Args(("content", "x")), tool);
        Assert.True(denied.Blocked);
        Assert.Contains("禁止写文档", denied.Message);

        var unknown = AgentHookPolicy.FromJson("""
            {"version":1,"rules":[{"id":"r2","tool":"*","event":"pre","action":"something"}]}
            """);
        Assert.True(new AgentHookEngine(unknown).EvaluatePre("ops_doc_read", null, null).Blocked);
    }

    [Fact]
    public void Hooks_require_evidence_and_postcheck_and_version_guard()
    {
        var policy = AgentHookPolicy.FromJson("""
            {"version":1,"rules":[
              {"id":"e1","tool":"ops_diagnosis_write","event":"pre","action":"require_evidence","argumentKey":"evidenceIds"},
              {"id":"p1","tool":"ssh_execute_command","event":"pre","action":"require_postcheck","postTool":"ssh_snapshot_diff"}
            ]}
            """);
        var engine = new AgentHookEngine(policy);

        Assert.True(engine.EvaluatePre("ops_diagnosis_write", Args(("evidenceIds", "")), null).Blocked);
        Assert.False(engine.EvaluatePre("ops_diagnosis_write", Args(("evidenceIds", "ev_123")), null).Blocked);

        var post = engine.EvaluatePre("ssh_execute_command", null, null);
        Assert.False(post.Blocked);
        Assert.Equal("ssh_snapshot_diff", post.RequiredPostTool);

        Assert.Throws<InvalidOperationException>(() => AgentHookPolicy.FromJson("""{"version":2,"rules":[]}"""));
    }

    [Fact]
    public async Task Evidence_ledger_binds_real_ids_and_deduplicates_writes()
    {
        var ledger = new EvidenceLedger();
        using (ledger.BeginScope())
        {
            Assert.Same(ledger, EvidenceLedger.Current);
            var record = ledger.Record("ssh_execute_command", "call-1", true);
            Assert.StartsWith("ev_", record.Id);
            Assert.True(ledger.Contains(record.Id));
            Assert.Empty(ledger.InvalidIds(new[] { record.Id }));
            Assert.Single(ledger.InvalidIds(new[] { "ev_fake" }));

            ledger.MarkUnverified("call-1");
            Assert.Single(ledger.InvalidIds(new[] { record.Id }));

            var args = Args(("command", "uptime"), ("serverId", "web01"));
            var key1 = EvidenceLedger.ComputeKey("ssh_execute_command", "k1", args);
            var key2 = EvidenceLedger.ComputeKey("ssh_execute_command", "k1",
                Args(("serverId", "web01"), ("command", "uptime")));
            var key3 = EvidenceLedger.ComputeKey("ssh_execute_command", "k1",
                Args(("command", "reboot"), ("serverId", "web01")));
            Assert.Equal(key1, key2);
            Assert.NotEqual(key1, key3);

            ledger.RecordIdempotent(key1, "首次结果");
            Assert.True(ledger.TryGetIdempotent(key1, out var cached));
            Assert.Equal("首次结果", cached);

            var diagnosis = DiagnosisTools.Create(null);
            var rejected = Text(await diagnosis.InvokeAsync(Args(
                ("mode", "change"), ("title", "t"), ("verification", "ok"), ("rollback", "none"),
                ("evidenceIds", "ev_fake")), default));
            Assert.Contains("不存在/失败/未验证", rejected);
        }
        Assert.Null(EvidenceLedger.Current);
    }

    [Fact]
    public void New_local_tools_are_registered_in_profiles()
    {
        foreach (var name in new[] { "ops_glob", "ops_grep", "ops_edit" })
        {
            Assert.True(LocalToolCatalog.AllowsLocal(name, AgentToolProfile.Auto));
            Assert.True(LocalToolCatalog.AllowsLocal(name, AgentToolProfile.Ops));
            Assert.False(LocalToolCatalog.IsHiddenFromModel(name));
        }
        Assert.True(LocalToolCatalog.AllowsLocal("ops_glob", AgentToolProfile.Chat));
        Assert.True(LocalToolCatalog.AllowsLocal("ops_grep", AgentToolProfile.Diagnose));
        Assert.False(LocalToolCatalog.AllowsLocal("ops_edit", AgentToolProfile.Chat));
    }

    private static Dictionary<string, object?> Args(params (string Key, object? Value)[] pairs)
    {
        var dict = new Dictionary<string, object?>();
        foreach (var (key, value) in pairs)
            dict[key] = value;
        return dict;
    }

    private static string Text(object? value) => value?.ToString() ?? string.Empty;
}
