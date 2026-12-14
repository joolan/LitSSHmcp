using System.Text.Json;
using System.Text.RegularExpressions;

namespace LitSSHmcp.Agent;

/// <summary>确定性 Hook 动作。提示词不作为授权依据，只有这里能拦截工具执行。</summary>
public enum HookAction
{
    Allow,
    Deny,
    RequireApproval,
    RequireEvidence,
    RequirePostCheck
}

/// <summary>一条外置 Hook 规则。Tool 支持精确名、逗号分隔列表与 * 通配。</summary>
public sealed class HookRule
{
    public string Id { get; set; } = string.Empty;
    public string Tool { get; set; } = "*";
    public string Event { get; set; } = "pre";
    public string Action { get; set; } = "allow";
    public string? ArgumentKey { get; set; }
    public string? ArgumentPattern { get; set; }
    public string? PostTool { get; set; }
    public string Message { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
}

/// <summary>
/// 外置版本化 Hook 策略文件（默认工作区根 <c>agent-hooks.json</c>）。
/// 版本不兼容或 JSON 非法时加载失败并明确报错，绝不静默降级为“放行”。
/// </summary>
public sealed class AgentHookPolicy
{
    public const string DefaultFileName = "agent-hooks.json";
    public const int SupportedVersion = 1;

    public int Version { get; set; } = SupportedVersion;
    public List<HookRule> Rules { get; set; } = new();
    public string? SourcePath { get; set; }

    public static AgentHookPolicy FromJson(string json)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip
        };
        var policy = JsonSerializer.Deserialize<AgentHookPolicy>(json, options)
                     ?? throw new InvalidOperationException("Hook 策略 JSON 为空");
        if (policy.Version != SupportedVersion)
            throw new InvalidOperationException(
                $"Hook 策略版本 {policy.Version} 不受支持（当前支持 {SupportedVersion}），已拒绝加载");
        policy.Rules ??= new List<HookRule>();
        return policy;
    }

    public static AgentHookPolicy LoadFromFile(string path)
    {
        if (!File.Exists(path))
            return new AgentHookPolicy { SourcePath = path };
        var json = File.ReadAllText(path);
        try
        {
            var policy = FromJson(json);
            policy.SourcePath = path;
            return policy;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Hook 策略文件 {path} JSON 非法: {ex.Message}", ex);
        }
    }
}

/// <summary>Hook 判定结果。Blocked=true 时调用不会执行。</summary>
public sealed record HookDecision(
    bool Blocked,
    HookAction Action,
    string RuleId,
    string Message,
    string? RequiredPostTool = null);

/// <summary>
/// 确定性 Hook 引擎：在工具调用前/后按外置规则判定，结果只取决于规则与参数，不取决于模型文本。
/// 降级方向恒为“多拦截”：未知动作按 Deny 处理。
/// </summary>
public sealed class AgentHookEngine
{
    private readonly AgentHookPolicy _policy;

    public AgentHookEngine(AgentHookPolicy policy) => _policy = policy ?? new AgentHookPolicy();

    public AgentHookPolicy Policy => _policy;

    public HookDecision EvaluatePre(string toolName, IDictionary<string, object?>? arguments, IAgentTool? tool)
    {
        string? requiredPostTool = null;
        foreach (var rule in _policy.Rules)
        {
            if (!rule.Enabled || !string.Equals(rule.Event, "pre", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!ToolMatches(rule.Tool, toolName))
                continue;

            if (!TryParseAction(rule.Action, out var action))
                return new HookDecision(true, HookAction.Deny, rule.Id,
                    $"Hook {rule.Id} 的动作 {rule.Action} 未知，按拒绝处理");

            switch (action)
            {
                case HookAction.Deny:
                    return new HookDecision(true, action, rule.Id,
                        Message(rule, $"Hook {rule.Id} 拒绝调用 {toolName}"));
                case HookAction.RequireApproval:
                    // harness 不能自行弹审批窗；对未标注 destructive 的工具一律拦截并要求宿主审批路径。
                    if (tool is null || !tool.Destructive)
                        return new HookDecision(true, action, rule.Id,
                            Message(rule, $"工具 {toolName} 按 Hook {rule.Id} 要求人工审批后才能执行"));
                    break;
                case HookAction.RequireEvidence:
                    if (!HasEvidence(arguments, rule))
                        return new HookDecision(true, action, rule.Id,
                            Message(rule, $"工具 {toolName} 按 Hook {rule.Id} 要求提供真实证据 ID（{rule.ArgumentKey}）"));
                    break;
                case HookAction.RequirePostCheck:
                    if (!string.IsNullOrWhiteSpace(rule.PostTool))
                        requiredPostTool = rule.PostTool;
                    break;
                case HookAction.Allow:
                default:
                    break;
            }
        }
        return new HookDecision(false, HookAction.Allow, string.Empty, string.Empty, requiredPostTool);
    }

    /// <summary>后置判定：post 规则可要求结果中包含指定证据标记，否则返回未验证提示。</summary>
    public HookDecision EvaluatePost(string toolName, string resultText)
    {
        foreach (var rule in _policy.Rules)
        {
            if (!rule.Enabled || !string.Equals(rule.Event, "post", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!ToolMatches(rule.Tool, toolName))
                continue;
            if (!TryParseAction(rule.Action, out var action) ||
                action is not (HookAction.RequireEvidence or HookAction.Deny))
                continue;
            if (!string.IsNullOrWhiteSpace(rule.ArgumentPattern))
            {
                try
                {
                    if (!Regex.IsMatch(resultText, rule.ArgumentPattern, RegexOptions.CultureInvariant))
                        return new HookDecision(false, action, rule.Id,
                            Message(rule, $"工具 {toolName} 的结果未按 Hook {rule.Id} 提供要求的验证标记"));
                }
                catch (ArgumentException)
                {
                    return new HookDecision(false, HookAction.Deny, rule.Id,
                        $"Hook {rule.Id} 的正则非法，按拒绝处理");
                }
            }
        }
        return new HookDecision(false, HookAction.Allow, string.Empty, string.Empty);
    }

    /// <summary>兼容外置文件里的 snake_case/kebab-case 写法（require_evidence 等）。</summary>
    private static bool TryParseAction(string? raw, out HookAction action)
    {
        action = default;
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        var normalized = raw.Replace("_", string.Empty).Replace("-", string.Empty).Trim();
        return Enum.TryParse(normalized, ignoreCase: true, out action);
    }

    private static bool HasEvidence(IDictionary<string, object?>? arguments, HookRule rule)
    {
        if (arguments is null)
            return false;
        var key = string.IsNullOrWhiteSpace(rule.ArgumentKey) ? "evidenceId" : rule.ArgumentKey!;
        if (!arguments.TryGetValue(key, out var value) || value is null)
            return false;
        var text = value switch
        {
            string s => s,
            JsonElement je => je.ToString(),
            _ => value.ToString() ?? string.Empty
        };
        if (string.IsNullOrWhiteSpace(text))
            return false;
        if (string.IsNullOrWhiteSpace(rule.ArgumentPattern))
            return true;
        try
        {
            return Regex.IsMatch(text, rule.ArgumentPattern, RegexOptions.CultureInvariant);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool ToolMatches(string pattern, string toolName)
    {
        foreach (var part in (pattern ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = part.Trim();
            if (trimmed.Length == 0)
                continue;
            if (string.Equals(trimmed, "*", StringComparison.Ordinal) ||
                string.Equals(trimmed, toolName, StringComparison.OrdinalIgnoreCase))
                return true;
            if (trimmed.Contains('*') || trimmed.Contains('?'))
            {
                var regex = "^" + Regex.Escape(trimmed).Replace("\\*", ".*").Replace("\\?", ".") + "$";
                if (Regex.IsMatch(toolName, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    return true;
            }
        }
        return false;
    }

    private static string Message(HookRule rule, string fallback) =>
        string.IsNullOrWhiteSpace(rule.Message) ? fallback : rule.Message;
}
