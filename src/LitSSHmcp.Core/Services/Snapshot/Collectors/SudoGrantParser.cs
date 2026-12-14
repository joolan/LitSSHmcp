using System.Text.RegularExpressions;

namespace LitSSHmcp.Core.Services.Snapshot.Collectors;

/// <summary>
/// 一条 sudo 授权（来自 <c>sudo -l</c> 或 sudoers 文件）。Subject 是被授权的用户/组，RunAs 是可切换到的目标用户，
/// Command 是完整命令（含参数），Scoped 表示授权限定到具体实例/参数而非任意参数（如 wg-quick@wg0 vs ALL）。
/// </summary>
public sealed record SudoGrant(
    string Subject,
    string RunAs,
    string Command,
    bool NoPassword,
    string Category,
    string Risk,
    bool Scoped)
{
    public Dictionary<string, object?> ToDictionary() => new()
    {
        ["subject"] = Subject,
        ["runAs"] = RunAs,
        ["command"] = Command,
        ["noPassword"] = NoPassword,
        ["category"] = Category,
        ["risk"] = Risk,
        ["scoped"] = Scoped
    };
}

/// <summary>
/// 解析 <c>sudo -n -l</c> 输出与 sudoers 文件行，把"某用户免密可执行哪些命令"结构化为 <see cref="SudoGrant"/>。
/// 目标：识别"普通用户可免密操作特定系统服务/WireGuard"这类限定授权——它不构成通用 root，
/// 但是明确的权限面，应在快照里可见。只做静态解析，不执行任何命令。
/// </summary>
public static class SudoGrantParser
{
    private static readonly Regex SubjectLinePattern = new(
        @"^User\s+(\S+)\s+may\s+run\s+the\s+following\s+commands", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RunAsPattern = new(@"\(([^)]*)\)", RegexOptions.Compiled);

    private static readonly Regex SudoersHeadPattern = new(
        @"^([^\s]+)\s+[^=]*=\s*(\([^)]*\)\s*)?", RegexOptions.Compiled);

    /// <summary>
    /// 解析合并文本：<c>sudo -n -l</c> 输出（含 "User X may run..." 头 + "(root) NOPASSWD: cmd, cmd" 行）
    /// 与 sudoers 文件行（"user ALL=(root) NOPASSWD: cmd"）都可混在一起传入。
    /// </summary>
    public static List<SudoGrant> Parse(string output)
    {
        var result = new List<SudoGrant>();
        if (string.IsNullOrWhiteSpace(output))
            return result;

        var currentSubject = string.Empty;
        foreach (var rawLine in output.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            var subjectMatch = SubjectLinePattern.Match(line);
            if (subjectMatch.Success)
            {
                currentSubject = subjectMatch.Groups[1].Value.Trim();
                continue;
            }

            var grant = ParseLine(line, currentSubject);
            if (grant is not null)
                result.AddRange(grant);
        }
        return result;
    }

    /// <summary>解析单行授权，返回 0~N 条（逗号分隔的命令各算一条）。</summary>
    public static List<SudoGrant>? ParseLine(string line, string currentSubject = "")
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            return null;

        var subject = currentSubject;
        var rest = trimmed;

        // sudoers 文件行: "mydebian ALL=(root) NOPASSWD: cmd" —— 取首个非空白 token 作为主体。
        var headMatch = SudoersHeadPattern.Match(trimmed);
        if (headMatch.Success && !trimmed.StartsWith('('))
        {
            var candidate = headMatch.Groups[1].Value;
            if (!candidate.StartsWith("User", StringComparison.OrdinalIgnoreCase) &&
                !candidate.Equals("Defaults", StringComparison.OrdinalIgnoreCase))
            {
                subject = candidate;
                // 去掉 "user HOST=(RUNAS)" 前缀，只留 NOPASSWD/PASSWD/命令部分。
                rest = trimmed[headMatch.Length..].Trim();
                if (rest.Length == 0)
                    return null;
            }
        }

        var runAs = "ALL";
        var runAsMatch = RunAsPattern.Match(rest);
        if (runAsMatch.Success)
        {
            runAs = runAsMatch.Groups[1].Value.Trim();
            if (string.IsNullOrWhiteSpace(runAs))
                runAs = "ALL";
            rest = rest[(runAsMatch.Index + runAsMatch.Length)..].Trim();
        }

        var noPassword = false;
        var pwdMarker = Regex.Match(rest, @"^(NOPASSWD|PASSWD)\s*:\s*", RegexOptions.IgnoreCase);
        if (pwdMarker.Success)
        {
            noPassword = pwdMarker.Groups[1].Value.Equals("NOPASSWD", StringComparison.OrdinalIgnoreCase);
            rest = rest[pwdMarker.Length..].Trim();
        }

        if (rest.Length == 0)
            return null;

        // 形如 "ALL" / "NOPASSWD: ALL" 的全权授权也要记录。
        var commands = SplitCommands(rest);
        var grants = new List<SudoGrant>();
        foreach (var cmd in commands)
        {
            var command = cmd.Trim();
            if (command.Length == 0)
                continue;
            grants.Add(new SudoGrant(
                string.IsNullOrEmpty(subject) ? "(unknown)" : subject,
                runAs,
                command,
                noPassword,
                Categorize(command, out var scoped),
                RiskOf(command),
                scoped));
        }
        return grants.Count > 0 ? grants : null;
    }

    /// <summary>按逗号切分命令列表；忽略引号/括号内的逗号（路径参数偶尔含逗号）。</summary>
    private static List<string> SplitCommands(string text)
    {
        var result = new List<string>();
        var depth = 0;
        var inQuote = '\0';
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inQuote != '\0')
            {
                if (c == inQuote && (i == 0 || text[i - 1] != '\\'))
                    inQuote = '\0';
                continue;
            }
            if (c is '\'' or '"')
            {
                inQuote = c;
                continue;
            }
            if (c is '(' or '[' or '{')
                depth++;
            else if (c is ')' or ']' or '}')
                depth = Math.Max(0, depth - 1);
            else if (c == ',' && depth == 0)
            {
                result.Add(text[start..i]);
                start = i + 1;
            }
        }
        result.Add(text[start..]);
        return result;
    }

    /// <summary>把命令归类到可审计的类别，并判断是否为限定实例（含 @ 或具体参数）。</summary>
    public static string Categorize(string command, out bool scoped)
    {
        var lower = command.ToLowerInvariant();
        scoped = lower.Contains('@') ||
                 (lower.Contains(' ') && !lower.Contains(" all") && !lower.TrimEnd().EndsWith("all"));
        if (lower is "all" or "all,root" or "all : all")
            return "full-root";
        if (lower.Contains("visudo") || lower.Contains("useradd") || lower.Contains("usermod") ||
            lower.Contains("userdel") || lower.Contains("passwd") || lower.Contains("chpasswd"))
            return "user-management";
        if (lower.Contains("/bin/sh") || lower.Contains("/bin/bash") || lower.Contains(" -c "))
            return "shell";
        if (lower.Contains("iptables") || lower.Contains("ufw") || lower.Contains("firewall-cmd") || lower.Contains("nft "))
            return "firewall";
        if (lower.Contains("systemctl") || lower.Contains("service "))
        {
            if (lower.Contains(" start") || lower.Contains(" stop") || lower.Contains(" restart") ||
                lower.Contains(" enable") || lower.Contains(" disable") || lower.Contains(" reload") ||
                lower.Contains(" mask") || lower.Contains(" daemon-reload"))
                return "service-control";
            if (lower.Contains(" status") || lower.Contains(" is-active") || lower.Contains(" is-enabled") ||
                lower.Contains(" list-units") || lower.Contains(" list-unit-files"))
                return "service-read";
            return "service-other";
        }
        if (lower.Contains("wg-quick") || Regex.IsMatch(lower, @"\bwg\s+(show|set|add|genkey|pubkey)"))
            return lower.Contains(" show") || lower.Contains(" wg show") ? "network-read" : "network-tool";
        if (lower.Contains("ip ") || lower.Contains("ifconfig") || lower.Contains("route "))
            return "network-tool";
        return "other";
    }

    /// <summary>风险分级：全权/shell/用户管理/防火墙=高，服务控制/网络配置=中，只读=低/info。</summary>
    public static string RiskOf(string command)
    {
        var category = Categorize(command, out var scoped);
        return category switch
        {
            "full-root" or "shell" or "user-management" or "firewall" => "high",
            "service-control" or "network-tool" => scoped ? "medium" : "high",
            "service-read" or "network-read" => "low",
            _ => "info"
        };
    }
}
