using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Datasource;
using LitSSHmcp.Core.Services.Sql;

namespace LitSSHmcp.App.ViewModels;

/// <summary>
/// SQL Server 执行计划展示：驱动层已用 SET SHOWPLAN_XML 取回 XML 文本，
/// 这里解析为计划树并复用工作台既有的计划 tab。从主 VM 拆出以守结构行数预算。
/// </summary>
public sealed partial class DbWorkbenchViewModel
{
    /// <summary>SQL Server 主版本号缓存（10=2008，11=2012）；null 表示探测失败，按旧版兼容处理。</summary>
    private readonly Dictionary<string, int?> _sqlServerMajorVersions = new(StringComparer.Ordinal);

    /// <summary>SQL Server 2008(10.x) 及更早不支持 OFFSET…FETCH；探测失败时按旧版兼容处理。</summary>
    private async Task<bool> UsesLegacySqlServerPagingAsync(DataSourceConfig ds)
    {
        if (!SqlDialect.IsSqlServer(ds.Type))
            return false;

        var key = string.Join("|", ds.Id, ds.Host, ds.Port, ds.InstanceName, ds.Username);
        if (!_sqlServerMajorVersions.TryGetValue(key, out var major))
        {
            major = _registry.Get(ds.Type) is ISqlServerVersionAware aware
                ? await aware.GetServerMajorVersionAsync(ds)
                : null;
            _sqlServerMajorVersions[key] = major;
        }

        return major is null or < 11;
    }

    /// <summary>旧版 SQL Server 用 TOP(offset+pageSize) 取数后，丢弃前面的 offset 行再展示。</summary>
    private static void TrimLeadingRows(IEnumerable<DatasourceQueryResult> sets, long skipRows)
    {
        var skip = (int)Math.Min(int.MaxValue, skipRows);
        foreach (var set in sets)
        {
            if (!set.Success)
                continue;
            if (skip >= set.Rows.Count)
                set.Rows.Clear();
            else if (skip > 0)
                set.Rows.RemoveRange(0, skip);
            set.RowCount = set.Rows.Count;
            // 旧版分页按 offset+pageSize 取数，命中 maxRows 只说明后面还有页，不是结果被截断。
            set.Truncated = false;
        }
    }

    /// <summary>返回 true 表示已处理（计划树已展示或已报错），主流程直接 return。</summary>
    internal async Task<bool> TryExplainSqlServerAsync(
        DataSourceConfig eff, string sql, IDatasourceDriver driver, CancellationToken ct)
    {
        var result = await driver.ExplainAsync(eff, sql, ct);
        if (!result.Success)
        {
            StatusMessage = "执行计划失败: " + result.Error;
            Results = null;
            return true;
        }

        var xml = result.Rows.Count > 0 && result.Rows[0].TryGetValue("QueryPlan", out var cell)
            ? cell as string
            : null;
        var nodes = SqlPlanParser.ParseSqlServerXml(xml);
        if (nodes.Count == 0)
            return false;   // XML 不可解析：回退到主流程的文本计划展示

        PlanNodes.Clear();
        foreach (var node in nodes)
            PlanNodes.Add(node);
        PlanText = string.Empty;
        ResultSetTabs.Clear();
        RebuildResultTabs(selectPlan: true);
        OnPropertyChanged(nameof(HasPlanTree));
        StatusMessage = "执行计划（计划树）";
        return true;
    }
}
