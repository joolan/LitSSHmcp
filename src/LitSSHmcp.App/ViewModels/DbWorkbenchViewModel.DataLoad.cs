using LitSSHmcp.App.Services;
using LitSSHmcp.Core.Services.Datasource;

namespace LitSSHmcp.App.ViewModels;

/// <summary>
/// 数据库工作台的数据加载：数据源/库列表读取，以及切换数据源或刷新时的世代保护。
/// 从 DbWorkbenchViewModel.cs 拆出以满足结构预算。
/// </summary>
public sealed partial class DbWorkbenchViewModel
{
    // ---------- 数据加载 ----------

    private async Task LoadAsync()
    {
        try
        {
            _config = await _configService.LoadConfigAsync();
            History.Clear();
            foreach (var h in WorkbenchHistoryStore.Load())
                History.Add(h);

            // 刷新：先记住当前选择（Datasources.Clear() 会让顶部下拉把 SelectedItem 置空回写，
            // 必须在 Clear 之前取，且用 _lastDatasourceId 兜住这个瞬时 null）
            var keepId = SelectedDatasource?.Id ?? _lastDatasourceId ?? _pendingSelectId;
            var keepDb = SelectedDatabase;

            Datasources.Clear();
            foreach (var ds in _config.DataSources)
            {
                if (ds.Type.Equals("mysql", StringComparison.OrdinalIgnoreCase) ||
                    ds.Type.Equals("postgres", StringComparison.OrdinalIgnoreCase) ||
                    ds.Type.Equals("redis", StringComparison.OrdinalIgnoreCase) ||
                    ds.Type.Equals("sqlite", StringComparison.OrdinalIgnoreCase) ||
                    ds.Type.Equals("sqlserver", StringComparison.OrdinalIgnoreCase))
                    Datasources.Add(ds);
            }

            // 同一数据源刷新（按 Id 匹配新实例）时恢复库选择；首次打开/请求打开才用 _pendingSelectId / 第一个
            var initial = keepId is null
                ? Datasources.FirstOrDefault()
                : Datasources.FirstOrDefault(d => d.Id == keepId) ?? Datasources.FirstOrDefault();
            if (initial is not null && string.Equals(initial.Id, keepId, StringComparison.Ordinal))
                _preferredDatabase = keepDb;   // LoadDatabasesAsync 完成后优先恢复它
            _pendingSelectId = null;
            var sameInstance = ReferenceEquals(SelectedDatasource, initial);
            SelectedDatasource = initial;
            if (sameInstance && initial is not null)
            {
                // 配置缓存返回同一实例时 setter 不会触发（Set 判等失败），手动补一次刷新
                if (IsRedisDb) _ = _redis.ScanKeysAsync();
                else _ = LoadDatabasesAsync();
            }

            StatusMessage = Datasources.Count == 0
                ? "没有可用的 MySQL / PostgreSQL 数据源，请先在数据源管理中添加。"
                : $"已加载 {Datasources.Count} 个数据源（只读工作台）";
        }
        catch (Exception ex)
        {
            StatusMessage = "加载失败: " + ex.Message;
        }
    }

    /// <summary>请求打开时定位到指定数据源（先记住 id，待数据源列表加载完成后应用）。</summary>
    public void RequestSelect(string datasourceId)
    {
        var match = Datasources.FirstOrDefault(d => d.Id == datasourceId);
        if (match is not null)
            SelectedDatasource = match;
        else
            _pendingSelectId = datasourceId;
    }

    private async Task LoadDatabasesAsync()
    {
        var ds = SelectedDatasource;
        if (ds is null) return;
        var explorer = _registry.Get(ds.Type) as IDatabaseExplorer;
        if (explorer is null) { StatusMessage = $"{ds.Type} 不支持对象浏览"; return; }

        var generation = ++_databaseLoadGeneration;
        var dsId = ds.Id;
        Busy = true;
        StatusMessage = "读取数据库列表…";
        try
        {
            var dbs = await explorer.ListDatabasesAsync(ds);
            // 只接受「最新一次加载且仍属于当前数据源」的结果：切换数据源/刷新期间
            // 旧世代晚返回会串库（SQL Server 连到 "mysql"、SQLite 用错库名）。
            if (!IsDatabaseLoadCurrent(generation, dsId)) return;

            Databases.Clear();
            foreach (var db in dbs)
                Databases.Add(db);

            // 优先恢复刷新前选中的库（Databases.Clear() 会把下拉 SelectedItem 置空），
            // 其次数据源默认库，最后第一个
            var preferred = _preferredDatabase;
            _preferredDatabase = null;
            if (preferred is not null && dbs.Contains(preferred))
                SelectedDatabase = preferred;
            else
                SelectedDatabase = !string.IsNullOrWhiteSpace(ds.DefaultDatabase) && dbs.Contains(ds.DefaultDatabase!)
                    ? ds.DefaultDatabase
                    : Databases.FirstOrDefault();
            StatusMessage = $"库: {Databases.Count} 个";
        }
        catch (Exception ex)
        {
            if (IsDatabaseLoadCurrent(generation, dsId))
                StatusMessage = "读取数据库失败: " + ex.Message;
        }
        finally
        {
            // 旧世代不得抢先复位 Busy，否则新加载期间按钮会被错误启用。
            if (generation == _databaseLoadGeneration) Busy = false;
        }
    }

    /// <summary>库列表异步结果是否仍适用于当前窗口状态（世代 + 数据源 Id 双校验）。</summary>
    private bool IsDatabaseLoadCurrent(int generation, string dsId) =>
        generation == _databaseLoadGeneration &&
        string.Equals(SelectedDatasource?.Id, dsId, StringComparison.Ordinal);
}
