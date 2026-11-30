using System.Data.SqlTypes;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Datasource;
using Xunit;

namespace LitSSHmcp.Tests;

/// <summary>
/// SQL Server 驱动纯逻辑测试（无真实库）：连接串/TLS 映射、实例名校验、元数据 SQL、
/// SHOWPLAN_XML 复位、ReadRow 归一化、注册表按 type 索引。
/// </summary>
public class SqlServerDriverTests
{
    private static DataSourceConfig Config(string? instance = null) => new()
    {
        Type = "sqlserver", Name = "ss", Host = "10.0.0.5", Port = 1433,
        Username = "sa", Password = "pwd", DefaultDatabase = "testdb", InstanceName = instance
    };

    // ---------- 连接串 ----------

    [Fact]
    public void Default_instance_uses_host_comma_port()
    {
        var cs = SqlServerConnectionProvider.BuildConnectionString(Config(), "10.0.0.5", 1433).ConnectionString;
        Assert.Contains("Data Source=10.0.0.5,1433", cs, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Initial Catalog=testdb", cs, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("User ID=sa", cs, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Integrated Security=False", cs, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Named_instance_uses_backslash_form()
    {
        var cs = SqlServerConnectionProvider.BuildConnectionString(Config("SQLEXPRESS"), "db-host", 1433).ConnectionString;
        Assert.Contains(@"Data Source=db-host\SQLEXPRESS", cs, StringComparison.OrdinalIgnoreCase);

        var csNonDefault = SqlServerConnectionProvider.BuildConnectionString(Config("INST"), "db-host", 1500).ConnectionString;
        Assert.Contains(@"Data Source=db-host\INST,1500", csNonDefault, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(DataSourceSslMode.None, false, false)]
    [InlineData(DataSourceSslMode.Preferred, true, true)]
    [InlineData(DataSourceSslMode.Required, true, true)]
    [InlineData(DataSourceSslMode.VerifyCA, true, false)]
    [InlineData(DataSourceSslMode.VerifyFull, true, false)]
    public void Ssl_mode_maps_to_encrypt_and_trust(DataSourceSslMode mode, bool encrypt, bool trust)
    {
        var (actualEncrypt, actualTrust) = SqlServerConnectionProvider.ResolveEncryption(mode, viaTunnel: false);
        Assert.Equal(encrypt, actualEncrypt);
        Assert.Equal(trust, actualTrust);
    }

    [Fact]
    public void Tunnel_always_trusts_certificate_and_disables_pooling()
    {
        var (encrypt, trust) = SqlServerConnectionProvider.ResolveEncryption(DataSourceSslMode.VerifyFull, viaTunnel: true);
        Assert.True(encrypt);
        Assert.True(trust);

        var cs = SqlServerConnectionProvider.BuildConnectionString(Config(), "127.0.0.1", 14345, viaTunnel: true).ConnectionString;
        Assert.Contains("Pooling=False", cs, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("SQLEXPRESS")]
    [InlineData("my_instance-1.data")]
    public void Valid_instance_names_pass(string? name)
        => Assert.Null(SqlServerConnectionProvider.ValidateInstanceName(name));

    [Theory]
    [InlineData("bad\\name")]
    [InlineData("bad;name")]
    [InlineData("a b")]
    public void Invalid_instance_names_rejected(string name)
        => Assert.NotNull(SqlServerConnectionProvider.ValidateInstanceName(name));

    // ---------- 元数据 SQL（无注入拼接） ----------

    [Fact]
    public void Metadata_uses_sys_catalog_and_parameterized_filters()
    {
        Assert.Contains("sys.databases", SqlServerDriver.ListDatabasesSql);
        Assert.Contains("sys.tables", SqlServerDriver.ListTablesSql);
        Assert.Contains("sys.extended_properties", SqlServerDriver.ListTablesSql);
        Assert.Contains("sys.columns", SqlServerDriver.ListColumnsSql);
        Assert.Contains("@schema", SqlServerDriver.ListColumnsSql);
        Assert.Contains("@table", SqlServerDriver.ListColumnsSql);
        Assert.Contains("sys.foreign_keys", SqlServerDriver.ListForeignKeysSql);
        Assert.Contains("sys.indexes", SqlServerDriver.ListIndexesSql);
        Assert.Contains("sys.dm_exec_query_stats", SqlServerDriver.DiagnoseSlowSql);
    }

    [Fact]
    public void Qualified_name_escapes_brackets()
        => Assert.Equal("[dbo].[a]]b]", SqlServerDriver.QualifiedName(null, "a]b"));

    [Fact]
    public void List_objects_sql_only_allows_known_catalog_views()
    {
        Assert.Contains("sys.views", SqlServerDriver.ListObjectsSql("sys.views"));
        Assert.Contains("sys.procedures", SqlServerDriver.ListObjectsSql("sys.procedures"));
    }

    [Fact]
    public void Definition_sql_uses_sql_modules_with_object_type_filter()
    {
        Assert.Contains("sys.sql_modules", SqlServerDriver.ViewDefinitionSql);
        Assert.Contains("o.type = 'V'", SqlServerDriver.ViewDefinitionSql);
        Assert.Contains("sys.sql_modules", SqlServerDriver.ProcedureDefinitionSql);
        Assert.Contains("o.type IN ('P','PC')", SqlServerDriver.ProcedureDefinitionSql);
        Assert.Contains("@schema", SqlServerDriver.ProcedureDefinitionSql);
    }

    // ---------- SHOWPLAN_XML ----------

    [Fact]
    public void Explain_normalizes_sql_without_explain_prefix()
    {
        Assert.Equal("SELECT * FROM t", SqlServerDriver.BuildExplainSql("  SELECT * FROM t;  "));
        Assert.DoesNotContain("EXPLAIN", SqlServerDriver.BuildExplainSql("SELECT 1"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Showplan_switch_constants_are_well_formed()
    {
        Assert.Equal("SET SHOWPLAN_XML ON", SqlServerDriver.ShowPlanOn);
        Assert.Equal("SET SHOWPLAN_XML OFF", SqlServerDriver.ShowPlanOff);
        Assert.NotEqual(SqlServerDriver.ShowPlanOn, SqlServerDriver.ShowPlanOff);
    }

    // ---------- ReadRow 归一化 ----------

    [Fact]
    public void Normalize_value_handles_sqlserver_specific_types()
    {
        Assert.Null(SqlServerDriver.NormalizeValue(DBNull.Value));
        Assert.Equal("d9d9d9d9-0000-0000-0000-000000000001",
            SqlServerDriver.NormalizeValue(Guid.Parse("d9d9d9d9-0000-0000-0000-000000000001")));
        Assert.Equal("01:02:03", SqlServerDriver.NormalizeValue(new TimeSpan(1, 2, 3)));
        Assert.Equal(Convert.ToBase64String(new byte[] { 1, 2 }), SqlServerDriver.NormalizeValue(new byte[] { 1, 2 }));
        Assert.Null(SqlServerDriver.NormalizeValue(SqlDecimal.Null));
        Assert.Null(SqlServerDriver.NormalizeValue(SqlString.Null));
        Assert.Equal("abc", SqlServerDriver.NormalizeValue(new SqlString("abc")));
        Assert.Equal(42, SqlServerDriver.NormalizeValue(42));
    }

    // ---------- 驱动契约与注册表 ----------

    [Fact]
    public void Driver_declares_sqlserver_type_and_explorer_capabilities()
    {
        var driver = new SqlServerDriver(new FakeProvider());
        Assert.Equal("sqlserver", driver.Type);
        Assert.IsAssignableFrom<IDatabaseExplorer>(driver);
        Assert.IsAssignableFrom<ISchemaObjectExplorer>(driver);
        Assert.IsAssignableFrom<ISchemaObjectDefinitionProvider>(driver);
    }

    [Fact]
    public async Task Prompt_uses_fake_provider_and_reports_connection_error()
    {
        var driver = new SqlServerDriver(new FakeProvider());
        var result = await driver.TestAsync(Config());
        Assert.False(result.Success);
        Assert.Contains("fake", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Registry_indexes_sqlserver_by_type()
    {
        var registry = new DatasourceDriverRegistry(new IDatasourceDriver[] { new SqlServerDriver(new FakeProvider()) });
        Assert.Same(registry.GetRequired("SQLSERVER"), registry.Get("sqlserver"));
        Assert.Contains("sqlserver", registry.SupportedTypes, StringComparer.OrdinalIgnoreCase);
    }

    private sealed class FakeProvider : ISqlServerConnectionProvider
    {
        public Task<ISqlServerSession> OpenAsync(DataSourceConfig ds, CancellationToken ct = default)
            => throw new InvalidOperationException("fake provider cannot open a real connection");
    }
}
