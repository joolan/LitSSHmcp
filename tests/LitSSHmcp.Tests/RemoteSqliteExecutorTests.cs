using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Datasource;
using LitSSHmcp.Core.Services.Security;
using Xunit;

namespace LitSSHmcp.Tests;

/// <summary>远程 SQLite 第一期只读：路径/命令/JSON/只读 SQL 防线与驱动分支。</summary>
public class RemoteSqliteExecutorTests
{
    private static DataSourceConfig RemoteConfig() => new()
    {
        Type = "sqlite",
        Name = "remote-db",
        SqliteLocation = SqliteLocation.RemoteSsh,
        RemoteServerId = "s1",
        RemotePath = "/var/lib/app.db"
    };

    [Theory]
    [InlineData("/var/lib/app.db")]
    [InlineData("/data/sample.sqlite3")]
    [InlineData("/opt/a b/c.sqlite")]
    public void Valid_remote_paths_pass(string path)
        => Assert.Null(RemoteSqliteExecutor.ValidateRemotePath(path));

    [Theory]
    [InlineData("")]
    [InlineData("relative/app.db")]
    [InlineData("/var/lib/app.txt")]
    [InlineData("/var/lib/../app.db")]
    [InlineData("/var/lib/a\nb.db")]
    public void Invalid_remote_paths_are_rejected(string path)
        => Assert.NotNull(RemoteSqliteExecutor.ValidateRemotePath(path));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/home/joolan/opt/sqlite-3.54.1/bin/sqlite3")]
    public void Valid_sqlite3_paths_pass(string? path)
        => Assert.Null(RemoteSqliteExecutor.ValidateSqlite3Path(path));

    [Theory]
    [InlineData("sqlite3")]
    [InlineData("bin/sqlite3")]
    [InlineData("/home/joolan/../sqlite3")]
    [InlineData("/home/joolan/a\nb")]
    public void Invalid_sqlite3_paths_are_rejected(string path)
        => Assert.NotNull(RemoteSqliteExecutor.ValidateSqlite3Path(path));

    [Fact]
    public void Read_only_command_uses_json_uri_and_query_only()
    {
        var command = RemoteSqliteExecutor.BuildReadOnlyCommandWithSqlArgument(
            "/var/lib/app.db", null, "SELECT 1");
        Assert.StartsWith("sqlite3 -json", command);
        Assert.Contains("file:/var/lib/app.db?mode=ro", command);
        Assert.Contains("PRAGMA query_only=ON;", command);
        Assert.Contains("SELECT 1", command);
        Assert.DoesNotContain("-cmd", command);
    }

    [Fact]
    public void Read_only_command_uses_configured_sqlite3_path()
    {
        var command = RemoteSqliteExecutor.BuildReadOnlyCommandWithSqlArgument(
            "/var/lib/app.db", "/home/joolan/opt/sqlite-3.54.1/bin/sqlite3", "SELECT 1");
        Assert.StartsWith("'/home/joolan/opt/sqlite-3.54.1/bin/sqlite3' -json", command);
    }

    [Fact]
    public void Sql_argument_is_shell_quoted()
    {
        var command = RemoteSqliteExecutor.BuildReadOnlyCommandWithSqlArgument(
            "/var/lib/app.db", null, "SELECT 'x'");
        Assert.Contains("'\\''x'\\''", command);
        Assert.DoesNotContain("base64", command);
    }

    [Fact]
    public void Read_only_command_quotes_single_quote_in_path()
    {
        var command = RemoteSqliteExecutor.BuildReadOnlyCommandWithSqlArgument(
            "/var/lib/a b'c.db", null, "SELECT 1");
        Assert.Contains("'file:/var/lib/a b'\\''c.db?mode=ro'", command);
    }

    [Fact]
    public void Read_only_sql_blocks_dot_commands_and_dangerous_cli_features()
    {
        Assert.NotNull(RemoteSqliteExecutor.ValidateReadOnlySql(".shell id"));
        Assert.NotNull(RemoteSqliteExecutor.ValidateReadOnlySql("SELECT 1;\n.shell id"));
        Assert.NotNull(RemoteSqliteExecutor.ValidateReadOnlySql("SELECT readfile('/etc/passwd')"));
        Assert.NotNull(RemoteSqliteExecutor.ValidateReadOnlySql("ATTACH '/tmp/other.db' AS x"));
        Assert.NotNull(RemoteSqliteExecutor.ValidateReadOnlySql("VACUUM INTO '/tmp/x.db'"));
        Assert.Null(RemoteSqliteExecutor.ValidateReadOnlySql("SELECT * FROM sqlite_master"));
        Assert.Null(RemoteSqliteExecutor.ValidateReadOnlySql("PRAGMA table_info('users')"));
    }

    [Fact]
    public void Read_only_sql_honors_external_filter()
    {
        var filter = new FakeSqlFilter { ReadOnly = SqlFilterResult.Blocked };
        Assert.NotNull(RemoteSqliteExecutor.ValidateReadOnlySql("SELECT 1", filter));
    }

    [Fact]
    public void Json_result_maps_columns_nulls_and_truncation()
    {
        var (columns, rows, truncated) = RemoteSqliteExecutor.ParseJsonResult(
            "[{\"a\":1,\"b\":null},{\"a\":2,\"c\":\"x\"}]", 10);
        Assert.Equal(new[] { "a", "b", "c" }, columns);
        Assert.Equal(2, rows.Count);
        Assert.Equal(1L, rows[0]["a"]);
        Assert.Null(rows[0]["b"]);
        Assert.Equal(2L, rows[1]["a"]);
        Assert.Equal("x", rows[1]["c"]);
        Assert.False(truncated);

        var limited = RemoteSqliteExecutor.ParseJsonResult("[{\"a\":1},{\"a\":2}]", 1);
        Assert.Single(limited.Rows);
        Assert.True(limited.Truncated);
    }

    [Theory]
    [InlineData("3.40.1 2022-01-01", 3, 40)]
    [InlineData("3.33.0", 3, 33)]
    public void Parses_sqlite_cli_version(string text, int major, int minor)
    {
        Assert.True(RemoteSqliteExecutor.TryParseVersion(text, out var version));
        Assert.Equal(major, version.Major);
        Assert.Equal(minor, version.Minor);
    }

    [Fact]
    public async Task Driver_remote_branches_use_injected_executor_and_reject_writes()
    {
        var fake = new FakeRemoteSqliteExecutor();
        var driver = new SqliteDriver(new SqliteConnectionProvider(), fake);
        var ds = RemoteConfig();

        var test = await driver.TestAsync(ds);
        Assert.True(test.Success);
        Assert.Equal("ssh", test.AccessMode);

        var tables = await driver.ListTablesAsync(ds, "app");
        Assert.Single(tables);
        Assert.Equal("users", tables[0].Name);

        var columns = await driver.ListColumnsAsync(ds, "app", "users");
        Assert.Contains(columns, c => c.Name == "id" && c.PrimaryKey);

        var execute = await driver.ExecuteAsync(ds, "DELETE FROM users");
        Assert.False(execute.Success);
        Assert.Contains("只读", execute.Error, StringComparison.Ordinal);
    }

    private sealed class FakeSqlFilter : ISqlFilterService
    {
        public SqlFilterResult ReadOnly { get; set; } = SqlFilterResult.Allowed;
        public SqlFilterResult CheckReadOnly(string sql) => ReadOnly;
        public SqlFilterResult CheckWrite(string sql) => SqlFilterResult.Allowed;
    }

    private sealed class FakeRemoteSqliteExecutor : IRemoteSqliteExecutor
    {
        public Task<DatasourceTestResult> TestAsync(DataSourceConfig ds, CancellationToken ct = default)
            => Task.FromResult(new DatasourceTestResult
            {
                Success = true, Version = "SQLite 3.40", AccessMode = "ssh"
            });

        public Task<DatasourceQueryResult> QueryAsync(
            DataSourceConfig ds, string sql, int maxRows, CancellationToken ct = default)
            => QueryTrustedAsync(ds, sql, maxRows, ct);

        public Task<DatasourceQueryResult> QueryTrustedAsync(
            DataSourceConfig ds, string sql, int maxRows, CancellationToken ct = default)
            => Task.FromResult(new DatasourceQueryResult
            {
                Success = true,
                Columns = sql.Contains("table_info", StringComparison.OrdinalIgnoreCase)
                    ? new[] { "cid", "name", "type", "notnull", "dflt_value", "pk" }
                    : new[] { "name" },
                Rows = sql.Contains("table_info", StringComparison.OrdinalIgnoreCase)
                    ? new List<Dictionary<string, object?>>
                    {
                        new()
                        {
                            ["cid"] = 0L, ["name"] = "id", ["type"] = "INTEGER",
                            ["notnull"] = 1L, ["dflt_value"] = null, ["pk"] = 1L
                        }
                    }
                    : new List<Dictionary<string, object?>> { new() { ["name"] = "users" } },
                RowCount = 1
            });

        public Task<DatasourceDiagnosticsResult> DiagnoseAsync(DataSourceConfig ds, CancellationToken ct = default)
            => Task.FromResult(new DatasourceDiagnosticsResult { Success = true });
    }
}
