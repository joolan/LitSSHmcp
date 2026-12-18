namespace LitSSHmcp.Core.Services.Storage;

public sealed record DataRootProcessInfo(string Name, int Id)
{
    public string Display => $"{Name}.exe (PID {Id})";
}

/// <summary>外部目录收编源（P1 接入默认布局时使用）：把 <see cref="SourcePath"/> 复制进 staging 的 <see cref="TargetRelativePath"/>。</summary>
public sealed record DataRootMigrationSource(string SourcePath, string TargetRelativePath);

public sealed class DataRootMigrationOptions
{
    public IReadOnlyList<DataRootMigrationSource> ExtraSources { get; init; } = Array.Empty<DataRootMigrationSource>();

    /// <summary>可注入的进程探测器（测试用）；空 = 检测本机运行中的 Web/MCP 进程。</summary>
    public Func<IReadOnlyList<DataRootProcessInfo>>? ProcessDetector { get; init; }

    /// <summary>是否在迁移前阻断运行中的 Web/MCP 进程（默认 true；硬阻断，不提供忽略）。</summary>
    public bool CheckRunningProcesses { get; init; } = true;

    public bool SkipFreeSpaceCheck { get; init; }

    /// <summary>旧默认工作区（默认 <see cref="ConfigPaths.LegacyWorkspaceDir"/>）；测试可注入临时目录。</summary>
    public string? LegacyWorkspaceDir { get; init; }

    /// <summary>解析旧覆盖字段相对路径的程序目录基准；空 = <see cref="AppContext.BaseDirectory"/>。</summary>
    public string? AppBase { get; init; }

    /// <summary>是否自动收编旧默认工作区与 5 个旧显式覆盖字段（默认 true）。</summary>
    public bool CollectLegacyOverrides { get; init; } = true;
}

public sealed record DataRootMigrationProgress
{
    public string Phase { get; init; } = string.Empty;
    public long BytesCopied { get; init; }
    public long TotalBytes { get; init; }
    public int FilesCopied { get; init; }
    public int TotalFiles { get; init; }
    public string? CurrentPath { get; init; }
}

public sealed record DataRootMigrationResult
{
    public bool Succeeded { get; init; }
    public bool Cancelled { get; init; }
    public bool BlockedByProcesses { get; init; }
    public string? ErrorMessage { get; init; }
    public IReadOnlyList<DataRootProcessInfo> BlockingProcesses { get; init; } = Array.Empty<DataRootProcessInfo>();
    public DataRootMigrationRecord? Record { get; init; }
}

public sealed class DataRootMigrationException : Exception
{
    public DataRootMigrationException(string message) : base(message)
    {
    }

    public DataRootMigrationException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>本机运行中的 LitSSH Web / MCP 进程检测（迁移前必须全部关闭，避免写旧目录造成数据分叉）。</summary>
public static class DataRootProcessGuard
{
    /// <summary>会写入数据目录或持有数据库连接的独立进程；迁移前必须全部关闭（含外部 AI 客户端拉起的 MCP、CLI 与第二个 App 实例）。</summary>
    private static readonly string[] ProcessNames =
    {
        "LitSSHmcp.McpServer",
        "LitSSHmcp.Web",
        "LitSSHmcp.Cli",
        "LitSSHmcp.App"
    };

    public static IReadOnlyList<DataRootProcessInfo> FindRunningProcesses()
    {
        var list = new List<DataRootProcessInfo>();
        foreach (var name in ProcessNames)
        {
            try
            {
                foreach (var process in System.Diagnostics.Process.GetProcessesByName(name))
                {
                    try
                    {
                        if (process.Id != Environment.ProcessId)
                            list.Add(new DataRootProcessInfo(name, process.Id));
                    }
                    finally
                    {
                        process.Dispose();
                    }
                }
            }
            catch
            {
                // 进程枚举失败不阻断迁移；单实例/迁移锁仍会阻止并发迁移。
            }
        }
        return list;
    }
}
