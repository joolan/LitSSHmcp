namespace LitSSHmcp.Core.Services.Storage;

/// <summary>
/// 统一的本机数据目录与文件路径（%APPDATA%\LitSSH）。
/// </summary>
public static class ConfigPaths
{
    public static string AppDataDir { get; } = Initialize();

    public static string ConfigFile => Path.Combine(AppDataDir, "config.json");

    public static string AuditDb => Path.Combine(AppDataDir, "audit.db");

    /// <summary>审计哈希链的本地签名密钥（DPAPI 保护）。</summary>
    public static string AuditKeyFile => AuditDb + ".key";

    /// <summary>服务器快照库（快照记录 + 快照事件，与审计库分离，便于独立备份/清理）。</summary>
    public static string SnapshotDb => Path.Combine(AppDataDir, "snapshots.db");

    /// <summary>AI 运维助手的会话/消息库（与审计库/快照库分离）。</summary>
    public static string AgentDb => Path.Combine(AppDataDir, "agent.db");

    /// <summary>AI 定时任务与运行历史库（与 agent.db 分离，便于独立备份/清理）。</summary>
    public static string AiTaskDb => Path.Combine(AppDataDir, "ai-tasks.db");

    /// <summary>MCP 长任务 Job 库（跨进程共享：job 状态 + 事件流；与 agent.db 分离）。</summary>
    public static string JobsDb => Path.Combine(AppDataDir, "jobs.db");

    /// <summary>Web 账号体系库（评估报告 §3.2 M3-1：自建账号/令牌/登录锁定）。</summary>
    public static string WebDb => Path.Combine(AppDataDir, "web.db");

    /// <summary>带外审批（CLI/IPC）待决/决策文件目录。</summary>
    public static string ApprovalsDir => Path.Combine(AppDataDir, "approvals");

    /// <summary>目标级跨进程状态（评估报告 §4.3/M2-1）：限流槽位/速率窗口 + 写互斥锁文件。</summary>
    public static string TargetStateDir => Path.Combine(AppDataDir, "target-state");

    /// <summary>资产拓扑可视化编辑器的布局（节点位置/尺寸、端点锚点）。</summary>
    public static string TopologyLayoutFile => Path.Combine(AppDataDir, "topology-layout.json");

    public static string KnownHostsFile => Path.Combine(AppDataDir, "known_hosts.json");

    /// <summary>局域网 HTTP / SOCKS5 代理配置（监听、账号、访问策略）。</summary>
    public static string ProxyConfigFile => Path.Combine(AppDataDir, "http-socks-proxy.json");

    /// <summary>轻量 DNS 服务器配置（监听、上游、本地记录、缓存与拦截策略）。</summary>
    public static string DnsConfigFile => Path.Combine(AppDataDir, "dns-server.json");

    /// <summary>简易 HTTP 文件服务器配置（监听、根目录、权限、上传与 ZIP 策略）。</summary>
    public static string FileServerConfigFile => Path.Combine(AppDataDir, "file-server.json");

    public static string LogsDir => Path.Combine(AppDataDir, "logs");

    private static string Initialize()
    {
        // 允许用环境变量覆盖数据目录(便于测试隔离 / 便携部署)；默认 %APPDATA%\LitSSH。
        var overrideDir = Environment.GetEnvironmentVariable("LITSSH_DATA_DIR");
        var dir = !string.IsNullOrWhiteSpace(overrideDir)
            ? overrideDir!
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LitSSH");

        Directory.CreateDirectory(dir);
        return dir;
    }
}
