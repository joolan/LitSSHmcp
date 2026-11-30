using System.IO;
using LitSSHmcp.App.ViewModels;
using LitSSHmcp.Core.Models;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>SQLite 数据源第一批：生效配置只读意图 / FilePath 复制 / 类型下拉与白名单文本守门。</summary>
public class SqliteDatasourceFirstBatchTests
{
    // BaseDirectory = <repo>/tests/LitSSHmcp.App.Tests/bin/Debug/net8.0/，上 5 级到仓库根。
    private static readonly string RepoRoot = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    private static string Read(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { RepoRoot }.Concat(parts).ToArray()));

    private static DataSourceConfig SqliteDs() => new()
    {
        Type = "sqlite", Name = "local", FilePath = @"C:\data\sample.db", ReadOnly = true
    };

    // ---------- Effective 只读意图与字段复制 ----------

    [Fact]
    public void Effective_default_propagates_force_read_only_and_file_path()
    {
        var ds = SqliteDs();
        var effective = DbWorkbenchViewModel.Effective(ds, null);
        Assert.True(effective.ForceReadOnly);
        Assert.Equal(ds.FilePath, effective.FilePath);
        Assert.NotSame(ds, effective); // 只读意图需要独立副本
    }

    [Fact]
    public void Effective_explicit_write_clears_force_read_only()
    {
        var ds = SqliteDs();
        ds.ReadOnly = false;
        var effective = DbWorkbenchViewModel.Effective(ds, null, forceReadOnly: false);
        Assert.False(effective.ForceReadOnly);
        Assert.Equal(ds.FilePath, effective.FilePath);
    }

    [Fact]
    public void Effective_copies_file_path_when_switching_database()
    {
        var ds = SqliteDs();
        var effective = DbWorkbenchViewModel.Effective(ds, "other");
        Assert.Equal("other", effective.DefaultDatabase);
        Assert.Equal(ds.FilePath, effective.FilePath);
        Assert.True(effective.ForceReadOnly);
    }

    [Fact]
    public void ForceReadOnly_is_not_persisted_to_config_json()
    {
        var prop = typeof(DataSourceConfig).GetProperty(nameof(DataSourceConfig.ForceReadOnly));
        Assert.NotNull(prop);
        Assert.Contains(prop!.CustomAttributes,
            a => a.AttributeType.Name == "JsonIgnoreAttribute");
    }

    // ---------- 类型下拉 / 映射 / 白名单文本守门 ----------

    [Fact]
    public void Edit_window_exposes_sqlite_type_and_file_path_picker()
    {
        var xaml = Read("src", "LitSSHmcp.App", "Views", "DatasourceEditWindow.xaml");
        Assert.Contains("ComboBoxItem Content=\"SQLite\"", xaml);
        Assert.Contains("PathPicker Value=\"{Binding FilePath, Mode=TwoWay}\"", xaml);
        Assert.Contains("Binding IsSqlite", xaml);
    }

    [Fact]
    public void Edit_vm_maps_sqlite_type_index_and_forces_read_only_default()
    {
        var src = Read("src", "LitSSHmcp.App", "ViewModels", "DatasourceEditViewModel.cs");
        Assert.Contains("\"sqlite\" => 3", src);
        Assert.Contains("3 => \"sqlite\"", src);
        Assert.Contains("TypeIndex == 3 && datasource is null", src);
        Assert.Contains("SqliteConnectionProvider.ValidateFilePath(FilePath)", src);
    }

    [Fact]
    public void Workbench_and_manager_whitelists_include_sqlite()
    {
        var workbench = Read("src", "LitSSHmcp.App", "ViewModels", "DbWorkbenchViewModel.cs");
        Assert.Contains("\"sqlite\"", workbench);
        Assert.Contains("is \"mysql\" or \"postgres\" or \"sqlite\"", workbench);
        var manage = Read("src", "LitSSHmcp.App", "ViewModels", "DatasourceManageViewModel.cs");
        Assert.Contains("is \"mysql\" or \"postgres\" or \"sqlite\"", manage);
        var menu = Read("src", "LitSSHmcp.App", "Views", "DatasourceManageView.xaml.cs");
        Assert.Contains("Equals(\"sqlite\", StringComparison.OrdinalIgnoreCase)", menu);
    }

    [Fact]
    public void Display_converter_maps_sqlite()
    {
        var src = Read("src", "LitSSHmcp.App", "Controls", "DisplayConverters.cs");
        Assert.Contains("\"sqlite\" => \"SQLite\"", src);
    }
}
