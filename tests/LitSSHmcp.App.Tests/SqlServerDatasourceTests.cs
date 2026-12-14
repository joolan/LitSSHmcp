using System.IO;
using LitSSHmcp.App.ViewModels;
using LitSSHmcp.Core.Models;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>
/// SQL Server 正式接入守门：四处 DI 装配、类型映射、白名单、InstanceName 生效复制与 AI 提示词方言段。
/// 纯文本/纯逻辑，不连真实库。
/// </summary>
public class SqlServerDatasourceTests
{
    private static readonly string RepoRoot = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    private static string Read(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot }.Concat(parts).ToArray()));

    // ---------- 生效配置：InstanceName 必须随切库/只读副本复制 ----------

    [Fact]
    public void Effective_copies_instance_name()
    {
        var ds = new DataSourceConfig
        {
            Type = "sqlserver", Name = "ss", Host = "h", InstanceName = "SQLEXPRESS"
        };
        var effective = DbWorkbenchViewModel.Effective(ds, "otherdb");
        Assert.Equal("SQLEXPRESS", effective.InstanceName);
        Assert.Equal("otherdb", effective.DefaultDatabase);
        Assert.True(effective.ForceReadOnly);
    }

    [Fact]
    public void InstanceName_is_persisted_to_config_json()
    {
        var prop = typeof(DataSourceConfig).GetProperty(nameof(DataSourceConfig.InstanceName));
        Assert.NotNull(prop);
        Assert.DoesNotContain(prop!.CustomAttributes, a => a.AttributeType.Name == "JsonIgnoreAttribute");
    }

    // ---------- 四处 DI 装配 ----------

    [Fact]
    public void Mcp_program_registers_provider_and_driver()
    {
        var program = Read("src", "LitSSHmcp.McpServer", "Program.cs");
        Assert.Contains("AddSingleton<ISqlServerConnectionProvider, SqlServerConnectionProvider>()", program);
        Assert.Contains("AddSingleton<IDatasourceDriver, SqlServerDriver>()", program);
    }

    [Fact]
    public void App_factory_registers_driver_in_both_registries()
    {
        var factory = Read("src", "LitSSHmcp.App", "Services", "AppServiceFactory.cs");
        Assert.Equal(2, CountOccurrences(factory, "new SqlServerConnectionProvider("));
        Assert.Equal(2, CountOccurrences(factory, "new SqlServerDriver("));
    }

    [Fact]
    public void Edit_viewmodel_uses_app_driver_factory_for_test_connection()
    {
        var vm = Read("src", "LitSSHmcp.App", "ViewModels", "DatasourceEditViewModel.cs");
        Assert.Contains("AppServiceFactory.CreateDriverRegistry(_configService)", vm);
        Assert.DoesNotContain("new SqlServerConnectionProvider(", vm);
        Assert.DoesNotContain("new SqlServerDriver(", vm);
    }

    // ---------- 编辑页类型映射 ----------

    [Fact]
    public void Edit_window_exposes_sqlserver_type_and_instance_name()
    {
        var xaml = Read("src", "LitSSHmcp.App", "Views", "DatasourceEditWindow.xaml");
        Assert.Contains("ComboBoxItem Content=\"SQL Server\"", xaml);
        Assert.Contains("Label=\"实例名\"", xaml);
        Assert.Contains("Binding InstanceName", xaml);
    }

    [Fact]
    public void Edit_viewmodel_maps_type_index_and_default_port()
    {
        var vm = Read("src", "LitSSHmcp.App", "ViewModels", "DatasourceEditViewModel.cs");
        Assert.Contains("\"sqlserver\" or \"sql server\" => 4", vm);
        Assert.Contains("4 => \"1433\"", vm);
        Assert.Contains("4 => \"sqlserver\"", vm);
        Assert.Contains("IsSqlServer => TypeIndex == 4", vm);
    }

    // ---------- 白名单与 AI 方言 ----------

    [Fact]
    public void Workbench_and_manage_whitelist_sqlserver()
    {
        // 数据加载（含数据源白名单）已拆到 DbWorkbenchViewModel.DataLoad.cs 以满足结构预算
        var workbench = Read("src", "LitSSHmcp.App", "ViewModels", "DbWorkbenchViewModel.cs")
                        + Read("src", "LitSSHmcp.App", "ViewModels", "DbWorkbenchViewModel.DataLoad.cs");
        Assert.Contains("ds.Type.Equals(\"sqlserver\", StringComparison.OrdinalIgnoreCase)", workbench);
        Assert.Contains("SupportsDatasourceAi =>", workbench);

        var manage = Read("src", "LitSSHmcp.App", "ViewModels", "DatasourceManageViewModel.cs");
        Assert.Contains("is \"mysql\" or \"postgres\" or \"sqlite\" or \"sqlserver\"", manage);

        var menu = Read("src", "LitSSHmcp.App", "Views", "DatasourceManageView.xaml.cs");
        Assert.Contains("ds.Type.Equals(\"sqlserver\", StringComparison.OrdinalIgnoreCase)", menu);
    }

    [Fact]
    public void Type_converter_shows_sqlserver_display_name()
    {
        var converters = Read("src", "LitSSHmcp.App", "Controls", "DisplayConverters.cs");
        Assert.Contains("\"sqlserver\" or \"sql server\" => \"SQL Server\"", converters);
    }

    [Fact]
    public void Ai_system_prompt_teaches_tsql_dialect()
    {
        var ai = Read("src", "LitSSHmcp.App", "ViewModels", "DatasourceAiViewModel.cs");
        Assert.Contains("SqlDialect.IsSqlServer(_datasource.Type)", ai);
        Assert.Contains("【SQL Server 方言】", ai);
        Assert.Contains("SHOWPLAN_XML", ai);
        Assert.Contains("禁止 EXEC/EXECUTE", ai);
    }

    [Fact]
    public void Sqlserver_plan_parser_and_partial_exist()
    {
        var parser = Read("src", "LitSSHmcp.Core", "Services", "Sql", "SqlPlanParser.cs");
        Assert.Contains("ParseSqlServerXml", parser);
        Assert.Contains("RelOp", parser);

        var partial = Read("src", "LitSSHmcp.App", "ViewModels", "DbWorkbenchViewModel.SqlServer.cs");
        Assert.Contains("TryExplainSqlServerAsync", partial);
    }

    private static int CountOccurrences(string text, string token)
    {
        var count = 0;
        var idx = 0;
        while ((idx = text.IndexOf(token, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += token.Length;
        }
        return count;
    }
}
