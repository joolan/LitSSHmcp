using LitSSHmcp.App.Services.DatasourceAi;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Datasource;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>数据源 AI 第三批 U2：schema 摘要 TTL 缓存（表清单 + 单表列分层）。</summary>
public class DatasourceAiSchemaCacheTests
{
    [Fact]
    public void TtlCache_hits_until_expired_and_clears()
    {
        var now = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        var cache = new TtlCache<string>(TimeSpan.FromMinutes(5), () => now);

        Assert.Null(cache.TryGet("k"));
        cache.Set("k", "v");
        Assert.Equal("v", cache.TryGet("k"));

        now += TimeSpan.FromMinutes(4);
        Assert.Equal("v", cache.TryGet("k"));   // TTL 内命中

        now += TimeSpan.FromMinutes(2);         // 超过 5 分钟
        Assert.Null(cache.TryGet("k"));         // 惰性剔除
        Assert.Equal(0, cache.Count);

        cache.Set("k", "v2");
        cache.Clear();
        Assert.Null(cache.TryGet("k"));
    }

    [Fact]
    public async Task Schema_digest_caches_table_list_and_columns_until_forced()
    {
        var explorer = new FakeExplorer();
        var builder = new DatasourceAiContextBuilder(new FakeRegistry(explorer));
        var scope = Scope();
        var table = new DbTableInfo { Name = "orders" };

        await builder.BuildSchemaDigestAsync(scope, table);
        await builder.BuildSchemaDigestAsync(scope, table);

        Assert.Equal(1, explorer.ListTablesCalls);   // 表清单只查一次
        Assert.Equal(1, explorer.ListColumnsCalls);  // 同表列命中缓存

        await builder.BuildSchemaDigestAsync(scope, table, forceRefresh: true);

        Assert.Equal(2, explorer.ListTablesCalls);   // 手动刷新：全部失效重查
        Assert.Equal(2, explorer.ListColumnsCalls);
    }

    [Fact]
    public async Task Switching_selected_table_only_queries_new_table_columns()
    {
        var explorer = new FakeExplorer();
        var builder = new DatasourceAiContextBuilder(new FakeRegistry(explorer));
        var scope = Scope();

        await builder.BuildSchemaDigestAsync(scope, new DbTableInfo { Name = "orders" });
        await builder.BuildSchemaDigestAsync(scope, new DbTableInfo { Name = "users" });

        Assert.Equal(1, explorer.ListTablesCalls);   // 表清单复用
        Assert.Equal(2, explorer.ListColumnsCalls);  // 只补查新表的列
    }

    [Fact]
    public async Task Expired_cache_entries_are_requeried()
    {
        var now = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        var tables = new TtlCache<IReadOnlyList<DbTableInfo>>(TimeSpan.FromMinutes(5), () => now);
        var columns = new TtlCache<IReadOnlyList<DbColumnInfo>>(TimeSpan.FromMinutes(5), () => now);
        var explorer = new FakeExplorer();
        var builder = new DatasourceAiContextBuilder(new FakeRegistry(explorer), tables, columns);
        var table = new DbTableInfo { Name = "orders" };

        await builder.BuildSchemaDigestAsync(Scope(), table);
        now += TimeSpan.FromMinutes(6);
        await builder.BuildSchemaDigestAsync(Scope(), table);

        Assert.Equal(2, explorer.ListTablesCalls);
        Assert.Equal(2, explorer.ListColumnsCalls);
    }

    private static DatasourceAiScope Scope()
        => new(new DataSourceConfig { Id = "ds1", Name = "Shop", Type = "mysql" }, "shop", "dsai:9");

    private sealed class FakeRegistry : IDatasourceDriverRegistry
    {
        private readonly IDatasourceDriver _driver;
        public FakeRegistry(IDatasourceDriver driver) => _driver = driver;
        public IDatasourceDriver? Get(string type) => _driver;
        public IDatasourceDriver GetRequired(string type) => _driver;
        public IReadOnlyCollection<string> SupportedTypes => new[] { "mysql" };
    }

    private sealed class FakeExplorer : IDatasourceDriver, IDatabaseExplorer
    {
        public int ListTablesCalls { get; private set; }
        public int ListColumnsCalls { get; private set; }
        public string Type => "mysql";

        public Task<IReadOnlyList<DbTableInfo>> ListTablesAsync(
            DataSourceConfig ds, string database, CancellationToken ct = default)
        {
            ListTablesCalls++;
            return Task.FromResult<IReadOnlyList<DbTableInfo>>(
            [
                new() { Name = "orders" },
                new() { Name = "users" }
            ]);
        }

        public Task<IReadOnlyList<DbColumnInfo>> ListColumnsAsync(
            DataSourceConfig ds, string database, string table, string? schema = null, CancellationToken ct = default)
        {
            ListColumnsCalls++;
            return Task.FromResult<IReadOnlyList<DbColumnInfo>>(
            [
                new() { Name = "id", Type = "int", PrimaryKey = true }
            ]);
        }

        public Task<IReadOnlyList<string>> ListDatabasesAsync(DataSourceConfig ds, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>(["shop"]);

        public Task<DatasourceTestResult> TestAsync(DataSourceConfig ds, CancellationToken ct = default)
            => Task.FromResult(new DatasourceTestResult { Success = true });

        public Task<DatasourceQueryResult> QueryAsync(
            DataSourceConfig ds, string sql, int maxRows, CancellationToken ct = default)
            => Task.FromResult(new DatasourceQueryResult { Success = true, Columns = Array.Empty<string>(), Rows = [] });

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
}
