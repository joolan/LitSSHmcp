using System.Net;
using System.Text.RegularExpressions;
using LitSSHmcp.Core.Services.Jenkins;

namespace LitSSHmcp.App.ViewModels;

/// <summary>
/// Jenkins 任务搜索：名称/路径/描述的多关键词匹配、打分与描述摘要。
/// 搜索框当前只覆盖已加载的任务树；本类不负责递归拉取未展开文件夹。
/// </summary>
internal static class JenkinsJobSearch
{
    private static readonly Regex HtmlTag = new("</?[a-zA-Z][^>]*>", RegexOptions.Compiled);
    private static readonly char[] TokenSeparators = { ' ', '\t', '\r', '\n', '\u00A0', '\u3000' };

    /// <summary>把查询拆成空格分隔的关键词；多个关键词按 AND 匹配。</summary>
    public static string[] Tokenize(string? query)
        => (query ?? string.Empty).Split(
            TokenSeparators,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>去掉 HTML 标签/实体并折叠空白，供描述匹配与摘要使用。</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var decoded = WebUtility.HtmlDecode(text);
        var withoutTags = HtmlTag.Replace(decoded, " ");
        var parts = withoutTags.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? string.Empty : string.Join(' ', parts);
    }

    /// <summary>便捷重载：内部按需规范化描述（测试/一次性匹配用）。</summary>
    public static bool TryMatch(JenkinsJob job, string query, out int score, out string snippet)
        => TryMatch(job, Normalize(job.Description), query, out score, out snippet);

    /// <summary>
    /// 名称/路径/描述均参与匹配；所有关键词必须至少命中一处。
    /// 名称命中权重最高，其次是路径，最后是描述；完整短语命中额外加分。
    /// </summary>
    public static bool TryMatch(
        JenkinsJob job,
        string normalizedDescription,
        string query,
        out int score,
        out string snippet)
    {
        score = 0;
        snippet = string.Empty;

        var tokens = Tokenize(query);
        if (tokens.Length == 0)
            return false;

        var name = job.Name ?? string.Empty;
        var path = job.Path ?? string.Empty;
        var description = normalizedDescription ?? string.Empty;

        foreach (var token in tokens)
        {
            if (name.Contains(token, StringComparison.OrdinalIgnoreCase))
                score += 100;
            else if (path.Contains(token, StringComparison.OrdinalIgnoreCase))
                score += 30;
            else if (description.Contains(token, StringComparison.OrdinalIgnoreCase))
                score += 10;
            else
                return false;
        }

        var phrase = query.Trim();
        if (name.Equals(phrase, StringComparison.OrdinalIgnoreCase))
            score += 1000;
        else if (name.StartsWith(phrase, StringComparison.OrdinalIgnoreCase))
            score += 300;
        else if (name.Contains(phrase, StringComparison.OrdinalIgnoreCase))
            score += 150;
        else if (path.Contains(phrase, StringComparison.OrdinalIgnoreCase))
            score += 60;
        else if (description.Contains(phrase, StringComparison.OrdinalIgnoreCase))
            score += 20;

        snippet = BuildSnippet(description, tokens, phrase);
        return true;
    }

    /// <summary>截取描述中命中关键词附近的一小段；未命中描述时返回空串。</summary>
    public static string BuildSnippet(string normalizedDescription, IReadOnlyList<string> tokens, string phrase)
    {
        if (string.IsNullOrEmpty(normalizedDescription))
            return string.Empty;

        var index = -1;
        if (!string.IsNullOrWhiteSpace(phrase))
            index = normalizedDescription.IndexOf(phrase, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            foreach (var token in tokens)
            {
                var at = normalizedDescription.IndexOf(token, StringComparison.OrdinalIgnoreCase);
                if (at >= 0 && (index < 0 || at < index))
                    index = at;
            }
        }

        if (index < 0)
            return string.Empty;

        const int before = 40;
        const int after = 120;
        var start = Math.Max(0, index - before);
        if (start > 0 && char.IsLowSurrogate(normalizedDescription[start]))
            start--;

        var length = Math.Min(normalizedDescription.Length - start, Math.Min(before + after + phrase.Length, 240));
        var end = Math.Min(normalizedDescription.Length, start + length);
        if (end < normalizedDescription.Length && char.IsLowSurrogate(normalizedDescription[end]))
            end++;
        else if (end > 0 && char.IsHighSurrogate(normalizedDescription[end - 1]))
            end--;

        var text = normalizedDescription[start..end].Trim();
        if (start > 0)
            text = "…" + text;
        if (end < normalizedDescription.Length)
            text += "…";
        return text;
    }
}
