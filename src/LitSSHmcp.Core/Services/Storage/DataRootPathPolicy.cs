namespace LitSSHmcp.Core.Services.Storage;

/// <summary>设置页保存“待迁移数据目录”前的校验结果（硬错误阻断保存，警告需二次确认）。</summary>
public sealed record DataRootTargetValidation
{
    public string RawInput { get; init; } = string.Empty;
    public string ResolvedTarget { get; init; } = string.Empty;
    public bool IsRelative { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
    public long SourceBytes { get; init; }
    public long RequiredFreeBytes { get; init; }

    /// <summary>目标目录已存在且非空（<c>allowNonEmptyTarget=false</c> 时记录为错误；true 时由调用方选择覆盖/仅切换指针）。</summary>
    public bool TargetHasExistingContent { get; init; }

    /// <summary>非空目标目录中存在 config.json（“仅切换指针”模式可用）。</summary>
    public bool TargetHasConfigFile { get; init; }

    public bool IsValid => Errors.Count == 0;
}

/// <summary>数据目录目标校验：路径合法性、重叠/非空/可写/空间检查与风险警告（只读，不修改目标）。</summary>
public static class DataRootPathPolicy
{
    public static bool TryResolveInput(string? input, string appBase, out string resolved, out bool isRelative,
        out string? error)
    {
        resolved = string.Empty;
        isRelative = false;
        error = null;

        if (string.IsNullOrWhiteSpace(input))
        {
            error = "请输入新的数据目录路径。";
            return false;
        }

        if (!string.Equals(input, input.Trim(), StringComparison.Ordinal))
        {
            error = "路径首尾不能包含空格。";
            return false;
        }

        if (input.Contains('"') || input.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            error = "路径包含非法字符。";
            return false;
        }

        var rooted = Path.IsPathRooted(input);
        var fullyQualified = Path.IsPathFullyQualified(input);
        if (rooted && !fullyQualified)
        {
            error = "请使用完整绝对路径（如 D:\\LitSSH-Data）或相对程序目录的路径（如 data）。";
            return false;
        }

        try
        {
            if (fullyQualified)
            {
                resolved = Path.GetFullPath(input);
            }
            else
            {
                isRelative = true;
                var baseDir = string.IsNullOrWhiteSpace(appBase) ? AppContext.BaseDirectory : appBase;
                resolved = Path.GetFullPath(Path.Combine(baseDir, input));
            }
            return true;
        }
        catch (Exception ex)
        {
            error = $"路径无效：{ex.Message}";
            return false;
        }
    }

    public static DataRootTargetValidation Validate(string currentDataDir, string? targetInput, string appBase,
        IReadOnlyList<string>? backupTargetDirs = null, long? sourceBytesOverride = null,
        bool allowNonEmptyTarget = false)
    {
        var rawInput = targetInput ?? string.Empty;
        if (!TryResolveInput(rawInput, appBase, out var resolved, out var isRelative, out var inputError))
        {
            return new DataRootTargetValidation
            {
                RawInput = rawInput,
                Errors = new[] { inputError ?? "路径无效。" }
            };
        }

        var errors = new List<string>();
        var warnings = new List<string>();
        var currentFull = string.Empty;
        try
        {
            if (!string.IsNullOrWhiteSpace(currentDataDir))
                currentFull = Path.GetFullPath(currentDataDir);
        }
        catch
        {
            // 当前路径异常按不冲突处理，后续由解析器报告
        }

        if (isRelative)
            warnings.Add($"输入为相对路径：按程序目录 {appBase} 解析为 {resolved}；程序安装目录移动后需重新确认。");

        if (currentFull.Length > 0)
        {
            if (PathEquals(resolved, currentFull))
                errors.Add("新数据目录不能与当前数据目录相同。");
            else if (IsSameOrUnder(resolved, currentFull))
                errors.Add("新数据目录不能位于当前数据目录之内（会导致递归复制）。");
            else if (IsSameOrUnder(currentFull, resolved))
                errors.Add("新数据目录不能是当前数据目录的父目录。");

            if (!Directory.Exists(currentFull))
                errors.Add($"当前数据目录不存在：{currentFull}");
        }

        var targetHasExistingContent = false;
        var targetHasConfigFile = false;
        if (File.Exists(resolved))
        {
            errors.Add($"目标路径是文件而不是目录：{resolved}");
        }
        else if (Directory.Exists(resolved))
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(resolved).Any())
                {
                    targetHasExistingContent = true;
                    targetHasConfigFile = File.Exists(Path.Combine(resolved, "config.json"));
                    if (!allowNonEmptyTarget)
                        errors.Add($"目标目录已存在且非空：{resolved}。请选择空目录或不存在的新路径。");
                }
            }
            catch (Exception ex)
            {
                errors.Add($"无法检查目标目录：{resolved}（{ex.Message}）");
            }
        }

        var sourceBytes = sourceBytesOverride ?? ComputeDirectorySize(currentFull);
        var requiredFree = (long)Math.Ceiling(sourceBytes * 1.1d);
        CheckWritable(resolved, errors);
        CheckFreeSpace(resolved, sourceBytes, requiredFree, errors,
            downgradeFreeSpaceError: allowNonEmptyTarget && targetHasExistingContent, warnings);

        AddWarnings(resolved, appBase, backupTargetDirs, warnings);

        return new DataRootTargetValidation
        {
            RawInput = rawInput,
            ResolvedTarget = resolved,
            IsRelative = isRelative,
            Errors = errors,
            Warnings = warnings,
            SourceBytes = sourceBytes,
            RequiredFreeBytes = requiredFree,
            TargetHasExistingContent = targetHasExistingContent,
            TargetHasConfigFile = targetHasConfigFile
        };
    }

    private static void CheckWritable(string target, List<string> errors)
    {
        var probeDir = Directory.Exists(target) ? target : FindExistingAncestor(target);
        if (probeDir is null)
        {
            errors.Add($"无法找到目标路径的可写父目录：{target}");
            return;
        }

        var probe = Path.Combine(probeDir, ".litssh-write-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (File.Create(probe))
            {
            }
            File.Delete(probe);
        }
        catch (Exception ex)
        {
            errors.Add($"目标位置不可写：{probeDir}（{ex.Message}）");
        }
    }

    private static void CheckFreeSpace(string target, long sourceBytes, long requiredFree, List<string> errors,
        bool downgradeFreeSpaceError = false, List<string>? warnings = null)
    {
        try
        {
            var root = Path.GetPathRoot(target);
            if (string.IsNullOrEmpty(root))
                return;
            var drive = new DriveInfo(root);
            if (!drive.IsReady)
            {
                errors.Add($"目标磁盘未就绪：{root}");
                return;
            }
            if (sourceBytes > 0 && drive.AvailableFreeSpace < requiredFree)
            {
                var message =
                    $"目标磁盘可用空间不足：需要约 {FormatBytes(requiredFree)}（源目录 {FormatBytes(sourceBytes)} × 1.1），" +
                    $"当前可用 {FormatBytes(drive.AvailableFreeSpace)}。";
                if (downgradeFreeSpaceError && warnings is not null)
                    warnings.Add(message + "若目标目录已有完整数据副本，可选“仅切换指针”（不需要额外复制空间）；“覆盖迁移”仍需要上述空间。");
                else
                    errors.Add(message);
            }
        }
        catch
        {
            // 无法获取磁盘信息不阻断（例如部分网络盘/挂载点）
        }
    }

    private static void AddWarnings(string target, string appBase, IReadOnlyList<string>? backupTargetDirs,
        List<string> warnings)
    {
        try
        {
            var programDir = string.IsNullOrWhiteSpace(appBase) ? AppContext.BaseDirectory : appBase;
            if (!string.IsNullOrWhiteSpace(programDir) && IsSameOrUnder(target, programDir))
                warnings.Add($"数据目录位于程序安装目录内（{programDir}），升级/重装可能影响数据，建议使用独立数据盘或 %APPDATA%。");
        }
        catch
        {
            // ignore
        }

        if (target.StartsWith(@"\\", StringComparison.Ordinal))
            warnings.Add("目标为网络路径（UNC），性能与可用性依赖网络，且其他进程可能同时写入。");

        try
        {
            var root = Path.GetPathRoot(target);
            if (!string.IsNullOrEmpty(root) && PathEquals(target, root))
                warnings.Add("目标为磁盘根目录，建议选择独立子目录（如 D:\\LitSSH-Data）。");
            if (!string.IsNullOrEmpty(root))
            {
                var drive = new DriveInfo(root);
                if (drive.DriveType == DriveType.Removable)
                    warnings.Add("目标位于可移动磁盘，拔出/盘符变化会导致数据目录不可用。");
                else if (drive.DriveType == DriveType.Network)
                    warnings.Add("目标位于网络驱动器，离线时 LitSSH 无法读取数据。");
            }
        }
        catch
        {
            // ignore
        }

        foreach (var systemDir in SystemDirectories())
        {
            if (!string.IsNullOrWhiteSpace(systemDir) && IsSameOrUnder(target, systemDir))
            {
                warnings.Add($"目标位于系统目录内（{systemDir}），不建议在此存放业务数据。");
                break;
            }
        }

        if (backupTargetDirs is not null)
        {
            foreach (var backupDir in backupTargetDirs)
            {
                if (string.IsNullOrWhiteSpace(backupDir) || !Path.IsPathFullyQualified(backupDir))
                    continue;
                try
                {
                    var normalized = Path.GetFullPath(backupDir);
                    if (IsSameOrUnder(target, normalized))
                        warnings.Add($"新数据目录位于备份计划目标目录内：{normalized}；备份与迁移可能互相包含。");
                    else if (IsSameOrUnder(normalized, target))
                        warnings.Add($"备份计划目标目录位于新数据目录内：{normalized}；迁移会复制备份文件并可能导致空间暴涨/路径失效。");
                }
                catch
                {
                    // ignore invalid backup target
                }
            }
        }
    }

    private static IEnumerable<string> SystemDirectories()
    {
        yield return Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    }

    public static long ComputeDirectorySize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return 0;
        long total = 0;
        try
        {
            if (File.Exists(path))
                return new FileInfo(path).Length;
            if (!Directory.Exists(path))
                return 0;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = true
            };
            foreach (var file in Directory.EnumerateFiles(path, "*", options))
            {
                try { total += new FileInfo(file).Length; } catch { /* ignore */ }
            }
        }
        catch
        {
            // ignore
        }
        return total;
    }

    public static string? FindExistingAncestor(string path)
    {
        var dir = Path.GetFullPath(path);
        while (!string.IsNullOrEmpty(dir))
        {
            if (Directory.Exists(dir))
                return dir;
            var parent = Path.GetDirectoryName(dir);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase))
                return null;
            dir = parent;
        }
        return null;
    }

    public static bool PathEquals(string left, string right)
    {
        try
        {
            var a = Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var b = Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>child 是否等于 parent 或位于 parent 之内（按路径段边界）。</summary>
    public static bool IsSameOrUnder(string child, string parent)
    {
        try
        {
            var childFull = Path.GetFullPath(child)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var parentFull = Path.GetFullPath(parent)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(childFull, parentFull, StringComparison.OrdinalIgnoreCase))
                return true;
            return childFull.StartsWith(parentFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / (1024d * 1024 * 1024):0.##} GB",
        >= 1024L * 1024 => $"{bytes / (1024d * 1024):0.##} MB",
        >= 1024L => $"{bytes / 1024d:0.##} KB",
        _ => $"{bytes} B"
    };
}
