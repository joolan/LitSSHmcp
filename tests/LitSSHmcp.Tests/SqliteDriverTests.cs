using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Datasource;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LitSSHmcp.Tests;

/// <summary>SQLite 本机文件驱动：真实临时 .db 端到端 + 连接串只读分流 + 路径校验。</summary>
public class SqliteDriverTests : IDisposable
{
    private readonly string _dir;
    private readonly string _dbPath;

    public SqliteDriverTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "litssh-sqlite-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _dbPath = Path.Combine(_dir, "sample.db");

        using var conn = new SqliteConnection($"Data Source={_dbPath};Mode=ReadWriteCreate");
        conn.Open();
        Execute(conn, "CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT NOT NULL, email TEXT)");
        Execute(conn, "INSERT INTO users (name, email) VALUES ('alice', 'a@example.com'), ('bob', 'b@example.com')");
        Execute(conn, "CREATE INDEX idx_users_name ON users(name)");
        Execute(conn, "CREATE VIEW v_users AS SELECT id, name FROM users");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { /* ignore */ }
    }

    private DataSourceConfig Config(bool forceReadOnly = true) => new()
    {
        Type = "sqlite", Name = "test", FilePath = _dbPath, ForceReadOnly = forceReadOnly
    };

    private static void Execute(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    // ---------- 连接串只读分流 ----------

    [Fact]
    public void ConnectionString_force_read_only_uses_ReadOnly_mode()
    {
        var ds = Config(forceReadOnly: true);
        var builder = SqliteConnectionProvider.BuildConnectionString(ds);
        Assert.Equal(SqliteOpenMode.ReadOnly, builder.Mode);
        Assert.Equal(_dbPath, builder.DataSource);
    }

    [Fact]
    public void ConnectionString_persistent_read_only_uses_ReadOnly_mode()
    {
        var ds = Config(forceReadOnly: false);
        ds.ReadOnly = true;
        Assert.Equal(SqliteOpenMode.ReadOnly, SqliteConnectionProvider.BuildConnectionString(ds).Mode);
    }

    [Fact]
    public void ConnectionString_explicit_write_uses_ReadWrite_mode()
    {
        var ds = Config(forceReadOnly: false); // 显式写入：ForceReadOnly=false 且 ReadOnly=false
        Assert.Equal(SqliteOpenMode.ReadWrite, SqliteConnectionProvider.BuildConnectionString(ds).Mode);
    }

    [Fact]
    public async Task ReadOnly_connection_rejects_write_at_engine_level()
    {
        var driver = new SqliteDriver(new SqliteConnectionProvider());
        var result = await driver.ExecuteAsync(Config(forceReadOnly: true), "DELETE FROM users");
        Assert.False(result.Success);
        Assert.Contains("readonly", result.Error!, StringComparison.OrdinalIgnoreCase);
    }

    // ---------- 路径校验 ----------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ValidateFilePath_rejects_empty(string? path)
        => Assert.NotNull(SqliteConnectionProvider.ValidateFilePath(path));

    [Fact]
    public void ValidateFilePath_rejects_wrong_extension_and_missing_file()
    {
        Assert.Contains("扩展名", SqliteConnectionProvider.ValidateFilePath(Path.Combine(_dir, "x.txt"))!);
        Assert.Contains("不存在", SqliteConnectionProvider.ValidateFilePath(Path.Combine(_dir, "missing.db"))!);
    }

    [Fact]
    public void ValidateFilePath_accepts_existing_db()
        => Assert.Null(SqliteConnectionProvider.ValidateFilePath(_dbPath));

    // ---------- 驱动契约 ----------

    [Fact]
    public async Task TestAsync_succeeds_with_sqlite_version()
    {
        var result = await new SqliteDriver(new SqliteConnectionProvider()).TestAsync(Config());
        Assert.True(result.Success, result.Error);
        Assert.Contains("SQLite", result.Version!);
        Assert.Equal("local", result.AccessMode);
    }

    [Fact]
    public async Task QueryAsync_reads_rows_and_honors_max_rows()
    {
        var driver = new SqliteDriver(new SqliteConnectionProvider());
        var result = await driver.QueryAsync(Config(), "SELECT id, name FROM users ORDER BY id", maxRows: 1);
        Assert.True(result.Success, result.Error);
        Assert.Equal(new[] { "id", "name" }, result.Columns);
        Assert.Single(result.Rows);
        Assert.True(result.Truncated);
    }

    [Fact]
    public async Task ExplainAsync_uses_query_plan_columns()
    {
        var driver = new SqliteDriver(new SqliteConnectionProvider());
        var result = await driver.ExplainAsync(Config(), "SELECT * FROM users WHERE name='alice'");
        Assert.True(result.Success, result.Error);
        Assert.True(result.Columns.Length >= 3, "EXPLAIN QUERY PLAN 应返回多列");
        Assert.Contains(result.Columns, c => c.Equals("detail", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DiagnoseAsync_reports_file_and_table_count()
    {
        var result = await new SqliteDriver(new SqliteConnectionProvider()).DiagnoseAsync(Config());
        Assert.True(result.Success, result.Error);
        Assert.Equal(1L, result.Data["tableCount"]);
        Assert.True(Convert.ToInt64(result.Data["fileSizeBytes"]) > 0);
    }

    // ---------- IDatabaseExplorer / ISchemaObjectExplorer ----------

    [Fact]
    public async Task ListTables_excludes_sqlite_internal_tables()
    {
        var explorer = (IDatabaseExplorer)new SqliteDriver(new SqliteConnectionProvider());
        var tables = await explorer.ListTablesAsync(Config(), "main");
        Assert.Single(tables);
        Assert.Equal("users", tables[0].Name);
    }

    [Fact]
    public async Task ListColumns_reports_primary_key_and_nullability()
    {
        var explorer = (IDatabaseExplorer)new SqliteDriver(new SqliteConnectionProvider());
        var cols = await explorer.ListColumnsAsync(Config(), "main", "users");
        Assert.Equal(3, cols.Count);
        Assert.Contains(cols, c => c.Name == "id" && c.PrimaryKey);
        Assert.Contains(cols, c => c.Name == "email" && c.Nullable);
        Assert.Contains(cols, c => c.Name == "name" && !c.Nullable);
    }

    [Fact]
    public async Task Schema_explorer_lists_views_and_indexes()
    {
        var explorer = (ISchemaObjectExplorer)new SqliteDriver(new SqliteConnectionProvider());
        var views = await explorer.ListViewsAsync(Config(), "main");
        Assert.Single(views);
        Assert.Equal("v_users", views[0].Name);
        var indexes = await explorer.ListIndexesAsync(Config(), "main", "users");
        Assert.Contains(indexes, i => i.Name == "idx_users_name" && i.Columns.Contains("name"));
    }

    [Fact]
    public async Task Schema_explorer_reads_view_definition_and_rejects_procedures()
    {
        var provider = (ISchemaObjectDefinitionProvider)new SqliteDriver(new SqliteConnectionProvider());
        var ddl = await provider.GetObjectDefinitionAsync(Config(), "main", DbObjectDefinitionKind.View, "", "v_users");
        Assert.NotNull(ddl);
        Assert.Contains("CREATE VIEW", ddl, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("users", ddl, StringComparison.OrdinalIgnoreCase);
        Assert.Null(await provider.GetObjectDefinitionAsync(
            Config(), "main", DbObjectDefinitionKind.Procedure, "", "p_demo"));
    }

    [Fact]
    public async Task ListDatabases_returns_single_file_name()
    {
        var explorer = (IDatabaseExplorer)new SqliteDriver(new SqliteConnectionProvider());
        var dbs = await explorer.ListDatabasesAsync(Config());
        Assert.Single(dbs);
        Assert.Equal("sample", dbs[0]);
    }

    [Fact]
    public void Registry_indexes_sqlite_driver_by_type()
    {
        var registry = new DatasourceDriverRegistry(new IDatasourceDriver[] { new SqliteDriver(new SqliteConnectionProvider()) });
        Assert.Contains("sqlite", registry.SupportedTypes);
        Assert.IsType<SqliteDriver>(registry.GetRequired("SQLITE"));
    }
}
