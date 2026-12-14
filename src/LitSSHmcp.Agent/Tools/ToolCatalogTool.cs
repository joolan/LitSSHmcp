using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LitSSHmcp.Core.Models;
using Microsoft.Extensions.AI;

namespace LitSSHmcp.Agent;

/// <summary>
/// 会话级工具目录（由 MCP <c>mcp_usage_guide</c> 升级而来）：只列出**当前会话实际注册且对模型可见**的工具。
/// <para>
/// - <c>detail=catalog</c>（默认）：名称 + 分组 + 一句话用途 + 只读/写标记，并附按会话裁剪的意图路由；
/// - <c>detail=schema</c>：传 <c>name</c> 返回该工具的完整参数 schema（inspect 层）；
/// - <c>detail=full</c>：返回筛选后工具的完整定义（有上限）。
/// </para>
/// 不持有静态工具清单：<c>local_shell</c> 等由配置开关控制的工具只有在本次会话真的注册时才会出现。
/// </summary>
public static class ToolCatalogTool
{
    public const string ToolName = "tool_catalog";

    private const int MaxCatalogLines = 120;
    private const int MaxFullTools = 12;
    private const int MaxDescriptionChars = 110;

    private static readonly Regex BacktickToken = new("`([^`]+)`", RegexOptions.Compiled);

    public static IAgentTool Create(IEnumerable<IAgentTool> tools, IReadOnlySet<string> hiddenFromModel)
    {
        var visible = tools
            .Where(t => !hiddenFromModel.Contains(t.Name))
            .Where(t => !string.Equals(t.Name, ToolName, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        var function = new LocalFunction(
            ToolName,
            "当前会话工具目录：列出本会话真实可用的 MCP/本地工具与意图路由；detail=schema 传 name 查看单个工具完整参数。" +
            "未启用的工具（如关闭的本机终端）不会出现在这里；只调用本目录列出的工具。",
            "{\"type\":\"object\",\"properties\":{" +
            "\"detail\":{\"type\":\"string\",\"enum\":[\"catalog\",\"schema\",\"full\"],\"description\":\"catalog=目录(默认), schema=单个工具完整参数, full=筛选后工具的完整定义(有上限)\"}," +
            "\"query\":{\"type\":\"string\",\"description\":\"按工具名/描述/分组过滤的关键字（大小写不敏感）\"}," +
            "\"group\":{\"type\":\"string\",\"description\":\"按分组过滤，如 ssh/docker/local/workspace；local=本地工具\"}," +
            "\"name\":{\"type\":\"string\",\"description\":\"detail=schema 时必填：工具名\"}" +
            "}}",
            args => Invoke(visible, args));

        return new LocalAgentTool(function, readOnly: true);
    }

    private static string Invoke(IReadOnlyList<IAgentTool> visible, IDictionary<string, object?> args)
    {
        var detail = (ArgumentReader.ReadString(args, "detail") ?? "catalog").Trim().ToLowerInvariant();
        var query = (ArgumentReader.ReadString(args, "query") ?? string.Empty).Trim();
        var group = (ArgumentReader.ReadString(args, "group") ?? string.Empty).Trim();
        var name = (ArgumentReader.ReadString(args, "name") ?? string.Empty).Trim();

        if (detail == "schema")
        {
            if (name.Length == 0)
                return "错误: detail=schema 时必须传 name";
            var target = visible.FirstOrDefault(t =>
                string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
            if (target is null)
                return $"错误: 本会话不可用工具 {name}；先用 tool_catalog 查正确名称";
            return Describe(target, includeSchema: true);
        }

        if (detail is not ("catalog" or "full"))
            return "错误: detail 仅支持 catalog/schema/full";

        var filtered = Filter(visible, query, group);
        if (filtered.Count == 0)
            return $"(无匹配) query={query}, group={group}; 本会话共 {visible.Count} 个可用工具";

        var sb = new StringBuilder();
        sb.AppendLine($"[tool_catalog] 本会话可用工具 {visible.Count} 个，当前列出 {filtered.Count} 个（{detail}）");
        AppendRoutes(sb, filtered);
        sb.AppendLine();
        sb.AppendLine("## 工具目录");

        if (detail == "full" && filtered.Count > MaxFullTools)
        {
            sb.AppendLine($"(full 模式最多展示 {MaxFullTools} 个，请用 query/group 缩小范围或用 detail=schema 精确查看)");
            filtered = filtered.Take(MaxFullTools).ToList();
        }

        var lines = 0;
        foreach (var tool in filtered)
        {
            if (lines++ >= MaxCatalogLines)
            {
                sb.AppendLine($"...(已截断，共 {filtered.Count} 个；请用 query/group 缩小范围)");
                break;
            }
            sb.AppendLine(Describe(tool, includeSchema: detail == "full"));
        }
        return sb.ToString().TrimEnd();
    }

    private static List<IAgentTool> Filter(IReadOnlyList<IAgentTool> tools, string query, string group)
    {
        IEnumerable<IAgentTool> result = tools;
        if (group.Length > 0)
        {
            result = result.Where(t =>
                string.Equals(DisplayGroup(t), group, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t.ToolGroup, group, StringComparison.OrdinalIgnoreCase));
        }
        if (query.Length > 0)
        {
            result = result.Where(t =>
                t.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (t.Tool as AIFunction)?.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) == true ||
                DisplayGroup(t).Contains(query, StringComparison.OrdinalIgnoreCase));
        }
        return result.OrderBy(t => DisplayGroup(t), StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void AppendRoutes(StringBuilder sb, IReadOnlyList<IAgentTool> visible)
    {
        var names = visible.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        sb.AppendLine("## 意图路由(按本会话裁剪)");
        sb.AppendLine("- 不确定用哪个工具 → tool_catalog；需要完整参数 → tool_catalog(detail=\"schema\", name=...)");
        foreach (var route in ToolRoutingCatalog.Routes)
        {
            var referenced = BacktickToken.Matches(route.Tools)
                .Select(m => m.Groups[1].Value)
                .Select(v => v.Split('(')[0].Trim())
                .Where(names.Contains)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (referenced.Length == 0)
                continue;
            sb.AppendLine($"- {route.Intent} → {string.Join("、", referenced)}" +
                          (string.IsNullOrWhiteSpace(route.Note) ? "" : $"（{route.Note}）"));
        }
    }

    private static string Describe(IAgentTool tool, bool includeSchema)
    {
        var function = tool.Tool as AIFunction;
        var description = function?.Description ?? string.Empty;
        if (description.Length > MaxDescriptionChars)
            description = description[..MaxDescriptionChars] + "…";
        var risk = tool.Destructive ? "写/高危" : tool.ReadOnly ? "只读" : "写";
        var sb = new StringBuilder();
        sb.AppendLine($"- {tool.Name} [{DisplayGroup(tool)}, {risk}] {description}");
        if (includeSchema)
        {
            var schema = function?.JsonSchema.ToString() ?? "{}";
            sb.AppendLine("  schema: " + CompactJson(schema));
        }
        return sb.ToString().TrimEnd();
    }

    private static string DisplayGroup(IAgentTool tool) =>
        tool.IsLocal ? "local" : tool.ToolGroup ?? "mcp";

    private static string CompactJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return JsonSerializer.Serialize(doc.RootElement);
        }
        catch (JsonException)
        {
            return json;
        }
    }
}
