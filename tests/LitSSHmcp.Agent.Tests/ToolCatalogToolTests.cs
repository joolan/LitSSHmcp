using LitSSHmcp.Agent;
using Microsoft.Extensions.AI;
using ModelContextProtocol;
using Xunit;

namespace LitSSHmcp.Agent.Tests;

/// <summary>会话级 tool_catalog：只列真实注册工具、local_shell 开关、schema 查看与提示词守门。</summary>
public class ToolCatalogToolTests
{
    [Fact]
    public async Task Catalog_lists_only_registered_tools_and_hides_legacy_guide()
    {
        var tools = new IAgentTool[]
        {
            Fake("ssh_execute_command", "执行命令", group: "ssh", readOnly: false, destructive: true),
            Fake("ops_grep", "搜索工作区文件", local: true),
            Fake("mcp_usage_guide", "旧版指南", group: "guide"),
            Fake("mcp_self_check", "MCP 自检", group: "guide")
        };
        var hidden = new HashSet<string>(StringComparer.Ordinal) { "mcp_usage_guide" };
        var catalog = ToolCatalogTool.Create(tools, hidden);
        Assert.True(catalog.ReadOnly);
        Assert.Equal(ToolCatalogTool.ToolName, catalog.Name);

        var text = Text(await catalog.InvokeAsync(Args(), default));
        Assert.Contains("ssh_execute_command", text);
        Assert.Contains("ops_grep", text);
        Assert.Contains("[local, 只读]", text);
        Assert.DoesNotContain("mcp_usage_guide", text);
        Assert.Contains("mcp_self_check", text);
    }

    [Fact]
    public async Task Disabled_local_shell_is_not_injected_into_catalog()
    {
        var withShell = new[] { Fake("ops_doc_read", "读文档", local: true), Fake("local_shell", "本机终端", local: true, readOnly: false) };
        var withoutShell = new[] { Fake("ops_doc_read", "读文档", local: true) };
        var hidden = new HashSet<string>(StringComparer.Ordinal);

        var enabledText = Text(await ToolCatalogTool.Create(withShell, hidden).InvokeAsync(Args(), default));
        var disabledText = Text(await ToolCatalogTool.Create(withoutShell, hidden).InvokeAsync(Args(), default));

        Assert.Contains("local_shell", enabledText);
        Assert.DoesNotContain("local_shell", disabledText);
    }

    [Fact]
    public async Task Schema_and_query_filters_work()
    {
        var tools = new IAgentTool[]
        {
            Fake("ssh_execute_command", "执行命令", group: "ssh", readOnly: false, destructive: true),
            Fake("docker_query", "容器查询", group: "docker")
        };
        var catalog = ToolCatalogTool.Create(tools, new HashSet<string>(StringComparer.Ordinal));

        var schema = Text(await catalog.InvokeAsync(Args(("detail", "schema"), ("name", "docker_query")), default));
        Assert.Contains("docker_query", schema);
        Assert.Contains("schema:", schema);
        Assert.Contains("type", schema);

        var filtered = Text(await catalog.InvokeAsync(Args(("group", "docker")), default));
        Assert.Contains("docker_query", filtered);
        Assert.DoesNotContain("ssh_execute_command", filtered);

        var rejected = Text(await catalog.InvokeAsync(Args(("detail", "schema"), ("name", "not_a_tool")), default));
        Assert.Contains("不可用工具", rejected);
    }

    [Fact]
    public void Prompt_mentions_catalog_only_when_session_has_it()
    {
        var withCatalog = SystemPromptBuilder.Build(null, null, null, toolCatalogTools: true);
        var withoutCatalog = SystemPromptBuilder.Build(null, null, null);
        Assert.Contains("tool_catalog", withCatalog);
        Assert.DoesNotContain("tool_catalog", withoutCatalog);
    }

    [Fact]
    public void Runtime_hides_legacy_guide_and_registers_catalog()
    {
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "LitSSHmcp.Agent", "AgentRuntime.cs"));
        Assert.Contains("ToolCatalogTool.Create(tools, hiddenForModel)", source);
        Assert.Contains("\"mcp_usage_guide\"", source);
        Assert.Contains("modelHiddenTools: hiddenForModel", source);
    }

    private static IAgentTool Fake(string name, string description, string? group = null,
        bool readOnly = true, bool destructive = false, bool local = false)
    {
        var function = new LocalFunction(name, description, "{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"string\"}}}",
            _ => "ok");
        return new FakeTool(function, readOnly, destructive, group, local);
    }

    private static Dictionary<string, object?> Args(params (string Key, object? Value)[] pairs)
    {
        var dict = new Dictionary<string, object?>();
        foreach (var (key, value) in pairs)
            dict[key] = value;
        return dict;
    }

    private static string Text(object? value) => value?.ToString() ?? string.Empty;

    private sealed class FakeTool : IAgentTool
    {
        private readonly AIFunction _function;
        public FakeTool(AIFunction function, bool readOnly, bool destructive, string? group, bool local)
        {
            _function = function;
            ReadOnly = readOnly;
            Destructive = destructive;
            ToolGroup = group;
            IsLocal = local;
        }
        public string Name => _function.Name;
        public bool Destructive { get; }
        public bool ReadOnly { get; }
        public string? ToolGroup { get; }
        public bool IsLocal { get; }
        public AITool Tool => _function;
        public Task<object?> InvokeAsync(IDictionary<string, object?>? arguments, CancellationToken ct) =>
            Task.FromResult<object?>("ok");
    }
}
