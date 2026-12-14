using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Datasource;

namespace LitSSHmcp.App.ViewModels;

/// <summary>
/// 对象树的异步加载与世代保护：从 WorkbenchObjectBrowser.cs 拆出以满足结构预算。
/// </summary>
internal sealed partial class WorkbenchObjectBrowser
{
    /// <summary>加载当前库的表/视图/存储过程并重建对象树。</summary>
    public async Task LoadSchemaAsync(bool forceRefresh = false)
    {
        var ds = _host.SelectedDatasource;
        var database = _host.SelectedDatabase;
        if (ds is null || string.IsNullOrWhiteSpace(database)) return;
        var explorer = _host.Registry.Get(ds.Type) as IDatabaseExplorer;
        if (explorer is null) return;

        // 捕获本次加载的「数据源 + 库」并分配世代：异步期间用户切换数据源/库后，
        // 旧结果不得写入集合或状态栏（此前会出现「表已加载但状态栏报另一个库的错」）。
        var generation = ++_schemaGeneration;
        var dsId = ds.Id;

        if (forceRefresh && _host.Registry.Get(ds.Type) is IRemoteSqliteMetadataCache cache)
            cache.InvalidateMetadata(ds);

        _host.Busy = true;
        try
        {
            var eff = _host.EffectiveForSchema(ds, database);
            Tables.Clear();
            var warnings = new List<string>();

            try
            {
                var tables = await explorer.ListTablesAsync(eff, database);
                if (!IsCurrent(generation, dsId, database)) return;
                foreach (var t in tables)
                    Tables.Add(t);
            }
            catch (Exception ex)
            {
                if (!IsCurrent(generation, dsId, database)) return;
                warnings.Add("表: " + ex.Message);
            }

            if (!IsCurrent(generation, dsId, database)) return;
            Views.Clear();
            Procedures.Clear();
            if (_host.Registry.Get(ds.Type) is ISchemaObjectExplorer objExplorer)
            {
                try
                {
                    var views = await objExplorer.ListViewsAsync(eff, database);
                    if (!IsCurrent(generation, dsId, database)) return;
                    foreach (var v in views)
                        Views.Add(v);
                }
                catch (Exception ex)
                {
                    if (!IsCurrent(generation, dsId, database)) return;
                    warnings.Add("视图: " + ex.Message);
                }
                try
                {
                    var procedures = await objExplorer.ListProceduresAsync(eff, database);
                    if (!IsCurrent(generation, dsId, database)) return;
                    foreach (var p in procedures)
                        Procedures.Add(p);
                }
                catch (Exception ex)
                {
                    if (!IsCurrent(generation, dsId, database)) return;
                    warnings.Add("存储过程: " + ex.Message);
                }
            }

            if (!IsCurrent(generation, dsId, database)) return;
            RebuildObjectTree();
            var status = warnings.Count == 0
                ? $"表 {Tables.Count} · 视图 {Views.Count} · 存储过程 {Procedures.Count}"
                : $"部分对象读取失败（{string.Join("；", warnings)}）";
            if (warnings.Count == 0 && Tables.Count == 0 && Views.Count == 0 &&
                ds.SqliteLocation == SqliteLocation.RemoteSsh)
                status += "（远程 SQLite 未发现表；请确认 remotePath 指向有表的库，并检查权限/WAL）";
            _host.StatusMessage = status;
        }
        catch (Exception ex)
        {
            if (IsCurrent(generation, dsId, database))
                _host.StatusMessage = "读取对象失败: " + ex.Message;
        }
        finally
        {
            if (generation == _schemaGeneration) _host.Busy = false;
        }
    }

    /// <summary>本次对象树加载是否仍是窗口当前状态（世代 + 数据源 Id + 库名三校验）。</summary>
    private bool IsCurrent(int generation, string dsId, string? database) =>
        generation == _schemaGeneration &&
        string.Equals(_host.SelectedDatasource?.Id, dsId, StringComparison.Ordinal) &&
        string.Equals(_host.SelectedDatabase, database, StringComparison.Ordinal);
}
