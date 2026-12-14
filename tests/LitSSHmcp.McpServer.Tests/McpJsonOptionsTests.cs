using System.Text.Json;
using LitSSHmcp.McpServer.Services;
using Xunit;

namespace LitSSHmcp.McpServer.Tests;

/// <summary>
/// MCP 工具序列化的中文可读性：SDK 默认选项会把中文转义成 ……，
/// 所有 WithTools 必须改传 McpJsonOptions.Relaxed（宽松编码，中文原样输出）。
/// </summary>
public class McpJsonOptionsTests
{
    [Fact]
    public void Relaxed_options_do_not_escape_chinese()
    {
        var dto = new SnapshotDto { Success = true, ServerName = "测试服务器", Hint = "提示：中文不转义" };
        var json = JsonSerializer.Serialize(dto, typeof(SnapshotDto), McpJsonOptions.Relaxed);

        Assert.Contains("测试服务器", json);
        Assert.Contains("提示：中文不转义", json);
        Assert.DoesNotContain("\\u6D4B", json);   // 测 的转义形式
        Assert.DoesNotContain("\\u63D0", json);   // 提 的转义形式
    }

    [Fact]
    public void Relaxed_options_still_deserialize_numbers_from_string()
    {
        // SDK 默认行为（AllowReadingFromString）必须保留：模型常把数字参数传成字符串
        var dto = JsonSerializer.Deserialize<SnapshotDto>("{\"snapshotId\":\"42\"}", McpJsonOptions.Relaxed);
        Assert.NotNull(dto);
        Assert.Equal(42, dto!.SnapshotId);
    }

    [Fact]
    public void Every_WithTools_call_passes_relaxed_options()
    {
        var root = FindRepoRoot();
        var program = File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.McpServer", "Program.cs"));

        var calls = System.Text.RegularExpressions.Regex.Matches(program, @"\.WithTools<[A-Za-z0-9_]+>\(");
        Assert.NotEmpty(calls);
        foreach (System.Text.RegularExpressions.Match call in calls)
        {
            var lineStart = program.LastIndexOf('\n', call.Index) + 1;
            var lineEnd = program.IndexOf('\n', call.Index);
            var line = program[lineStart..(lineEnd < 0 ? program.Length : lineEnd)];
            Assert.Contains("McpJsonOptions.Relaxed", line);
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null &&
               !File.Exists(Path.Combine(dir.FullName, "LitSSHmcp.slnx")) &&
               !File.Exists(Path.Combine(dir.FullName, "LitSSHmcp.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("repo root not found");
    }
}
