using System.Text.Json;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Datasource;
using LitSSHmcp.Core.Services.Security;
using LitSSHmcp.Core.Services.SSH;
using LitSSHmcp.Core.Services.Storage;
using Xunit;

namespace LitSSHmcp.Tests;

/// <summary>
/// 真实 SQL Server 端到端（**默认跳过**）：仅当设置 <c>LITSSH_TEST_SQLSERVER=1</c> 时执行。
/// 数据源取自本机 config.json（DPAPI 解密走 ConfigService 真实链路），默认条目名 win2008-sqlserver，
/// 可用 <c>LITSSH_TEST_SQLSERVER_NAME</c> 覆盖。覆盖：连接/对象浏览/查询/计划/诊断/写入闭环 + 值归一化 JSON 可序列化。
/// </summary>
public class SqlServerEndToEndTests
{
    private static async Task<DataSourceConfig?> LoadDatasourceAsync()
    {
        var config = await new ConfigService().LoadConfigAsync();
        var name = Environment.GetEnvironmentVariable("LITSSH_TEST_SQLSERVER_NAME") ?? "win2008-sqlserver";
        return config.DataSources.FirstOrDefault(ds =>
            ds.Type.Equals("sqlserver", StringComparison.OrdinalIgnoreCase) &&
            ds.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    private static (SqlServerDriver Driver, DataSourceConfig Ds) Create()
    {
        var security = new SecurityOptionsProvider();
        var provider = new SqlServerConnectionProvider(
            new ConfigService(), new FileSshKnownHostsStore(), security,
            new TargetLimiter(security, ConfigPaths.TargetStateDir));
        return (new SqlServerDriver(provider), null!);
    }

    [Fact]
    public async Task Full_chain_against_real_sqlserver()
    {
        if (Environment.GetEnvironmentVariable("LITSSH_TEST_SQLSERVER") != "1")
            return;

        var ds = await LoadDatasourceAsync();
        Assert.NotNull(ds);
        // 真实链路必须能解密 DPAPI 密文；解密失败时 provider 会带密文登录并报登录失败。
        Assert.False(DpapiSecretProtectorHelper.IsProtected(ds!.Password), "密码应已由 ConfigService 解密");

        var (driver, _) = Create();

        // 1. 连接测试：版本号可读
        var test = await driver.TestAsync(ds);
        Assert.True(test.Success, "TestAsync 失败: " + test.Error);
        Assert.Contains("Microsoft SQL Server", test.Version ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Direct", test.AccessMode);

        // 2. 数据库列表：至少有 master
        var databases = await driver.ListDatabasesAsync(ds);
        Assert.Contains("master", databases);

        // 3. 在 master 的 dbo.spt_monitor（SQL Server 自带表）上浏览表/列
        var tables = await driver.ListTablesAsync(ds, "master");
        Assert.NotEmpty(tables);
        var table = tables.FirstOrDefault(t => t.Name == "spt_monitor" && t.Schema == "dbo")
            ?? tables.First();
        var columns = await driver.ListColumnsAsync(ds, "master", table.Name, table.Schema);
        Assert.NotEmpty(columns);
        Assert.All(columns, c => Assert.False(string.IsNullOrEmpty(c.Name)));

        // 4. 查询 + 值归一化（uniqueidentifier/decimal/varbinary/datetimeoffset 全部可 JSON 序列化）
        var query = await driver.QueryAsync(ds, """
            SELECT CAST('6F9619FF-8B86-D011-B42D-00C04FC964FF' AS uniqueidentifier) AS g,
                   CAST(123.45 AS decimal(18,4)) AS d,
                   CAST(0x1234 AS varbinary(8)) AS b,
                   CAST('2026-11-29 12:00:00 +08:00' AS datetimeoffset) AS dto,
                   CAST('2026-11-29 12:00:00' AS datetime) AS dt,
                   CAST('01:02:03' AS time) AS t,
                   N'中文' AS s
            """, 10);
        Assert.True(query.Success, "QueryAsync 失败: " + query.Error);
        var row = Assert.Single(query.Rows);
        Assert.Equal("6f9619ff-8b86-d011-b42d-00c04fc964ff", row["g"]?.ToString());
        Assert.Equal("123.4500", row["d"]?.ToString());
        Assert.Equal("EjQ=", row["b"]?.ToString());
        Assert.Equal("中文", row["s"]?.ToString());
        // 归一化后必须能过 JSON 序列化（Guid/SqlDecimal/DateTimeOffset 原始类型会炸）
        _ = JsonSerializer.Serialize(row);

        // 5. 执行计划：SHOWPLAN_XML 返回可解析 XML，且 finally 复位后查询仍正常执行
        var plan = await driver.ExplainAsync(ds, "SELECT name FROM sys.databases WHERE database_id = 1");
        Assert.True(plan.Success, "ExplainAsync 失败: " + plan.Error);
        var xml = Assert.Single(plan.Rows)["QueryPlan"]?.ToString();
        Assert.Contains("ShowPlanXML", xml ?? string.Empty);
        Assert.Contains("RelOp", xml ?? string.Empty);
        var afterPlan = await driver.QueryAsync(ds, "SELECT 1 AS ok", 5);
        Assert.True(afterPlan.Success, "Explain 后查询失败（SHOWPLAN 复位被污染）: " + afterPlan.Error);
        Assert.Equal("1", afterPlan.Rows.Single()["ok"]?.ToString());

        // 6. 诊断：DMV 可读
        var diag = await driver.DiagnoseAsync(ds);
        Assert.True(diag.Success, "DiagnoseAsync 失败: " + diag.Error);
        Assert.NotNull(diag.Data);
        Assert.True(diag.Data.ContainsKey("version"));
        Assert.True(diag.Data.ContainsKey("sessions"));

        // 7. 写入闭环：建表 → 插入 → 查询 → 清理（在 tempdb 外用独立表，结尾 DROP）
        var tableName = "litssh_e2e_" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var create = await driver.ExecuteAsync(ds,
                $"CREATE TABLE dbo.[{tableName}] (id int PRIMARY KEY, name nvarchar(50))");
            Assert.True(create.Success, "CREATE 失败: " + create.Error);

            var insert = await driver.ExecuteAsync(ds,
                $"INSERT INTO dbo.[{tableName}] (id, name) VALUES (1, N'端到端')");
            Assert.True(insert.Success, "INSERT 失败: " + insert.Error);
            Assert.Equal(1, insert.RowsAffected);

            var select = await driver.QueryAsync(ds, $"SELECT name FROM dbo.[{tableName}] WHERE id = 1", 5);
            Assert.True(select.Success);
            Assert.Equal("端到端", Assert.Single(select.Rows)["name"]?.ToString());
        }
        finally
        {
            await driver.ExecuteAsync(ds, $"IF OBJECT_ID('dbo.[{tableName}]') IS NOT NULL DROP TABLE dbo.[{tableName}]");
        }
    }

    [Fact]
    public async Task Registry_dispatches_sqlserver_and_workbench_explorer_works()
    {
        if (Environment.GetEnvironmentVariable("LITSSH_TEST_SQLSERVER") != "1")
            return;

        var ds = await LoadDatasourceAsync();
        Assert.NotNull(ds);

        // 经注册表取驱动（工作台/MCP 同一派发路径）
        var registry = new DatasourceDriverRegistry(new IDatasourceDriver[]
        {
            new SqliteDriver(new SqliteConnectionProvider()),
            new SqlServerDriver(new SqlServerConnectionProvider(
                new ConfigService(), new FileSshKnownHostsStore(), new SecurityOptionsProvider(),
                new TargetLimiter(new SecurityOptionsProvider(), ConfigPaths.TargetStateDir)))
        });
        var driver = registry.GetRequired("sqlserver");
        Assert.Equal("sqlserver", driver.Type);

        var dbExplorer = Assert.IsAssignableFrom<IDatabaseExplorer>(driver);
        var databases = await dbExplorer.ListDatabasesAsync(ds);
        Assert.NotEmpty(databases);

        var schema = Assert.IsAssignableFrom<ISchemaObjectExplorer>(driver);
        var firstDb = databases.FirstOrDefault(d => d is not ("master" or "tempdb" or "model" or "msdb")) ?? "master";
        var tables = await dbExplorer.ListTablesAsync(ds, firstDb);
        if (tables.Count > 0)
        {
            var t = tables[0];
            var indexes = await schema.ListIndexesAsync(ds, firstDb, t.Name, t.Schema);
            Assert.NotNull(indexes);
            var fks = await schema.ListForeignKeysAsync(ds, firstDb, t.Name, t.Schema);
            Assert.NotNull(fks);
        }
    }
}

/// <summary>暴露 internal 的密文判定给测试（同程序集外用最简包装）。</summary>
internal static class DpapiSecretProtectorHelper
{
    private static readonly DpapiSecretProtector Protector = new();
    public static bool IsProtected(string? value) => Protector.IsProtected(value);
}
