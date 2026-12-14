namespace LitSSHmcp.Agent;

/// <summary>
/// 滚动上下文的增量注入：终端/数据库工作台每轮都会刷新一段「最近内容」拼进用户消息，
/// 而上一轮的工具结果里往往已有同一份输出。整段重复注入既多耗 token，又会挤占上下文阈值、
/// 打散提示词前缀缓存。这里逐行求「上次注入尾部 == 当前头部」的最长重叠，只返回新增行。
///
/// 终端上下文是从最后一个 [AI] 标记起、尾部截断的滚动窗口；数据源 AI 上下文是
/// 「作用域 + 编辑器 SQL + schema 摘要」的滚动拼接，两者都符合这个模型。
/// 找不到可靠重叠（新对话、用户手工编辑上下文、标记跳变）时回退全量注入，宁可多送也不丢状态。
/// </summary>
public static class ContextDelta
{
    /// <summary>至少 2 行重叠才认定为同一滚动窗口，避免单行巧合导致漏注入。</summary>
    public const int MinOverlapLines = 2;

    public static string Compute(string context, string? lastInjected)
    {
        if (string.IsNullOrEmpty(context)) return string.Empty;
        if (string.IsNullOrEmpty(lastInjected)) return context;
        if (string.Equals(context, lastInjected, StringComparison.Ordinal)) return string.Empty;

        var current = SplitLines(context);
        var previous = SplitLines(lastInjected);
        for (var k = Math.Min(previous.Length, current.Length); k >= MinOverlapLines; k--)
        {
            var overlap = true;
            for (var i = 0; i < k && overlap; i++)
                overlap = string.Equals(previous[previous.Length - k + i], current[i], StringComparison.Ordinal);
            if (!overlap) continue;
            // 当前窗口完全被历史覆盖时无需注入。
            return k == current.Length ? string.Empty : string.Join("\n", current.Skip(k)).TrimEnd();
        }
        return context;
    }

    /// <summary>上下文为空或与上一轮注入完全相同则跳过，避免每轮重复计入 token。</summary>
    public static bool ShouldInject(string? context, string? lastInjected) =>
        !string.IsNullOrEmpty(context) &&
        !string.Equals(context, lastInjected, StringComparison.Ordinal);

    private static string[] SplitLines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
}
