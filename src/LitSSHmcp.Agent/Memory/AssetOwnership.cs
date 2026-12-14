namespace LitSSHmcp.Agent;

/// <summary>
/// 召回时的资产归属判定：默认 SearchAsync 只要「资产有交集」就放行，因此一条同时标注
/// <c>ssh:…,ds:…</c> 的服务器事件经验会被只请求 <c>ds:xxx</c> 的数据源 AI 召回。
/// 严格模式要求命中条目的资产**全部**落在请求集合内（未标注资产的通用经验仍保留）。
/// </summary>
internal static class AssetOwnership
{
    internal static bool IsStrictlyOwnedBy(string? hitAssetIds, IReadOnlyCollection<string> allowed)
    {
        var set = (allowed ?? Array.Empty<string>())
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // 未限定资产时不做额外过滤；未标注资产的通用经验对任何资产都可召回。
        if (set.Count == 0 || string.IsNullOrWhiteSpace(hitAssetIds))
            return true;

        var hitAssets = hitAssetIds.Split(',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return hitAssets.Length > 0 && hitAssets.All(set.Contains);
    }
}
