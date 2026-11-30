using System.Text.Json;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Datasource;
using LitSSHmcp.Core.Services.Security;
using LitSSHmcp.Core.Services.Storage;
using LitSSHmcp.McpServer.Services;
using LitSSHmcp.McpServer.Tools;
using Xunit;

namespace LitSSHmcp.McpServer.Tests;

/// <summary>通用 sql_* 工具与 mysql_*/postgres_* 兼容别名的派发、类型约束与 SQLite 写拒绝。</summary>
public class SqlToolsTests
{
    private static (SqlTools Generic, MysqlTools Mysql, PostgresTools Postgres, RecordingDriver Driver) Build(string type)
    {
        var config = new AppConfig
        {
            DataSources =
            [
                new DataSourceConfig { Id = "ds1", Name = "db", Type = type, Host = "localhost", Port = 3306 }
            ]
        };
        var driver = new RecordingDriver(type);
        var core = new SqlToolCore(
            new StubConfig(config),
            new StubRegistry(driver),
            new SqlFilterService(new StubOptions()),
            new ApprovedApproval(),
            new NoopAudit(),
            new StubOptions());
        return (new SqlTools(core), new MysqlTools(core), new PostgresTools(core), driver);
    }

    [Fact]
    public async Task Generic_query_dispatches_to_registered_driver()
    {
        var (tools, _, _, driver) = Build("mysql");

        var result = await tools.SqlQuery("ds1", "query", "SELECT 1");

        Assert.True(result.Success);
        Assert.Equal("SELECT 1", driver.LastSql);
        Assert.Equal(100, driver.LastMaxRows);
    }

    [Fact]
    public async Task Generic_query_explain_uses_driver_explain()
    {
        var (tools, _, _, driver) = Build("postgres");

        var result = await tools.SqlQuery("ds1", "explain", "SELECT 1");

        Assert.True(result.Success);
        Assert.Equal("EXPLAIN:SELECT 1", driver.LastSql);
    }

    [Fact]
    public async Task Generic_query_dispatches_to_sqlserver_driver()
    {
        var (tools, _, _, driver) = Build("sqlserver");

        var result = await tools.SqlQuery("ds1", "query", "SELECT 1");

        Assert.True(result.Success);
        Assert.Equal("sqlserver", driver.Type);
        Assert.Equal("SELECT 1", driver.LastSql);
    }

    [Fact]
    public async Task Generic_diagnostics_unsupported_type_returns_unsupported()
    {
        var (tools, _, _, _) = Build("sqlite");

        var result = await tools.SqlQuery("ds1", "diagnostics");

        Assert.False(result.Success);
        Assert.Equal("unsupported", result.Status);
    }

    [Fact]
    public async Task Compatibility_alias_rejects_wrong_type()
    {
        var (_, mysql, _, driver) = Build("sqlite");

        var result = await mysql.MysqlQuery("ds1", "query", "SELECT 1");

        Assert.Equal("unsupported_type", result.Status);
        Assert.Null(driver.LastSql);
    }

    [Fact]
    public async Task Compatibility_alias_dispatches_matching_type()
    {
        var (_, mysql, postgres, driver) = Build("mysql");

        var mysqlResult = await mysql.MysqlQuery("ds1", "query", "SELECT 1");
        var pgResult = await postgres.PostgresQuery("ds1", "query", "SELECT 1");

        Assert.True(mysqlResult.Success);
        Assert.Equal("unsupported_type", pgResult.Status);
        Assert.Equal("SELECT 1", driver.LastSql);
    }

    [Fact]
    public void Remote_sqlite_datasource_target_also_requires_ssh_server()
    {
        var config = new AppConfig
        {
            Servers = [new SshServerConfig { Id = "s1", Name = "srv", Host = "127.0.0.1" }],
            DataSources =
            [
                new DataSourceConfig
                {
                    Id = "ds1", Name = "remote-sqlite", Type = "sqlite",
                    SqliteLocation = SqliteLocation.RemoteSsh,
                    RemoteServerId = "s1",
                    RemotePath = "/var/lib/app.db"
                }
            ]
        };
        var descriptor = ToolSecurityCatalog.Find("sql_query")!;
        using var argsDoc = JsonDocument.Parse("{\"datasourceId\":\"ds1\"}");
        var args = argsDoc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);

        var resolution = ToolTargetResolver.Resolve(config, descriptor, args);

        Assert.Null(resolution.Error);
        Assert.Contains("ds:ds1", resolution.TargetKeys);
        Assert.Contains("ssh:s1", resolution.TargetKeys);
    }

    [Fact]
    public async Task Generic_execute_rejects_sqlite_even_when_not_readonly()
    {
        var (tools, _, _, driver) = Build("sqlite");

        var result = await tools.SqlExecute("ds1", "CREATE TABLE t (id INTEGER)");

        Assert.Equal("unsupported_type", result.Status);
        Assert.Null(driver.LastSql);
    }

    [Fact]
    public async Task Generic_execute_blocks_dangerous_sql_for_mysql()
    {
        var (tools, _, _, driver) = Build("mysql");

        var result = await tools.SqlExecute("ds1", "DROP TABLE users");

        Assert.Equal("blocked", result.Status);
        Assert.Null(driver.LastSql);
    }

    [Fact]
    public async Task Generic_execute_allows_sensitive_sql_after_approval()
    {
        var (tools, _, _, driver) = Build("mysql");

        var result = await tools.SqlExecute("ds1", "UPDATE users SET a=1 WHERE id=1");

        Assert.True(result.Success);
        Assert.Equal("UPDATE users SET a=1 WHERE id=1", driver.LastSql);
    }

    private sealed class RecordingDriver(string type) : IDatasourceDriver
    {
        public string Type => type;
        public string? LastSql { get; private set; }
        public int LastMaxRows { get; private set; }

        public Task<DatasourceTestResult> TestAsync(DataSourceConfig ds, CancellationToken ct = default) =>
            Task.FromResult(new DatasourceTestResult());

        public Task<DatasourceQueryResult> QueryAsync(DataSourceConfig ds, string sql, int maxRows, CancellationToken ct = default)
        {
            LastSql = sql;
            LastMaxRows = maxRows;
            return Task.FromResult(new DatasourceQueryResult { Success = true, Columns = ["id"], RowCount = 1 });
        }

        public Task<DatasourceExecuteResult> ExecuteAsync(DataSourceConfig ds, string sql, CancellationToken ct = default)
        {
            LastSql = sql;
            return Task.FromResult(new DatasourceExecuteResult { Success = true, RowsAffected = 1 });
        }

        public Task<DatasourceQueryResult> ExplainAsync(DataSourceConfig ds, string sql, CancellationToken ct = default)
        {
            LastSql = "EXPLAIN:" + sql;
            return Task.FromResult(new DatasourceQueryResult { Success = true, RowCount = 1 });
        }

        public Task<DatasourceDiagnosticsResult> DiagnoseAsync(DataSourceConfig ds, CancellationToken ct = default) =>
            Task.FromResult(new DatasourceDiagnosticsResult { Success = true });
    }

    private sealed class StubRegistry(IDatasourceDriver driver) : IDatasourceDriverRegistry
    {
        public IDatasourceDriver? Get(string type) =>
            type.Equals(driver.Type, StringComparison.OrdinalIgnoreCase) ? driver : null;
        public IDatasourceDriver GetRequired(string type) => Get(type)!;
        public IReadOnlyCollection<string> SupportedTypes => [driver.Type];
    }

    private sealed class StubConfig(AppConfig config) : IConfigService
    {
        public Task<AppConfig> LoadConfigAsync() => Task.FromResult(config);
        public Task SaveConfigAsync(AppConfig config) => Task.CompletedTask;
        public string GetConfigPath() => string.Empty;
    }

    private sealed class StubOptions : ISecurityOptionsProvider
    {
        public bool Enabled => true;
        public CommandFilterConfig CommandFilter { get; } = new();
        public SqlFilterConfig SqlFilter { get; } = new();
        public ScriptRiskConfig ScriptRisk { get; } = new();
        public FileTransferConfig FileTransfer { get; } = new();
        public SshHostKeyConfig SshHostKey { get; } = new();
        public DiscoveryConfig Discovery { get; } = new();
        public LimitsConfig Limits { get; } = new();
        public AuditConfig Audit { get; } = new();
        public ApprovalConfig Approval { get; } = new() { TimeoutSeconds = 30 };
        public ConnectionPoolConfig ConnectionPool { get; } = new();
        public void Invalidate() { }
    }

    private sealed class ApprovedApproval : IApprovalService
    {
        public Task<ApprovalOutcome> RequestApprovalAsync(string serverName, string command,
            CommandFilterResult filterResult, string? filePath = null, string? operationLabel = null,
            CancellationToken ct = default, string? riskReport = null) =>
            Task.FromResult(ApprovalOutcome.Approved);
    }

    private sealed class NoopAudit : IAuditLogService
    {
        public string? SessionId { get; set; }
        public Task InitializeAsync() => Task.CompletedTask;
        public Task LogCommandAsync(CommandAuditLog log) => Task.CompletedTask;
        public Task<CommandAuditLog[]> GetLogsAsync(string? serverId = null, int limit = 100, string? keyword = null,
            bool includeHistory = false, int offset = 0, string? sessionId = null, string? tool = null,
            AuditCategory? category = null, IReadOnlyCollection<string>? userIds = null, string? toolPrefix = null) =>
            Task.FromResult(Array.Empty<CommandAuditLog>());
        public Task LogSqlAsync(SqlAuditLog log) => Task.CompletedTask;
        public Task<SqlAuditLog[]> GetSqlLogsAsync(string? dataSourceId = null, int limit = 100, string? keyword = null,
            bool includeHistory = false, int offset = 0, string? sessionId = null, string? tool = null,
            AuditCategory? category = null, IReadOnlyCollection<string>? userIds = null, string? toolPrefix = null) =>
            Task.FromResult(Array.Empty<SqlAuditLog>());
        public Task RecordSessionAsync(AuditSession session) => Task.CompletedTask;
        public Task<AuditSession[]> GetSessionsAsync(int limit = 50, string? ownerUserId = null) =>
            Task.FromResult(Array.Empty<AuditSession>());
        public Task<AuditVerifyResult> VerifyChainAsync(CancellationToken ct = default) =>
            Task.FromResult(new AuditVerifyResult { Ok = true });
    }
}
