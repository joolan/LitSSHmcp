namespace LitSSHmcp.Core.Services.Storage;

/// <summary>
/// 统一的数据目录解析入口：<c>LITSSH_DATA_DIR</c> 环境变量 &gt; 锚点文件 <c>data-root.json</c> &gt; 默认 <c>%APPDATA%\LitSSH</c>。
/// 所有进程（App / MCP / Web / CLI / 计划任务）共用同一套解析规则。
/// </summary>
public static class DataRootResolver
{
    public const string EnvironmentVariable = "LITSSH_DATA_DIR";

    public static DataRootResolution Resolve() =>
        Resolve(Environment.GetEnvironmentVariable(EnvironmentVariable), DataRootStore.Default);

    /// <summary>纯解析逻辑（可单测）：不创建目录，只在锚点异常/待迁移时返回对应状态。</summary>
    public static DataRootResolution Resolve(string? envOverride, DataRootStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        var anchorPath = store.AnchorPath;
        var defaultDir = store.AnchorDir;

        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            try
            {
                var dir = Path.GetFullPath(envOverride.Trim());
                return new DataRootResolution
                {
                    DataDir = dir,
                    DefaultDir = defaultDir,
                    AnchorPath = anchorPath,
                    Source = DataRootSource.Environment,
                    Status = DataRootStartupStatus.Ok
                };
            }
            catch (Exception ex)
            {
                return new DataRootResolution
                {
                    DataDir = defaultDir,
                    DefaultDir = defaultDir,
                    AnchorPath = anchorPath,
                    Source = DataRootSource.Environment,
                    Status = DataRootStartupStatus.Error,
                    ErrorMessage = $"环境变量 {EnvironmentVariable} 不是有效的目录路径：{envOverride}（{ex.Message}）"
                };
            }
        }

        var load = store.TryLoad();
        if (load.Error is not null)
        {
            return new DataRootResolution
            {
                DataDir = defaultDir,
                DefaultDir = defaultDir,
                AnchorPath = anchorPath,
                Source = DataRootSource.Default,
                Status = DataRootStartupStatus.Error,
                ErrorMessage = load.Error,
                AnchorExists = true
            };
        }

        if (!load.Exists)
        {
            return new DataRootResolution
            {
                DataDir = defaultDir,
                DefaultDir = defaultDir,
                AnchorPath = anchorPath,
                Source = DataRootSource.Default,
                Status = DataRootStartupStatus.Ok,
                AnchorExists = false
            };
        }

        var anchor = load.Anchor!;
        var oldDir = string.IsNullOrWhiteSpace(anchor.DataDir)
            ? defaultDir
            : SafeFullPath(anchor.DataDir!, defaultDir);

        if (anchor.Pending is not null)
        {
            return new DataRootResolution
            {
                DataDir = oldDir,
                DefaultDir = defaultDir,
                AnchorPath = anchorPath,
                Source = string.IsNullOrWhiteSpace(anchor.DataDir) ? DataRootSource.Default : DataRootSource.Anchor,
                Status = DataRootStartupStatus.PendingMigration,
                Pending = anchor.Pending,
                Anchor = anchor,
                AnchorExists = true
            };
        }

        if (string.IsNullOrWhiteSpace(anchor.DataDir))
        {
            return new DataRootResolution
            {
                DataDir = defaultDir,
                DefaultDir = defaultDir,
                AnchorPath = anchorPath,
                Source = DataRootSource.Default,
                Status = DataRootStartupStatus.Ok,
                Anchor = anchor,
                AnchorExists = true
            };
        }

        var dataDir = oldDir;
        if (!Directory.Exists(dataDir))
        {
            return new DataRootResolution
            {
                DataDir = dataDir,
                DefaultDir = defaultDir,
                AnchorPath = anchorPath,
                Source = DataRootSource.Anchor,
                Status = DataRootStartupStatus.Error,
                ErrorMessage = $"数据目录锚点指向的目录不存在：{dataDir}（锚点文件：{anchorPath}）",
                Anchor = anchor,
                AnchorExists = true
            };
        }

        var configPath = Path.Combine(dataDir, "config.json");
        if (!File.Exists(configPath) && !PathEquals(dataDir, defaultDir))
        {
            return new DataRootResolution
            {
                DataDir = dataDir,
                DefaultDir = defaultDir,
                AnchorPath = anchorPath,
                Source = DataRootSource.Anchor,
                Status = DataRootStartupStatus.Error,
                ErrorMessage =
                    $"数据目录 {dataDir} 下未找到 config.json（期望路径：{configPath}；锚点文件：{anchorPath}）。" +
                    "请启动 LitSSHmcp 桌面端在 设置 → 存储维护 中修复数据目录，或删除锚点文件恢复默认目录。",
                Anchor = anchor,
                AnchorExists = true
            };
        }

        return new DataRootResolution
        {
            DataDir = dataDir,
            DefaultDir = defaultDir,
            AnchorPath = anchorPath,
            Source = DataRootSource.Anchor,
            Status = DataRootStartupStatus.Ok,
            Anchor = anchor,
            AnchorExists = true
        };
    }

    private static string SafeFullPath(string value, string fallback)
    {
        try
        {
            return Path.GetFullPath(value);
        }
        catch
        {
            return fallback;
        }
    }

    internal static bool PathEquals(string left, string right)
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
}
