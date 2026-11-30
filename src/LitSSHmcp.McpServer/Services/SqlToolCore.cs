using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Datasource;
using LitSSHmcp.Core.Services.Security;
using LitSSHmcp.Core.Services.Storage;

namespace LitSSHmcp.McpServer.Services;

/// <summary>
/// SQL 类 MCP 工具的公共实现。mysql_* / postgres_* 兼容别名与通用 sql_* 工具都转调这里，
/// 差异只在「期望的数据源类型」与错误提示里出现的工具名。
/// </summary>
public sealed class SqlToolCore
{
    private readonly IConfigService _configService;
    private readonly IDatasourceDriverRegistry _driverRegistry;
    private readonly ISqlFilterService _sqlFilter;
    private readonly IApprovalService _approvalService;
    private readonly IAuditLogService _auditLogService;
    private readonly ISecurityOptionsProvider _securityOptions;

    public SqlToolCore(
        IConfigService configService,
        IDatasourceDriverRegistry driverRegistry,
        ISqlFilterService sqlFilter,
        IApprovalService approvalService,
        IAuditLogService auditLogService,
        ISecurityOptionsProvider securityOptions)
    {
        _configService = configService;
        _driverRegistry = driverRegistry;
        _sqlFilter = sqlFilter;
        _approvalService = approvalService;
        _auditLogService = auditLogService;
        _securityOptions = securityOptions;
    }

    public async Task<QueryResultDto> QueryAsync(
        string datasourceId,
        string action,
        string? sql,
        int maxRows,
        string? expectedType,
        string queryToolName,
        string executeToolName,
        CancellationToken cancellationToken)
    {
        var kind = action.Trim().ToLowerInvariant();
        switch (kind)
        {
            case "query":
                if (string.IsNullOrWhiteSpace(sql))
                    return QueryResultDto.Fail("invalid_argument", "action=query 时必须提供 sql。");
                var query = await QueryCoreAsync(datasourceId, sql!, maxRows, expectedType, queryToolName, executeToolName, cancellationToken);
                query.Action = kind;
                return query;
            case "explain":
                if (string.IsNullOrWhiteSpace(sql))
                    return QueryResultDto.Fail("invalid_argument", "action=explain 时必须提供 sql。");
                var explain = await ExplainAsync(datasourceId, sql!, expectedType, queryToolName, executeToolName, cancellationToken);
                explain.Action = kind;
                return explain;
            case "diagnostics":
                var diagnostics = await DiagnosticsAsync(datasourceId, expectedType, cancellationToken);
                return new QueryResultDto
                {
                    Success = diagnostics.Success,
                    Status = diagnostics.Status,
                    Error = diagnostics.Error,
                    DatasourceId = diagnostics.DatasourceId,
                    Name = diagnostics.Name,
                    Action = kind,
                    Summary = diagnostics.Summary,
                    Data = diagnostics.Data,
                    DurationMs = diagnostics.DurationMs
                };
            default:
                return QueryResultDto.Fail("invalid_argument", "action 须为 query / explain / diagnostics");
        }
    }

    private async Task<QueryResultDto> QueryCoreAsync(
        string datasourceId,
        string sql,
        int maxRows,
        string? expectedType,
        string queryToolName,
        string executeToolName,
        CancellationToken cancellationToken)
    {
        var (ds, driver, config, status, error) = await ResolveAsync(datasourceId, expectedType);
        if (ds is null || driver is null) return QueryResultDto.Fail(status!, error!);

        maxRows = Math.Clamp(maxRows, 1, 1000);
        if (ds.MaxRows is int maxRowsCap && maxRowsCap > 0)
            maxRows = Math.Min(maxRows, maxRowsCap);

        var filterResult = _sqlFilter.CheckReadOnly(sql);
        if (filterResult == SqlFilterResult.Blocked)
        {
            await AuditAsync(ds, SqlOperation.Query, sql, CommandStatus.Blocked,
                "非只读或多语句或命中禁止规则, 只读查询仅允许 SELECT/SHOW/EXPLAIN/DESC/WITH");
            return QueryResultDto.Fail("blocked",
                $"该语句不允许在只读查询工具中执行。{queryToolName} 仅允许 SELECT/SHOW/EXPLAIN/DESC/WITH。" +
                $"写操作请使用 {executeToolName}(会经过安全过滤与用户审批)。");
        }

        if (filterResult == SqlFilterResult.Sensitive)
        {
            await AuditAsync(ds, SqlOperation.Query, sql, CommandStatus.Blocked,
                "只读通道检测到写语句(数据修改CTE或EXPLAIN ANALYZE)");
            return QueryResultDto.Fail("not_readonly_statement",
                "该语句以只读关键字(WITH/EXPLAIN)开头但包含写操作(数据修改 CTE 或 EXPLAIN ANALYZE <DML>), " +
                $"不能走只读查询。请改用 {executeToolName}, 它会做安全过滤并需要用户审批。");
        }

        using var cts = CreateTimeout(ds, cancellationToken);
        var result = await driver.QueryAsync(ds, sql, maxRows, cts.Token);

        if (result.Success)
            ResultMasker.Apply(result.Columns, result.Rows, config.Security.Masking);

        await AuditAsync(ds, SqlOperation.Query, sql,
            result.Success ? CommandStatus.Executed : CommandStatus.Failed,
            result.Success ? $"rows={result.RowCount} truncated={result.Truncated}" : Truncate(result.Error, 500),
            result.RowCount, result.DurationMs);

        return new QueryResultDto
        {
            Success = result.Success,
            Status = result.Success ? null : "query_error",
            Error = result.Error,
            DatasourceId = ds.Id,
            Name = ds.Name,
            Columns = result.Columns,
            Rows = result.Rows,
            RowCount = result.RowCount,
            Truncated = result.Truncated,
            DurationMs = result.DurationMs
        };
    }

    public async Task<ExecuteResultDto> ExecuteAsync(
        string datasourceId,
        string sql,
        string? expectedType,
        string queryToolName,
        CancellationToken cancellationToken)
    {
        var (ds, driver, _, status, error) = await ResolveAsync(datasourceId, expectedType);
        if (ds is null || driver is null) return ExecuteResultDto.Fail(status!, error!);

        // 本期 SQLite 定位为「本机文件只读分析」，MCP 不开放写工具。
        if (ds.Type.Equals("sqlite", StringComparison.OrdinalIgnoreCase))
            return ExecuteResultDto.Fail("unsupported_type",
                "SQLite 数据源本期仅支持只读分析，请使用 sql_query；本地文件编辑请到数据库工作台显式开启写入模式。");

        if (ds.ReadOnly)
        {
            await AuditAsync(ds, SqlOperation.Execute, sql, CommandStatus.Blocked, "数据源为只读, 拒绝写操作");
            return ExecuteResultDto.Fail("readonly_datasource", $"数据源 {ds.Name} 已配置为只读, 拒绝写操作。");
        }

        var keyword = SqlFilterConfig.GetFirstKeyword(sql);
        if (IsReadOnlyRoute(sql, keyword))
            return ExecuteResultDto.Fail("readonly_statement", $"这是只读语句, 请改用 {queryToolName} 执行。");

        var filterResult = _sqlFilter.CheckWrite(sql);
        if (filterResult == SqlFilterResult.Blocked)
        {
            await AuditAsync(ds, SqlOperation.Execute, sql, CommandStatus.Blocked, "命中SQL禁止规则");
            return ExecuteResultDto.Fail("blocked",
                "该SQL被安全策略禁止执行(如无WHERE的DELETE/UPDATE、DROP TABLE/DATABASE、GRANT等)。" +
                "被禁止的语句不会以任何方式执行。");
        }

        if (filterResult == SqlFilterResult.Sensitive)
        {
            if (ds.WriteApproval == WriteApprovalMode.AutoApprove)
            {
                await AuditAsync(ds, SqlOperation.Execute, sql, CommandStatus.Approved, "数据源策略自动放行(WriteApproval=AutoApprove)");
            }
            else
            {
                var outcome = await _approvalService.RequestApprovalAsync(
                    ToolSupport.DatasourceLabel(ds), sql, CommandFilterResult.Sensitive, null, "SQL写操作", cancellationToken);

                if (outcome != ApprovalOutcome.Approved)
                {
                    var (failStatus, failError) = ApprovalOutcomeText.Describe(outcome, _securityOptions.Approval.TimeoutSeconds);
                    await AuditAsync(ds, SqlOperation.Execute, sql, CommandStatus.Rejected, failStatus);
                    return ExecuteResultDto.Fail(failStatus, failError);
                }

                await AuditAsync(ds, SqlOperation.Execute, sql, CommandStatus.Approved, "用户批准");
            }
        }

        using var cts = CreateTimeout(ds, cancellationToken);
        var result = await driver.ExecuteAsync(ds, sql, cts.Token);

        await AuditAsync(ds, SqlOperation.Execute, sql,
            result.Success ? CommandStatus.Executed : CommandStatus.Failed,
            result.Success ? $"rowsAffected={result.RowsAffected}" : Truncate(result.Error, 500),
            result.RowsAffected, result.DurationMs);

        return new ExecuteResultDto
        {
            Success = result.Success,
            Status = result.Success ? null : "execute_error",
            Error = result.Error,
            DatasourceId = ds.Id,
            Name = ds.Name,
            RowsAffected = result.RowsAffected,
            DurationMs = result.DurationMs
        };
    }

    private async Task<QueryResultDto> ExplainAsync(
        string datasourceId,
        string sql,
        string? expectedType,
        string queryToolName,
        string executeToolName,
        CancellationToken cancellationToken)
    {
        var (ds, driver, _, status, error) = await ResolveAsync(datasourceId, expectedType);
        if (ds is null || driver is null) return QueryResultDto.Fail(status!, error!);

        var filterResult = _sqlFilter.CheckReadOnly(sql);
        if (filterResult == SqlFilterResult.Blocked)
            return QueryResultDto.Fail("blocked", "EXPLAIN 仅接受只读SELECT/WITH语句。");
        if (filterResult == SqlFilterResult.Sensitive)
            return QueryResultDto.Fail("not_readonly_statement",
                $"该语句含写操作(数据修改 CTE 或 EXPLAIN ANALYZE <DML>), 不能在 {queryToolName} action=explain 中执行, 请改用 {executeToolName}。");

        using var cts = CreateTimeout(ds, cancellationToken);
        var result = await driver.ExplainAsync(ds, sql, cts.Token);

        await AuditAsync(ds, SqlOperation.Explain, $"EXPLAIN {Truncate(sql, 400)}",
            result.Success ? CommandStatus.Executed : CommandStatus.Failed,
            result.Success ? $"rows={result.RowCount}" : Truncate(result.Error, 500),
            result.RowCount, result.DurationMs);

        return new QueryResultDto
        {
            Success = result.Success,
            Status = result.Success ? null : "explain_error",
            Error = result.Error,
            DatasourceId = ds.Id,
            Name = ds.Name,
            Columns = result.Columns,
            Rows = result.Rows,
            RowCount = result.RowCount,
            DurationMs = result.DurationMs
        };
    }

    private async Task<DiagnosticsResultDto> DiagnosticsAsync(
        string datasourceId,
        string? expectedType,
        CancellationToken cancellationToken)
    {
        var (ds, driver, _, status, error) = await ResolveAsync(datasourceId, expectedType);
        if (ds is null || driver is null) return DiagnosticsResultDto.Fail(status!, error!);

        using var cts = CreateTimeout(ds, cancellationToken);
        var result = await driver.DiagnoseAsync(ds, cts.Token);

        if (result.Success && string.IsNullOrWhiteSpace(result.Summary) && result.Data.Count == 0)
            return DiagnosticsResultDto.Fail("unsupported",
                $"数据源类型 {ds.Type} 暂无诊断实现。其余只读能力（query/explain）不受影响。");

        await AuditAsync(ds, SqlOperation.Diagnostics, "-- diagnostics",
            result.Success ? CommandStatus.Executed : CommandStatus.Failed,
            result.Success ? Truncate(result.Summary, 500) : Truncate(result.Error, 500),
            null, result.DurationMs);

        return new DiagnosticsResultDto
        {
            Success = result.Success,
            Status = result.Success ? null : "diagnostics_error",
            Error = result.Error,
            DatasourceId = ds.Id,
            Name = ds.Name,
            Summary = result.Summary,
            Data = result.Data,
            DurationMs = result.DurationMs
        };
    }

    private async Task<(DataSourceConfig? Ds, IDatasourceDriver? Driver, AppConfig Config, string? Status, string? Error)> ResolveAsync(
        string datasourceId,
        string? expectedType)
    {
        var config = await _configService.LoadConfigAsync();
        var (ds, notFoundStatus, notFoundError) = ToolSupport.ResolveDatasource(config, datasourceId);
        if (ds is null)
            return (null, null, config, notFoundStatus, notFoundError);

        if (expectedType is not null && !ds.Type.Equals(expectedType, StringComparison.OrdinalIgnoreCase))
            return (null, null, config, "unsupported_type",
                $"数据源 {ds.Name} 的类型是 {ds.Type}, 不是 {expectedType}。该工具只能在 type={expectedType} 的数据源上执行。");

        var driver = _driverRegistry.Get(ds.Type);
        if (driver is null)
            return (null, null, config, "unsupported_type", $"暂不支持的数据源类型: {ds.Type}");

        return (ds, driver, config, null, null);
    }

    private static CancellationTokenSource CreateTimeout(DataSourceConfig ds, CancellationToken ct = default)
    {
        var cts = ct.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : new CancellationTokenSource();
        cts.CancelAfter(ds.TimeoutSeconds is int s && s > 0 ? TimeSpan.FromSeconds(s) : TimeSpan.FromSeconds(30));
        return cts;
    }

    /// <summary>
    /// 首关键字只读不等于整条语句只读: WITH 后面可以接数据修改 CTE, EXPLAIN 后面可以接
    /// ANALYZE &lt;DML&gt;。只有这些"看起来只读"的语句确实只读时, 才路由到只读通道。
    /// </summary>
    private bool IsReadOnlyRoute(string sql, string keyword) =>
        keyword is "select" or "show" or "desc" or "describe"
        || (keyword is "with" or "explain" && !_securityOptions.SqlFilter.IsSensitive(sql));

    private async Task AuditAsync(
        DataSourceConfig ds,
        SqlOperation operation,
        string sql,
        CommandStatus status,
        string? result,
        long? rows = null,
        double? durationMs = null)
    {
        var audit = _securityOptions.Audit;
        var storedSql = audit.StoreSqlText
            ? (audit.MaskLiterals ? SqlRedactor.Mask(sql) : sql)
            : "[未记录: storeSqlText=false]";

        await _auditLogService.LogSqlAsync(new SqlAuditLog
        {
            DataSourceId = ds.Id,
            DataSourceName = ds.Name,
            Operation = operation,
            Sql = storedSql.Length > 4000 ? storedSql[..4000] + "..." : storedSql,
            Status = status,
            Result = result,
            RowsAffected = rows,
            DurationMs = durationMs,
            Category = ToolSupport.SqlCategory(operation, status),
            Decision = ToolSupport.SqlDecision(status, result)
        });
    }

    private static string Truncate(string? value, int max) =>
        string.IsNullOrEmpty(value) ? string.Empty : (value.Length <= max ? value : value[..max] + "...");
}
