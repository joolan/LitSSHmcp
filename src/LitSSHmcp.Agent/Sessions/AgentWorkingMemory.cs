using System.Text;
using System.Text.Json;

namespace LitSSHmcp.Agent;

/// <summary>
/// 单会话的小型任务工作记忆：当前目标、计划、已确认事实、未完成项。
/// 作为临时上下文按轮注入，不替代完整历史，也不写入 append-only 会话记录。
/// </summary>
public sealed class AgentWorkingMemory
{
    private const int MaxFacts = 10;
    private const int MaxOpenItems = 6;
    private const int MaxPlanItems = 12;
    private const int MaxFactChars = 240;
    private const int MaxGoalChars = 2000;
    private const int GoalHeadChars = 600;

    /// <summary>
    /// 新目标（非追问）时是否清空上一任务的事实。通用助手按任务隔离；
    /// 终端 AI 绑定单台服务器，可在同一终端会话内跨目标保留事实，避免“换一个问题就失忆”。
    /// </summary>
    public bool ResetFactsOnNewGoal { get; set; } = true;

    private readonly List<string> _facts = new();
    private readonly List<string> _openItems = new();
    private IReadOnlyList<PlanItem> _plan = Array.Empty<PlanItem>();

    public string Goal { get; private set; } = string.Empty;
    public IReadOnlyList<string> Facts => _facts;
    public IReadOnlyList<string> OpenItems => _openItems;
    public IReadOnlyList<PlanItem> Plan => _plan;

    public void SetGoal(string? goal)
    {
        // 终端 AI 的用户消息会附带最多 5 万字符的终端尾部上下文；目标只取开头，
        // 避免 Goal 无限膨胀。追问判定另外看结尾，兼顾“长日志后补一句继续”的用法。
        var raw = (goal ?? string.Empty).Trim();
        if (raw.Length == 0)
            return;
        var head = raw.Length <= GoalHeadChars ? raw : raw[..GoalHeadChars];
        var text = Compact(head, MaxGoalChars);

        // 追问判定同时看开头和结尾：长消息（粘贴日志/报错）常把“继续/刚才”放在末尾；
        // 终端 AI 追加的历史输出在结尾也无妨——它已关闭“新目标清空事实”。
        var continuationText = raw.Length <= GoalHeadChars * 2
            ? raw
            : head + "\n" + raw[^GoalHeadChars..];

        // 新目标（非“继续/然后/刚才”等追问）时清理上一任务的临时事实，避免串味。
        var continuation = continuationText.Contains("继续", StringComparison.Ordinal) ||
                           continuationText.Contains("接着", StringComparison.Ordinal) ||
                           continuationText.Contains("然后", StringComparison.Ordinal) ||
                           continuationText.Contains("下一步", StringComparison.Ordinal) ||
                           continuationText.Contains("刚才", StringComparison.Ordinal) ||
                           continuationText.Contains("这个", StringComparison.Ordinal) ||
                           continuationText.Contains("上面的", StringComparison.Ordinal) ||
                           continuationText.Contains("顺便", StringComparison.Ordinal) ||
                           continuationText.Contains("另外", StringComparison.Ordinal) ||
                           continuationText.Contains("还有", StringComparison.Ordinal);
        if (ResetFactsOnNewGoal && Goal.Length > 0 && !continuation &&
            !string.Equals(Goal, text, StringComparison.Ordinal))
        {
            _facts.Clear();
            _openItems.Clear();
            _plan = Array.Empty<PlanItem>();
        }
        Goal = text;
    }

    public void SetPlan(IReadOnlyList<PlanItem>? plan) => _plan = plan ?? Array.Empty<PlanItem>();

    /// <summary>导出为小型 JSON，供 agent_sessions.WorkingMemory 持久化。</summary>
    public string ExportJson() => JsonSerializer.Serialize(new WorkingMemoryState
    {
        Goal = Goal,
        Facts = _facts.ToList(),
        OpenItems = _openItems.ToList(),
        Plan = _plan.Select(p => new WorkingMemoryPlanItem { Done = p.Done, Text = p.Text }).ToList()
    });

    /// <summary>从持久化 JSON 恢复；损坏时保持空工作记忆，不阻断会话。</summary>
    public void ImportJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return;
        try
        {
            var state = JsonSerializer.Deserialize<WorkingMemoryState>(json);
            if (state is null)
                return;
            Goal = state.Goal ?? string.Empty;
            _facts.Clear();
            _facts.AddRange((state.Facts ?? new List<string>()).Take(MaxFacts));
            _openItems.Clear();
            _openItems.AddRange((state.OpenItems ?? new List<string>()).Take(MaxOpenItems));
            _plan = (state.Plan ?? new List<WorkingMemoryPlanItem>())
                .Where(p => !string.IsNullOrWhiteSpace(p.Text))
                .Select(p => new PlanItem(p.Done, p.Text))
                .Take(MaxPlanItems)
                .ToList();
        }
        catch (JsonException)
        {
            // 损坏的工作记忆不应阻断主流程
        }
    }

    private sealed class WorkingMemoryState
    {
        public string? Goal { get; set; }
        public List<string>? Facts { get; set; }
        public List<string>? OpenItems { get; set; }
        public List<WorkingMemoryPlanItem>? Plan { get; set; }
    }

    private sealed class WorkingMemoryPlanItem
    {
        public bool Done { get; set; }
        public string Text { get; set; } = string.Empty;
    }

    public void RecordToolResult(string toolName, bool ok, string? resultText)
    {
        if (string.IsNullOrWhiteSpace(toolName))
            return;

        if (toolName is "spill" or "update_plan")
            return;

        if (!ok)
        {
            AddOpenItem($"{toolName} 失败: {Compact(resultText)}");
            return;
        }

        // 终端工具的结果是长对话里最容易丢失的部分：把“命令 + 退出码 + 首行输出/错误”
        // 压成一条事实，每轮随工作记忆回灌，不依赖滚动摘要是否保留到细节。
        if (IsTerminalTool(toolName))
        {
            var terminalFact = ExtractTerminalFact(toolName, resultText);
            if (!string.IsNullOrWhiteSpace(terminalFact))
                AddFact(terminalFact);
            return;
        }

        // 只记录能形成“事实”的只读/取证类结果；写操作与维护工具不进入工作记忆。
        if (!IsFactTool(toolName))
            return;

        var fact = ExtractFact(toolName, resultText);
        if (!string.IsNullOrWhiteSpace(fact))
            AddFact(fact);
    }

    public string? BuildContext(int maxChars = 3200)
    {
        var sb = new StringBuilder();
        if (Goal.Length > 0)
            sb.AppendLine("- 目标: " + Compact(Goal, 300));

        var plan = _plan.Take(MaxPlanItems).ToList();
        if (plan.Count > 0)
        {
            sb.AppendLine("- 计划:");
            foreach (var item in plan)
                sb.AppendLine($"  {(item.Done ? "[x]" : "[ ]")} {Compact(item.Text, 160)}");
        }

        if (_facts.Count > 0)
        {
            sb.AppendLine("- 已确认事实:");
            foreach (var fact in _facts.TakeLast(MaxFacts))
                sb.AppendLine("  - " + Compact(fact, MaxFactChars));
        }

        if (_openItems.Count > 0)
        {
            sb.AppendLine("- 未完成/阻塞:");
            foreach (var item in _openItems.TakeLast(MaxOpenItems))
                sb.AppendLine("  - " + Compact(item, MaxFactChars));
        }

        if (sb.Length == 0)
            return null;

        var text = "## 任务工作记忆(临时, 以实际工具结果为准)\n" + sb.ToString().TrimEnd();
        if (text.Length <= maxChars)
            return text;

        // 保留头（目标/计划）和尾（最新事实与未完成项）：旧实现只截尾部，
        // 长会话下恰好丢掉最新命令结果；两端各留一部分更符合“记得刚做过什么”的诉求。
        const string marker = "\n…[工作记忆已按上限截断]\n";
        if (maxChars <= marker.Length)
            return marker[..Math.Max(0, maxChars)];
        var budget = maxChars - marker.Length;
        var head = budget / 3;
        var tail = budget - head;
        return text[..head] + marker + text[^tail..];
    }

    private void AddFact(string fact)
    {
        // 同一条命令重复执行时用最新结果覆盖旧结果，避免“df 显示 95%”和“df 显示 60%”
        // 同时出现在工作记忆里让模型二选一；job 事实保留多条（start/status 各有用处）。
        var key = ExecFactKey(fact);
        if (key is not null)
            _facts.RemoveAll(f => string.Equals(ExecFactKey(f), key, StringComparison.Ordinal));
        if (_facts.Contains(fact, StringComparer.Ordinal))
            return;
        _facts.Add(fact);
        if (_facts.Count > MaxFacts)
            _facts.RemoveRange(0, _facts.Count - MaxFacts);
    }

    /// <summary>terminal_exec/terminal_sudo 的“工具 + 命令”键，用于覆盖同一命令的旧结果。</summary>
    private static string? ExecFactKey(string fact)
    {
        if (!fact.StartsWith("terminal_exec:", StringComparison.Ordinal) &&
            !fact.StartsWith("terminal_sudo:", StringComparison.Ordinal))
            return null;
        var end = fact.IndexOf(';');
        return end < 0 ? fact : fact[..end];
    }

    private void AddOpenItem(string item)
    {
        if (_openItems.Contains(item, StringComparer.Ordinal))
            return;
        _openItems.Add(item);
        if (_openItems.Count > MaxOpenItems)
            _openItems.RemoveRange(0, _openItems.Count - MaxOpenItems);
    }

    private static bool IsFactTool(string name) =>
        name.StartsWith("ssh_snapshot_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("log_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("docker_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("service_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("java_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("mysql_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("postgres_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("redis_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("topology_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("app_health_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("fleet_", StringComparison.OrdinalIgnoreCase) ||
        name == "run_subagent" ||
        name == "ssh_execute_command" ||
        name == "ssh_execute_sudo";

    private static bool IsTerminalTool(string name) =>
        name is "terminal_exec" or "terminal_sudo" or "terminal_job";

    /// <summary>
    /// 终端工具结果摘要：优先保留命令、jobId、状态、退出码、首行输出或错误。
    /// 只做单行压缩，不复制整段终端输出，避免工作记忆本身变成新的上下文负担。
    /// </summary>
    private static string ExtractTerminalFact(string toolName, string? resultText)
    {
        var text = (resultText ?? string.Empty).Trim();
        if (text.Length == 0)
            return string.Empty;

        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return toolName + ": " + Compact(text);

            var parts = new List<string>(6);
            if (TryGetString(root, "command", out var command))
                parts.Add(Compact(command, 120));
            if (TryGetString(root, "jobId", out var jobId))
                parts.Add("jobId=" + jobId);
            if (TryGetString(root, "state", out var state))
                parts.Add("state=" + state);
            if (root.TryGetProperty("exitCode", out var exitCode) &&
                exitCode.ValueKind == JsonValueKind.Number)
                parts.Add("exit=" + exitCode.GetRawText());
            if (root.TryGetProperty("manualRequired", out var manual) &&
                manual.ValueKind == JsonValueKind.True)
                parts.Add("等待用户在终端输入 sudo 密码，尚未执行");
            if (root.TryGetProperty("busy", out var busy) && busy.ValueKind == JsonValueKind.True)
                parts.Add("终端被用户命令占用");
            if (root.TryGetProperty("timedOut", out var timedOut) && timedOut.ValueKind == JsonValueKind.True)
                parts.Add("命令超时");

            var failed = root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False;
            if (failed)
            {
                var detail = TryGetString(root, "error", out var error) && !string.IsNullOrWhiteSpace(error)
                    ? error
                    : TryGetString(root, "output", out var output) ? output : string.Empty;
                parts.Add(string.IsNullOrWhiteSpace(detail)
                    ? "执行失败"
                    : "失败: " + Compact(FirstMeaningfulLine(detail), 140));
            }
            else if (TryGetString(root, "output", out var output))
            {
                var first = FirstMeaningfulLine(output);
                if (!string.IsNullOrWhiteSpace(first))
                    parts.Add("输出: " + Compact(first, 120));
            }

            return parts.Count == 0
                ? toolName + ": " + Compact(text)
                : Compact(toolName + ": " + string.Join("; ", parts), MaxFactChars);
        }
        catch (JsonException)
        {
            return toolName + ": " + Compact(text);
        }
    }

    private static bool TryGetString(JsonElement element, string name, out string value)
    {
        if (element.TryGetProperty(name, out var property) &&
            property.ValueKind == JsonValueKind.String)
        {
            value = property.GetString() ?? string.Empty;
            return true;
        }
        value = string.Empty;
        return false;
    }

    private static string FirstMeaningfulLine(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim().TrimEnd('\r');
            if (trimmed.Length > 0)
                return trimmed;
        }
        return string.Empty;
    }

    private static string ExtractFact(string toolName, string? resultText)
    {
        var text = (resultText ?? string.Empty).Trim();
        if (text.Length == 0)
            return string.Empty;

        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var parts = new List<string>();
            foreach (var key in new[] { "status", "state", "success", "error", "reason", "hint", "summary" })
            {
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var value) &&
                    value.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
                    parts.Add(key + "=" + Compact(value.ToString(), 120));
            }

            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("data", out var data) &&
                data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("sections", out var sections) &&
                sections.ValueKind == JsonValueKind.Object)
            {
                var names = sections.EnumerateObject().Select(p => p.Name).Take(8);
                parts.Add("sections=" + string.Join(",", names));
            }

            if (parts.Count > 0)
                return toolName + ": " + string.Join("; ", parts);
        }
        catch (JsonException)
        {
            // 非 JSON 结果按文本摘要
        }

        return toolName + ": " + Compact(text, MaxFactChars);
    }

    private static string Compact(string? text, int max = MaxFactChars)
    {
        var value = string.Join(' ', (text ?? string.Empty)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (value.Length == 0)
            return string.Empty;
        return value.Length <= max ? value : value[..max] + "…";
    }
}
