using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace LitSSHmcp.Core.Services.Storage;

/// <summary>
/// 数据目录迁移引擎（P0）：硬阻断运行中的 Web/MCP → 生成计划与冲突校验 → 复制到同卷 staging →
/// 校验文件数/字节 → 在 staging 内重写 config.json 与 agent.db 绝对路径 → 原子切换目录与锚点。
/// 旧目录始终保留；任一步失败/取消只清理本次 staging，锚点与旧目录不动。
/// </summary>
public sealed class DataRootMigrationService
{
    private sealed record PlannedFile(string SourcePath, string DestinationRelative, long Size,
        bool OnlineSqliteCopy = false);

    private sealed record MigrationPlan(
        string OldDir,
        string NewDir,
        List<PlannedFile> Files,
        List<string> Directories,
        PathPrefixMap Map,
        List<DataRootMigrationSource> AcceptedSources,
        ConfigOverrideAnalysis Overrides,
        long TotalBytes);

    public async Task<DataRootMigrationResult> RunPendingAsync(
        DataRootStore store,
        DataRootAnchor anchor,
        string oldDataDir,
        DataRootMigrationOptions? options = null,
        IProgress<DataRootMigrationProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(anchor);
        options ??= new DataRootMigrationOptions();

        var pending = anchor.Pending;
        if (pending is null)
            return Fail("没有待迁移的数据目录任务。");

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
                return new DataRootMigrationResult
                {
                    BlockedByProcesses = true,
                    BlockingProcesses = running,
                    ErrorMessage = BuildProcessBlockMessage(running)
                };
            }
        }

        string stagingPath = string.Empty;
        string? replacedBackupPath = null;
        var targetMovedToBackup = false;
        var movedToTarget = false;
        var success = false;
        try
        {
            var oldDir = Path.GetFullPath(oldDataDir);
            var newDir = Path.GetFullPath(pending.Target);
            ValidateBasicPaths(oldDir, newDir);

            var mode = pending.Mode;
            var targetHasContent = Directory.Exists(newDir) && HasAnyEntry(newDir);
            if (File.Exists(newDir))
                throw new DataRootMigrationException($"迁移目标路径是文件而不是目录：{newDir}");
            if (targetHasContent && mode == DataRootMigrationMode.Copy)
                throw new DataRootMigrationException(
                    $"迁移目标目录已存在且非空：{newDir}。请在存储维护中选择“覆盖迁移”或“仅切换指针”，或清空/更换目标目录。");
            if (mode == DataRootMigrationMode.Relink)
            {
                if (!Directory.Exists(newDir) || !targetHasContent)
                    throw new DataRootMigrationException(
                        $"仅切换指针模式要求目标目录已存在且包含 config.json（目标为空或不存在）：{newDir}");
                var probeConfig = Path.Combine(newDir, "config.json");
                if (!File.Exists(probeConfig))
                    throw new DataRootMigrationException(
                        $"仅切换指针模式要求目标目录包含 config.json（未找到：{probeConfig}）。请先复制完整数据目录，或改用覆盖迁移。");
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

            await using (lockStream)
            {
                ct.ThrowIfCancellationRequested();
                if (mode == DataRootMigrationMode.Relink)
                {
                    var relinkId = string.IsNullOrWhiteSpace(pending.MigrationId)
                        ? DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]
                        : SanitizeSegment(pending.MigrationId);
                    var relinkResult = await RunRelinkAsync(store, anchor, pending, oldDir, newDir, relinkId, progress, ct);
                    if (relinkResult.Succeeded)
                        success = true;
                    return relinkResult;
                }

                if (!Directory.Exists(oldDir))
                    throw new DataRootMigrationException($"旧数据目录不存在：{oldDir}");

                progress?.Report(new DataRootMigrationProgress { Phase = "正在生成迁移计划…" });

                ConfigOverrideAnalysis overrides;
                try
                {
                    overrides = options.CollectLegacyOverrides
                        ? ConfigOverrideCollector.Analyze(
                            Path.Combine(oldDir, "config.json"), oldDir, newDir,
                            options.LegacyWorkspaceDir, options.AppBase)
                        : new ConfigOverrideAnalysis();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new DataRootMigrationException("分析旧配置覆盖路径失败：" + ex.Message, ex);
                }

                var plan = BuildPlan(oldDir, newDir, options.ExtraSources, overrides);
                CheckFreeSpace(plan, options);

                var parent = Path.GetDirectoryName(newDir)
                             ?? throw new DataRootMigrationException($"无法确定迁移目标父目录：{newDir}");
                Directory.CreateDirectory(parent);
                CleanupStaleStaging(parent, Path.GetFileName(newDir));

                var id = string.IsNullOrWhiteSpace(pending.MigrationId)
                    ? DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]
                    : SanitizeSegment(pending.MigrationId);
                stagingPath = Path.Combine(parent, Path.GetFileName(newDir) + ".litssh-migrating-" + id);
                if (Directory.Exists(stagingPath))
                    TryDeleteDirectory(stagingPath);
                Directory.CreateDirectory(stagingPath);

                long copiedBytes = 0;
                var filesCopied = 0;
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
                        TotalBytes = plan.TotalBytes,
                        FilesCopied = filesCopied,
                        TotalFiles = plan.Files.Count
                    });
                });

                report("正在复制旧数据…", true);
                foreach (var dir in plan.Directories)
                    Directory.CreateDirectory(Path.Combine(stagingPath, dir));

                foreach (var file in plan.Files)
                {
                    ct.ThrowIfCancellationRequested();
                    var destination = Path.Combine(stagingPath, file.DestinationRelative);
                    var currentFile = file.SourcePath;
                    if (file.OnlineSqliteCopy)
                    {
                        // SQLite 库在线备份复制（含 WAL 已提交页），输出自洽单文件，不复制 -wal/-shm。
                        await Task.Run(() => CopySqliteOnline(file.SourcePath, destination), ct);
                        copiedBytes += new FileInfo(destination).Length;
                    }
                    else
                    {
                        await CopyFileAsync(file.SourcePath, destination, bytes =>
                        {
                            copiedBytes += bytes;
                            report("正在复制旧数据… " + currentFile, false);
                        }, ct);
                    }
                    filesCopied++;
                    report("正在复制旧数据…", true);
                }

                report("正在校验迁移副本…", true);
                VerifyPlan(plan, stagingPath);
                ct.ThrowIfCancellationRequested();

                report("正在重写配置与数据库路径…", true);
                var configFields = ConfigPathRewriter.RewriteConfigFile(
                    Path.Combine(stagingPath, "config.json"), plan.Map);
                var clearedFields = ConfigPathRewriter.ClearOverrideFields(
                    Path.Combine(stagingPath, "config.json"));
                var sessionRows = await ConfigPathRewriter.RewriteAgentDbAsync(
                    Path.Combine(stagingPath, "agent.db"), plan.Map, ct);

                var retainedDirs = BuildRetainedDirs(oldDir, plan.AcceptedSources);
                var record = new DataRootMigrationRecord
                {
                    Id = string.IsNullOrWhiteSpace(pending.MigrationId) ? id : pending.MigrationId,
                    Mode = mode,
                    OldDataDir = oldDir,
                    NewDataDir = newDir,
                    CompletedAt = DateTimeOffset.Now.ToString("O"),
                    RetainedDirs = retainedDirs,
                    Rewrite = new DataRootRewriteSummary
                    {
                        ConfigFields = configFields.ToArray(),
                        ClearedOverrideFields = clearedFields.Keys.ToArray(),
                        SessionWorkspaceRows = sessionRows,
                        FilesCopied = plan.Files.Count,
                        BytesCopied = plan.TotalBytes
                    },
                    Overrides = plan.Overrides.Normalizations.Select(n => new DataRootOverrideRecord
                    {
                        Field = n.Field,
                        OldValue = n.OldValue,
                        ResolvedSource = n.ResolvedSource,
                        TargetRelativePath = n.TargetRelativePath,
                        Adopted = n.Adopted
                    }).ToList()
                };

                report("正在切换数据目录…", true);
                if (Directory.Exists(newDir))
                {
                    if (HasAnyEntry(newDir))
                    {
                        if (mode != DataRootMigrationMode.Overwrite)
                            throw new DataRootMigrationException(
                                $"迁移目标目录已存在且非空：{newDir}。请在存储维护中选择“覆盖迁移”或“仅切换指针”。");
                        replacedBackupPath = BuildUniqueBackupPath(newDir + ".litssh-replaced-" + id);
                        Directory.Move(newDir, replacedBackupPath);
                        targetMovedToBackup = true;
                        DataRootLog.Log($"覆盖迁移：目标原有内容已移至备份目录 {replacedBackupPath}");
                    }
                    else
                    {
                        Directory.Delete(newDir, recursive: false);
                    }
                }
                Directory.Move(stagingPath, newDir);
                movedToTarget = true;
                record.ReplacedTargetBackupDir = replacedBackupPath;

                var updated = new DataRootAnchor
                {
                    Version = DataRootStore.AnchorVersion,
                    DataDir = newDir,
                    Raw = pending.Raw,
                    AppBase = pending.AppBase,
                    Pending = null,
                    Migrations = (anchor.Migrations ?? new List<DataRootMigrationRecord>()).ToList(),
                    CleanedDirs = (anchor.CleanedDirs ?? new List<string>()).ToList(),
                    LegacyUpgradeDeferred = anchor.LegacyUpgradeDeferred
                };
                updated.Migrations.Add(record);
                try
                {
                    store.Save(updated);
                }
                catch (Exception ex)
                {
                    throw new DataRootMigrationException($"写入数据目录锚点失败，迁移未生效：{ex.Message}", ex);
                }

                success = true;
                progress?.Report(new DataRootMigrationProgress
                {
                    Phase = "迁移完成",
                    BytesCopied = copiedBytes,
                    TotalBytes = plan.TotalBytes,
                    FilesCopied = filesCopied,
                    TotalFiles = plan.Files.Count
                });
                return new DataRootMigrationResult { Succeeded = true, Record = record };
            }
        }
        catch (OperationCanceledException)
        {
            return new DataRootMigrationResult { Cancelled = true, ErrorMessage = "已取消数据目录迁移，旧数据目录未改动。" };
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
        finally
        {
            var targetFull = TryFullPath(anchor.Pending?.Target);
            if (!success && movedToTarget)
            {
                try
                {
                    if (Directory.Exists(stagingPath))
                        TryDeleteDirectory(stagingPath);
                    if (targetFull is not null)
                        Directory.Move(targetFull, stagingPath);
                }
                catch
                {
                    try
                    {
                        if (targetFull is not null && Directory.Exists(targetFull))
                            TryDeleteDirectory(targetFull);
                    }
                    catch
                    {
                        // 回滚清理失败不影响旧目录与锚点（仍旧有效）
                    }
                }
            }

            if (!success && !string.IsNullOrEmpty(stagingPath) && Directory.Exists(stagingPath))
                TryDeleteDirectory(stagingPath);

            // 覆盖迁移回滚：目标目录被移走备份且本次未生效时，原样移回。
            if (!success && targetMovedToBackup && !string.IsNullOrEmpty(replacedBackupPath) &&
                Directory.Exists(replacedBackupPath) && targetFull is not null && !Directory.Exists(targetFull))
            {
                try
                {
                    Directory.Move(replacedBackupPath, targetFull);
                }
                catch
                {
                    // 备份目录保留在原处，用户可手动恢复/清理
                }
            }
        }
    }

    private static string? TryFullPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        try
        {
            return Path.GetFullPath(value.Trim());
        }
        catch
        {
            return null;
        }
    }

    private static bool HasAnyEntry(string directory)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(directory).Any();
        }
        catch (Exception ex)
        {
            throw new DataRootMigrationException($"无法检查目标目录：{directory}（{ex.Message}）", ex);
        }
    }

    private static string BuildUniqueBackupPath(string basePath)
    {
        if (!Directory.Exists(basePath) && !File.Exists(basePath))
            return basePath;
        for (var i = 1; i < 1000; i++)
        {
            var candidate = basePath + "-" + i;
            if (!Directory.Exists(candidate) && !File.Exists(candidate))
                return candidate;
        }
        return basePath + "-" + Guid.NewGuid().ToString("N")[..8];
    }

    /// <summary>
    /// 仅切换指针（Relink）模式：不复制旧数据、不移动目标目录文件；只归一化目标目录 config.json 的覆盖字段并
    /// 重写目标目录 agent.db 的会话工作区路径，然后切换锚点。重写/写锚点失败或取消时恢复目标文件原样。
    /// </summary>
    private static async Task<DataRootMigrationResult> RunRelinkAsync(
        DataRootStore store,
        DataRootAnchor anchor,
        PendingDataRootMigration pending,
        string oldDir,
        string newDir,
        string migrationId,
        IProgress<DataRootMigrationProgress>? progress,
        CancellationToken ct)
    {
        progress?.Report(new DataRootMigrationProgress { Phase = "正在校验目标数据目录…" });
        var configPath = Path.Combine(newDir, "config.json");
        if (!File.Exists(configPath))
            throw new DataRootMigrationException(
                $"仅切换指针模式要求目标目录包含 config.json（未找到：{configPath}）。请先复制完整数据目录，或改用覆盖迁移。");

        var dbPath = Path.Combine(newDir, "agent.db");
        byte[]? configBytes = null;
        byte[]? dbBytes = null;
        var sidecarSuffixes = new[] { "-wal", "-shm", "-journal" };
        Dictionary<string, byte[]>? sidecars = null;
        try
        {
            configBytes = await File.ReadAllBytesAsync(configPath, ct);
            if (File.Exists(dbPath))
            {
                dbBytes = await File.ReadAllBytesAsync(dbPath, ct);
                sidecars = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
                foreach (var suffix in sidecarSuffixes)
                {
                    var side = dbPath + suffix;
                    if (File.Exists(side))
                        sidecars[side] = await File.ReadAllBytesAsync(side, ct);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new DataRootMigrationException($"无法读取目标数据目录文件（可能被占用或不可读）：{ex.Message}", ex);
        }

        DataRootMigrationRecord record;
        try
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new DataRootMigrationProgress { Phase = "正在重写目标配置与数据库路径…" });
            var configResult = ConfigPathRewriter.NormalizeConfigForRelink(configPath, oldDir, newDir);
            var sessionRows = await ConfigPathRewriter.RewriteAgentDbForRelinkAsync(dbPath, oldDir, newDir, ct);
            ct.ThrowIfCancellationRequested();

            record = new DataRootMigrationRecord
            {
                Id = migrationId,
                Mode = DataRootMigrationMode.Relink,
                OldDataDir = oldDir,
                NewDataDir = newDir,
                CompletedAt = DateTimeOffset.Now.ToString("O"),
                RetainedDirs = new[] { oldDir },
                Rewrite = new DataRootRewriteSummary
                {
                    ConfigFields = configResult.RewrittenFields.ToArray(),
                    ClearedOverrideFields = configResult.ClearedFields.Keys.ToArray(),
                    SessionWorkspaceRows = sessionRows,
                    FilesCopied = 0,
                    BytesCopied = 0
                },
                Overrides = configResult.ClearedFields.Select(pair => new DataRootOverrideRecord
                {
                    Field = pair.Key,
                    OldValue = pair.Value,
                    TargetRelativePath = DefaultRelativeTarget(pair.Key),
                    Adopted = false
                }).ToList()
            };

            progress?.Report(new DataRootMigrationProgress { Phase = "正在切换数据目录…" });
            var updated = new DataRootAnchor
            {
                Version = DataRootStore.AnchorVersion,
                DataDir = newDir,
                Raw = pending.Raw,
                AppBase = pending.AppBase,
                Pending = null,
                Migrations = (anchor.Migrations ?? new List<DataRootMigrationRecord>()).ToList(),
                CleanedDirs = (anchor.CleanedDirs ?? new List<string>()).ToList(),
                LegacyUpgradeDeferred = anchor.LegacyUpgradeDeferred
            };
            updated.Migrations.Add(record);
            store.Save(updated);
        }
        catch (OperationCanceledException)
        {
            await TryRestoreRelinkFilesAsync(configPath, configBytes, dbPath, dbBytes, sidecars, sidecarSuffixes);
            throw;
        }
        catch (DataRootMigrationException)
        {
            await TryRestoreRelinkFilesAsync(configPath, configBytes, dbPath, dbBytes, sidecars, sidecarSuffixes);
            throw;
        }
        catch (Exception ex)
        {
            await TryRestoreRelinkFilesAsync(configPath, configBytes, dbPath, dbBytes, sidecars, sidecarSuffixes);
            throw new DataRootMigrationException($"仅切换数据目录失败：{ex.Message}", ex);
        }

        progress?.Report(new DataRootMigrationProgress { Phase = "切换完成" });
        return new DataRootMigrationResult { Succeeded = true, Record = record };
    }

    private static string DefaultRelativeTarget(string field) => field switch
    {
        "agent.skillsDir" => "skills",
        "agent.workspaceDir" => "workspace",
        "agent.spillDir" => "spills",
        "agent.workLog.dir" => Path.Combine("workspace", "worklogs"),
        "web.jobsRoot" => "jobs",
        _ => string.Empty
    };

    private static async Task TryRestoreRelinkFilesAsync(string configPath, byte[]? configBytes,
        string dbPath, byte[]? dbBytes, Dictionary<string, byte[]>? sidecars, string[] sidecarSuffixes)
    {
        try
        {
            if (configBytes is not null)
                await File.WriteAllBytesAsync(configPath, configBytes);
        }
        catch
        {
            // best effort
        }

        try
        {
            if (dbBytes is not null)
                await File.WriteAllBytesAsync(dbPath, dbBytes);
        }
        catch
        {
            // best effort
        }

        if (dbBytes is null)
            return;
        foreach (var suffix in sidecarSuffixes)
        {
            var side = dbPath + suffix;
            try
            {
                if (sidecars is not null && sidecars.TryGetValue(side, out var bytes))
                    await File.WriteAllBytesAsync(side, bytes);
                else if (File.Exists(side))
                    File.Delete(side);
            }
            catch
            {
                // best effort
            }
        }
    }

    private static void ValidateBasicPaths(string oldDir, string newDir)
    {
        if (DataRootPathPolicy.PathEquals(oldDir, newDir))
            throw new DataRootMigrationException("新数据目录不能与旧数据目录相同。");
        if (DataRootPathPolicy.IsSameOrUnder(newDir, oldDir))
            throw new DataRootMigrationException("新数据目录不能位于旧数据目录内。");
        if (DataRootPathPolicy.IsSameOrUnder(oldDir, newDir))
            throw new DataRootMigrationException("新数据目录不能是旧数据目录的父目录。");
    }

    private static MigrationPlan BuildPlan(string oldDir, string newDir,
        IReadOnlyList<DataRootMigrationSource>? extraSources,
        ConfigOverrideAnalysis overrides)
    {
        var files = new List<PlannedFile>();
        var directories = new List<string>();
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mappings = new List<(string OldPrefix, string NewPrefix)> { (oldDir, newDir) };
        mappings.AddRange(overrides.Mappings);
        var acceptedSources = new List<DataRootMigrationSource>();
        var excludedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rel in overrides.ExcludedOldDataSubtrees)
        {
            var normalized = NormalizeRelativeTarget(rel);
            if (normalized is not null)
                excludedDirs.Add(normalized);
        }

        WalkDirectory(oldDir, string.Empty, string.Empty, skipInternalTopLevel: true,
            files, directories, destinations, excludedDirs);

        var sourcesToAdopt = new List<DataRootMigrationSource>();
        if (extraSources is not null)
            sourcesToAdopt.AddRange(extraSources);
        foreach (var item in overrides.AdoptSources)
            sourcesToAdopt.Add(new DataRootMigrationSource(item.SourcePath, item.TargetRelativePath));

        var targetToSource = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var extra in sourcesToAdopt)
        {
            var relative = NormalizeRelativeTarget(extra.TargetRelativePath);
            if (relative is null)
                throw new DataRootMigrationException($"收编源目标路径无效：{extra.TargetRelativePath}");

            string sourceFull;
            try
            {
                var trimmedSource = extra.SourcePath?.Trim() ?? string.Empty;
                if (trimmedSource.Length == 0 || !Path.IsPathFullyQualified(trimmedSource))
                    throw new DataRootMigrationException($"收编源路径不是绝对路径：{extra.SourcePath}");
                sourceFull = Path.GetFullPath(trimmedSource);
            }
            catch (DataRootMigrationException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new DataRootMigrationException($"收编源路径无效：{extra.SourcePath}（{ex.Message}）", ex);
            }

            if (targetToSource.TryGetValue(relative, out var previousSource))
            {
                if (DataRootPathPolicy.PathEquals(previousSource, sourceFull))
                    continue; // 同一源重复传入只复制一次
                throw new DataRootMigrationException(
                    $"收编源目标冲突：多个源映射到同一目标 {relative}（{previousSource} 与 {sourceFull}）");
            }

            if (!Directory.Exists(sourceFull))
                continue; // 规则 2：源不存在视为无数据，不报错

            List<string> topEntries;
            try
            {
                topEntries = Directory.EnumerateFileSystemEntries(sourceFull).Take(1).ToList();
            }
            catch (Exception ex)
            {
                throw new DataRootMigrationException($"收编源不可读：{sourceFull}（{ex.Message}）", ex);
            }
            if (topEntries.Count == 0)
                continue;

            var existingAtTarget = Path.Combine(oldDir, relative);
            if (File.Exists(existingAtTarget))
                throw new DataRootMigrationException($"收编源目标冲突（已有同名文件）：{existingAtTarget}");
            if (Directory.Exists(existingAtTarget))
            {
                try
                {
                    if (Directory.EnumerateFileSystemEntries(existingAtTarget).Any())
                        throw new DataRootMigrationException($"收编源目标冲突：目录已存在且非空：{existingAtTarget}");
                }
                catch (DataRootMigrationException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    throw new DataRootMigrationException($"无法检查收编目标冲突：{existingAtTarget}（{ex.Message}）", ex);
                }
            }

            targetToSource[relative] = sourceFull;
            WalkDirectory(sourceFull, string.Empty, relative, skipInternalTopLevel: false,
                files, directories, destinations, null);
            acceptedSources.Add(new DataRootMigrationSource(sourceFull, relative));
            mappings.Add((sourceFull, Path.Combine(newDir, relative)));
        }

        files = ApplySqlitePlan(files);
        ValidateNestedAdoptTargets(newDir, acceptedSources);

        return new MigrationPlan(
            oldDir,
            newDir,
            files,
            directories,
            PathPrefixMap.Create(mappings),
            acceptedSources,
            overrides,
            files.Sum(file => file.Size));
    }

    /// <summary>嵌套收编目标（如 workspace 与 workspace\worklogs）在父源中存在同名子路径时阻断，避免静默合并。</summary>
    private static void ValidateNestedAdoptTargets(string newDir, List<DataRootMigrationSource> accepted)
    {
        for (var i = 0; i < accepted.Count; i++)
        {
            for (var j = 0; j < accepted.Count; j++)
            {
                if (i == j)
                    continue;
                var parentTarget = NormalizeRelativeTarget(accepted[i].TargetRelativePath);
                var childTarget = NormalizeRelativeTarget(accepted[j].TargetRelativePath);
                if (parentTarget is null || childTarget is null)
                    continue;
                if (string.Equals(parentTarget, childTarget, StringComparison.OrdinalIgnoreCase))
                    continue;

                string parentFull;
                string childFull;
                try
                {
                    parentFull = Path.GetFullPath(Path.Combine(newDir, parentTarget));
                    childFull = Path.GetFullPath(Path.Combine(newDir, childTarget));
                }
                catch
                {
                    continue;
                }
                if (!DataRootPathPolicy.IsSameOrUnder(childFull, parentFull))
                    continue;

                var sub = Path.GetRelativePath(parentFull, childFull);
                if (string.IsNullOrWhiteSpace(sub) || sub.StartsWith("..", StringComparison.Ordinal))
                    continue;
                var probe = Path.Combine(accepted[i].SourcePath, sub);
                if (File.Exists(probe) || Directory.Exists(probe))
                {
                    throw new DataRootMigrationException(
                        $"收编源目标冲突：源 {accepted[i].SourcePath} 中存在 {sub}，与另一收编目标 {childTarget} 重叠，请先合并或移除其中一个源目录。");
                }
            }
        }
    }

    private static void WalkDirectory(
        string currentFullDir,
        string currentRelative,
        string destinationPrefix,
        bool skipInternalTopLevel,
        List<PlannedFile> files,
        List<string> directories,
        HashSet<string> destinations,
        HashSet<string>? excludedDirs)
    {
        List<string> dirEntries;
        List<string> fileEntries;
        try
        {
            dirEntries = Directory.EnumerateDirectories(currentFullDir).ToList();
            fileEntries = Directory.EnumerateFiles(currentFullDir).ToList();
        }
        catch (Exception ex)
        {
            throw new DataRootMigrationException($"无法读取源目录：{currentFullDir}（{ex.Message}）", ex);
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
                throw new DataRootMigrationException($"无法读取目录属性：{dir}（{ex.Message}）", ex);
            }
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                continue;

            var name = Path.GetFileName(dir);
            if (string.IsNullOrEmpty(currentRelative) && skipInternalTopLevel &&
                DataRootStore.IsInternalAnchorFileName(name))
                continue;

            var childRelative = string.IsNullOrEmpty(currentRelative) ? name : Path.Combine(currentRelative, name);
            if (excludedDirs is not null && excludedDirs.Contains(childRelative))
                continue; // 源已作为收编目标单独复制到新默认位置，避免重复复制/目标冲突

            var destinationDir = string.IsNullOrEmpty(destinationPrefix)
                ? childRelative
                : Path.Combine(destinationPrefix, childRelative);
            directories.Add(destinationDir);
            WalkDirectory(dir, childRelative, destinationPrefix, skipInternalTopLevel,
                files, directories, destinations, excludedDirs);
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
                throw new DataRootMigrationException($"无法读取文件属性：{file}（{ex.Message}）", ex);
            }

            var name = Path.GetFileName(file);
            if (string.IsNullOrEmpty(currentRelative) && skipInternalTopLevel &&
                DataRootStore.IsInternalAnchorFileName(name))
                continue;

            var childRelative = string.IsNullOrEmpty(currentRelative) ? name : Path.Combine(currentRelative, name);
            var destinationRelative = string.IsNullOrEmpty(destinationPrefix)
                ? childRelative
                : Path.Combine(destinationPrefix, childRelative);
            if (!destinations.Add(destinationRelative))
                throw new DataRootMigrationException($"迁移目标路径冲突（多个源映射到同一位置）：{destinationRelative}");

            files.Add(new PlannedFile(file, destinationRelative, size));
        }
    }

    private static string? NormalizeRelativeTarget(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var trimmed = value.Trim();
        if (Path.IsPathRooted(trimmed))
            return null;
        var parts = trimmed.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(part => part is "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            return null;
        return Path.Combine(parts);
    }

    private static void CheckFreeSpace(MigrationPlan plan, DataRootMigrationOptions options)
    {
        if (options.SkipFreeSpaceCheck || plan.TotalBytes <= 0)
            return;
        try
        {
            var root = Path.GetPathRoot(plan.NewDir);
            if (string.IsNullOrEmpty(root))
                return;
            var drive = new DriveInfo(root);
            if (!drive.IsReady)
                return;
            var required = (long)Math.Ceiling(plan.TotalBytes * 1.1d);
            if (drive.AvailableFreeSpace < required)
                throw new DataRootMigrationException(
                    $"目标磁盘可用空间不足：需要约 {DataRootPathPolicy.FormatBytes(required)}（源 {DataRootPathPolicy.FormatBytes(plan.TotalBytes)} × 1.1），" +
                    $"当前可用 {DataRootPathPolicy.FormatBytes(drive.AvailableFreeSpace)}。");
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

    private static void VerifyPlan(MigrationPlan plan, string stagingPath)
    {
        foreach (var file in plan.Files)
        {
            var destination = Path.Combine(stagingPath, file.DestinationRelative);
            if (!File.Exists(destination))
                throw new DataRootMigrationException($"迁移副本校验失败：缺少文件 {file.DestinationRelative}");
            if (file.OnlineSqliteCopy)
            {
                // 在线备份产出的自洽快照大小可能与源库文件（含未 checkpoint 的 WAL）不同，校验非空且是有效 SQLite 文件。
                if (new FileInfo(destination).Length == 0 || !IsSqliteDatabaseFile(destination))
                    throw new DataRootMigrationException($"迁移副本校验失败：SQLite 快照无效 {file.DestinationRelative}");
                continue;
            }
            var actual = new FileInfo(destination).Length;
            if (actual != file.Size)
                throw new DataRootMigrationException(
                    $"迁移副本校验失败：{file.DestinationRelative} 大小不一致（期望 {file.Size}，实际 {actual}）");
        }
    }

    /// <summary>
    /// SQLite 库（*.db 且带 SQLite 文件头）改走在线 BackupDatabase 复制，得到包含 WAL 已提交页的自洽单文件快照；
    /// 同时从迁移计划剔除这些库对应的 -wal/-shm/-journal（旧的伴生日志复制过去会被重放到新库上，
    /// 造成页混合、数据库损坏或审计哈希链校验失败）。
    /// </summary>
    private static List<PlannedFile> ApplySqlitePlan(List<PlannedFile> files)
    {
        var sqliteDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            if (IsSqliteDatabaseFile(file.SourcePath))
                sqliteDestinations.Add(file.DestinationRelative);
        }

        if (sqliteDestinations.Count == 0)
            return files;

        var planned = new List<PlannedFile>(files.Count);
        foreach (var file in files)
        {
            if (sqliteDestinations.Contains(file.DestinationRelative))
            {
                planned.Add(file with { OnlineSqliteCopy = true });
                continue;
            }
            var baseRelative = StripSqliteTransientSuffix(file.DestinationRelative);
            if (baseRelative is not null && sqliteDestinations.Contains(baseRelative))
                continue;
            planned.Add(file);
        }
        return planned;
    }

    private static bool IsSqliteDatabaseFile(string path)
    {
        if (!path.EndsWith(".db", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> header = stackalloc byte[16];
            return stream.Read(header) == 16 && header.SequenceEqual("SQLite format 3\0"u8);
        }
        catch
        {
            return false;
        }
    }

    private static string? StripSqliteTransientSuffix(string relative)
    {
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
        {
            if (relative.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return relative[..^suffix.Length];
        }
        return null;
    }

    /// <summary>用 SQLite 在线备份 API 复制库（含 WAL 中已提交但未 checkpoint 的页），迁移后无需携带 WAL/SHM 文件。</summary>
    private static void CopySqliteOnline(string sourcePath, string destinationPath)
    {
        if (string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(destinationPath), StringComparison.OrdinalIgnoreCase))
            return;
        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        if (File.Exists(destinationPath))
            File.Delete(destinationPath);

        using var source = new SqliteConnection($"Data Source={sourcePath};Pooling=False;Default Timeout=10");
        using var target = new SqliteConnection($"Data Source={destinationPath};Pooling=False");
        source.Open();
        target.Open();
        source.BackupDatabase(target);
        target.Close();
    }

    private static string[] BuildRetainedDirs(string oldDir, List<DataRootMigrationSource> acceptedSources)
    {
        var list = new List<string> { oldDir };
        foreach (var source in acceptedSources)
        {
            if (list.Any(existing => DataRootPathPolicy.PathEquals(existing, source.SourcePath)))
                continue;
            if (DataRootPathPolicy.IsSameOrUnder(source.SourcePath, oldDir) ||
                DataRootPathPolicy.IsSameOrUnder(oldDir, source.SourcePath))
                continue;
            list.Add(source.SourcePath);
        }
        return list.ToArray();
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
            // 残留 staging 清理失败不影响后续新建
        }
    }

    private static string SanitizeSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Trim().Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
        var result = new string(chars);
        return result.Length == 0 ? "migration" : result;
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

    public static string BuildProcessBlockMessage(IReadOnlyList<DataRootProcessInfo> processes)
    {
        var list = string.Join("、", processes.Select(p => p.Display));
        return $"检测到正在运行的进程：{list}。数据目录迁移会复制旧数据并切换指针，" +
               "为避免运行中的进程继续写旧目录造成数据分叉，请先关闭这些进程（包括外部 MCP 客户端拉起的 LitSSHmcp.McpServer、CLI 命令行与其它 App 实例）后重试。";
    }

    private static DataRootMigrationResult Fail(string message) =>
        new() { ErrorMessage = message };
}
