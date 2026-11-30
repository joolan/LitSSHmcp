// 【同步约定 · 请勿删除】本文件中的工具若发生变动(新增/改名/删除、参数或描述变化), 必须同步更新:
//   ① docs/TOOLS.md —— 工具说明的唯一事实来源(接入说明、意图路由表、参数与返回结构);
//   ② App 端菜单"配置 → MCP工具说明"(McpToolsWindow, 内容由 docs/TOOLS.md 嵌入) + mcp_usage_guide 内置清单(由注解反射生成, 无需手改);
//   ③ 若新增了工具类, 记得在 Program.cs 注册 WithTools<T>()。
// 只同步其一, AI 客户端拿到的工具说明就会与实际能力不一致。详见 docs/TOOLS.md 顶部"同步约定"。
//
// 本类是 postgres_* 工具的兼容别名：工具名/描述/参数注解保持不变，实现统一转调 SqlToolCore，
// 与通用 sql_query / sql_execute 共用同一套安全闸门、审批、超时与审计链路。
using System.ComponentModel;
using LitSSHmcp.McpServer.Services;
using ModelContextProtocol.Server;

namespace LitSSHmcp.McpServer.Tools;

[McpServerToolType]
public class PostgresTools
{
    private readonly SqlToolCore _core;

    public PostgresTools(SqlToolCore core) => _core = core;

    [McpServerTool(Name = "postgres_query", UseStructuredContent = true, OutputSchemaType = typeof(QueryResultDto), ReadOnly = true, OpenWorld = true)]
    [Description("PG 只读入口：action=query 执行 SELECT/SHOW/EXPLAIN/WITH；action=explain 看执行计划；action=diagnostics 做连接/锁/复制诊断。写用 postgres_execute")]
    public Task<QueryResultDto> PostgresQuery(
        [Description("数据源 ID/名称")] string datasourceId,
        [Description("读取类型：query / explain / diagnostics")] string action,
        [Description("query/explain 的只读 SQL；diagnostics 可留空")] string? sql = null,
        [Description("query 最大返回行数(默认100, 上限1000)")] int maxRows = 100,
        CancellationToken cancellationToken = default)
        => _core.QueryAsync(datasourceId, action, sql, maxRows, "postgres", "postgres_query", "postgres_execute", cancellationToken);

    [McpServerTool(Name = "postgres_execute", UseStructuredContent = true, OutputSchemaType = typeof(ExecuteResultDto), Destructive = true, OpenWorld = true)]
    [Description("在 PostgreSQL 数据源执行写 SQL(INSERT/UPDATE/DELETE/DDL)。危险语句拒绝、敏感语句需确认；只读用 postgres_query")]
    public Task<ExecuteResultDto> PostgresExecute(
        [Description("数据源 ID/名称")] string datasourceId,
        [Description("要执行的SQL语句(单条)")] string sql,
        CancellationToken cancellationToken = default)
        => _core.ExecuteAsync(datasourceId, sql, "postgres", "postgres_query", cancellationToken);
}
