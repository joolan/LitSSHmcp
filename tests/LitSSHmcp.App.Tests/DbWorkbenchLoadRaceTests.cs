using System.IO;
using LitSSHmcp.App.ViewModels;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Datasource;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>
/// 双击数据源打开工作台时的串库竞态：配置服务带内存缓存时 LoadAsync 可能同步完成并先选中
/// 列表第一个数据源、发起一次 ListDatabasesAsync；随后 RequestSelect 切到目标数据源又发起一次。
/// 旧加载晚返回会把上一个源的库名（如 mysql）写进新数据源的库下拉 / 生效连接串。
/// </summary>
public class DbWorkbenchLoadRaceTests
{
    [Fact]
    public async Task Stale_schema_load_does_not_overwrite_new_datasource()
    {
        var dsA = new DataSourceConfig { Id = "A", Name = "A", Type = "fake" };
        var dsB = new DataSourceConfig { Id = "B", Name = "B", Type = "fake" };
        var driver = new FakeDriver
        {
            FirstGate = new TaskCompletionSource<IReadOnlyList<DbTableInfo>>(
                TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var host = new FakeHost(new FakeRegistry(driver))
        {
            SelectedDatasource = dsA,
            SelectedDatabase = "mysql"
        };
        var browser = new WorkbenchObjectBrowser(host);

        // 第一次加载挂在 ListTablesAsync 上（模拟 MySQL 慢查询）
        var stale = browser.LoadSchemaAsync();

        // 期间用户双击了另一个数据源：宿主状态切换 + 对象树清空
        host.SelectedDatasource = dsB;
        host.SelectedDatabase = "dbB";
        browser.Clear();
        await browser.LoadSchemaAsync();

        // 旧加载此刻才返回，必须被丢弃
        driver.FirstGate!.SetResult(new[] { new DbTableInfo { Name = "STALE" } });
        await stale;

        Assert.Single(browser.Tables);
        Assert.Equal("T2", browser.Tables[0].Name);
        Assert.DoesNotContain("失败", host.StatusMessage);
        Assert.False(host.Busy);
        // eff 的 DefaultDatabase 必须与本次捕获的 database 一致，不能拿"当前库"去拼旧数据源
        Assert.All(driver.Calls, c => Assert.Equal(c.Database, c.DefaultDatabase));
    }

    [Fact]
    public void Datasource_switch_invalidates_in_flight_database_load()
    {
        var root = FindRepoRoot();
        var viewModels = Path.Combine(root, "src", "LitSSHmcp.App", "ViewModels");
        var vm = File.ReadAllText(Path.Combine(viewModels, "DbWorkbenchViewModel.cs"))
                 + File.ReadAllText(Path.Combine(viewModels, "DbWorkbenchViewModel.DataLoad.cs"));
        var win = File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.App", "Views", "DbWorkbenchWindow.xaml.cs"));
        var browser = File.ReadAllText(Path.Combine(viewModels, "WorkbenchObjectBrowser.cs"))
                      + File.ReadAllText(Path.Combine(viewModels, "WorkbenchObjectBrowser.Load.cs"));

        // VM：世代令牌 + 切换时清空残留库名 + 构造时直接定位目标数据源
        Assert.Contains("_databaseLoadGeneration", vm);
        Assert.Contains("IsDatabaseLoadCurrent(generation, dsId)", vm);
        Assert.Contains("_selectedDatabase = null", vm);
        Assert.Contains("initialDatasourceId", vm);
        Assert.Contains("EffectiveForSchema(DataSourceConfig ds, string? database)", vm);
        // 窗口：把双击的数据源 id 传进 VM，避免先连第一个数据源再切换
        Assert.Contains("initialDatasourceId: initial?.Id", win);
        // 对象树：同样按世代丢弃旧结果，且 eff 用捕获的库
        Assert.Contains("_schemaGeneration", browser);
        Assert.Contains("IsCurrent(generation, dsId, database)", browser);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "LitSSHmcp.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("未找到仓库根目录(含 LitSSHmcp.slnx)");
    }

    private sealed class FakeHost : IWorkbenchObjectBrowserHost
    {
        public FakeHost(IDatasourceDriverRegistry registry) => Registry = registry;
        public DataSourceConfig? SelectedDatasource { get; set; }
        public string? SelectedDatabase { get; set; }
        public DbTableInfo? SelectedTable { get; set; }
        public bool Busy { get; set; }
        public string StatusMessage { get; set; } = string.Empty;
        public IDatasourceDriverRegistry Registry { get; }

        public DataSourceConfig EffectiveForSchema(DataSourceConfig ds, string? database) =>
            new() { Id = ds.Id, Name = ds.Name, Type = ds.Type, DefaultDatabase = database };
    }

    private sealed class FakeRegistry : IDatasourceDriverRegistry
    {
        private readonly IDatasourceDriver _driver;
        public FakeRegistry(IDatasourceDriver driver) => _driver = driver;
        public IDatasourceDriver? Get(string type) => _driver;
        public IDatasourceDriver GetRequired(string type) => _driver;
        public IReadOnlyCollection<string> SupportedTypes => new[] { "fake" };
    }

    private sealed class FakeDriver : IDatasourceDriver, IDatabaseExplorer
    {
        private int _callIndex;
        public string Type => "fake";
        public TaskCompletionSource<IReadOnlyList<DbTableInfo>>? FirstGate { get; set; }
        public List<(string? DefaultDatabase, string Database)> Calls { get; } = new();

        public Task<IReadOnlyList<string>> ListDatabasesAsync(DataSourceConfig ds, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>(new[] { "db" });

        public Task<IReadOnlyList<DbTableInfo>> ListTablesAsync(DataSourceConfig ds, string database, CancellationToken ct = default)
        {
            Calls.Add((ds.DefaultDatabase, database));
            if (++_callIndex == 1 && FirstGate is not null)
                return FirstGate.Task;
            return Task.FromResult<IReadOnlyList<DbTableInfo>>(new[] { new DbTableInfo { Name = "T2" } });
        }

        public Task<IReadOnlyList<DbColumnInfo>> ListColumnsAsync(DataSourceConfig ds, string database,
            string table, string? schema = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DbColumnInfo>>(Array.Empty<DbColumnInfo>());

        public Task<DatasourceTestResult> TestAsync(DataSourceConfig ds, CancellationToken ct = default) =>
            throw new NotImplementedException();
        public Task<DatasourceQueryResult> QueryAsync(DataSourceConfig ds, string sql, int maxRows, CancellationToken ct = default) =>
            throw new NotImplementedException();
        public Task<DatasourceExecuteResult> ExecuteAsync(DataSourceConfig ds, string sql, CancellationToken ct = default) =>
            throw new NotImplementedException();
        public Task<DatasourceQueryResult> ExplainAsync(DataSourceConfig ds, string sql, CancellationToken ct = default) =>
            throw new NotImplementedException();
        public Task<DatasourceDiagnosticsResult> DiagnoseAsync(DataSourceConfig ds, CancellationToken ct = default) =>
            throw new NotImplementedException();
    }
}
