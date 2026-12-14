using System.Text;
using System.Text.RegularExpressions;
using LitSSHmcp.Core.Services.Security;
using Microsoft.Extensions.AI;

namespace LitSSHmcp.Agent;

/// <summary>
/// 工作区文件树级检索原语（P0-1）：<c>ops_glob</c> 列文件、<c>ops_grep</c> 正则搜内容。
/// 与 <c>spill(action=grep)</c> 的区别：后者只能搜已落盘的工具结果句柄，本工具搜真实工作区文件树。
/// 复用 <see cref="WorkspaceTools"/> 的双根解析、路径守卫、大小上限与脱敏，不写审计（只读）。
/// </summary>
public static class SearchTools
{
    public const string GlobTool = "ops_glob";
    public const string GrepTool = "ops_grep";

    private const int DefaultMaxFiles = 200;
    private const int MaxFilesCap = 500;
    private const int DefaultMaxMatches = 100;
    private const int MaxMatchesCap = 500;
    private const int MaxScannedFiles = 3000;
    private const int MaxLineChars = 2000;

    public static IReadOnlyList<IAgentTool> Create(string workspaceDir, string? sharedDir)
    {
        var root = Path.GetFullPath(workspaceDir);
        var shared = string.IsNullOrWhiteSpace(sharedDir) ? null : Path.GetFullPath(sharedDir);
        if (shared is not null &&
            string.Equals(shared.TrimEnd(Path.DirectorySeparatorChar), root.TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
            shared = null;

        var glob = new LocalFunction(
            GlobTool,
            "按 glob 模式列出工作区文件(返回相对路径/大小), 支持 ** 跨目录、* 单段、? 单字符; " +
            "path=shared/ 可检索共享工作区资产档案与脚本库; 不跟随符号链接。",
            "{\"type\":\"object\",\"properties\":{" +
            "\"pattern\":{\"type\":\"string\",\"description\":\"glob 模式, 如 **/*.cs / shared/OPS_ASSETS.md / scripts/**/*.sh\"}," +
            "\"path\":{\"type\":\"string\",\"description\":\"起始目录(默认工作区根); shared/ 前缀表示共享工作区\"}," +
            "\"max\":{\"type\":\"integer\",\"description\":\"最多返回条数, 默认 200, 上限 500\"}" +
            "},\"required\":[\"pattern\"]}",
            args =>
            {
                var pattern = (ArgumentReader.ReadString(args, "pattern") ?? string.Empty).Trim();
                if (pattern.Length == 0)
                    return "错误: pattern 为必填";
                var max = Math.Clamp(ArgumentReader.ReadInt(args, "max") ?? DefaultMaxFiles, 1, MaxFilesCap);
                if (!TryResolveBase(root, shared, ArgumentReader.ReadString(args, "path"),
                        out var baseDir, out var error))
                    return error;

                Regex regex;
                try
                {
                    regex = BuildGlobRegex(pattern, true);
                }
                catch (ArgumentException ex)
                {
                    return "错误: glob 模式非法: " + ex.Message;
                }

                var matched = new List<string>();
                var scanned = 0;
                foreach (var file in EnumerateFiles(baseDir))
                {
                    if (++scanned > MaxScannedFiles)
                        return $"(扫描文件数超过上限 {MaxScannedFiles}, 请缩小 path 或 pattern; 已匹配 {matched.Count} 条)";
                    var rel = WorkspaceTools.Rel(root, file, shared);
                    if (IsExcluded(rel))
                        continue;
                    if (Matches(regex, rel))
                        matched.Add($"{rel}\t{new FileInfo(file).Length} 字节");
                    if (matched.Count >= max)
                        break;
                }
                return matched.Count == 0
                    ? $"(无匹配) pattern={pattern}"
                    : $"[ops_glob] {pattern} → {matched.Count} 条\n" + string.Join('\n', matched);
            });

        var grep = new LocalFunction(
            GrepTool,
            "在工作区文件树中正则搜索内容, 返回 path:行号: 内容(带上下文行); 输出经脱敏; " +
            "可先用 ops_glob 缩小范围。只读, 不修改文件。",
            "{\"type\":\"object\",\"properties\":{" +
            "\"pattern\":{\"type\":\"string\",\"description\":\"正则表达式(区分大小写, 除非 ignoreCase=true)\"}," +
            "\"path\":{\"type\":\"string\",\"description\":\"起始目录或单个文件(默认工作区根); shared/ 前缀表示共享工作区\"}," +
            "\"glob\":{\"type\":\"string\",\"description\":\"可选文件筛选 glob, 如 *.cs / **/*.md\"}," +
            "\"context\":{\"type\":\"integer\",\"description\":\"匹配行前后上下文行数, 默认 0, 上限 5\"}," +
            "\"max\":{\"type\":\"integer\",\"description\":\"最多返回匹配数, 默认 100, 上限 500\"}," +
            "\"ignoreCase\":{\"type\":\"boolean\",\"description\":\"忽略大小写, 默认 false\"}" +
            "},\"required\":[\"pattern\"]}",
            args =>
            {
                var pattern = (ArgumentReader.ReadString(args, "pattern") ?? string.Empty).Trim();
                if (pattern.Length == 0)
                    return "错误: pattern 为必填";
                Regex regex;
                try
                {
                    regex = new Regex(pattern, RegexOptions.CultureInvariant |
                        (ArgumentReader.ReadBool(args, "ignoreCase", false) ? RegexOptions.IgnoreCase : RegexOptions.None));
                }
                catch (ArgumentException ex)
                {
                    return "错误: 正则表达式非法: " + ex.Message;
                }

                var max = Math.Clamp(ArgumentReader.ReadInt(args, "max") ?? DefaultMaxMatches, 1, MaxMatchesCap);
                var context = Math.Clamp(ArgumentReader.ReadInt(args, "context") ?? 0, 0, 5);
                var globText = ArgumentReader.ReadString(args, "glob");
                Regex? fileFilter = null;
                if (!string.IsNullOrWhiteSpace(globText))
                {
                    try { fileFilter = BuildGlobRegex(globText!, true); }
                    catch (ArgumentException ex) { return "错误: glob 非法: " + ex.Message; }
                }

                if (!TryResolveBase(root, shared, ArgumentReader.ReadString(args, "path"),
                        out var baseDir, out var error))
                    return error;

                var files = Directory.Exists(baseDir)
                    ? EnumerateFiles(baseDir)
                    : new[] { baseDir };
                var sb = new StringBuilder();
                var matches = 0;
                var scanned = 0;
                var truncatedFiles = 0;
                foreach (var file in files)
                {
                    if (++scanned > MaxScannedFiles)
                    {
                        sb.AppendLine($"[扫描文件数超过上限 {MaxScannedFiles}, 已匹配 {matches} 条]");
                        break;
                    }
                    var rel = WorkspaceTools.Rel(root, file, shared);
                    if (IsExcluded(rel))
                        continue;
                    if (fileFilter is not null && !Matches(fileFilter, rel))
                        continue;
                    var info = new FileInfo(file);
                    if (info.Length > WorkspaceTools.MaxReadBytes)
                    {
                        truncatedFiles++;
                        continue;
                    }
                    string[] lines;
                    try
                    {
                        lines = File.ReadAllLines(file);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        continue;
                    }
                    for (var i = 0; i < lines.Length && matches < max; i++)
                    {
                        if (!regex.IsMatch(lines[i]))
                            continue;
                        matches++;
                        for (var c = Math.Max(0, i - context); c <= Math.Min(lines.Length - 1, i + context); c++)
                        {
                            var marker = c == i ? ":" : "-";
                            sb.Append(rel).Append(marker).Append(c + 1).Append(": ")
                                .AppendLine(Trim(SecretRedactor.Redact(lines[c])));
                        }
                    }
                    if (matches >= max)
                        break;
                }
                if (truncatedFiles > 0)
                    sb.AppendLine($"[跳过 {truncatedFiles} 个超过 {WorkspaceTools.MaxReadBytes} 字节的文件]");
                return matches == 0
                    ? $"(无匹配) pattern={pattern}, path={ArgumentReader.ReadString(args, "path") ?? "(工作区根)"}"
                    : $"[ops_grep] {pattern} → {matches} 条\n" + sb.ToString().TrimEnd();
            });

        return new IAgentTool[]
        {
            new LocalAgentTool(glob, readOnly: true),
            new LocalAgentTool(grep, readOnly: true)
        };
    }

    private static bool TryResolveBase(string root, string? shared, string? path,
        out string baseDir, out string error)
    {
        baseDir = string.Empty;
        error = string.Empty;
        var trimmedPath = path?.Trim() ?? string.Empty;
        var useShared = shared is not null &&
                        trimmedPath.StartsWith(WorkspaceTools.SharedPrefix, StringComparison.OrdinalIgnoreCase);
        var owner = useShared ? shared! : root;
        if (string.IsNullOrWhiteSpace(trimmedPath) ||
            (useShared && string.Equals(trimmedPath.TrimEnd('/'), "shared", StringComparison.OrdinalIgnoreCase)))
        {
            // 默认检索主根；共享区根用 path=shared/ 显式进入（ResolveTarget 拒绝目录根自身）。
            baseDir = owner;
            return true;
        }
        try
        {
            baseDir = WorkspaceTools.ResolveTarget(root, shared, path, out _);
        }
        catch (InvalidOperationException ex)
        {
            error = "错误: " + ex.Message;
            return false;
        }
        if (!PathGuard.IsUnder(owner, baseDir))
        {
            error = "错误: 路径越出工作区";
            return false;
        }
        return true;
    }

    private static IEnumerable<string> EnumerateFiles(string baseDir)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true
        };
        if (File.Exists(baseDir))
        {
            yield return baseDir;
            yield break;
        }
        if (!Directory.Exists(baseDir))
            yield break;
        foreach (var file in Directory.EnumerateFiles(baseDir, "*", options))
            yield return file;
    }

    private static bool IsExcluded(string rel)
    {
        var normalized = rel.StartsWith(WorkspaceTools.SharedPrefix, StringComparison.OrdinalIgnoreCase)
            ? rel[WorkspaceTools.SharedPrefix.Length..]
            : rel;
        // 会话树禁止跨会话触达；worklogs 由宿主维护且可能含历史对话，不作为模型检索面。
        return normalized.StartsWith("jobs/", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("worklogs/", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("/.litssh-", StringComparison.OrdinalIgnoreCase) ||
               Path.GetFileName(normalized).StartsWith(".litssh-", StringComparison.OrdinalIgnoreCase);
    }

    private static bool Matches(Regex regex, string rel) =>
        regex.IsMatch(rel.Replace('\\', '/')) ||
        (rel.StartsWith(WorkspaceTools.SharedPrefix, StringComparison.OrdinalIgnoreCase) &&
         regex.IsMatch(rel[WorkspaceTools.SharedPrefix.Length..].Replace('\\', '/')));

    private static Regex BuildGlobRegex(string glob, bool ignoreCase)
    {
        var normalized = glob.Replace('\\', '/').TrimStart('/');
        var sb = new StringBuilder("^");
        for (var i = 0; i < normalized.Length; i++)
        {
            var c = normalized[i];
            if (c == '*')
            {
                if (i + 1 < normalized.Length && normalized[i + 1] == '*')
                {
                    i++;
                    if (i + 1 < normalized.Length && normalized[i + 1] == '/')
                    {
                        i++;
                        sb.Append("(?:.*/)?");
                    }
                    else
                        sb.Append(".*");
                }
                else
                    sb.Append("[^/]*");
            }
            else if (c == '?')
                sb.Append("[^/]");
            else
                sb.Append(Regex.Escape(c.ToString()));
        }
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.CultureInvariant |
            (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None));
    }

    private static string Trim(string line)
    {
        line = line.TrimEnd('\r');
        return line.Length > MaxLineChars ? line[..MaxLineChars] + "…[截断]" : line;
    }
}
