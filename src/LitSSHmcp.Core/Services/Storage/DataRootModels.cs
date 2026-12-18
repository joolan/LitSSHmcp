using System.Text.Json.Serialization;

namespace LitSSHmcp.Core.Services.Storage;

/// <summary>
/// 数据目录迁移模式：<see cref="Copy"/> 常规复制（目标必须为空/不存在）；<see cref="Overwrite"/> 目标已有内容时先备份再替换；
/// <see cref="Relink"/> 仅切换指针并重写目标目录内的配置/数据库路径，不复制旧数据。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DataRootMigrationMode
{
    Copy,
    Overwrite,
    Relink
}

/// <summary>
/// 数据目录锚点文件 <c>%APPDATA%\LitSSH\data-root.json</c> 的内容。
/// 只存指针与迁移记录，不存业务数据；Anchor 始终位于固定默认位置，供 App / MCP / Web / CLI / 计划任务统一解析。
/// </summary>
public sealed class DataRootAnchor
{
    public int Version { get; set; } = DataRootStore.AnchorVersion;

    /// <summary>解析后的绝对路径；空 = 使用默认 <c>%APPDATA%\LitSSH</c>。</summary>
    public string? DataDir { get; set; }

    /// <summary>用户原始输入（输入相对路径时保留；纯绝对路径为空）。</summary>
    public string? Raw { get; set; }

    /// <summary>解析相对路径时使用的程序目录（<see cref="AppContext.BaseDirectory"/>）。</summary>
    public string? AppBase { get; set; }

    /// <summary>待重启执行的迁移；非空时所有业务进程必须拒绝启动或跳过本轮。</summary>
    public PendingDataRootMigration? Pending { get; set; }

    public List<DataRootMigrationRecord> Migrations { get; set; } = new();

    /// <summary>已由用户手动清理的旧目录路径（避免默认锚点目录清理后仍反复出现在列表）。</summary>
    public List<string> CleanedDirs { get; set; } = new();

    /// <summary>
    /// 用户选择「暂不迁移旧工作区（保持旧行为）」后置 true，避免同目录布局升级在每次启动反复尝试/弹窗；
    /// 显式修改数据目录的数据迁移不受影响。
    /// </summary>
    public bool LegacyUpgradeDeferred { get; set; }
}

/// <summary>用户已确认、等待重启后由启动预检执行的迁移请求。</summary>
public sealed class PendingDataRootMigration
{
    public string Target { get; set; } = string.Empty;
    public string? Raw { get; set; }
    public string? AppBase { get; set; }
    public string RequestedAt { get; set; } = string.Empty;
    public string MigrationId { get; set; } = string.Empty;

    /// <summary>目标目录非空时的处理模式（默认 <see cref="DataRootMigrationMode.Copy"/>，兼容旧锚点）。</summary>
    public DataRootMigrationMode Mode { get; set; } = DataRootMigrationMode.Copy;
}

/// <summary>一次成功迁移的记录：旧目录保留供回滚/手动清理，不自动删除。</summary>
public sealed class DataRootMigrationRecord
{
    public string Id { get; set; } = string.Empty;
    public string OldDataDir { get; set; } = string.Empty;
    public string NewDataDir { get; set; } = string.Empty;
    public string CompletedAt { get; set; } = string.Empty;

    /// <summary>本次迁移使用的模式（历史旧记录缺省按 <see cref="DataRootMigrationMode.Copy"/>）。</summary>
    public DataRootMigrationMode Mode { get; set; } = DataRootMigrationMode.Copy;

    /// <summary>覆盖迁移时目标目录原有内容被移到的同级备份目录（不存在/未覆盖为 null；可手动清理）。</summary>
    public string? ReplacedTargetBackupDir { get; set; }

    /// <summary>迁移时复制并保留在磁盘的旧目录（旧数据目录 + 收编的旧外部目录）。</summary>
    public string[] RetainedDirs { get; set; } = Array.Empty<string>();

    public DataRootRewriteSummary? Rewrite { get; set; }

    /// <summary>P1：旧显式覆盖字段的归一化记录（迁移后字段置空；旧值可追溯）。</summary>
    public List<DataRootOverrideRecord>? Overrides { get; set; }
}

/// <summary>一次迁移中对旧目录覆盖字段的处理记录。</summary>
public sealed class DataRootOverrideRecord
{
    public string Field { get; set; } = string.Empty;
    public string OldValue { get; set; } = string.Empty;
    public string? ResolvedSource { get; set; }
    public string TargetRelativePath { get; set; } = string.Empty;
    public bool Adopted { get; set; }
}

/// <summary>迁移期间在 staging 内完成的路径归一化摘要。</summary>
public sealed class DataRootRewriteSummary
{
    public string[] ConfigFields { get; set; } = Array.Empty<string>();
    public int SessionWorkspaceRows { get; set; }
    public int FilesCopied { get; set; }
    public long BytesCopied { get; set; }

    /// <summary>P1：迁移后被置空的旧覆盖字段（归一化跟随新默认布局）。</summary>
    public string[] ClearedOverrideFields { get; set; } = Array.Empty<string>();
}

public enum DataRootSource
{
    Default,
    Anchor,
    Environment
}

public enum DataRootStartupStatus
{
    Ok,
    PendingMigration,
    Error
}

/// <summary>进程启动时解析到的数据目录与状态；ConfigPaths 与各入口据此 fail-closed。</summary>
public sealed record DataRootResolution
{
    public required string DataDir { get; init; }
    public required string DefaultDir { get; init; }
    public required string AnchorPath { get; init; }
    public DataRootSource Source { get; init; }
    public DataRootStartupStatus Status { get; init; }
    public string? ErrorMessage { get; init; }
    public PendingDataRootMigration? Pending { get; init; }
    public DataRootAnchor? Anchor { get; init; }
    public bool AnchorExists { get; init; }
}

/// <summary>数据目录锚点损坏、待迁移或不可用；调用方必须 fail-closed，不得静默创建空配置。</summary>
public sealed class DataDirectoryException : Exception
{
    public DataDirectoryException(string message) : base(message)
    {
    }

    public DataDirectoryException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>锚点文件读取结果。</summary>
public sealed record DataRootLoadResult(bool Exists, DataRootAnchor? Anchor, string? Error);
