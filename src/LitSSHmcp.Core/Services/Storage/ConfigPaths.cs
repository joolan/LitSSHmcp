namespace LitSSHmcp.Core.Services.Storage;

/// <summary>
/// 统一的本机数据目录与文件路径（%APPDATA%\LitSSH）。
/// </summary>
public static class ConfigPaths
{
    /// <summary>统一解析后的数据目录解析结果（env &gt; 锚点 &gt; 默认）；启动门卫据此 fail-closed。</summary>
    public static DataRootResolution Resolution { get; } = Initialize();

    /// <summary>固定位于 %APPDATA%\LitSSH\data-root.json 的数据目录锚点文件（不随数据目录移动）。</summary>
    public static string AnchorFile => DataRootStore.DefaultAnchorPath;

    public static string AppDataDir => Resolution.DataDir;

    /// <summary>共享工作区根（旧的默认「我的文档\LitSSH」改为数据目录下 <c>workspace</c>）。</summary>
    public static string WorkspaceDir => Path.Combine(AppDataDir, "workspace");

    /// <summary>技能根目录（默认稳定目录）。</summary>
    public static string SkillsDir => Path.Combine(AppDataDir, "skills");

    /// <summary>大结果 spill 目录。</summary>
    public static string SpillsDir => Path.Combine(AppDataDir, "spills");

    /// <summary>Web 会话工作区根。</summary>
    public static string JobsDir => Path.Combine(AppDataDir, "jobs");

    /// <summary>显式配置值优先，否则回退数据目录默认位置（设置页只读展示实际生效路径；常规情况下 5 个覆盖字段为空）。</summary>
    public static string EffectiveWorkspaceDir(string? configured) => ResolveOverride(configured, WorkspaceDir);

    /// <summary>实际生效的技能根目录（空=数据目录下 <c>skills</c>）。</summary>
    public static string EffectiveSkillsDir(string? configured) => ResolveOverride(configured, SkillsDir);

    /// <summary>实际生效的 spill 落盘目录（空=数据目录下 <c>spills</c>）。</summary>
    public static string EffectiveSpillsDir(string? configured) => ResolveOverride(configured, SpillsDir);

    /// <summary>实际生效的 Web 会话工作区根（空=数据目录下 <c>jobs</c>）。</summary>
    public static string EffectiveJobsDir(string? configured) => ResolveOverride(configured, JobsDir);

    /// <summary>实际生效的工作日志目录（空=&lt;workspace&gt;\worklogs；相对路径沿用相对工作区根的旧行为）。</summary>
    public static string EffectiveWorkLogDir(string? configured, string? workspaceConfigured = null)
    {
        var workspace = EffectiveWorkspaceDir(workspaceConfigured);
        var raw = configured?.Trim();
        if (string.IsNullOrEmpty(raw))
            return Path.Combine(workspace, "worklogs");
        return Path.IsPathRooted(raw) ? raw : Path.Combine(workspace, raw);
    }

    private static string ResolveOverride(string? configured, string fallback)
    {
        var value = configured?.Trim();
        return string.IsNullOrEmpty(value) ? fallback : value;
    }

    /// <summary>升级前的旧默认共享工作区（<c>我的文档\LitSSH</c>）；首次升级时自动收编到 <see cref="WorkspaceDir"/>。</summary>
    public static string LegacyWorkspaceDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "LitSSH");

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

    private static DataRootResolution Initialize()
    {
        // 允许用环境变量覆盖数据目录(便于测试隔离 / 便携部署)；其次读锚点文件；默认 %APPDATA%\LitSSH。
        var resolution = DataRootResolver.Resolve();
        if (resolution.Status != DataRootStartupStatus.Ok)
            return resolution;

        try
        {
            Directory.CreateDirectory(resolution.DataDir);
            return resolution;
        }
        catch (Exception ex)
        {
            return resolution with
            {
                Status = DataRootStartupStatus.Error,
                ErrorMessage = $"无法创建数据目录 {resolution.DataDir}：{ex.Message}"
            };
        }
    }
}
