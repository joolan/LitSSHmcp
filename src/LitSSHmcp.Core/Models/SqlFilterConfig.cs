using System.Text.RegularExpressions;

namespace LitSSHmcp.Core.Models;

public class SqlFilterConfig
{
    public string[] ReadOnlyStatements { get; set; } =
    {
        "select", "show", "explain", "desc", "describe", "with", "table", "help", "use"
    };

    public string[] BlockedPatterns { get; set; } =
    {
        @"\bdrop\s+(database|table|user|index)\b",
        @"\btruncate\b",
        @"\bgrant\b",
        @"\brevoke\b",
        @"\bcreate\s+user\b",
        @"\bset\s+password\b",
        @"\bflush\s+privileges\b",
        @"\bshutdown\b",
        @"\binto\s+(outfile|dumpfile)\b",
        @"\bload\s+file\s*\(",
        @"\bdelete\s+from\b(?![^;]*\bwhere\b)",
        @"\bupdate\b(?![^;]*\bwhere\b)",
        @"\breplace\s+into\b",
        @"\bmerge\s+into\b",
        @"\bcopy\b[\s\S]*\b(from|to)\s+program\b",
        @"^\s*do\b",
        @"^\s*prepare\b",
        @"^\s*execute\b"
    };

    public string[] SensitivePatterns { get; set; } =
    {
        @"\binsert\b",
        @"\bupdate\b",
        @"\bdelete\b",
        @"\balter\b",
        @"\brename\b",
        @"\bcreate\b",
        @"\bcall\b",
        @"\bkill\b",
        @"\bload\s+data\b",
        @"\bset\s+global\b",
        @"\block\s+tables?\b",
        @"\bunlock\s+tables?\b",
        @"\btruncate\b",
        @"\bdrop\b",
        @"\bcopy\b"
    };

    /// <summary>
    /// 资源消耗型函数：语法上仍是只读语句，但可能拖垮数据库（SLEEP / BENCHMARK / WAITFOR DELAY 等）。
    /// 不作为 Sensitive/Blocked 硬拦截（有正当分析用途），由调用方写审计告警并在确认时提示用户。
    /// </summary>
    private static readonly Regex[] ExpensiveRegexes =
    [
        new(@"\bsleep\s*\(", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\bpg_sleep\s*\(", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\bbenchmark\s*\(", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\bwaitfor\s+delay\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\bdbms_lock\s*\.\s*sleep\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)
    ];

    private Regex[]? _compiledBlocked;
    private Regex[]? _compiledSensitive;

    public bool IsReadOnlyStatement(string sql)
    {
        var first = GetFirstKeyword(sql);
        return ReadOnlyStatements.Contains(first);
    }

    public bool IsBlocked(string sql)
    {
        _compiledBlocked ??= BlockedPatterns
            .Select(p => new Regex(p, RegexOptions.IgnoreCase | RegexOptions.Compiled))
            .ToArray();
        return _compiledBlocked.Any(r => r.IsMatch(sql));
    }

    public bool IsSensitive(string sql)
    {
        _compiledSensitive ??= SensitivePatterns
            .Select(p => new Regex(p, RegexOptions.IgnoreCase | RegexOptions.Compiled))
            .ToArray();
        return _compiledSensitive.Any(r => r.IsMatch(sql));
    }

    /// <summary>是否含资源消耗型函数。先剥掉字符串字面量与注释，避免 'sleep(1)' 这类文本误报。</summary>
    public static bool IsExpensive(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
            return false;
        var code = Regex.Replace(sql, @"'(?:''|[^'])*'", " ", RegexOptions.Singleline);
        code = Regex.Replace(code, @"--[^\n]*|/\*[\s\S]*?\*/", " ", RegexOptions.Singleline);
        return ExpensiveRegexes.Any(r => r.IsMatch(code));
    }

    public static bool IsMultiStatement(string sql)
    {
        var trimmed = sql.Trim().TrimEnd(';').Trim();
        return trimmed.Contains(';');
    }

    public static string GetFirstKeyword(string sql)
    {
        var cleaned = Regex.Replace(sql, @"^(\s|--[^\n]*\n|/\*.*?\*/)+", "", RegexOptions.Singleline);
        var match = Regex.Match(cleaned, @"^[A-Za-z]+");
        return match.Success ? match.Value.ToLowerInvariant() : string.Empty;
    }
}
