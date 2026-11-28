using System.IO;
using System.Text.Json;
using LitSSHmcp.Agent;
using LitSSHmcp.App.Services.DatasourceAi;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Datasource;
using LitSSHmcp.Core.Services.Security;
using LitSSHmcp.Core.Services.Storage;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>数据源 AI 第二批：S2 只读账号提示、S3 不可信包裹（Agent 侧）、R2 确认串行、S4 资源消耗告警。</summary>
public class DatasourceAiSecondBatchTests
{
    [Theory]
    [InlineData("SELECT SLEEP(5)", true)]
    [InlineData("SELECT benchmark(100000, md5('x'))", true)]
    [InlineData("SELECT pg_sleep(2)", true)]
    [InlineData("WAITFOR DELAY '00:00:05'", true)]
    [InlineData("SELECT COUNT(*) FROM orders", false)]
    [InlineData("SELECT 'sleep(1)' AS note -- benchmark(1,1)", false)] // 字符串/注释不误报
    public void Expensive_patterns_are_detected_outside_literals_and_comments(string sql, bool expected)
        => Assert.Equal(expected, SqlFilterConfig.IsExpensive(sql));

    [Fact]
    public async Task Expensive_query_warns_before_confirmation_and_writes_gate_audit()
    {
        var driver = new FakeDriver();
        var audit = new FakeAudit();
        string? confirmSummary = null;
        var tool = new DatasourceAiQueryTool(
            Scope(), new FakeRegistry(driver), new AllowFilter(), audit, null,
            (_, summary, _) => { confirmSummary = summary; return Task.FromResult(DatasourceAiSqlDecision.Execute); },
            _ => { }, (_, _) => { });

        var result = await tool.InvokeAsync(new Dictionary<string, object?> { ["sql"] = "SELECT SLEEP(1)" },
            CancellationToken.None);

        Assert.Contains("资源消耗型", confirmSummary ?? "");
        using var doc = JsonDocument.Parse(result!.ToString()!);
        Assert.True(doc.RootElement.GetProperty("executed").GetBoolean());
        Assert.Contains("资源消耗型", doc.RootElement.GetProperty("warning").GetString() ?? "");
        Assert.Contains(audit.SqlLogs, l => l.Decision == "expensive-warning" && l.Category == AuditCategory.Gate);
        Assert.Contains(audit.SqlLogs, l => l.Decision == "manual-approved" && l.Category == AuditCategory.Exec);
    }

    [Fact]
    public async Task Normal_query_has_no_warning_and_no_extra_gate_log()
    {
        var audit = new FakeAudit();
        string? confirmSummary = null;
        var tool = new DatasourceAiQueryTool(
            Scope(), new FakeRegistry(new FakeDriver()), new AllowFilter(), audit, null,
            (_, summary, _) => { confirmSummary = summary; return Task.FromResult(DatasourceAiSqlDecision.Cancel); },
            _ => { }, (_, _) => { });

        await tool.InvokeAsync(new Dictionary<string, object?> { ["sql"] = "SELECT id FROM orders" },
            CancellationToken.None);

        Assert.DoesNotContain("资源消耗型", confirmSummary ?? "");
        Assert.DoesNotContain(audit.SqlLogs, l => l.Decision == "expensive-warning");
    }

    [Fact]
    public void Only_query_tool_requires_serial_execution()
    {
        var scope = Scope();
        var registry = new FakeRegistry(new FakeDriver());
        var audit = new FakeAudit();

        var query = new DatasourceAiQueryTool(scope, registry, new AllowFilter(), audit, null,
            (_, _, _) => Task.FromResult(DatasourceAiSqlDecision.Cancel), _ => { }, (_, _) => { });
        var schema = new DatasourceAiSchemaTool(scope, registry, () => null);
        var explain = new DatasourceAiExplainTool(scope, registry, new AllowFilter(), audit, null);

        // 默认接口成员只能通过接口引用访问（具体类上不可见）。
        Assert.True(((IAgentTool)query).RequiresSerialExecution);
        Assert.False(((IAgentTool)schema).RequiresSerialExecution);
        Assert.False(((IAgentTool)explain).RequiresSerialExecution);
        Assert.True(query.ReadOnly); // 串行不代表可写：仍受只读闸门与用户确认约束
    }

    [Fact]
    public void Readonly_account_hint_is_visible_in_drawer_and_security_settings()
    {
        var root = FindRepoRoot();
        var drawer = File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.App", "Controls", "DatasourceAiDrawer.xaml"));
        var settings = File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.App", "Views", "SecuritySettingsView.xaml"));

        Assert.Contains("只读数据库账号", drawer);
        Assert.Contains("不是数据库权限边界", drawer);
        Assert.Contains("只读数据库账号", settings);
        Assert.Contains("WAITFOR DELAY", settings);
    }

    private static DatasourceAiScope Scope()
        => new(new DataSourceConfig { Id = "ds1", Name = "Shop", Type = "mysql" }, "shop", "dsai:9");

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LitSSHmcp.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("未找到仓库根目录(缺少 LitSSHmcp.slnx)");
    }

    private sealed class AllowFilter : ISqlFilterService
    {
        public SqlFilterResult CheckReadOnly(string sql) => SqlFilterResult.Allowed;
        public SqlFilterResult CheckWrite(string sql) => SqlFilterResult.Allowed;
    }

    private sealed class FakeRegistry : IDatasourceDriverRegistry
    {
        private readonly IDatasourceDriver _driver;
        public FakeRegistry(IDatasourceDriver driver) => _driver = driver;
        public IDatasourceDriver? Get(string type) => _driver;
        public IDatasourceDriver GetRequired(string type) => _driver;
        public IReadOnlyCollection<string> SupportedTypes => new[] { "mysql" };
    }

    private sealed class FakeDriver : IDatasourceDriver
    {
        public string Type => "mysql";
        public Task<DatasourceTestResult> TestAsync(DataSourceConfig ds, CancellationToken ct = default)
            => Task.FromResult(new DatasourceTestResult { Success = true });
        public Task<DatasourceQueryResult> QueryAsync(
            DataSourceConfig ds, string sql, int maxRows, CancellationToken ct = default)
            => Task.FromResult(new DatasourceQueryResult
            {
                Success = true,
                Columns = new[] { "id" },
                RowCount = 1,
                Rows = new List<Dictionary<string, object?>> { new() { ["id"] = 1 } }
            });
        public Task<DatasourceExecuteResult> ExecuteAsync(
            DataSourceConfig ds, string sql, CancellationToken ct = default)
            => Task.FromResult(new DatasourceExecuteResult { Success = true });
        public Task<DatasourceQueryResult> ExplainAsync(
            DataSourceConfig ds, string sql, CancellationToken ct = default)
            => QueryAsync(ds, sql, 100, ct);
        public Task<DatasourceDiagnosticsResult> DiagnoseAsync(
            DataSourceConfig ds, CancellationToken ct = default)
            => Task.FromResult(new DatasourceDiagnosticsResult { Success = true });
    }

    private sealed class FakeAudit : IAuditLogService
    {
        public List<SqlAuditLog> SqlLogs { get; } = new();
        public string? SessionId { get; set; }
        public Task InitializeAsync() => Task.CompletedTask;
        public Task LogCommandAsync(CommandAuditLog log) => Task.CompletedTask;
        public Task LogSqlAsync(SqlAuditLog log)
        {
            SqlLogs.Add(log);
            return Task.CompletedTask;
        }
        public Task<CommandAuditLog[]> GetLogsAsync(
            string? serverId = null, int limit = 100, string? keyword = null,
            bool includeHistory = false, int offset = 0, string? sessionId = null,
            string? tool = null, AuditCategory? category = null,
            IReadOnlyCollection<string>? userIds = null, string? toolPrefix = null)
            => Task.FromResult(Array.Empty<CommandAuditLog>());
        public Task<SqlAuditLog[]> GetSqlLogsAsync(
            string? dataSourceId = null, int limit = 100, string? keyword = null,
            bool includeHistory = false, int offset = 0, string? sessionId = null,
            string? tool = null, AuditCategory? category = null,
            IReadOnlyCollection<string>? userIds = null, string? toolPrefix = null)
            => Task.FromResult(SqlLogs.ToArray());
        public Task RecordSessionAsync(AuditSession session) => Task.CompletedTask;
        public Task<AuditSession[]> GetSessionsAsync(int limit = 50, string? ownerUserId = null)
            => Task.FromResult(Array.Empty<AuditSession>());
        public Task<AuditVerifyResult> VerifyChainAsync(CancellationToken ct = default)
            => Task.FromResult(new AuditVerifyResult { Ok = true });
    }
}
