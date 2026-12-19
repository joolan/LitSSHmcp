namespace LitSSHmcp.Core.Services.Storage;

/// <summary>
/// 数据目录启动门卫（fail-closed）：锚点损坏、目录不可用或存在待完成迁移时给出可操作错误，
/// 各入口（App / MCP / Web / CLI / 无头任务）不得静默继续或自动创建空配置。
/// </summary>
public static class DataRootStartupGuard
{
    public static string BuildBlockingMessage(DataRootResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        return resolution.Status switch
        {
            DataRootStartupStatus.Ok => string.Empty,
            DataRootStartupStatus.PendingMigration =>
                $"检测到待完成的数据目录迁移（目标：{resolution.Pending?.Target}；锚点文件：{resolution.AnchorPath}）。" +
                "请先启动 LitSSHmcp 桌面端完成迁移；桌面端启动时会自动执行并重启。",
            _ =>
                $"数据目录不可用：{resolution.ErrorMessage}\n" +
                $"锚点文件：{resolution.AnchorPath}\n" +
                "请启动 LitSSHmcp 桌面端在 设置 → 存储维护 中修复数据目录（重试/恢复备份/使用默认目录），" +
                $"或设置环境变量 {DataRootResolver.EnvironmentVariable} 指向有效的数据目录。"
        };
    }

    public static void EnsureReady(DataRootResolution resolution)
    {
        var message = BuildBlockingMessage(resolution);
        if (resolution.Status != DataRootStartupStatus.Ok)
            throw new DataDirectoryException(message);
    }

    /// <summary>
    /// 无头模式（计划任务 --run-backup / --run-ai-task）遇到待迁移/错误时的处理：
    /// 待迁移跳过本轮（退出码 0，避免计划任务误报失败）；锚点错误返回 1；可用返回 null。
    /// </summary>
    public static int? TryGetHeadlessBlockExitCode(DataRootResolution resolution, string operation,
        out string logMessage)
    {
        if (resolution.Status == DataRootStartupStatus.Ok)
        {
            logMessage = string.Empty;
            return null;
        }
        logMessage = $"{operation} 跳过/失败：{BuildBlockingMessage(resolution)}";
        return resolution.Status == DataRootStartupStatus.PendingMigration ? 0 : 1;
    }

    public static void EnsureReady() => EnsureReady(ConfigPaths.Resolution);

    /// <summary>入口启动时使用：可用返回 true；否则给出阻断消息并返回 false。</summary>
    public static bool TryEnsureReady(out string message)
    {
        var resolution = ConfigPaths.Resolution;
        if (resolution.Status == DataRootStartupStatus.Ok)
        {
            message = string.Empty;
            return true;
        }

        message = BuildBlockingMessage(resolution);
        return false;
    }
}

/// <summary>数据目录相关操作日志：写入当前数据目录（不可用时退回固定锚点目录）的 logs/data-root-migration.log。</summary>
public static class DataRootLog
{
    public const string LogFileName = "data-root-migration.log";

    public static void Log(string message)
    {
        try
        {
            var resolution = ConfigPaths.Resolution;
            var baseDir = resolution.Status == DataRootStartupStatus.Ok
                ? resolution.DataDir
                : DataRootStore.DefaultAnchorDir;
            var dir = Path.Combine(baseDir, "logs");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, LogFileName),
                $"[{DateTime.Now:O}] {message}{Environment.NewLine}");
        }
        catch
        {
            // 日志失败不影响主流程
        }
    }
}
