using System.Text.RegularExpressions;
using LitSSHmcp.Core.Services.Sql;

namespace LitSSHmcp.Core.Models;

public class SqlFilterConfig
{
    /// <summary>
    /// 已退役的只读首关键字。合并用户旧配置时必须剔除，否则老用户保存过的配置会把这些
    /// 关键字重新带回来（例如 use 会放行切库，绕过 AI 侧的 IsDatabaseSwitch 双保险）。
    /// </summary>
    private static readonly string[] RetiredReadOnlyStatements = ["use"];

    public string[] ReadOnlyStatements { get; set; } =
    {
        "select", "show", "explain", "desc", "describe", "with", "table", "help",
        // SQLite 内省（PRAGMA table_info 等）本身只读；写类 PRAGMA 由 BlockedPatterns 拦。
        "pragma"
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
        // LOAD_FILE 是下划线形式；[_\s]+ 同时覆盖 LOAD_FILE( / LOAD FILE( / LOAD/**/FILE(（注释折叠后）。
        @"\bload[_\s]+file\s*\(",
        @"\bdelete\s+from\b(?![^;]*\bwhere\b)",
        @"\bupdate\b(?![^;]*\bwhere\b)",
        @"\breplace\s+into\b",
        @"\bmerge\s+into\b",
        @"\bcopy\b[\s\S]*\b(from|to)\s+program\b",
        @"^\s*do\b",
        @"^\s*prepare\b",
        @"^\s*execute\b",

        // —— SQLite：扩展加载 / 外挂数据库 / 写类 PRAGMA / 系统表改写 ——
        @"\bload_extension\s*\(",
        @"\battach\s+database\b",
        @"\bdetach\s+database\b",
        @"\bpragma\s+(writable_schema|journal_mode|wal_checkpoint|locking_mode|temp_store_directory|ignore_check_constraints|trusted_schema)\b",
        @"\bpragma\s+foreign_keys\s*=\s*off\b",
        @"^\s*(update|delete|insert|drop|alter)\b[\s\S]*\bsqlite_master\b",

        // —— SQL Server：EXEC 简写绕过 / 危险扩展存储过程 / 外部数据源 / 链接服务器 ——
        @"^\s*exec(ute)?\s+(xp_|sp_executesql\b|sp_oacreate\b|sp_oamethod\b|sp_addlinkedserver\b|sp_addlinkedsrvlogin\b)",
        @"^\s*exec(ute)?\b[\s\S]*\s+at\s+[\[\]\w]+",
        @"\bopenrowset\s*\(",
        @"\bopendatasource\s*\(",
        @"\bopenquery\s*\(",
        @"\bbulk\s+insert\b",
        @"\bsp_configure\b",
        // WAITFOR DELAY 此前只在 ExpensiveRegexes 里告警，但首关键字 waitfor 不在只读白名单、
        // 也不在写通道 Sensitive 里 → 告警分支不可达且写通道可静默执行。明确硬拦截。
        @"^\s*waitfor\s+(delay|time)\b"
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
        @"\bcopy\b",

        // SQL Server：sp_executesql 也可经 SELECT 之外的上下文调用；作为敏感项留确认口。
        @"\bsp_executesql\b",
        @"\bsp_oacreate\b"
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
        new(@"\bdbms_lock\s*\.\s*sleep\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        // SQLite：大 blob 分配与无界递归 CTE 都能耗尽 CPU/内存。
        new(@"\b(randomblob|zeroblob)\s*\(", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\bwith\s+recursive\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)
    ];

    private Regex[]? _compiledBlocked;
    private Regex[]? _compiledSensitive;

    /// <summary>
    /// 归一化 SQL 后再做规则匹配：字面量、普通注释（-- / # / /* */）折叠为空白，
    /// MySQL / MariaDB 版本注释（/*!…*/、/*M!…*/）只去掉标记并保留 body 参与匹配。
    /// 必须先清洗，否则 PostgreSQL dollar-quote（$$…$$ / $tag$…$tag$）里的文本会被当成代码：
    /// <c>SELECT $$sleep(1)$$</c> 误报告警、<c>SELECT $$DELETE FROM t$$</c> 误判 Sensitive。
    /// 方括号 [name] 刻意不剥离——SQL Server 允许用 [xp_cmdshell] 调用扩展存储过程，
    /// 剥掉标识符会制造绕过口。
    /// </summary>
    internal static string SanitizeForPatterns(string sql)
    {
        if (string.IsNullOrEmpty(sql)) return string.Empty;

        // 1) dollar-quote（必须在单引号之前，否则 body 内的引号会干扰单引号匹配）
        var code = Regex.Replace(
            sql,
            @"(?<d>\$[A-Za-z_][A-Za-z0-9_]*\$|\$\$)(?<body>[\s\S]*?)\k<d>",
            " ", RegexOptions.Singleline);

        // 2) 单引号字符串：同时支持 SQL 标准的 '' 与 MySQL 的反斜杠转义
        code = Regex.Replace(code, @"'(?:''|\\.|[^'\\])*'", " ", RegexOptions.Singleline);

        // 3) MySQL / MariaDB 版本注释（/*!50000 DROP TABLE x*/、/*M!...*/）：
        //    服务端版本满足时其中的 SQL 真的会执行，必须保留 body 参与规则匹配；
        //    若整段丢弃，/*!50000 DROP TABLE x*/ 就会变成空白而绕过所有黑名单。
        code = Regex.Replace(code, @"/\*(?:!|M!)\d*([\s\S]*?)\*/", " $1 ",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);

        // 4) 其余注释折叠成空白（不是删除）：REPLACE/**/INTO 必须归一化成 REPLACE INTO 才能命中规则。
        //    MySQL 的 # 行注释也在此处理；SQL Server 的 #temp 临时表同样被折叠成空白，
        //    危险关键字仍会保留下来，属于保守方向，不会因此放行写操作。
        code = Regex.Replace(code, @"--[^\n]*|#[^\n]*|/\*[\s\S]*?\*/", " ", RegexOptions.Singleline);
        return code;
    }

    /// <summary>
    /// 与内置默认规则合并：以默认规则为底，用户配置的数组取并集（OrdinalIgnoreCase 去重、保序）。
    /// 用户数组为空时保留默认；已退役的关键字（use）一律剔除。结果幂等。
    /// </summary>
    public static SqlFilterConfig MergeWithDefaults(SqlFilterConfig? configured)
    {
        var defaults = new SqlFilterConfig();
        if (configured is null) return defaults;
        return new SqlFilterConfig
        {
            ReadOnlyStatements = Union(defaults.ReadOnlyStatements, configured.ReadOnlyStatements, RetiredReadOnlyStatements),
            BlockedPatterns = Union(defaults.BlockedPatterns, configured.BlockedPatterns),
            SensitivePatterns = Union(defaults.SensitivePatterns, configured.SensitivePatterns)
        };
    }

    private static string[] Union(string[] defaults, string[]? configured, string[]? retired = null)
    {
        var result = new List<string>(defaults);
        var seen = new HashSet<string>(result, StringComparer.OrdinalIgnoreCase);
        if (configured is null) return result.ToArray();
        foreach (var item in configured)
        {
            if (string.IsNullOrWhiteSpace(item)) continue;
            if (retired is not null && retired.Contains(item, StringComparer.OrdinalIgnoreCase)) continue;
            if (seen.Add(item)) result.Add(item);
        }
        return result.ToArray();
    }

    public bool IsReadOnlyStatement(string sql) => ReadOnlyStatements.Contains(GetFirstKeyword(sql));

    public bool IsBlocked(string sql)
    {
        _compiledBlocked ??= BlockedPatterns
            .Select(p => new Regex(p, RegexOptions.IgnoreCase | RegexOptions.Compiled))
            .ToArray();
        var code = SanitizeForPatterns(sql);
        return _compiledBlocked.Any(r => r.IsMatch(code));
    }

    public bool IsSensitive(string sql)
    {
        _compiledSensitive ??= SensitivePatterns
            .Select(p => new Regex(p, RegexOptions.IgnoreCase | RegexOptions.Compiled))
            .ToArray();
        var code = SanitizeForPatterns(sql);
        return _compiledSensitive.Any(r => r.IsMatch(code));
    }

    /// <summary>是否含资源消耗型函数。先剥掉字符串字面量与注释，避免 'sleep(1)' 这类文本误报。</summary>
    public static bool IsExpensive(string sql)
        => !string.IsNullOrWhiteSpace(sql) && ExpensiveRegexes.Any(r => r.IsMatch(SanitizeForPatterns(sql)));

    /// <summary>
    /// 是否多语句。字面量里的分号（含 dollar-quote）不算语句分隔符；SQL Server 独占一行的
    /// GO 批处理指令同样算多语句——必须与实际执行路径的拆分器判定一致，否则审计/闸门会失配。
    /// </summary>
    public static bool IsMultiStatement(string sql)
        => SqlScriptSplitter.Split(sql).Count > 1;

    public static string GetFirstKeyword(string sql)
    {
        // 注释/字面量被折叠成空白后可能留下前导空格（如 "/*!80000 SELECT 1*/"），
        // 必须先 TrimStart，否则首关键字变成空串，合法语句会被误判为 Blocked。
        var code = SanitizeForPatterns(sql).TrimStart();
        var match = Regex.Match(code, @"^[A-Za-z]+");
        return match.Success ? match.Value.ToLowerInvariant() : string.Empty;
    }
}
