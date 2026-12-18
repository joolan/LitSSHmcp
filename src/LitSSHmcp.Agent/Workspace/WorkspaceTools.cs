using System.Text;
using System.Text.Json;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Security;
using LitSSHmcp.Core.Services.Storage;
using Microsoft.Extensions.AI;

namespace LitSSHmcp.Agent;

/// <summary>
/// 提供给模型的**工作区文档读写工具**（本地、非 MCP）：用于维护技能要求的运维资产档案（默认 OPS_ASSETS.md）。
/// 所有路径被限制在工作区内，拦截 <c>..</c> 越界、绝对路径逃逸与链接逃逸（§10.C.3），并有大小上限。
/// 双根（评估报告需求 D / D6）：会话分配独立目录时默认读写会话目录（任务产出），
/// <c>shared/</c> 前缀与省略 path 的默认文档指向共享工作区（OPS_ASSETS 资产档案跨会话保留）；
/// 未分配会话目录时共享区即唯一根（现状行为）。
/// 采用自实现的 <see cref="AIFunction"/>（手动读参），避免不同大模型连接器对参数编组/默认值的差异。
/// </summary>
public static class WorkspaceTools
{
    public const string DefaultDoc = "OPS_ASSETS.md";

    /// <summary>共享区路径前缀（会话目录模式下访问共享工作区资产）。</summary>
    public const string SharedPrefix = "shared/";

    internal const int MaxReadBytes = 200_000;
    private const int MaxWriteChars = 200_000;

    /// <summary>共享工作区根：显式配置优先，否则跟随统一数据目录（<c>&lt;dataDir&gt;\workspace</c>）。</summary>
    public static string ResolveDir(string? configured) =>
        !string.IsNullOrWhiteSpace(configured)
            ? configured!
            : ConfigPaths.WorkspaceDir;

    /// <param name="workspaceDir">主根：会话工作目录（已分配）或共享工作区（未分配=现状）。</param>
    /// <param name="sharedDir">共享工作区根；与 <paramref name="workspaceDir"/> 相同或空 = 单根模式（行为与既往一致）。</param>
    /// <param name="sharedWritable">共享区是否可写（Web 普通成员为 false，会话目录始终可写；桌面默认 true）。</param>
    public static IReadOnlyList<IAgentTool> Create(string workspaceDir, string? sharedDir = null, bool sharedWritable = true)
    {
        var root = Path.GetFullPath(workspaceDir);
        Directory.CreateDirectory(root);

        var shared = string.IsNullOrWhiteSpace(sharedDir) ? null : Path.GetFullPath(sharedDir);
        if (shared is not null &&
            string.Equals(shared.TrimEnd(Path.DirectorySeparatorChar), root.TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
            shared = null;
        if (shared is not null)
            Directory.CreateDirectory(shared);

        var pathDoc = shared is null
            ? "相对工作区根目录的路径"
            : "相对本会话工作目录的路径; shared/ 前缀表示共享工作区(如 shared/OPS_ASSETS.md)";

        var read = new LocalFunction(
            "ops_doc_read",
            "工作区文档: action=list 列出文件, action=read 读取文档(默认); read 支持 offset/limit 按行分页与 withLineNumbers 带行号(便于精确引用与 ops_edit 定位); " + pathDoc,
            "{\"type\":\"object\",\"properties\":{" +
            "\"action\":{\"type\":\"string\",\"enum\":[\"list\",\"read\"],\"description\":\"list=列出工作区文档, read=读取文档(默认)\"}," +
            "\"offset\":{\"type\":\"integer\",\"description\":\"read: 起始行(0 起), 默认 0\"}," +
            "\"limit\":{\"type\":\"integer\",\"description\":\"read: 读取行数, 默认 0=全部, 上限 2000\"}," +
            "\"withLineNumbers\":{\"type\":\"boolean\",\"description\":\"read: 输出带行号(格式 行号<TAB>内容), 默认 false\"}," +
            PathProp(pathDoc + "; read 省略则读 OPS_ASSETS.md(共享资产档案); list 可限定目录(如 shared/worklogs 回看工作日志)") + "}}",
            args =>
            {
                var action = (ArgumentReader.ReadString(args, "action") ?? "read").Trim().ToLowerInvariant();
                return action switch
                {
                    "list" => List(root, shared, ArgumentReader.ReadString(args, "path")),
                    "read" => Read(root, shared, ArgumentReader.ReadString(args, "path"),
                        ArgumentReader.ReadInt(args, "offset") ?? 0,
                        ArgumentReader.ReadInt(args, "limit") ?? 0,
                        ArgumentReader.ReadBool(args, "withLineNumbers", false)),
                    _ => "错误: action 仅支持 list/read"
                };
            });

        var write = new LocalFunction(
            "ops_doc_write",
            "写入/增量更新工作区文档; mode=overwrite 覆盖全文(默认), append 末尾追加(不存在则创建), patch 把第一处 find 替换为 replace; " +
            "用于维护资产档案(共享区)与任务产出文档(本会话目录); append 也可补写当天工作日志(如 shared/worklogs/YYYY/YYYY-MM-DD.md), overwrite/patch 不允许改工作日志" +
            (shared is null ? string.Empty : "; 脚本类文件(.sh/.py/.ps1等)直接写入共享区会自动在文件头标记『未审阅』(建议改经 ops_promote 提升以桌面确认)"),
            "{\"type\":\"object\",\"properties\":{" +
            "\"mode\":{\"type\":\"string\",\"enum\":[\"overwrite\",\"append\",\"patch\"],\"description\":\"overwrite=覆盖全文(默认), append=末尾追加, patch=定点替换\"}," +
            "\"content\":{\"type\":\"string\",\"description\":\"overwrite/append 的文本内容\"}," +
            "\"find\":{\"type\":\"string\",\"description\":\"patch 要查找的原文(须精确匹配, 含空白)\"}," +
            "\"replace\":{\"type\":\"string\",\"description\":\"patch 替换为的新文本\"}," +
            PathProp(pathDoc + "; 省略则写 OPS_ASSETS.md(共享资产档案)") + "}}",
            async (args, ct) =>
            {
                var mode = (ArgumentReader.ReadString(args, "mode") ?? "overwrite").Trim().ToLowerInvariant();
                var path = ArgumentReader.ReadString(args, "path");
                var content = ArgumentReader.ReadString(args, "content");
                if (mode is "overwrite" or "append" && content is null)
                    return $"错误: mode={mode} 需要 content";
                return mode switch
                {
                    "overwrite" => await Write(root, shared, sharedWritable, path, content!, ct),
                    "append" => await Append(root, shared, sharedWritable, path, content!, ct),
                    "patch" => await Patch(root, shared, sharedWritable, path,
                        ArgumentReader.ReadString(args, "find") ?? string.Empty,
                        ArgumentReader.ReadString(args, "replace") ?? string.Empty, ct),
                    _ => "错误: mode 仅支持 overwrite/append/patch"
                };
            });

        return new IAgentTool[]
        {
            new LocalAgentTool(read, readOnly: true),
            new LocalAgentTool(write)
        };
    }

    /// <summary>JSON Schema 的 path 属性片段（description 由调用方按单/双根模式拼好）。</summary>
    private static string PathProp(string description) =>
        "\"path\":{\"type\":\"string\",\"description\":\"" + description + "\"}";

    private const string UnreviewedStampPrefix = "# 未审阅:";

    /// <summary>
    /// 提升审阅策略的另一半（评估报告 §10.D.1 待办 #9 / §5.1 行 185，M1 实现时定）：
    /// 脚本类产物经 <c>ops_promote</c> 提升走**桌面确认**；若 AI 直接经 <c>shared/</c> 前缀把脚本类文件
    /// 写进共享区（绕过提升命令的旁路），则按报告的备选方案**打"未审阅"标记**——文件头部注入注释行
    /// （含来源会话），读取方与后续执行审批可据此识别未审阅产物。仅会话模式（双根）生效；
    /// 单根=旧会话共享区现状行为不打标，避免全量噪音。内容已带标记或非脚本类/非跨根写入则原样返回。
    /// </summary>
    internal static string MaybeStampUnreviewed(string root, string? shared, string full, string content)
    {
        if (shared is null)
            return content;                                       // 单根模式: 现状行为
        if (PathGuard.IsUnder(root, full))
            return content;                                       // 会话目录内写入: 产出地, 无需标记
        if (!PathGuard.IsUnder(shared, full))
            return content;                                       // 理论不可达(Resolve 已约束), 防御性放行
        if (!ScriptRiskAnalyzer.IsScriptFile(full))
            return content;                                       // 仅脚本类产物
        if (content.StartsWith(UnreviewedStampPrefix, StringComparison.Ordinal))
            return content;                                       // 已标记, 不重复
        var session = LocalAudit.AmbientSessionId ?? "unknown";
        return $"{UnreviewedStampPrefix} 由 AI 直接写入共享区(未经 ops_promote 桌面确认), 来源会话 {session}\n{content}";
    }

    private static string Read(string root, string? shared, string? path,
        int offset = 0, int limit = 0, bool withLineNumbers = false)
    {
        var full = Resolve(root, shared, path);
        if (!File.Exists(full))
            return $"(文件不存在) {Rel(root, full, shared)}";
        var info = new FileInfo(full);
        if (info.Length > MaxReadBytes)
            return $"(文件过大 {info.Length} 字节, 超过上限 {MaxReadBytes}, 未读取)";
        var text = File.ReadAllText(full);
        if (!withLineNumbers && offset <= 0 && limit <= 0)
            return text;

        // 行号/范围模式：行号从 1 开始展示，offset 为 0 起的起始行（与 spill 一致）。
        const int maxLineChars = 4000;
        var lines = text.Split('\n');
        var start = Math.Clamp(offset, 0, lines.Length);
        var count = limit <= 0 ? lines.Length - start : Math.Min(Math.Clamp(limit, 1, 2000), lines.Length - start);
        var sb = new StringBuilder();
        sb.AppendLine($"[行号从 1 开始; offset={start}, limit={limit}; 共 {lines.Length} 行]");
        for (var i = start; i < start + count; i++)
        {
            var line = lines[i];
            if (line.EndsWith('\r'))
                line = line[..^1];
            if (line.Length > maxLineChars)
                line = line[..maxLineChars] + "…[截断]";
            sb.Append(i + 1).Append('\t').AppendLine(line);
        }
        if (start + count < lines.Length)
            sb.Append($"[已显示 {count} 行, 剩余 {lines.Length - start - count} 行; 用 offset={start + count} 继续]");
        return sb.ToString().TrimEnd();
    }

    // 写/追加/打补丁三类**变更**操作写审计（评估报告 §10.A.1 本地工具补审计；读/list 为只读不记, 避免噪音）。

    private static async Task<string> Write(string root, string? shared, bool sharedWritable, string? path, string content, CancellationToken ct = default)
    {
        var full = ResolveTarget(root, shared, path, out var isShared);
        EnsureSharedWriteAllowed(sharedWritable, isShared);
        if (IsWorkLogPath(Rel(root, full, shared)))
            return "(工作日志目录由宿主维护, 禁止通过 ops_doc_* 写入)";
        content = MaybeStampUnreviewed(root, shared, full, content);
        if (content.Length > MaxWriteChars)
            return $"(内容过长 {content.Length} 字符, 超过上限 {MaxWriteChars}, 未写入)";
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        var bytes = Encoding.UTF8.GetByteCount(content);
        await LocalAudit.LogAsync("ops_doc_write", $"DOC_WRITE: {Rel(root, full, shared)}",
            CommandStatus.Executed, result: $"{bytes} 字节", filePath: full).ConfigureAwait(false);
        return $"已写入 {Rel(root, full, shared)} ({bytes} 字节)";
    }

    private static async Task<string> Append(string root, string? shared, bool sharedWritable, string? path, string content, CancellationToken ct = default)
    {
        var full = ResolveTarget(root, shared, path, out var isShared);
        EnsureSharedWriteAllowed(sharedWritable, isShared);
        var rel = Rel(root, full, shared);
        var isWorkLog = IsWorkLogPath(rel);

        // 工作日志只允许 append（overwrite/patch 仍由 Write/Patch 拦截）；写前脱敏，复用自动日志的跨进程锁。
        if (isWorkLog)
            content = SecretRedactor.Redact(content);
        if (!File.Exists(full))
            content = MaybeStampUnreviewed(root, shared, full, content);

        if (content.Length > MaxWriteChars)
            return $"(内容过长 {content.Length} 字符, 超过上限 {MaxWriteChars}, 未追加)";

        Directory.CreateDirectory(Path.GetDirectoryName(full)!);

        if (isWorkLog)
        {
            var lockPath = Path.Combine(Path.GetTempPath(), "LitSSH", "worklog.lock");
            using var _ = await CrossProcessFileLock.AcquireAsync(lockPath, TimeSpan.FromSeconds(5), ct);
            var header = $"# {DateTime.Now:yyyy-MM-dd} 工作日志{Environment.NewLine}{Environment.NewLine}";
            if (!File.Exists(full) || new FileInfo(full).Length == 0)
                await File.WriteAllTextAsync(full, header + content, new UTF8Encoding(false), ct);
            else
                await File.AppendAllTextAsync(full, Environment.NewLine + content, new UTF8Encoding(false), ct);
        }
        else
        {
            var prefix = File.Exists(full) && new FileInfo(full).Length > 0 ? Environment.NewLine : string.Empty;
            File.AppendAllText(full, prefix + content);
        }

        var bytes = Encoding.UTF8.GetByteCount(content);
        await LocalAudit.LogAsync("ops_doc_append", $"DOC_APPEND: {rel}",
            CommandStatus.Executed, result: $"+{bytes} 字节", filePath: full).ConfigureAwait(false);
        return $"已追加到 {rel} ({bytes} 字节)";
    }
    private static async Task<string> Patch(string root, string? shared, bool sharedWritable, string? path, string find, string replace, CancellationToken ct = default)
    {
        var full = ResolveTarget(root, shared, path, out var isShared);
        EnsureSharedWriteAllowed(sharedWritable, isShared);
        if (IsWorkLogPath(Rel(root, full, shared)))
            return "(工作日志目录由宿主维护, 禁止通过 ops_doc_* 写入)";
        if (!File.Exists(full))
            return $"(文件不存在) {Rel(root, full, shared)}";
        if (string.IsNullOrEmpty(find))
            return "(find 不能为空)";

        var text = File.ReadAllText(full);
        var index = text.IndexOf(find, StringComparison.Ordinal);
        if (index < 0)
            return "(未找到匹配文本, 未修改)";
        if (text.Length > MaxWriteChars)
            return $"(文件过长 {text.Length} 字符, 超过上限 {MaxWriteChars}, 未修改)";

        var updated = string.Concat(text.AsSpan(0, index), replace, text.AsSpan(index + find.Length));
        File.WriteAllText(full, updated);
        await LocalAudit.LogAsync("ops_doc_patch", $"DOC_PATCH: {Rel(root, full, shared)}",
            CommandStatus.Executed, result: "替换 1 处", filePath: full).ConfigureAwait(false);
        return $"已更新 {Rel(root, full, shared)} (替换 1 处)";
    }

    internal static void EnsureSharedWriteAllowed(bool sharedWritable, bool isShared)
    {
        if (isShared && !sharedWritable)
            throw new InvalidOperationException("共享工作区只读(仅管理员可写), 请写入本会话工作目录");
    }

    private static string List(string root, string? shared, string? path = null)
    {
        if (!string.IsNullOrWhiteSpace(path))
            return ListDirectory(root, shared, path!);

        // 不跟随 reparse point（junction/符号链接），避免沿链接枚举到工作区之外（§10.C.3）
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var files = new List<string>();
        files.AddRange(Directory.EnumerateFiles(root, "*", options)
            .Select(f => Rel(root, f, shared))
            .Where(rel => !IsWorkLogPath(rel)));

        if (shared is not null)
        {
            // 共享区只展示资产档案与其它脚本/报告文档，避免 jobs/ 下会话目录进入清单
            var sharedFiles = Directory.EnumerateFiles(shared, "*", options)
                .Select(f => Path.GetRelativePath(shared, f).Replace('\\', '/'))
                .Where(rel => !IsSessionTreePath(rel) && !IsWorkLogPath(rel))
                .Select(rel => SharedPrefix + rel);
            files.AddRange(sharedFiles);
        }

        var ordered = files
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .Take(200)
            .ToList();
        return ordered.Count == 0 ? "(工作区暂无文件)" : string.Join('\n', ordered);
    }

    /// <summary>显式目录列举（如 shared/worklogs 回看历史工作日志）；不受默认列表的 worklogs 隐藏规则限制。</summary>
    private static string ListDirectory(string root, string? shared, string path)
    {
        string full;
        bool isShared;
        try
        {
            full = ResolveTarget(root, shared, path, out isShared);
        }
        catch (Exception ex)
        {
            return $"(非法路径) {ex.Message}";
        }

        if (!Directory.Exists(full))
            return $"(目录不存在) {path}";

        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            var files = Directory.EnumerateFiles(full, "*", options)
                .Select(f => isShared
                    ? SharedPrefix + Path.GetRelativePath(shared!, f).Replace('\\', '/')
                    : Path.GetRelativePath(root, f).Replace('\\', '/'))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .Take(200)
                .ToList();
            return files.Count == 0 ? "(目录下无文件)" : string.Join('\n', files);
        }
        catch (Exception ex)
        {
            return $"(列目录失败) {ex.Message}";
        }
    }
    /// <summary>把相对路径解析到工作区内（单根，供 <c>ops_script_register</c> 等外部调用复用）。</summary>
    public static string ResolvePath(string root, string? path) => Resolve(root, null, path);

    /// <summary>
    /// 双根解析：<c>shared/</c> 前缀 → 共享区；省略 path → 共享区默认文档（会话模式）；
    /// 其余 → 主根（会话目录）。共享区禁止经 <c>shared/jobs/</c> 触达其他会话目录；
    /// 逃逸（<c>..</c>、绝对路径、链接）由 <see cref="PathGuard"/> 按物理路径判定。
    /// </summary>
    private static string Resolve(string root, string? shared, string? path) =>
        ResolveTarget(root, shared, path, out _);

    internal static string ResolveTarget(string root, string? shared, string? path, out bool isShared)
    {
        var useDefault = string.IsNullOrWhiteSpace(path);
        var rel = NormalizeRelative(useDefault ? DefaultDoc : path!.Trim());

        string target;
        isShared = false;
        if (shared is not null && !useDefault &&
            rel.StartsWith(SharedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            target = shared;
            isShared = true;
            rel = rel[SharedPrefix.Length..];
            if (IsSessionTreePath(rel))
                throw new InvalidOperationException("非法路径(禁止经 shared/ 访问会话目录)");
        }
        else if (shared is not null && useDefault)
        {
            // 会话模式下省略 path = 共享区资产档案（跨会话共享，不落会话目录）
            target = shared;
            isShared = true;
            rel = DefaultDoc;
        }
        else
        {
            target = root;
        }

        var full = Path.GetFullPath(Path.Combine(target, rel));
        var canonicalTarget = PathGuard.TryCanonicalize(target);
        var canonicalFull = PathGuard.TryCanonicalize(full);
        var underRoot = PathGuard.IsUnder(target, full);
        // 严格包含：根自身（解析后相等）不算合法文件落点
        var isRootItself = canonicalTarget is not null && canonicalFull is not null &&
            string.Equals(canonicalTarget.TrimEnd(Path.DirectorySeparatorChar),
                canonicalFull.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
        if (!underRoot || isRootItself || canonicalFull is null)
            throw new InvalidOperationException("非法路径(越出工作区)");
        return full;
    }

    /// <summary>
    /// 字面归一化相对路径：统一分隔符、去掉空段与 <c>.</c> 段，拒绝任何含 <c>..</c> 的输入。
    /// 必须先归一化再判断 <c>shared/jobs</c>，否则 <c>shared/./jobs</c> 可绕过会话树隔离。
    /// </summary>
    private static string NormalizeRelative(string path)
    {
        var rel = path.Replace('\\', '/').TrimStart('/');
        if (rel.Contains("..", StringComparison.Ordinal))
            throw new InvalidOperationException("非法路径(禁止 .. 越界)");

        var segments = rel.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(segment => segment != ".");
        return string.Join('/', segments);
    }

    /// <summary>相对路径的首段是否为会话树 <c>jobs</c>（含该目录自身，大小写不敏感）。</summary>
    private static bool IsSessionTreePath(string relative)
    {
        if (relative.Length == 0)
            return false;
        var slash = relative.IndexOf('/');
        var first = slash < 0 ? relative : relative[..slash];
        return string.Equals(first, WorkspaceLayout.JobsDirName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>工作日志目录不进入 ops_doc_read(action=list)（避免按天文件挤占文档清单；需要时仍可按路径显式读取）。</summary>
    internal static bool IsWorkLogPath(string relative)
    {
        var rel = relative.StartsWith(SharedPrefix, StringComparison.OrdinalIgnoreCase)
            ? relative[SharedPrefix.Length..]
            : relative;
        return string.Equals(rel, WorkLogStore.DirName, StringComparison.OrdinalIgnoreCase)
               || rel.StartsWith(WorkLogStore.DirName + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>相对展示路径：共享区条目带 shared/ 前缀，主根条目为相对主根路径。</summary>
    internal static string Rel(string root, string full, string? shared)
    {
        if (shared is not null &&
            Path.GetFullPath(full).StartsWith(shared.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
            return SharedPrefix + Path.GetRelativePath(shared, full).Replace('\\', '/');
        return Path.GetRelativePath(root, full).Replace('\\', '/');
    }
}
