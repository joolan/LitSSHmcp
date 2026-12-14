using LitSSHmcp.Agent;

namespace LitSSHmcp.App.Views;

/// <summary>
/// 草稿窗口的展示卡片：把服务层拼接的多行 Content 拆成结构化字段，
/// 让问题/SQL 骨架/结论各自占位，而不是一整段密集文本。
/// 解析只做展示，不改写写入记忆的原始数据。
/// </summary>
public partial class DatasourceAiDraftsWindow
{
    public sealed record DraftCard(
        ExperienceDraft Draft,
        string Question,
        string Sql,
        string Conclusion,
        string Database,
        string KeyShort)
    {
        public long Id => Draft.Id;
        public string Key => Draft.Key;
        public string Evidence => Draft.Evidence;
    }

    internal static DraftCard ToCard(ExperienceDraft draft)
    {
        var question = string.Empty;
        var sql = string.Empty;
        var conclusion = string.Empty;
        var database = string.Empty;

        foreach (var raw in draft.Content.Split('\n'))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (line.StartsWith("问题:", StringComparison.Ordinal))
                question = line["问题:".Length..].Trim();
            else if (line.StartsWith("可复用查询骨架:", StringComparison.Ordinal))
                sql = line["可复用查询骨架:".Length..].Trim();
            else if (line.StartsWith("结论要点:", StringComparison.Ordinal))
                conclusion = line["结论要点:".Length..].Trim();
            else if (line.StartsWith("适用范围:", StringComparison.Ordinal))
                database = ParseDatabase(line);
        }

        if (question.Length == 0)
            question = draft.Key;
        var marker = draft.Key.LastIndexOf(':');
        var keyShort = marker >= 0 && marker < draft.Key.Length - 1
            ? draft.Key[(marker + 1)..]
            : draft.Key;
        if (keyShort.Length > 12)
            keyShort = keyShort[..12] + "…";

        return new DraftCard(draft, question, sql, conclusion, database, keyShort);
    }

    /// <summary>从「适用范围: 数据源 xxx / 库 test（其它数据源不得套用）」里取出库名。</summary>
    internal static string ParseDatabase(string scopeLine)
    {
        const string marker = "/ 库 ";
        var start = scopeLine.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
            return string.Empty;
        var rest = scopeLine[(start + marker.Length)..];
        var end = rest.IndexOf('（');
        return (end >= 0 ? rest[..end] : rest).Trim();
    }
}
