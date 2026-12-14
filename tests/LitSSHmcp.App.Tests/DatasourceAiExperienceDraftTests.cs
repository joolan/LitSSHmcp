using System.IO;
using LitSSHmcp.Agent;
using LitSSHmcp.App.Services.DatasourceAi;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>数据源 AI 记忆闭环（A 层）：候选经验脱敏、草稿幂等隔离、召回资产硬锁定与顺手修复的源码守门。</summary>
public class DatasourceAiExperienceDraftTests
{
    private const string Sql =
        "SELECT u.id, u.name, o.amount FROM users u JOIN orders o ON o.user_id = u.id " +
        "WHERE u.phone = '13800138000' AND o.status = 2 ORDER BY o.created_at DESC LIMIT 20";

    [Fact]
    public void Build_strips_literals_but_keeps_query_structure()
    {
        var candidate = DatasourceAiExperienceDrafts.Build(
            "查一下这个手机号最近的订单", Sql, "orders 通过 user_id 关联 users", "ds1", "shop");

        Assert.NotNull(candidate);
        Assert.DoesNotContain("13800138000", candidate!.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("'13800138000'", candidate.Content, StringComparison.Ordinal);
        Assert.Contains("可复用查询骨架", candidate.Content, StringComparison.Ordinal);
        Assert.Contains("users", candidate.Content, StringComparison.Ordinal);
        Assert.Contains("JOIN orders", candidate.Content, StringComparison.Ordinal);
        Assert.Contains("?", candidate.Content, StringComparison.Ordinal);
        Assert.Contains("结论要点", candidate.Content, StringComparison.Ordinal);
        Assert.Contains("ds1", candidate.Key, StringComparison.Ordinal);
        Assert.Contains("datasource-ai:ds1:shop:", candidate.DedupeKey, StringComparison.Ordinal);
        Assert.Contains("用户确认执行成功", candidate.Evidence, StringComparison.Ordinal);
    }

    [Fact]
    public void NormalizeSql_keeps_quoted_identifiers_and_removes_literals()
    {
        var skeleton = DatasourceAiExperienceDrafts.NormalizeSql(
            "SELECT \"name\", [dbo].[t] FROM t WHERE x = 'a''b' AND n = 42");

        Assert.Contains("\"name\"", skeleton, StringComparison.Ordinal);
        Assert.Contains("[dbo].[t]", skeleton, StringComparison.Ordinal);
        Assert.DoesNotContain("a''b", skeleton, StringComparison.Ordinal);
        Assert.DoesNotContain("42", skeleton, StringComparison.Ordinal);
        Assert.Contains("?", skeleton, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_rejects_missing_or_trivial_inputs()
    {
        Assert.Null(DatasourceAiExperienceDrafts.Build(null, Sql, null, "ds1", "shop"));
        Assert.Null(DatasourceAiExperienceDrafts.Build("问题", null, null, "ds1", "shop"));
        Assert.Null(DatasourceAiExperienceDrafts.Build("问题", "SELECT 1", null, "ds1", "shop"));
        Assert.Null(DatasourceAiExperienceDrafts.Build("   ", Sql, null, "ds1", "shop"));
    }

    [Fact]
    public void Dedupe_key_is_stable_and_isolated_by_datasource_database_and_skeleton()
    {
        static string Key(string sql, string ds, string db) =>
            DatasourceAiExperienceDrafts.Build("同一个问题", sql, null, ds, db)!.DedupeKey;

        Assert.Equal(Key(Sql, "ds1", "shop"), Key(Sql, "ds1", "shop"));
        Assert.NotEqual(Key(Sql, "ds1", "shop"), Key(Sql, "ds1", "other"));
        Assert.NotEqual(Key(Sql, "ds1", "shop"), Key(Sql, "ds2", "shop"));
        Assert.NotEqual(Key(Sql, "ds1", "shop"), Key(Sql.Replace(" ORDER BY", ""), "ds1", "shop"));
    }

    [Fact]
    public void SplitAssets_parses_comma_separated_asset_ids()
    {
        var assets = DatasourceAiExperienceDrafts.SplitAssets("ds:1, ssh:abc, , ds:2");
        Assert.Equal(new[] { "ds:1", "ssh:abc", "ds:2" }, assets);
        Assert.Empty(DatasourceAiExperienceDrafts.SplitAssets(null));
    }

    /// <summary>
    /// 真实数据里事件蒸馏的草稿会把 ssh:… 与 ds:… 一起写进 AssetIds
    /// （数据源经 SSH 连接 / 只是被事件提及时图谱都会关联）。
    /// 只看「任一资产命中 ds:xxx」会把服务器运维事件显示成数据源草稿。
    /// </summary>
    [Fact]
    public void Ownership_filter_rejects_incident_drafts_with_mixed_assets()
    {
        static ExperienceDraft Draft(string kind, string key, string assetIds, string evidence,
            string status = "pending") =>
            new(1, kind, key, "现象: 服务器巡检结论", assetIds, evidence, 0.6, status, "2026-12-11");

        var own = Draft("asset", "ds-query:ds1:abc1234567", "ds:ds1",
            "datasource-ai:ds1/shop · 用户确认执行成功");
        Assert.True(DatasourceAiExperienceDrafts.IsOwnedByDatasource(own, "ds1"));

        // 事件蒸馏草稿：即便包含 ds:ds1，也不属于本数据源的候选经验
        var incident = Draft("task", "33060-是-MySQL-8.0-的-X-Protocol:4",
            "ssh:e1cb95a7172b49b4989afcd15bfd3bc2,ssh:0f96328167724212b0be278c654c3915,ds:ds1",
            "incident:4");
        Assert.False(DatasourceAiExperienceDrafts.IsOwnedByDatasource(incident, "ds1"));

        // 纯 SSH 事件、其它数据源、混合数据源、已处理、伪造来源前缀也都排除
        Assert.False(DatasourceAiExperienceDrafts.IsOwnedByDatasource(
            Draft("task", "巡检:2", "ssh:313b3e15f3df4c64a3ab4651c6db5241", "incident:2"), "ds1"));
        Assert.False(DatasourceAiExperienceDrafts.IsOwnedByDatasource(
            Draft("asset", "ds-query:ds2:abc", "ds:ds2", "datasource-ai:ds2/shop · 用户确认执行成功"), "ds1"));
        Assert.False(DatasourceAiExperienceDrafts.IsOwnedByDatasource(
            Draft("asset", "ds-query:ds1:abc", "ds:ds1,ds:ds2", "datasource-ai:ds1/shop · 用户确认执行成功"), "ds1"));
        Assert.False(DatasourceAiExperienceDrafts.IsOwnedByDatasource(
            Draft("asset", "ds-query:ds1:abc", "ds:ds1", "datasource-ai:ds1/shop · 用户确认执行成功", "applied"), "ds1"));
        Assert.False(DatasourceAiExperienceDrafts.IsOwnedByDatasource(
            Draft("task", "ds-query:ds1:abc", "ds:ds1", "datasource-ai:ds1/shop · 用户确认执行成功"), "ds1"));
        Assert.False(DatasourceAiExperienceDrafts.IsOwnedByDatasource(
            Draft("asset", "巡检:2", "ds:ds1", "incident:2"), "ds1"));
    }

    /// <summary>源码守门：列表/确认都用收紧后的归属判定，确认时资产硬写本数据源。</summary>
    [Fact]
    public void Draft_list_and_confirm_use_strict_ownership()
    {
        var root = FindRepoRoot();
        var drafts = File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.App", "Services",
            "DatasourceAi", "DatasourceAiExperienceDrafts.cs"));
        Assert.Contains("IsOwnedByDatasource(d, datasourceId)", drafts);
        Assert.Contains("AssetNode.Ds(datasourceId), \"datasource-ai-confirmed\"", drafts);
        Assert.DoesNotContain("Contains(asset, StringComparer.Ordinal)", drafts);

        var window = File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.App", "Views",
            "DatasourceAiDraftsWindow.xaml.cs"));
        Assert.Contains("已排除", window);
    }

    /// <summary>源码守门：召回必须硬锁定当前数据源、缓存必须复用、上下文必须增量注入。</summary>
    [Fact]
    public void Datasource_ai_recall_is_asset_locked_and_reuses_caches()
    {
        var root = FindRepoRoot();
        var vm = File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.App", "ViewModels", "DatasourceAiViewModel.cs"));
        Assert.DoesNotContain("recall: null", vm, StringComparison.Ordinal);
        Assert.Contains("assetIds: new[] { dsAsset }", vm, StringComparison.Ordinal);
        Assert.Contains("strictAssetOwnership: true", vm, StringComparison.Ordinal);
        Assert.Contains("DataSourceAssetGraph()", vm, StringComparison.Ordinal);
        Assert.Contains("ContextDelta.Compute(context, _lastInjectedContext)", vm, StringComparison.Ordinal);
        Assert.Contains("() => _workbench.SelectedTable, _contextBuilder", vm, StringComparison.Ordinal);
        Assert.Contains("DatasourceAiExperienceDrafts.TryCreateAsync", vm, StringComparison.Ordinal);
        Assert.Contains("QueueExperienceDraftAsync(turn)", vm, StringComparison.Ordinal);
        Assert.Contains("历史经验，仅供参考", vm, StringComparison.Ordinal);

        var tools = File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.App", "Services",
            "DatasourceAi", "DatasourceAiTools.cs"));
        Assert.DoesNotContain("new DatasourceAiContextBuilder(_registry)", tools, StringComparison.Ordinal);
        Assert.Contains("_contextBuilder.BuildSchemaDigestAsync", tools, StringComparison.Ordinal);

        var drawer = File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.App", "Controls", "DatasourceAiDrawer.xaml"));
        Assert.Contains("OpenDraftsCommand", drawer, StringComparison.Ordinal);
        Assert.Contains("DraftCountText", drawer, StringComparison.Ordinal);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "LitSSHmcp.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
