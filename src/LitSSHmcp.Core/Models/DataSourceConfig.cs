using System.Text.Json.Serialization;

namespace LitSSHmcp.Core.Models;

public enum AccessMode
{
    Direct,
    SshTunnel
}

/// <summary>SQLite 文件位置：本机文件，或远程 SSH 服务器上的文件（第一期只读）。</summary>
public enum SqliteLocation
{
    LocalFile,
    RemoteSsh
}

/// <summary>数据源写操作审批策略。</summary>
public enum WriteApprovalMode
{
    /// <summary>一律弹出桌面确认（默认，最安全）。</summary>
    Always,
    /// <summary>受信任目标：跳过桌面确认（仍受硬拦截规则约束），用于开发库等低风险场景。</summary>
    AutoApprove
}

/// <summary>
/// 数据库连接 TLS 策略（MySQL/PostgreSQL 共用；Redis 不适用）。
/// 默认 <see cref="Preferred"/>，与 MySqlConnector 默认一致，升级后行为不变。
/// </summary>
public enum DataSourceSslMode
{
    /// <summary>禁用 TLS（旧版 MySQL/MariaDB TLS 握手不兼容时使用；明文传输）。</summary>
    None,
    /// <summary>服务端支持则使用 TLS（默认）。</summary>
    Preferred,
    /// <summary>强制 TLS，不校验证书（自签证书/隧道场景常用）。</summary>
    Required,
    /// <summary>强制 TLS 并校验证书链，但容忍主机名不匹配。</summary>
    VerifyCA,
    /// <summary>强制 TLS 并校验主机名（隧道下连 127.0.0.1 时通常不可用）。</summary>
    VerifyFull
}

public class DataSourceConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = "mysql";
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 3306;
    public string Username { get; set; } = string.Empty;
    public string? Password { get; set; }
    public string? DefaultDatabase { get; set; }

    /// <summary>SQLite 本机数据库文件路径（仅 SqliteLocation=LocalFile）。</summary>
    public string? FilePath { get; set; }

    /// <summary>SQLite 文件位置（仅 type=sqlite 使用；默认本机文件，序列化时省略默认值）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public SqliteLocation SqliteLocation { get; set; } = SqliteLocation.LocalFile;

    /// <summary>远程 SQLite 所在的 SSH 服务器 Id（仅 SqliteLocation=RemoteSsh）。</summary>
    public string? RemoteServerId { get; set; }

    /// <summary>远程 SQLite 文件绝对路径（仅 SqliteLocation=RemoteSsh；第一期只读）。</summary>
    public string? RemotePath { get; set; }

    /// <summary>
    /// 远程 SQLite 使用的 sqlite3 可执行文件绝对路径（可选；留空 = PATH 中的 sqlite3）。
    /// 多版本环境可指向独立安装的高版本，例如 /home/user/opt/sqlite-3.54.1/bin/sqlite3。
    /// </summary>
    public string? RemoteSqlite3Path { get; set; }

    /// <summary>
    /// SQL Server 命名实例名（仅 type=sqlserver 使用；留空 = 默认实例，走 Port）。
    /// 本期认证仅 SQL 账号（Username/Password），不扩展 Windows 集成认证。
    /// </summary>
    public string? InstanceName { get; set; }
    public AccessMode AccessMode { get; set; } = AccessMode.Direct;
    public string? TunnelServerId { get; set; }
    public string? Group { get; set; }
    public string? Description { get; set; }
    public string[] Tags { get; set; } = Array.Empty<string>();
    public string[] Aliases { get; set; } = Array.Empty<string>();
    public string? AssetKey { get; set; }
    public string? InstanceKey { get; set; }
    public RuntimeEnvironmentKind RuntimeKind { get; set; } = RuntimeEnvironmentKind.Unspecified;
    public string? RuntimeSshAssetKey { get; set; }
    public string? RuntimeDockerAssetKey { get; set; }
    public string? RuntimeContainerName { get; set; }
    public string? RuntimeComposeService { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    // —— 治理（可选）：每数据源的限额 / 只读 / 写审批策略 ——

    /// <summary>单次查询最大返回行数（留空 = 使用工具默认与上限）。</summary>
    public int? MaxRows { get; set; }

    /// <summary>命令超时（秒，留空 = 驱动默认）。</summary>
    public int? TimeoutSeconds { get; set; }

    /// <summary>只读数据源：拒绝该数据源上的所有写操作（mysql_execute / redis_execute）。</summary>
    public bool ReadOnly { get; set; }

    /// <summary>
    /// 只读意图（运行时，不持久化）：连接层据此把 SQLite 打开为 Mode=ReadOnly，
    /// 作为引擎级兜底；AI 会话与工作台只读路径为真，工作台显式写入模式为假。
    /// 其它数据库类型忽略此标志，仍由账号权限与 SQL 闸门约束。
    /// </summary>
    [JsonIgnore]
    public bool ForceReadOnly { get; set; }

    /// <summary>写操作审批策略：Always=一律桌面确认（默认）；AutoApprove=跳过桌面确认（仍受硬拦截规则）。</summary>
    public WriteApprovalMode WriteApproval { get; set; } = WriteApprovalMode.Always;

    /// <summary>是否启用数据库连接池（默认关闭）。仅对直连生效；经 SSH 隧道时始终禁用（隧道随连接建立）。</summary>
    public bool UsePooling { get; set; }

    // —— TLS（MySQL/PostgreSQL；Redis 忽略）——

    /// <summary>TLS 策略，默认 Preferred（服务端支持则加密）。</summary>
    public DataSourceSslMode SslMode { get; set; } = DataSourceSslMode.Preferred;

    /// <summary>MySQL 8 caching_sha2_password 在非 TLS 下需允许获取服务端公钥（默认关闭）。</summary>
    public bool AllowPublicKeyRetrieval { get; set; }

    /// <summary>自定义 CA 证书（本地 PEM 路径），配合 VerifyCA/VerifyFull 使用。</summary>
    public string? SslCaFile { get; set; }
}

public class ApplicationConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = "java";
    public int? Port { get; set; }
    public string? Host { get; set; }
    public string? Group { get; set; }
    public string? Description { get; set; }
    public string[] Tags { get; set; } = Array.Empty<string>();
    public string[] Aliases { get; set; } = Array.Empty<string>();
    public string? AssetKey { get; set; }
    public string? ServerId { get; set; }
    public RuntimeEnvironmentKind RuntimeKind { get; set; } = RuntimeEnvironmentKind.Unspecified;
    public string? RuntimeSshAssetKey { get; set; }
    public string? RuntimeDockerAssetKey { get; set; }
    public string? RuntimeContainerName { get; set; }
    public string? RuntimeComposeService { get; set; }
    public UrlPattern[] Urls { get; set; } = Array.Empty<UrlPattern>();

    /// <summary>Docker 容器名（type=docker 时用于把应用关联到容器，便于 AI 运维；拓扑发现据此匹配并自动建立 runsOn 关系）。</summary>
    public string? ContainerName { get; set; }

    /// <summary>应用路径（可选）：部署目录 / jar / 可执行文件路径，便于定位日志与排查。自动发现时会尝试推断并预填。</summary>
    public string? Path { get; set; }

    /// <summary>
    /// 该应用的日志文件路径（可多条）。供 log_query 在只传 appId 时解析路径；
    /// 仍受 security.logs.allowedPaths 白名单约束。
    /// </summary>
    public string[] LogPaths { get; set; } = Array.Empty<string>();
}

public class RelationConfig
{
    public string From { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string? Note { get; set; }
}

public static class AssetNode
{
    public const string SshPrefix = "ssh:";
    public const string DsPrefix = "ds:";
    public const string AppPrefix = "app:";
    public const string MqPrefix = "mq:";
    public const string DomainPrefix = "domain:";
    public const string PortPrefix = "port:";
    public const string CertPrefix = "cert:";
    public const string ServicePrefix = "service:";
    public const string ContainerPrefix = "container:";
    public const string DeployPrefix = "deploy:";
    public const string SystemPrefix = "system:";

    public static string Ssh(string serverId) => SshPrefix + serverId;
    public static string Ds(string datasourceId) => DsPrefix + datasourceId;
    public static string App(string applicationId) => AppPrefix + applicationId;
    public static string Mq(string endpoint) => MqPrefix + endpoint;
    public static string Domain(string domain) => DomainPrefix + domain;
    public static string Port(string endpoint) => PortPrefix + endpoint;
    public static string Cert(string fingerprint) => CertPrefix + fingerprint;
    public static string Service(string endpoint) => ServicePrefix + endpoint;
    public static string Container(string endpoint) => ContainerPrefix + endpoint;
    public static string Deploy(string endpoint) => DeployPrefix + endpoint;
    public static string System(string systemId) => SystemPrefix + systemId;
}
