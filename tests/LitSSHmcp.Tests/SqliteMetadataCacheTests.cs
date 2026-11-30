using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Datasource;
using Xunit;

namespace LitSSHmcp.Tests;

/// <summary>远程 SQLite 元数据 30 秒缓存 + 刷新时失效。</summary>
public class SqliteMetadataCacheTests
{
    private static DataSourceConfig RemoteConfig(string id = "ds-cache") => new()
    {
        Id = id,
        Type = "sqlite",
        Name = "remote",
        SqliteLocation = SqliteLocation.RemoteSsh,
        RemoteServerId = "s1",
        RemotePath = "/var/lib/app.db",
        RemoteSqlite3Path = "/home/user/opt/sqlite/bin/sqlite3"
    };

    [Fact]
    public async Task Table_metadata_is_cached_and_invalidated()
    {
        var fake = new CountingRemoteSqliteExecutor();
        var driver = new SqliteDriver(new SqliteConnectionProvider(), fake);
        var ds = RemoteConfig();

        var first = await driver.ListTablesAsync(ds, "app");
        var second = await driver.ListTablesAsync(ds, "app");

        Assert.Single(first);
        Assert.Same(first, second);
        Assert.Equal(1, fake.Calls);

        ((IRemoteSqliteMetadataCache)driver).InvalidateMetadata(ds);
        await driver.ListTablesAsync(ds, "app");
        Assert.Equal(2, fake.Calls);
    }

    [Fact]
    public async Task Column_metadata_is_cached_per_table_and_invalidated()
    {
        var fake = new CountingRemoteSqliteExecutor();
        var driver = new SqliteDriver(new SqliteConnectionProvider(), fake);
        var ds = RemoteConfig();

        var first = await driver.ListColumnsAsync(ds, "app", "users");
        var second = await driver.ListColumnsAsync(ds, "app", "users");

        Assert.Single(first);
        Assert.Same(first, second);
        Assert.Equal(1, fake.Calls);

        ((IRemoteSqliteMetadataCache)driver).InvalidateMetadata(ds);
        await driver.ListColumnsAsync(ds, "app", "users");
        Assert.Equal(2, fake.Calls);
    }

    private sealed class CountingRemoteSqliteExecutor : IRemoteSqliteExecutor
    {
        public int Calls { get; private set; }

        public Task<DatasourceTestResult> TestAsync(DataSourceConfig ds, CancellationToken ct = default)
            => Task.FromResult(new DatasourceTestResult { Success = true });

        public Task<DatasourceQueryResult> QueryAsync(
            DataSourceConfig ds, string sql, int maxRows, CancellationToken ct = default)
            => QueryTrustedAsync(ds, sql, maxRows, ct);

        public Task<DatasourceQueryResult> QueryTrustedAsync(
            DataSourceConfig ds, string sql, int maxRows, CancellationToken ct = default)
        {
            Calls++;
            var isColumns = sql.Contains("table_info", StringComparison.OrdinalIgnoreCase);
            return Task.FromResult(new DatasourceQueryResult
            {
                Success = true,
                Columns = isColumns
                    ? new[] { "cid", "name", "type", "notnull", "dflt_value", "pk" }
                    : new[] { "name" },
                Rows = isColumns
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
        }

        public Task<DatasourceDiagnosticsResult> DiagnoseAsync(DataSourceConfig ds, CancellationToken ct = default)
            => Task.FromResult(new DatasourceDiagnosticsResult { Success = true });
    }
}
