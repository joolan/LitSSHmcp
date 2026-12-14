using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using LitSSHmcp.Agent;
using LitSSHmcp.Core.Models;

namespace LitSSHmcp.App.Services.DatasourceAi;

/// <summary>
/// 数据源 AI 的「候选经验」：从用户确认执行且成功的查询里提炼可复用的查询模式，
/// 只写**脱敏后的骨架**（问题 → SQL 骨架 → 结论要点），绝不写结果行、字面量或凭据。
///
/// 草稿落在 agent_consolidation_candidate（status=pending，不进召回），必须经用户确认
/// 才由 AgentMemoryService.SaveAsync 写入结构化经验；复用项目已有的草稿确认契约，
/// 避免错误 SQL / 错误口径被反复采纳形成自我强化。按 AssetNode.Ds 硬隔离数据源。
/// </summary>
public static class DatasourceAiExperienceDrafts
{
    public const int MaxQuestionChars = 160;
    public const int MaxSqlChars = 1200;
    public const int MaxConclusionChars = 300;
    private const double Confidence = 0.65;
    private const int MinSkeletonChars = 20;

    public sealed record Candidate(string Key, string Content, string Evidence, string DedupeKey);

    /// <summary>从一轮成功对话构造候选；SQL 太简单、缺问题或骨架过短时返回 null。</summary>
    public static Candidate? Build(string? question, string? sql, string? conclusion,
        string datasourceId, string database)
    {
        if (string.IsNullOrWhiteSpace(question) || string.IsNullOrWhiteSpace(sql))
            return null;

        var skeleton = NormalizeSql(sql);
        if (skeleton.Length < MinSkeletonChars)
            return null;

        var q = Flatten(question, MaxQuestionChars);
        var c = Flatten(conclusion, MaxConclusionChars);
        if (q.Length == 0)
            return null;

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(skeleton)));
        var shortHash = hash[..10];
        var key = $"ds-query:{datasourceId}:{shortHash}";
        var content = new StringBuilder()
            .AppendLine($"问题: {q}")
            .AppendLine($"适用范围: 数据源 {datasourceId} / 库 {database}（其它数据源不得套用）")
            .AppendLine($"可复用查询骨架: {Truncate(skeleton, MaxSqlChars)}")
            .AppendLine(string.IsNullOrEmpty(c) ? string.Empty : $"结论要点: {c}")
            .AppendLine("骨架中的 ? 是字面量占位；表/字段/口径请用 datasource_schema 与查询结果重新核实。")
            .ToString().Trim();

        var evidence = $"datasource-ai:{datasourceId}/{database} · 用户确认执行成功";
        var dedupeKey = $"datasource-ai:{datasourceId}:{database}:{hash[..16]}";
        return new Candidate(key, content, evidence, dedupeKey);
    }

    /// <summary>
    /// SQL 骨架：去掉单引号字面量与数字字面量（保留双引号/方括号标识符），
    /// 只留下表/字段/JOIN/WHERE 等结构，避免把业务数据写进记忆。
    /// </summary>
    internal static string NormalizeSql(string sql)
    {
        var text = sql.Replace('\r', ' ').Replace('\n', ' ');
        text = Regex.Replace(text, "'(?:''|[^'])*'", "?");
        text = Regex.Replace(text, @"\b\d+(?:\.\d+)?\b", "?");
        text = Regex.Replace(text, @"\s+", " ");
        return text.Trim();
    }

    public static async Task<bool> TryCreateAsync(AgentMemoryService memory, Candidate candidate,
        string datasourceId, CancellationToken ct = default)
    {
        var id = await memory.Store.AddDraftAsync("asset", candidate.Key, candidate.Content,
            AssetNode.Ds(datasourceId), candidate.Evidence, Confidence, candidate.DedupeKey, ct);
        return id is not null;
    }

    /// <summary>
    /// 判定一条草稿是否「由数据源 AI 为本数据源提炼」。
    ///
    /// 事件蒸馏（ExperienceDistiller）把事件涉及的**所有**资产原样写进 AssetIds，
    /// 常见形如 <c>ssh:…,ssh:…,ds:…</c>：数据源经 SSH 服务器连接、或只是在事件里被提及，
    /// 图谱就会把 ssh 与 ds 一起关联。若只按「任一资产命中 ds:xxx」过滤，这些服务器运维
    /// 事件草稿就会出现在数据源草稿窗口里，看起来像与 SSH 经验"串味"。
    /// 因此要求「来源前缀 + 唯一资产归属」同时成立，而不是任一命中。
    /// </summary>
    internal static bool IsOwnedByDatasource(ExperienceDraft draft, string datasourceId)
    {
        var asset = AssetNode.Ds(datasourceId);
        return string.Equals(draft.Status, "pending", StringComparison.Ordinal) &&
               string.Equals(draft.Kind, "asset", StringComparison.Ordinal) &&
               draft.Key.StartsWith($"ds-query:{datasourceId}:", StringComparison.Ordinal) &&
               draft.Evidence.StartsWith($"datasource-ai:{datasourceId}/", StringComparison.Ordinal) &&
               SplitAssets(draft.AssetIds).SequenceEqual(new[] { asset }, StringComparer.Ordinal);
    }

    /// <summary>只列出归属于当前数据源、且由数据源 AI 自己提炼的待确认草稿。</summary>
    public static async Task<IReadOnlyList<ExperienceDraft>> ListAsync(AgentMemoryService memory,
        string datasourceId, CancellationToken ct = default)
    {
        var drafts = await memory.Store.ListDraftsAsync(100, ct);
        return drafts.Where(d => IsOwnedByDatasource(d, datasourceId)).ToList();
    }

    /// <summary>确认草稿 → SaveAsync 写入结构化经验（复用敏感词/近重复/资产冲突保护）。</summary>
    public static async Task<string> ConfirmAsync(AgentMemoryService memory, long draftId,
        string datasourceId, string? overrideKey, CancellationToken ct = default)
    {
        if (draftId <= 0)
            return "错误: 请选择一条草稿。";
        var draft = (await ListAsync(memory, datasourceId, ct)).FirstOrDefault(d => d.Id == draftId);
        if (draft is null)
            return $"错误: 未找到本数据源的待确认草稿 #{draftId}";

        var key = string.IsNullOrWhiteSpace(overrideKey) ? draft.Key : overrideKey.Trim();
        // 资产归属硬写成本数据源：即使库里存在混合资产的旧草稿，确认后也只会生成
        // 归属单一的结构化经验，不会把 ssh:/app: 带进记忆、污染后续召回。
        var result = await memory.SaveAsync(draft.Kind, key, draft.Content,
            AssetNode.Ds(datasourceId), "datasource-ai-confirmed", ct);
        if (result.StartsWith("错误", StringComparison.Ordinal))
            return result;
        await memory.Store.SetDraftStatusAsync(draft.Id, "applied", $"datasource-ai:{key}", ct);
        return $"已确认草稿 #{draft.Id} → {result}（key={key}）";
    }

    public static async Task<string> RejectAsync(AgentMemoryService memory, long draftId,
        string datasourceId, string reason, CancellationToken ct = default)
    {
        if (draftId <= 0)
            return "错误: 请选择一条草稿。";
        var draft = (await ListAsync(memory, datasourceId, ct)).FirstOrDefault(d => d.Id == draftId);
        if (draft is null)
            return $"错误: 未找到本数据源的待确认草稿 #{draftId}";
        var ok = await memory.Store.SetDraftStatusAsync(draftId, "rejected", reason, ct);
        return ok ? $"已丢弃草稿 #{draftId}" : $"错误: 草稿 #{draftId} 已处理";
    }

    internal static IReadOnlyList<string> SplitAssets(string? assetIds) =>
        (assetIds ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Flatten(string? text, int max)
    {
        var flat = (text ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return Truncate(Regex.Replace(flat, @"\s+", " "), max);
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}
