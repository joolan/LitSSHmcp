namespace LitSSHmcp.Core.Services.Storage;

/// <summary>需要收编的旧目录覆盖源（源目录 → 新数据目录下相对目标）。</summary>
public sealed record ConfigOverrideAdoptSource(
    string Field,
    string SourcePath,
    string TargetRelativePath,
    string OldValue);

/// <summary>旧显式覆盖字段的归一化记录（迁移后字段置空，跟随新默认布局）。</summary>
public sealed record ConfigOverrideNormalization(
    string Field,
    string OldValue,
    string? ResolvedSource,
    string TargetRelativePath,
    bool Adopted);

/// <summary>旧布局升级/数据目录迁移所需的收编与路径映射分析结果。</summary>
public sealed class ConfigOverrideAnalysis
{
    public List<ConfigOverrideAdoptSource> AdoptSources { get; } = new();

    /// <summary>config.json 中非空的 5 个覆盖字段（迁移后统一置空）。</summary>
    public List<ConfigOverrideNormalization> Normalizations { get; } = new();

    /// <summary>数据目录迁移时需从“旧数据目录整目录复制”中排除的子树（相对旧数据目录，源改为按目标位置收编，避免重复）。</summary>
    public List<string> ExcludedOldDataSubtrees { get; } = new();

    /// <summary>旧前缀 → 新前缀映射（写入 PathPrefixMap，用于 DB 绝对路径重写）。</summary>
    public List<(string OldPrefix, string NewPrefix)> Mappings { get; } = new();

    public bool NeedsChange => AdoptSources.Count > 0 || Normalizations.Count > 0;
}

/// <summary>
/// 统一数据目录 P1：识别旧默认工作区（<c>我的文档\LitSSH</c>）与 5 个旧显式覆盖值
/// （<c>agent.workspaceDir/skillsDir/spillDir/workLog.dir</c>、<c>web.jobsRoot</c>），
/// 生成收编到新默认布局（<c>&lt;dataDir&gt;\workspace/skills/spills/jobs</c>）的计划与映射。
/// fail-closed：源不可读/不是目录、路径非法直接抛 <see cref="DataRootMigrationException"/>。
/// </summary>
public static class ConfigOverrideCollector
{
    public const string WorkspaceField = "agent.workspaceDir";
    public const string SkillsField = "agent.skillsDir";
    public const string SpillField = "agent.spillDir";
    public const string WorkLogField = "agent.workLog.dir";
    public const string WebJobsField = "web.jobsRoot";
    public const string LegacyWorkspaceDisplayField = "(旧默认工作区)";

    public const string WorkspaceTargetRelative = "workspace";
    public const string SkillsTargetRelative = "skills";
    public const string SpillTargetRelative = "spills";
    public const string WorkLogTargetRelative = "workspace\\worklogs";
    public const string WebJobsTargetRelative = "jobs";

    /// <summary>
    /// 分析旧配置。数据目录迁移时 <paramref name="oldDataDir"/> 与 <paramref name="newDataDir"/> 不同；
    /// 同目录布局升级（升级后首次启动）时二者相同。
    /// </summary>
    public static ConfigOverrideAnalysis Analyze(
        string configPath,
        string oldDataDir,
        string newDataDir,
        string? legacyWorkspaceDir = null,
        string? appBase = null)
    {
        var oldDir = FullPath(oldDataDir, "旧数据目录");
        var newDir = FullPath(newDataDir, "新数据目录");
        var legacy = FullPath(legacyWorkspaceDir ?? ConfigPaths.LegacyWorkspaceDir, "旧默认工作区");
        var app = FullPath(appBase ?? AppContext.BaseDirectory, "程序目录");
        var sameDir = DataRootPathPolicy.PathEquals(oldDir, newDir);

        var result = new ConfigOverrideAnalysis();
        var raw = ConfigPathRewriter.ReadOverrideValues(configPath);
        var wsRaw = TrimToNull(Get(raw, WorkspaceField));
        var skillsRaw = TrimToNull(Get(raw, SkillsField));
        var spillRaw = TrimToNull(Get(raw, SpillField));
        var workLogRaw = TrimToNull(Get(raw, WorkLogField));
        var jobsRaw = TrimToNull(Get(raw, WebJobsField));

        // 旧工作区根（旧行为默认「我的文档\LitSSH」；显式 workspaceDir 覆盖按旧行为解析）
        var workspaceTarget = Path.Combine(newDir, WorkspaceTargetRelative);
        var workspaceSource = wsRaw is not null
            ? ResolveField(wsRaw, app, WorkspaceField)
            : legacy;

        // 1) 共享工作区：旧默认迁移（目标已存在/非空视为已完成，跳过）；显式覆盖始终收编（目标冲突由调用方 fail-closed）
        var workspaceAdopted = false;
        if (!DataRootPathPolicy.PathEquals(workspaceSource, workspaceTarget))
        {
            if (DirectoryExistsNonEmpty(workspaceSource))
            {
                if (wsRaw is null)
                    workspaceAdopted = !PathExistsNonEmpty(workspaceTarget);
                else
                    workspaceAdopted = !IsCarriedByDataCopy(oldDir, newDir, workspaceSource, WorkspaceTargetRelative);
            }
        }

        if (workspaceAdopted)
        {
            result.AdoptSources.Add(new ConfigOverrideAdoptSource(
                wsRaw is null ? LegacyWorkspaceDisplayField : WorkspaceField,
                workspaceSource,
                WorkspaceTargetRelative,
                wsRaw ?? workspaceSource));
            if (!sameDir && DataRootPathPolicy.IsSameOrUnder(workspaceSource, oldDir))
            {
                var rel = ToRelative(oldDir, workspaceSource);
                if (!RelativeEquals(rel, WorkspaceTargetRelative))
                    result.ExcludedOldDataSubtrees.Add(rel);
            }
        }
        if (wsRaw is not null)
        {
            result.Normalizations.Add(new ConfigOverrideNormalization(
                WorkspaceField, wsRaw, workspaceSource, WorkspaceTargetRelative, workspaceAdopted));
        }
        AddMapping(result, workspaceSource, workspaceTarget);

        // 2) 其余 4 个显式覆盖（源不存在/为空仅清空字段；源存在则收编到新默认位置）
        ProcessPathField(result, SkillsField, skillsRaw, SkillsTargetRelative, app,
            oldDir, newDir, sameDir, workspaceSource, workspaceAdopted, carriedByWorkspace: false);
        ProcessPathField(result, SpillField, spillRaw, SpillTargetRelative, app,
            oldDir, newDir, sameDir, workspaceSource, workspaceAdopted, carriedByWorkspace: false);
        ProcessPathField(result, WorkLogField, workLogRaw, WorkLogTargetRelative, workspaceSource,
            oldDir, newDir, sameDir, workspaceSource, workspaceAdopted, carriedByWorkspace: true);
        // web.jobsRoot 旧行为只接受绝对路径（相对路径会被忽略并回退默认）：相对值仅清空字段，不解析为源
        if (jobsRaw is not null && !Path.IsPathRooted(jobsRaw))
        {
            result.Normalizations.Add(new ConfigOverrideNormalization(
                WebJobsField, jobsRaw, null, WebJobsTargetRelative, false));
        }
        else
        {
            ProcessPathField(result, WebJobsField, jobsRaw, WebJobsTargetRelative, app,
                oldDir, newDir, sameDir, workspaceSource, workspaceAdopted, carriedByWorkspace: false);
        }

        return result;
    }

    private static void ProcessPathField(
        ConfigOverrideAnalysis result,
        string field,
        string? rawValue,
        string targetRelative,
        string relativeBase,
        string oldDir,
        string newDir,
        bool sameDir,
        string workspaceSource,
        bool workspaceAdopted,
        bool carriedByWorkspace)
    {
        if (rawValue is null)
            return;

        var resolved = ResolveField(rawValue, relativeBase, field);
        var target = Path.Combine(newDir, targetRelative.Replace('/', Path.DirectorySeparatorChar));
        var adopted = false;

        if (!DataRootPathPolicy.PathEquals(resolved, target))
        {
            var carried = IsCarriedByDataCopy(oldDir, newDir, resolved, targetRelative);

            if (!carried && carriedByWorkspace && workspaceAdopted &&
                DataRootPathPolicy.IsSameOrUnder(resolved, workspaceSource))
            {
                // workLog.dir 正好位于被收编的旧工作区的 worklogs 下：随 workspace 一起复制到同一目标位置
                var relUnderWorkspace = ToRelative(workspaceSource, resolved);
                carried = RelativeEquals(relUnderWorkspace, "worklogs");
            }

            if (!carried && DirectoryExistsNonEmpty(resolved))
            {
                adopted = true;
                result.AdoptSources.Add(new ConfigOverrideAdoptSource(
                    field, resolved, targetRelative.Replace('/', Path.DirectorySeparatorChar), rawValue));
                if (!sameDir && DataRootPathPolicy.IsSameOrUnder(resolved, oldDir))
                {
                    var rel = ToRelative(oldDir, resolved);
                    if (!RelativeEquals(rel, targetRelative))
                        result.ExcludedOldDataSubtrees.Add(rel);
                }
            }
        }

        result.Normalizations.Add(new ConfigOverrideNormalization(
            field, rawValue, resolved, targetRelative, adopted));
        AddMapping(result, resolved, target);
    }

    /// <summary>源位于旧数据目录内且其相对位置恰好等于目标相对位置（<c>oldDir\skills → newDir\skills</c> 等）：随整目录复制携带，无需单独收编。</summary>
    private static bool IsCarriedByDataCopy(string oldDir, string newDir, string resolved, string targetRelative)
    {
        if (DataRootPathPolicy.PathEquals(oldDir, newDir))
            return false;
        if (!DataRootPathPolicy.IsSameOrUnder(resolved, oldDir))
            return false;
        var rel = ToRelative(oldDir, resolved);
        return RelativeEquals(rel, targetRelative);
    }

    private static void AddMapping(ConfigOverrideAnalysis result, string oldPrefix, string newPrefix)
    {
        if (string.IsNullOrWhiteSpace(oldPrefix) || string.IsNullOrWhiteSpace(newPrefix))
            return;
        if (DataRootPathPolicy.PathEquals(oldPrefix, newPrefix))
            return;
        result.Mappings.Add((oldPrefix, newPrefix));
    }

    private static string ResolveField(string rawValue, string relativeBase, string field)
    {
        try
        {
            var trimmed = rawValue.Trim();
            var full = Path.IsPathRooted(trimmed)
                ? Path.GetFullPath(trimmed)
                : Path.GetFullPath(Path.Combine(relativeBase, trimmed));
            return full;
        }
        catch (Exception ex)
        {
            throw new DataRootMigrationException($"配置 {field} 的路径无效：{rawValue}（{ex.Message}）", ex);
        }
    }

    /// <summary>目录存在且至少有一个文件系统项（不跟随重解析点）；不存在返回 false；是文件/不可读抛异常（fail-closed）。</summary>
    private static bool DirectoryExistsNonEmpty(string path)
    {
        if (File.Exists(path))
            throw new DataRootMigrationException($"收编源不是目录：{path}");
        if (!Directory.Exists(path))
            return false;
        try
        {
            using var enumerator = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
            return enumerator.MoveNext();
        }
        catch (Exception ex)
        {
            throw new DataRootMigrationException($"收编源不可读：{path}（{ex.Message}）", ex);
        }
    }

    private static bool PathExistsNonEmpty(string path)
    {
        if (File.Exists(path))
            return true;
        if (!Directory.Exists(path))
            return false;
        try
        {
            using var enumerator = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
            return enumerator.MoveNext();
        }
        catch
        {
            // 目标不可读时按“已存在”处理，避免覆盖
            return true;
        }
    }

    private static string? Get(Dictionary<string, string> values, string key) =>
        values.TryGetValue(key, out var value) ? value : null;

    private static string? TrimToNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string FullPath(string value, string what)
    {
        try
        {
            return Path.GetFullPath(value);
        }
        catch (Exception ex)
        {
            throw new DataRootMigrationException($"{what}路径无效：{value}（{ex.Message}）", ex);
        }
    }

    private static string ToRelative(string root, string path) =>
        Path.GetRelativePath(root, path);

    private static bool RelativeEquals(string left, string right)
    {
        static string Normalize(string value) =>
            value.Replace('/', '\\').Trim().Trim('\\');
        return string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);
    }
}
