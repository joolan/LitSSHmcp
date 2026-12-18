using System.IO;
using LitSSHmcp.Agent;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Storage;

namespace LitSSHmcp.App.Services.Backup;

public enum BackupItemKind
{
    File,
    Directory,
    SqliteDatabase
}

public sealed class BackupItemDescriptor
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required BackupItemKind Kind { get; init; }
    public required Func<AppConfig, string, string> ResolvePath { get; init; }

    /// <summary>复制/统计该目录时排除的顶层子目录（如 workspace 根排除已有独立备份项 jobs/worklogs/ops-changes）。</summary>
    public string[] ExcludedSubdirectories { get; init; } = Array.Empty<string>();
}

public sealed class BackupItemInfo
{
    public required BackupItemDescriptor Descriptor { get; init; }
    public required string Path { get; init; }
    public required bool Exists { get; init; }
    public required long Size { get; init; }
    public string SizeText => BackupFormat.Size(Size);

    public string Id => Descriptor.Id;
    public string Name => Descriptor.Name;
    public string Description => Descriptor.Description;
}

public sealed class BackupItemOption
{
    public required BackupItemInfo Item { get; init; }
    public bool IsSelected { get; set; }
    public string Id => Item.Id;
    public string Name => Item.Name;
    public string SizeText => Item.SizeText;
    public string Description => Item.Description;
}

public static class BackupItemCatalog
{
    public static IReadOnlyList<BackupItemDescriptor> Descriptors { get; } = new[]
    {
        FileItem("config", "配置 config.json", "服务器、工具与安全配置", "config.json"),
        FileItem("proxy-config", "局域网代理 http-socks-proxy.json",
            "HTTP/SOCKS5 监听、账号与访问策略", "http-socks-proxy.json"),
        FileItem("dns-config", "轻量 DNS dns-server.json",
            "DNS 监听、上游、本地记录、缓存与黑白名单", "dns-server.json"),
        FileItem("file-server-config", "HTTP 文件服务器 file-server.json",
            "监听、根目录、权限、上传与 ZIP 策略", "file-server.json"),
        SqliteItem("agent-db", "AI 会话 / 记忆 agent.db", "会话、消息、记忆与队列", "agent.db"),
        SqliteItem("audit-db", "审计 audit.db", "命令审计与哈希链（含签名密钥 audit.db.key）", "audit.db"),
        SqliteItem("snapshot-db", "快照 snapshots.db", "服务器快照与历史", "snapshots.db"),
        FileItem("notifications-inbox", "通知中心 notifications.json", "通知收件箱、已读状态与消息类型", "notifications.json"),
        SqliteItem("notifications-outbox", "通知投递 notifications.db", "通知渠道投递队列、重试与历史", "notifications.db"),
        DirItem("skills", "技能 skills", "本机技能文件", "skills"),
        DirItem("logs", "日志 logs", "应用运行日志（可能含敏感信息，默认不选）", "logs"),
        DirItem("terminal-logs", "终端会话日志 terminal-logs", "交互式终端录像与文本日志（默认不选）", "terminal-logs"),
        DirItem("vaults", "加密文件柜", "加密文件柜目录", "vaults"),
        DirItem("password-vault", "密码保管箱", "密码保管箱目录", "password-vault"),
        DirItem("pet-assets", "桌面宠物素材", "自定义宠物素材包、动画与许可证文件", "pet-assets"),
        new BackupItemDescriptor
        {
            Id = "spills",
            Name = "大结果 spills",
            Description = "Agent 大结果文件",
            Kind = BackupItemKind.Directory,
            ResolvePath = (config, dataDir) =>
            {
                var dir = config.Agent?.SpillDir;
                return string.IsNullOrWhiteSpace(dir) ? Path.Combine(dataDir, "spills") : dir!;
            }
        },
        new BackupItemDescriptor
        {
            Id = "workspace",
            Name = "工作区 jobs",
            Description = "Agent 工作区会话目录",
            Kind = BackupItemKind.Directory,
            ResolvePath = (config, _) =>
                Path.Combine(WorkspaceTools.ResolveDir(config.Agent?.WorkspaceDir),
                    WorkspaceLayout.JobsDirName)
        },
        new BackupItemDescriptor
        {
            Id = "workspace-root",
            Name = "共享工作区根 workspace",
            Description = "共享工作区根（OPS_ASSETS.md、scripts/、shared/ 等；排除单独备份的 jobs/worklogs/ops-changes）",
            Kind = BackupItemKind.Directory,
            ResolvePath = (config, _) => WorkspaceTools.ResolveDir(config.Agent?.WorkspaceDir),
            ExcludedSubdirectories = new[]
            {
                WorkspaceLayout.JobsDirName,
                WorkLogStore.DirName,
                OpsChangeNoteStore.DirName
            }
        },
        new BackupItemDescriptor
        {
            Id = "worklogs",
            Name = "运维工作日志 worklogs",
            Description = "AI 助手与终端 AI 的变更流水（按天 Markdown，含命令、退出码与结果摘要）",
            Kind = BackupItemKind.Directory,
            ResolvePath = (config, _) => ResolveOpsDocDir(config, WorkLogStore.DirName)
        },
        new BackupItemDescriptor
        {
            Id = "ops-changes",
            Name = "变更说明 ops-changes",
            Description = "终端 AI 助手补充的决策理由、回滚方案与关联资产（按天 Markdown）",
            Kind = BackupItemKind.Directory,
            ResolvePath = (config, _) => ResolveOpsDocDir(config, OpsChangeNoteStore.DirName)
        }
    };

    /// <summary>
    /// 运维文档目录解析：与写入端保持一致。worklogs 允许 agent.workLog.dir 覆盖
    /// （绝对或相对工作区根），ops-changes 固定在共享工作区根下。
    /// </summary>
    internal static string ResolveOpsDocDir(AppConfig config, string defaultDirName)
    {
        var workspaceRoot = WorkspaceTools.ResolveDir(config.Agent?.WorkspaceDir);
        if (!string.Equals(defaultDirName, WorkLogStore.DirName, StringComparison.Ordinal))
            return Path.Combine(workspaceRoot, defaultDirName);

        var dir = config.Agent?.WorkLog?.Dir;
        if (string.IsNullOrWhiteSpace(dir))
            return Path.Combine(workspaceRoot, defaultDirName);
        return Path.IsPathRooted(dir!.Trim())
            ? Path.GetFullPath(dir.Trim())
            : Path.GetFullPath(Path.Combine(workspaceRoot, dir.Trim()));
    }

    public static IReadOnlyList<BackupItemInfo> Build(AppConfig config, string dataDir,
        IEnumerable<string>? ids = null)
    {
        var result = new List<BackupItemInfo>();
        var wanted = ids?.ToHashSet(StringComparer.Ordinal);
        foreach (var descriptor in Descriptors)
        {
            if (wanted is not null && !wanted.Contains(descriptor.Id))
                continue;
            string path;
            try { path = descriptor.ResolvePath(config, dataDir); }
            catch { path = string.Empty; }
            var exists = !string.IsNullOrWhiteSpace(path) &&
                         (File.Exists(path) || Directory.Exists(path));
            result.Add(new BackupItemInfo
            {
                Descriptor = descriptor,
                Path = path,
                Exists = exists,
                Size = exists ? Measure(path, descriptor.ExcludedSubdirectories) : 0
            });
        }
        return result;
    }

    public static long Measure(string path) => Measure(path, null);

    public static long Measure(string path, IReadOnlyList<string>? excludedSubdirectories)
    {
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
            var total = 0L;
            foreach (var file in Directory.EnumerateFiles(path, "*", options))
            {
                if (IsExcludedSubdirectory(path, file, excludedSubdirectories))
                    continue;
                try { total += new FileInfo(file).Length; } catch { /* ignore */ }
            }
            return total;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>文件是否位于排除的顶层子目录内（用于 workspace-root 不重复备份 jobs/worklogs/ops-changes）。</summary>
    public static bool IsExcludedSubdirectory(string rootPath, string filePath,
        IReadOnlyList<string>? excludedSubdirectories)
    {
        if (excludedSubdirectories is null || excludedSubdirectories.Count == 0)
            return false;
        string relative;
        try
        {
            relative = Path.GetRelativePath(rootPath, filePath);
        }
        catch
        {
            return false;
        }
        if (relative.StartsWith("..", StringComparison.Ordinal))
            return false;
        var separatorIndex = relative.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar });
        var first = separatorIndex < 0 ? relative : relative[..separatorIndex];
        foreach (var excluded in excludedSubdirectories)
        {
            if (string.Equals(excluded, first, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static BackupItemDescriptor FileItem(string id, string name, string description, string fileName) => new()
    {
        Id = id,
        Name = name,
        Description = description,
        Kind = BackupItemKind.File,
        ResolvePath = (_, dataDir) => Path.Combine(dataDir, fileName)
    };

    private static BackupItemDescriptor SqliteItem(string id, string name, string description, string fileName) => new()
    {
        Id = id,
        Name = name,
        Description = description,
        Kind = BackupItemKind.SqliteDatabase,
        ResolvePath = (_, dataDir) => Path.Combine(dataDir, fileName)
    };

    private static BackupItemDescriptor DirItem(string id, string name, string description, string directoryName) => new()
    {
        Id = id,
        Name = name,
        Description = description,
        Kind = BackupItemKind.Directory,
        ResolvePath = (_, dataDir) => Path.Combine(dataDir, directoryName)
    };
}

public static class BackupFormat
{
    public static string Size(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / (1024d * 1024 * 1024):0.##} GB",
        >= 1024L * 1024 => $"{bytes / (1024d * 1024):0.##} MB",
        >= 1024L => $"{bytes / 1024d:0.##} KB",
        _ => $"{bytes} B"
    };
}
