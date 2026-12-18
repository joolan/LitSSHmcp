using System.Diagnostics;

namespace LitSSHmcp.Core.Services.Storage;

/// <summary>同目录布局升级选项（测试可注入旧默认工作区/程序目录与进程探测器）。</summary>
public sealed class LegacyWorkspaceUpgradeOptions
{
    public string? LegacyWorkspaceDir { get; init; }
    public string? AppBase { get; init; }
    public bool CheckRunningProcesses { get; init; } = true;
    public Func<IReadOnlyList<DataRootProcessInfo>>? ProcessDetector { get; init; }
    public bool SkipFreeSpaceCheck { get; init; }
}

/// <summary>同目录布局升级（P1）结果。</summary>
public sealed record LegacyWorkspaceUpgradeResult
{
    public bool Succeeded { get; init; }
    public bool NotNeeded { get; init; }
    public bool BlockedByProcesses { get; init; }
    public bool Cancelled { get; init; }
    public string? ErrorMessage { get; init; }
    public IReadOnlyList<DataRootProcessInfo> BlockingProcesses { get; init; } = Array.Empty<DataRootProcessInfo>();
    public DataRootMigrationRecord? Record { get; init; }
}

/// <summary>
/// 升级后首次启动的同目录布局归一化（P1）：
/// 不收编数据目录本体（数据目录保持不变），只把旧默认共享工作区（<c>我的文档\LitSSH</c>）与
/// 5 个旧显式覆盖值（<c>workspaceDir/skillsDir/spillDir/workLog.dir/web.jobsRoot</c>）复制到新默认位置，
/// 随后原子清空 config.json 的 5 个旧覆盖字段并在事务中重写 agent.db 的 <c>agent_sessions.WorkspaceDir</c>。
/// 复制采用 staging + 校验 + 原子改名；任一步失败/取消会恢复配置与原目标，旧目录始终保留。
/// </summary>
public sealed class LegacyWorkspaceUpgradeService
{
    private sealed record SourceFile(string SourcePath, string Relative, long Size);

    private sealed class SourcePlan
    {
        public List<SourceFile> Files { get; } = new();
        public List<string> Directories { get; } = new();
        public long TotalBytes { get; set; }
        public int TotalFiles => Files.Count;
    }

    private sealed record AdoptTarget(ConfigOverrideAdoptSource Source, string TargetFullPath, SourcePlan Plan);

    /// <summary>轻量预检：是否需要执行布局升级（不复制、不修改）。异常视为需要（交由 RunAsync 给出明确错误）。</summary>
    public bool IsUpgradeNeeded(DataRootAnchor? anchor, string dataDir, LegacyWorkspaceUpgradeOptions? options = null)
    {
        options ??= new LegacyWorkspaceUpgradeOptions();
        if (anchor?.LegacyUpgradeDeferred == true)
            return false;
        try
        {
            var dataDirFull = Path.GetFullPath(dataDir);
            var configPath = Path.Combine(dataDirFull, "config.json");
            if (!File.Exists(configPath))
                return false;
            return ConfigOverrideCollector.Analyze(configPath, dataDirFull, dataDirFull,
                options.LegacyWorkspaceDir, options.AppBase).NeedsChange;
        }
        catch
        {
            return true; // 交给 RunAsync 生成可读错误并走 defer/重试流程
        }
    }

    public async Task<LegacyWorkspaceUpgradeResult> RunAsync(
        DataRootStore store,
        DataRootAnchor? anchor,
        string dataDir,
        LegacyWorkspaceUpgradeOptions? options = null,
        IProgress<DataRootMigrationProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        options ??= new LegacyWorkspaceUpgradeOptions();

        if (anchor?.LegacyUpgradeDeferred == true)
            return new LegacyWorkspaceUpgradeResult { NotNeeded = true };

        var dataDirFull = Path.GetFullPath(dataDir);
        var configPath = Path.Combine(dataDirFull, "config.json");
        if (!File.Exists(configPath))
            return new LegacyWorkspaceUpgradeResult { NotNeeded = true };

        ConfigOverrideAnalysis analysis;
        try
        {
            analysis = ConfigOverrideCollector.Analyze(configPath, dataDirFull, dataDirFull,
                options.LegacyWorkspaceDir, options.AppBase);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fail("分析旧布局配置失败：" + ex.Message);
        }

        if (!analysis.NeedsChange)
            return new LegacyWorkspaceUpgradeResult { NotNeeded = true };

        if (options.CheckRunningProcesses)
        {
            IReadOnlyList<DataRootProcessInfo> running;
            try
            {
                var detector = options.ProcessDetector ?? DataRootProcessGuard.FindRunningProcesses;
                running = detector() ?? Array.Empty<DataRootProcessInfo>();
            }
            catch
            {
                running = Array.Empty<DataRootProcessInfo>();
            }
            if (running.Count > 0)
            {
                return new LegacyWorkspaceUpgradeResult
                {
                    BlockedByProcesses = true,
                    BlockingProcesses = running,
                    ErrorMessage = DataRootMigrationService.BuildProcessBlockMessage(running)
                };
            }
        }

        Directory.CreateDirectory(store.AnchorDir);
        FileStream lockStream;
        try
        {
            lockStream = new FileStream(store.MigrationLockPath, FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return Fail("另一个数据目录迁移正在执行，请稍后重试。");
        }

        var createdTargets = new List<string>();
        var stagingDirs = new List<string>();
        byte[]? originalConfig = null;
        var configCleared = false;
        var success = false;
        var id = DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            await using (lockStream)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new DataRootMigrationProgress { Phase = "正在检查旧布局…" });

                var targets = BuildAdoptTargets(dataDirFull, analysis);
                CheckFreeSpace(dataDirFull, targets, options);

                long copiedBytes = 0;
                var copiedFiles = 0;
                var totalBytes = targets.Sum(t => t.Plan.TotalBytes);
                var totalFiles = targets.Sum(t => t.Plan.TotalFiles);
                var lastReport = Stopwatch.StartNew();
                var report = new Action<string, bool>((phase, force) =>
                {
                    if (!force && lastReport.ElapsedMilliseconds < 100)
                        return;
                    lastReport.Restart();
                    progress?.Report(new DataRootMigrationProgress
                    {
                        Phase = phase,
                        BytesCopied = copiedBytes,
                        TotalBytes = totalBytes,
                        FilesCopied = copiedFiles,
                        TotalFiles = totalFiles
                    });
                });

                report("正在复制旧工作区/覆盖目录…", true);
                foreach (var item in targets)
                {
                    ct.ThrowIfCancellationRequested();
                    var parent = Path.GetDirectoryName(item.TargetFullPath)
                                 ?? throw new DataRootMigrationException($"无法确定目标父目录：{item.TargetFullPath}");
                    Directory.CreateDirectory(parent);
                    CleanupStaleStaging(parent, Path.GetFileName(item.TargetFullPath));

                    var staging = Path.Combine(parent,
                        Path.GetFileName(item.TargetFullPath) + ".litssh-migrating-" + id);
                    if (Directory.Exists(staging))
                        TryDeleteDirectory(staging);
                    Directory.CreateDirectory(staging);
                    stagingDirs.Add(staging);

                    report("正在复制：" + item.Source.SourcePath, true);
                    foreach (var dir in item.Plan.Directories)
                        Directory.CreateDirectory(Path.Combine(staging, dir));
                    foreach (var file in item.Plan.Files)
                    {
                        ct.ThrowIfCancellationRequested();
                        await CopyFileAsync(file.SourcePath, Path.Combine(staging, file.Relative),
                            bytes =>
                            {
                                copiedBytes += bytes;
                                report("正在复制：" + file.SourcePath, false);
                            }, ct);
                        copiedFiles++;
                        report("正在复制旧工作区/覆盖目录…", false);
                    }
                    VerifyCopy(item.Plan, staging);

                    // 目标已确认不存在或为空目录（BuildAdoptTargets 已校验）
                    if (Directory.Exists(item.TargetFullPath))
                        Directory.Delete(item.TargetFullPath, recursive: false);
                    Directory.Move(staging, item.TargetFullPath);
                    stagingDirs.Remove(staging);
                    createdTargets.Add(item.TargetFullPath);
                }

                ct.ThrowIfCancellationRequested();
                progress?.Report(new DataRootMigrationProgress
                {
                    Phase = "正在重写配置与数据库路径…",
                    BytesCopied = copiedBytes,
                    TotalBytes = totalBytes,
                    FilesCopied = copiedFiles,
                    TotalFiles = totalFiles
                });

                originalConfig = await File.ReadAllBytesAsync(configPath, ct);
                var cleared = ConfigPathRewriter.ClearOverrideFields(configPath);
                configCleared = true;

                var map = PathPrefixMap.Create(analysis.Mappings);
                var sessionRows = await ConfigPathRewriter.RewriteAgentDbAsync(
                    Path.Combine(dataDirFull, "agent.db"), map, ct);

                var record = new DataRootMigrationRecord
                {
                    Id = "legacy-layout-" + id,
                    OldDataDir = dataDirFull,
                    NewDataDir = dataDirFull,
                    CompletedAt = DateTimeOffset.Now.ToString("O"),
                    RetainedDirs = targets
                        .Select(t => t.Source.SourcePath)
                        .Where(path => !DataRootPathPolicy.PathEquals(path, dataDirFull))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray(),
                    Rewrite = new DataRootRewriteSummary
                    {
                        ConfigFields = Array.Empty<string>(),
                        ClearedOverrideFields = cleared.Keys.ToArray(),
                        SessionWorkspaceRows = sessionRows,
                        FilesCopied = copiedFiles,
                        BytesCopied = copiedBytes
                    },
                    Overrides = analysis.Normalizations.Select(n => new DataRootOverrideRecord
                    {
                        Field = n.Field,
                        OldValue = n.OldValue,
                        ResolvedSource = n.ResolvedSource,
                        TargetRelativePath = n.TargetRelativePath,
                        Adopted = n.Adopted
                    }).ToList()
                };

                var baseAnchor = anchor ?? new DataRootAnchor { DataDir = dataDirFull };
                var updated = new DataRootAnchor
                {
                    Version = DataRootStore.AnchorVersion,
                    DataDir = baseAnchor.DataDir ?? dataDirFull,
                    Raw = baseAnchor.Raw,
                    AppBase = baseAnchor.AppBase,
                    Pending = null,
                    Migrations = (baseAnchor.Migrations ?? new List<DataRootMigrationRecord>()).ToList(),
                    CleanedDirs = (baseAnchor.CleanedDirs ?? new List<string>()).ToList(),
                    LegacyUpgradeDeferred = baseAnchor.LegacyUpgradeDeferred
                };
                updated.Migrations.Add(record);
                try
                {
                    store.Save(updated);
                }
                catch
                {
                    // 数据与配置迁移已完成；锚点记录失败不影响本次启动使用新布局
                }

                success = true;
                progress?.Report(new DataRootMigrationProgress
                {
                    Phase = "旧工作区升级完成",
                    BytesCopied = copiedBytes,
                    TotalBytes = totalBytes,
                    FilesCopied = copiedFiles,
                    TotalFiles = totalFiles
                });
                return new LegacyWorkspaceUpgradeResult { Succeeded = true, Record = record };
            }
        }
        catch (OperationCanceledException)
        {
            Rollback(createdTargets, configPath, configCleared ? originalConfig : null);
            return new LegacyWorkspaceUpgradeResult { Cancelled = true, ErrorMessage = "已取消旧工作区迁移。" };
        }
        catch (Exception ex)
        {
            Rollback(createdTargets, configPath, configCleared ? originalConfig : null);
            return Fail(ex.Message);
        }
        finally
        {
            if (!success)
            {
                foreach (var staging in stagingDirs)
                    TryDeleteDirectory(staging);
            }
        }
    }

    /// <summary>
    /// 用户选择「暂不迁移旧工作区」：若原配置未显式指定其他工作区，则把 agent.workspaceDir 显式指回旧工作区，
    /// 并在锚点记录 LegacyUpgradeDeferred 避免每次启动重复尝试；旧行为保持可用、不丢数据。
    /// </summary>
    public bool Defer(DataRootStore store, DataRootAnchor? anchor, string dataDir,
        string? legacyWorkspaceDir = null, string? appBase = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        try
        {
            var dataDirFull = Path.GetFullPath(dataDir);
            var legacy = Path.GetFullPath(legacyWorkspaceDir ?? ConfigPaths.LegacyWorkspaceDir);
            var configPath = Path.Combine(dataDirFull, "config.json");
            if (File.Exists(configPath))
            {
                var raw = ConfigPathRewriter.ReadOverrideValues(configPath);
                raw.TryGetValue(ConfigOverrideCollector.WorkspaceField, out var wsValue);
                if (string.IsNullOrWhiteSpace(wsValue) || PathEqualsOrSame(wsValue, legacy, appBase ?? AppContext.BaseDirectory))
                    ConfigPathRewriter.SetOverrideField(configPath, ConfigOverrideCollector.WorkspaceField, legacy);
            }

            var baseAnchor = anchor ?? new DataRootAnchor { DataDir = dataDirFull };
            var updated = new DataRootAnchor
            {
                Version = DataRootStore.AnchorVersion,
                DataDir = baseAnchor.DataDir ?? dataDirFull,
                Raw = baseAnchor.Raw,
                AppBase = baseAnchor.AppBase,
                Pending = null,
                Migrations = (baseAnchor.Migrations ?? new List<DataRootMigrationRecord>()).ToList(),
                CleanedDirs = (baseAnchor.CleanedDirs ?? new List<string>()).ToList(),
                LegacyUpgradeDeferred = true
            };
            store.Save(updated);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool PathEqualsOrSame(string value, string legacyFull, string appBase)
    {
        try
        {
            var trimmed = value.Trim();
            var full = Path.IsPathRooted(trimmed)
                ? Path.GetFullPath(trimmed)
                : Path.GetFullPath(Path.Combine(appBase, trimmed));
            return DataRootPathPolicy.PathEquals(full, legacyFull);
        }
        catch
        {
            return false;
        }
    }

    private static List<AdoptTarget> BuildAdoptTargets(string dataDirFull, ConfigOverrideAnalysis analysis)
    {
        var targets = new List<AdoptTarget>();
        var targetSeen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in analysis.AdoptSources)
        {
            var targetRelative = source.TargetRelativePath.Trim();
            if (targetRelative.Length == 0 || Path.IsPathRooted(targetRelative) ||
                targetRelative.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries)
                    .Any(part => part is "." or ".."))
                throw new DataRootMigrationException($"收编目标路径无效：{source.TargetRelativePath}");

            var targetFull = Path.GetFullPath(Path.Combine(dataDirFull, targetRelative));
            if (!DataRootPathPolicy.IsSameOrUnder(targetFull, dataDirFull) ||
                DataRootPathPolicy.PathEquals(targetFull, dataDirFull))
                throw new DataRootMigrationException($"收编目标必须位于数据目录内：{targetFull}");

            if (targetSeen.TryGetValue(targetFull, out var existing))
            {
                if (DataRootPathPolicy.PathEquals(existing, source.SourcePath))
                    continue;
                throw new DataRootMigrationException(
                    $"收编源目标冲突：多个源映射到同一目标 {targetRelative}（{existing} 与 {source.SourcePath}）");
            }
            targetSeen[targetFull] = source.SourcePath;

            if (File.Exists(targetFull))
                throw new DataRootMigrationException($"收编源目标冲突（已存在同名文件）：{targetFull}");
            if (Directory.Exists(targetFull))
            {
                bool hasContent;
                try
                {
                    using var enumerator = Directory.EnumerateFileSystemEntries(targetFull).GetEnumerator();
                    hasContent = enumerator.MoveNext();
                }
                catch (Exception ex)
                {
                    throw new DataRootMigrationException($"无法检查收编目标冲突：{targetFull}（{ex.Message}）", ex);
                }
                if (hasContent)
                    throw new DataRootMigrationException($"收编源目标冲突：目录已存在且非空：{targetFull}。请先清空或人工合并该目录后重试。");
            }

            var plan = ScanSource(source.SourcePath);
            if (plan.TotalFiles == 0 && plan.Directories.Count == 0)
                continue; // 空目录不迁移
            targets.Add(new AdoptTarget(source, targetFull, plan));
        }

        // 嵌套目标（workspace 与 workspace\worklogs）：父源中存在同名子路径即阻断
        for (var i = 0; i < targets.Count; i++)
        {
            for (var j = 0; j < targets.Count; j++)
            {
                if (i == j)
                    continue;
                var parent = targets[i];
                var child = targets[j];
                if (DataRootPathPolicy.PathEquals(parent.TargetFullPath, child.TargetFullPath))
                    continue;
                if (!DataRootPathPolicy.IsSameOrUnder(child.TargetFullPath, parent.TargetFullPath))
                    continue;
                var sub = Path.GetRelativePath(parent.TargetFullPath, child.TargetFullPath);
                if (string.IsNullOrWhiteSpace(sub) || sub.StartsWith("..", StringComparison.Ordinal))
                    continue;
                var probe = Path.Combine(parent.Source.SourcePath, sub);
                if (File.Exists(probe) || Directory.Exists(probe))
                {
                    throw new DataRootMigrationException(
                        $"收编源目标冲突：源 {parent.Source.SourcePath} 中存在 {sub}，与另一收编目标 {child.Source.TargetRelativePath} 重叠，请先合并或移除其中一个源目录。");
                }
            }
        }

        // 父目标先复制（workspace 先于 workspace\worklogs）
        return targets
            .OrderBy(t => t.TargetFullPath.Length)
            .ToList();
    }

    private static SourcePlan ScanSource(string sourceDir)
    {
        var plan = new SourcePlan();
        Walk(sourceDir, string.Empty, plan);
        return plan;
    }

    private static void Walk(string currentDir, string relative, SourcePlan plan)
    {
        List<string> dirEntries;
        List<string> fileEntries;
        try
        {
            dirEntries = Directory.EnumerateDirectories(currentDir).ToList();
            fileEntries = Directory.EnumerateFiles(currentDir).ToList();
        }
        catch (Exception ex)
        {
            throw new DataRootMigrationException($"无法读取收编源：{currentDir}（{ex.Message}）", ex);
        }

        foreach (var dir in dirEntries)
        {
            FileAttributes attrs;
            try
            {
                attrs = File.GetAttributes(dir);
            }
            catch (Exception ex)
            {
                throw new DataRootMigrationException($"无法读取收编源目录属性：{dir}（{ex.Message}）", ex);
            }
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                continue;
            var childRelative = Path.Combine(relative, Path.GetFileName(dir));
            plan.Directories.Add(childRelative);
            Walk(dir, childRelative, plan);
        }

        foreach (var file in fileEntries)
        {
            FileAttributes attrs;
            long size;
            try
            {
                attrs = File.GetAttributes(file);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    continue;
                size = new FileInfo(file).Length;
            }
            catch (Exception ex)
            {
                throw new DataRootMigrationException($"无法读取收编源文件：{file}（{ex.Message}）", ex);
            }
            plan.Files.Add(new SourceFile(file, Path.Combine(relative, Path.GetFileName(file)), size));
            plan.TotalBytes += size;
        }
    }

    private static void CheckFreeSpace(string dataDirFull, List<AdoptTarget> targets, LegacyWorkspaceUpgradeOptions options)
    {
        if (options.SkipFreeSpaceCheck)
            return;
        var totalBytes = targets.Sum(t => t.Plan.TotalBytes);
        if (totalBytes <= 0)
            return;
        try
        {
            var root = Path.GetPathRoot(dataDirFull);
            if (string.IsNullOrEmpty(root))
                return;
            var drive = new DriveInfo(root);
            if (!drive.IsReady)
                return;
            var required = (long)Math.Ceiling(totalBytes * 1.1d);
            if (drive.AvailableFreeSpace < required)
                throw new DataRootMigrationException(
                    $"目标磁盘可用空间不足：需要约 {DataRootPathPolicy.FormatBytes(required)}（源 {DataRootPathPolicy.FormatBytes(totalBytes)} × 1.1），当前可用 {DataRootPathPolicy.FormatBytes(drive.AvailableFreeSpace)}。");
        }
        catch (DataRootMigrationException)
        {
            throw;
        }
        catch
        {
            // 无法读取磁盘信息时不阻断
        }
    }

    private static void VerifyCopy(SourcePlan plan, string staging)
    {
        foreach (var dir in plan.Directories)
        {
            if (!Directory.Exists(Path.Combine(staging, dir)))
                throw new DataRootMigrationException($"旧工作区副本校验失败：缺少目录 {dir}");
        }
        foreach (var file in plan.Files)
        {
            var destination = Path.Combine(staging, file.Relative);
            if (!File.Exists(destination))
                throw new DataRootMigrationException($"旧工作区副本校验失败：缺少文件 {file.Relative}");
            var actual = new FileInfo(destination).Length;
            if (actual != file.Size)
                throw new DataRootMigrationException(
                    $"旧工作区副本校验失败：{file.Relative} 大小不一致（期望 {file.Size}，实际 {actual}）");
        }
    }

    private static async Task CopyFileAsync(string sourcePath, string destinationPath,
        Action<int> onBytes, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        await using (var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                         128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        await using (var destination = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write,
                         FileShare.None, 128 * 1024, FileOptions.Asynchronous))
        {
            var buffer = new byte[128 * 1024];
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
                if (read <= 0)
                    break;
                await destination.WriteAsync(buffer.AsMemory(0, read), ct);
                onBytes(read);
            }
            await destination.FlushAsync(ct);
        }

        try
        {
            File.SetLastWriteTimeUtc(destinationPath, File.GetLastWriteTimeUtc(sourcePath));
        }
        catch
        {
            // 保留时间戳失败不影响迁移
        }
    }

    private static void Rollback(List<string> createdTargets, string configPath, byte[]? originalConfig)
    {
        foreach (var target in createdTargets.AsEnumerable().Reverse())
        {
            try
            {
                if (Directory.Exists(target))
                    Directory.Delete(target, recursive: true);
            }
            catch
            {
                // 回滚失败时保留新建副本（源目录始终未删）
            }
        }
        if (originalConfig is not null)
        {
            try
            {
                var tmp = configPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllBytes(tmp, originalConfig);
                File.Move(tmp, configPath, overwrite: true);
            }
            catch
            {
                // 恢复旧配置失败时保留备份内容（源目录与旧值未删）
            }
        }
    }

    private static void CleanupStaleStaging(string parent, string targetName)
    {
        var prefix = targetName + ".litssh-migrating-";
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(parent))
            {
                var name = Path.GetFileName(dir);
                if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    TryDeleteDirectory(dir);
            }
        }
        catch
        {
            // 清理失败不影响后续新建
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // best effort
        }
    }

    private static LegacyWorkspaceUpgradeResult Fail(string message) =>
        new() { ErrorMessage = message };
}
