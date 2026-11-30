using System.Text.Json;
using System.Xml.Linq;

namespace LitSSHmcp.Core.Services.Sql;

/// <summary>执行计划树的一个节点（用于可视化展示）。</summary>
public sealed class SqlPlanNode
{
    public string Name { get; init; } = string.Empty;
    public string Detail { get; init; } = string.Empty;
    public IReadOnlyList<SqlPlanNode> Children { get; init; } = Array.Empty<SqlPlanNode>();
}

/// <summary>
/// 解析 PostgreSQL <c>EXPLAIN (FORMAT JSON)</c> 的输出为计划树。
/// 输入形如 <c>[{ "Plan": { "Node Type": "Seq Scan", ..., "Plans": [ ... ] } }]</c>。
/// </summary>
public static class SqlPlanParser
{
    public static IReadOnlyList<SqlPlanNode> ParsePostgresJson(string? json)
    {
        var list = new List<SqlPlanNode>();
        if (string.IsNullOrWhiteSpace(json))
            return list;

        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement plan;
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                if (root.GetArrayLength() == 0)
                    return list;
                var first = root[0];
                plan = first.ValueKind == JsonValueKind.Object && first.TryGetProperty("Plan", out var p) ? p : first;
            }
            else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("Plan", out var p2))
            {
                plan = p2;
            }
            else
            {
                plan = root;
            }

            if (plan.ValueKind == JsonValueKind.Object)
                list.Add(Build(plan));
        }
        catch
        {
            // 非法 JSON：返回空
        }
        return list;
    }

    private static SqlPlanNode Build(JsonElement node)
    {
        string Get(string key) => node.TryGetProperty(key, out var v)
            ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : v.ToString()
            : string.Empty;

        var type = Get("Node Type");
        var relation = Get("Relation Name");
        var index = Get("Index Name");
        var subplan = Get("Subplan Name");
        var cost = Get("Total Cost");
        var rows = Get("Plan Rows");
        var actual = Get("Actual Total Time");

        var name = type;
        if (!string.IsNullOrEmpty(relation))
            name += "  " + relation;
        if (!string.IsNullOrEmpty(index))
            name += " [" + index + "]";
        if (!string.IsNullOrEmpty(subplan))
            name = subplan + " → " + name;

        var detail = $"cost={cost}  rows={rows}";
        if (!string.IsNullOrEmpty(actual))
            detail += $"  actual={actual}ms";

        var children = new List<SqlPlanNode>();
        if (node.TryGetProperty("Plans", out var plans) && plans.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in plans.EnumerateArray())
                if (child.ValueKind == JsonValueKind.Object)
                    children.Add(Build(child));
        }

        return new SqlPlanNode { Name = name, Detail = detail, Children = children };
    }

    /// <summary>
    /// 解析 SQL Server <c>SET SHOWPLAN_XML ON</c> 的输出为计划树。
    /// ShowplanXML 的逻辑算子是 <c>RelOp</c>（含 PhysicalOp/LogicalOp/EstimateTotalRows），
    /// 子节点嵌在 <c>RelOpList</c> 中；命名空间用 LocalName 匹配以兼容不同 SQL Server 版本。
    /// </summary>
    public static IReadOnlyList<SqlPlanNode> ParseSqlServerXml(string? xml)
    {
        var list = new List<SqlPlanNode>();
        if (string.IsNullOrWhiteSpace(xml))
            return list;

        try
        {
            var doc = XDocument.Parse(xml);
            foreach (var relOp in doc.Descendants().Where(e => e.Name.LocalName == "RelOp"))
            {
                // 只取顶层 RelOp：嵌套的 RelOp 由 BuildSqlServerNode 递归处理
                if (relOp.Ancestors().Any(a => a.Name.LocalName == "RelOp"))
                    continue;
                list.Add(BuildSqlServerNode(relOp));
            }
        }
        catch
        {
            // 非法 XML：返回空
        }
        return list;
    }

    private static SqlPlanNode BuildSqlServerNode(XElement relOp)
    {
        string Attr(string name) => relOp.Attributes()
            .FirstOrDefault(a => a.Name.LocalName == name)?.Value ?? string.Empty;

        // ShowplanXML 的估算值位置随版本变化：可能在 RelOp 自身属性、
        // RunTimeCountersPerThread 属性，或 <EstimateRows Value="..."/> 子元素。全部兼容。
        string Estimate(string name)
        {
            var own = Attr(name);
            if (!string.IsNullOrEmpty(own)) return own;
            var descendant = relOp.Descendants()
                .SelectMany(e => e.Attributes())
                .FirstOrDefault(a => a.Name.LocalName == name)?.Value;
            if (!string.IsNullOrEmpty(descendant)) return descendant!;
            return relOp.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == name)?
                .Attributes().FirstOrDefault(a => a.Name.LocalName == "Value")?.Value ?? string.Empty;
        }

        var physical = Attr("PhysicalOp");
        var logical = Attr("LogicalOp");
        var name = string.IsNullOrEmpty(physical) ? logical : physical;
        if (!string.IsNullOrEmpty(logical) && !string.Equals(physical, logical, StringComparison.OrdinalIgnoreCase))
            name += "  (" + logical + ")";

        var rows = Estimate("EstimateRows");
        var cost = Estimate("EstimatedTotalSubtreeCost");
        var detail = $"rows={rows}  cost={cost}";

        var children = new List<SqlPlanNode>();
        var relOpList = relOp.Elements().FirstOrDefault(e => e.Name.LocalName == "RelOpList");
        if (relOpList is not null)
            foreach (var child in relOpList.Elements().Where(e => e.Name.LocalName == "RelOp"))
                children.Add(BuildSqlServerNode(child));

        return new SqlPlanNode { Name = name, Detail = detail, Children = children };
    }
}
