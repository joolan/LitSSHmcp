using System.Text;
using System.Text.Json;

namespace LitSSHmcp.Agent;

/// <summary>按工具类型给工具结果分配上下文预算；超限先摘要，再落盘。</summary>
public static class ToolResultBudget
{
    public const int SnapshotChars = 8000;
    public const int LogChars = 8000;
    public const int FleetChars = 6000;
    public const int TopologyChars = 6000;
    // 终端诊断（ss/ps/iptables/find 等）输出天然偏大；4k 预览经常刚好丢掉关键段，
    // 给 12k 预览 + 头尾摘要，超过后仍由 spill 句柄按需读取完整内容。
    public const int TerminalChars = 12000;
    // spill 单页读取上限：与工具结果「预览预算」方向相反（预览要抬高下限，读取要压住上限）。
    // 终端 AI 会把它自己的 ToolResultMaxChars 抬到 12k，若直接传给 spill，一次 read 就能回 12k，
    // 连续分页会迅速顶到上下文阈值。这里给独立上限，用户显式设更小的值仍尊重。
    public const int SpillReadChars = 6000;

    /// <summary>spill 单页读取预算；0 沿用全局「不截断」语义（不主动限制读取总量）。</summary>
    public static int ResolveSpillRead(int configuredMaxChars) =>
        configuredMaxChars <= 0 ? 0 : Math.Min(configuredMaxChars, SpillReadChars);

    internal static bool IsTerminalTool(string toolName) =>
        toolName is "terminal_exec" or "terminal_sudo" or "terminal_job";

    public static int Resolve(string toolName, int configuredMaxChars)
    {
        // 终端诊断输出默认给 12k；用户显式设为 0（不截断）时尊重该设置。
        if (IsTerminalTool(toolName))
            return configuredMaxChars <= 0 ? 0 : Math.Max(configuredMaxChars, TerminalChars);

        var category = toolName switch
        {
            _ when toolName.StartsWith("ssh_snapshot_", StringComparison.OrdinalIgnoreCase) => SnapshotChars,
            "log_query" => LogChars,
            _ when toolName.EndsWith("_logs", StringComparison.OrdinalIgnoreCase) => LogChars,
            _ when toolName.StartsWith("fleet_", StringComparison.OrdinalIgnoreCase) => FleetChars,
            _ when toolName.StartsWith("topology_", StringComparison.OrdinalIgnoreCase) => TopologyChars,
            _ => 0
        };

        if (category == 0)
            return configuredMaxChars;
        return configuredMaxChars <= 0 ? category : Math.Max(configuredMaxChars, category);
    }

    public static bool PreferTail(string toolName) =>
        toolName.Equals("terminal_job", StringComparison.OrdinalIgnoreCase) ||
        toolName.Equals("log_query", StringComparison.OrdinalIgnoreCase) ||
        toolName.Equals("docker_query", StringComparison.OrdinalIgnoreCase) ||
        toolName.Equals("local_shell", StringComparison.OrdinalIgnoreCase) ||
        toolName.EndsWith("_logs", StringComparison.OrdinalIgnoreCase);
}

/// <summary>工具结果超预算时生成紧凑摘要；原始结果仍由 SpillStore 保留。</summary>
internal static class ToolResultSummaryBuilder
{
    public static string Build(string toolName, string resultText, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(resultText) || maxChars <= 0)
            return string.Empty;

        // 终端结果是 JSON 包装（command/exitCode/output），通用 JSON 摘要只挑 status/error，
        // 会把真正的命令输出全丢掉。这里单独给「命令头 + 输出头尾」，大输出再由 spill 兜底。
        if (ToolResultBudget.IsTerminalTool(toolName) &&
            TryBuildTerminalSummary(toolName, resultText, maxChars, out var terminalSummary))
            return terminalSummary;

        var trimmed = resultText.TrimStart();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                using var doc = JsonDocument.Parse(resultText);
                var summary = SummarizeJson(doc.RootElement);
                if (!string.IsNullOrWhiteSpace(summary))
                    return Truncate(summary, maxChars);
            }
            catch (JsonException)
            {
                // 非 JSON 文本按普通文本处理
            }
        }

        var preferTail = ToolResultBudget.PreferTail(toolName);
        var textSummary = SummarizeText(resultText, preferTail, maxChars);
        return preferTail ? textSummary : Truncate(textSummary, maxChars);
    }

    /// <summary>终端工具专用摘要：保留命令/退出码/状态，并对输出做头尾双端采样。</summary>
    private static bool TryBuildTerminalSummary(string toolName, string resultText, int maxChars,
        out string summary)
    {
        summary = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(resultText);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            var header = new List<string>();
            if (TryGet(root, "command", out var command))
                header.Add("command=" + Truncate(command.ToString(), 160));
            if (TryGet(root, "jobId", out var jobId))
                header.Add("jobId=" + jobId);
            if (TryGet(root, "state", out var state))
                header.Add("state=" + state);
            if (TryGet(root, "exitCode", out var exitCode) && exitCode.ValueKind == JsonValueKind.Number)
                header.Add("exit=" + exitCode.GetRawText());
            if (TryGet(root, "ok", out var ok) && ok.ValueKind == JsonValueKind.False)
                header.Add("失败");
            if (TryGet(root, "manualRequired", out var manual) && manual.ValueKind == JsonValueKind.True)
                header.Add("等待 sudo 密码");
            if (TryGet(root, "busy", out var busy) && busy.ValueKind == JsonValueKind.True)
                header.Add("终端被占用");
            if (TryGet(root, "timedOut", out var timedOut) && timedOut.ValueKind == JsonValueKind.True)
                header.Add("超时");

            var output = TryGet(root, "output", out var outputElement) ? outputElement.ToString() : string.Empty;
            var error = TryGet(root, "error", out var errorElement) ? errorElement.ToString() : string.Empty;
            var body = !string.IsNullOrWhiteSpace(output) ? output : error;
            var headerText = header.Count == 0 ? string.Empty : "[" + toolName + "] " + string.Join("; ", header);

            if (string.IsNullOrWhiteSpace(body))
            {
                summary = headerText.Length > 0 ? headerText : Truncate(resultText, maxChars);
                return true;
            }

            var budget = Math.Max(200, maxChars - headerText.Length - 80);
            string rendered;
            if (body.Length <= budget)
            {
                rendered = body;
            }
            else
            {
                var tailShare = ToolResultBudget.PreferTail(toolName) ? 0.75 : 0.5;
                var headLength = Math.Max(1, (int)(budget * (1 - tailShare)));
                var tailLength = Math.Max(1, budget - headLength);
                var omitted = Math.Max(0, body.Length - headLength - tailLength);
                rendered = TextTruncate.Head(body, headLength) +
                           $"\n…[中间省略 {omitted} 字符；完整内容用 spill(action=\"read\"|\"grep\") 读取]…\n" +
                           TextTruncate.Tail(body, tailLength);
            }

            summary = Truncate((headerText.Length > 0 ? headerText + "\n" : string.Empty) + rendered, maxChars);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string SummarizeJson(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (TryGet(root, "data", out var data) && TryGet(data, "sections", out var sections) &&
                sections.ValueKind == JsonValueKind.Object ||
                TryGet(root, "sections", out sections) && sections.ValueKind == JsonValueKind.Object)
            {
                var parts = new List<string>();
                foreach (var section in sections.EnumerateObject())
                {
                    if (section.Value.ValueKind != JsonValueKind.Object)
                        continue;
                    var status = TryGet(section.Value, "status", out var s) ? s.ToString() : "?";
                    var chars = TryGet(section.Value, "dataChars", out var c) ? c.ToString() : "?";
                    parts.Add($"{section.Name}({status},{chars})");
                }
                if (parts.Count > 0)
                    return "[快照摘要] sections: " + string.Join("; ", parts);
            }

            if (TryGet(root, "results", out var results) && results.ValueKind == JsonValueKind.Array)
            {
                var success = results.EnumerateArray().Count(item =>
                    TryGet(item, "success", out var ok) && ok.ValueKind == JsonValueKind.True);
                return $"[批量结果] total={results.GetArrayLength()}, success={success}, failed={results.GetArrayLength() - success}";
            }

            var meta = new List<string>();
            foreach (var key in new[] { "status", "state", "success", "error", "reason", "hint", "summary" })
            {
                if (TryGet(root, key, out var value) && value.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
                    meta.Add(key + "=" + Truncate(value.ToString(), 200));
            }
            if (meta.Count > 0)
                return "[JSON摘要] " + string.Join("; ", meta);
        }

        if (root.ValueKind == JsonValueKind.Array)
            return $"[数组结果] count={root.GetArrayLength()}";

        return string.Empty;
    }

    private static string SummarizeText(string text, bool preferTail, int maxChars)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var nonEmpty = lines.Count(l => l.Length > 0);
        var budget = Math.Max(40, maxChars - 40);
        if (preferTail)
        {
            var tail = TextTruncate.Tail(text, budget);
            return $"[文本摘要] 约 {nonEmpty} 行，最新片段:\n{tail}";
        }

        var head = lines.Take(8).Select(l => Truncate(l, 180));
        return $"[文本摘要] 约 {nonEmpty} 行，开头片段:\n" + string.Join('\n', head);
    }

    private static bool TryGet(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object)
            return false;
        return element.TryGetProperty(name, out value);
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : TextTruncate.Head(text, max) + "…";
}
