using LitSSHmcp.Agent;
using LitSSHmcp.Core.Models;
using Xunit;

namespace LitSSHmcp.Agent.Tests;

/// <summary>
/// 工具面隔离守门：<c>ops_change_note</c> 是终端 AI 助手专属的本地工具，
/// 不得混入主助手（AgentRuntime / LocalToolCatalog profile）或 MCP 工具面。
/// 防止后续维护者"顺手"把它加进主助手装配，导致工具面膨胀与归属语义丢失。
/// </summary>
public class TerminalOnlyToolGuardTests
{
    private const string ToolName = "ops_change_note";

    /// <summary>资产层断言：主助手的本地工具目录各集合都不含该工具。</summary>
    [Fact]
    public void Change_note_is_absent_from_all_main_agent_local_catalogs()
    {
        Assert.DoesNotContain(ToolName, LocalToolCatalog.HiddenFromModel);
        Assert.DoesNotContain(ToolName, LocalToolCatalog.DiagnoseVisible);
        Assert.DoesNotContain(ToolName, LocalToolCatalog.AssetsVisible);
        Assert.DoesNotContain(ToolName, LocalToolCatalog.ChatVisible);
        Assert.DoesNotContain(ToolName, LocalToolCatalog.OpsVisible);
        Assert.DoesNotContain(ToolName, AgentRuntime.ModelHiddenLocalToolNames);
        Assert.False(LocalToolCatalog.IsHiddenFromModel(ToolName));
        // Auto/Change 为"默认放行所有本地工具"的宽松 profile，不作隔离判据；
        // 真正收口的四类白名单 profile 必须全部拒绝该工具。
        foreach (var profile in new[]
                 {
                     AgentToolProfile.Diagnose, AgentToolProfile.Assets,
                     AgentToolProfile.Chat, AgentToolProfile.Ops
                 })
            Assert.False(LocalToolCatalog.AllowsLocal(ToolName, profile));
    }

    /// <summary>源码守门：AgentRuntime 的装配代码不得创建/注册 ops_change_note。</summary>
    [Fact]
    public void AgentRuntime_does_not_register_change_note_tool()
    {
        var runtime = ReadSource("src", "LitSSHmcp.Agent", "AgentRuntime.cs");
        Assert.DoesNotContain("OpsChangeNote", runtime, StringComparison.Ordinal);
        Assert.DoesNotContain(ToolName, runtime, StringComparison.Ordinal);
    }

    /// <summary>源码守门：本地工具目录与系统提示词路由都不得提及该工具。</summary>
    [Fact]
    public void Main_agent_catalog_and_prompt_do_not_reference_change_note_tool()
    {
        var catalog = ReadSource("src", "LitSSHmcp.Agent", "LocalToolCatalog.cs");
        var composer = ReadSource("src", "LitSSHmcp.Agent", "Prompt", "PromptComposer.cs");
        Assert.DoesNotContain(ToolName, catalog, StringComparison.Ordinal);
        Assert.DoesNotContain(ToolName, composer, StringComparison.Ordinal);
    }

    /// <summary>正向确认：该工具的创建点只存在于终端 AI 助手 ViewModel 一处。</summary>
    [Fact]
    public void Change_note_tool_is_created_only_by_terminal_assistant()
    {
        var root = FindRepoRoot();
        var creators = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => File.ReadAllText(f).Contains("CreateChangeNoteTool(", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .ToArray();

        Assert.Equal(new[] { "TerminalAiViewModel.cs" }, creators);
    }

    private static string ReadSource(params string[] segments)
    {
        var parts = new string[segments.Length + 1];
        parts[0] = FindRepoRoot();
        Array.Copy(segments, 0, parts, 1, segments.Length);
        return File.ReadAllText(Path.Combine(parts));
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LitSSHmcp.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("未找到仓库根目录(含 LitSSHmcp.slnx)");
    }
}
