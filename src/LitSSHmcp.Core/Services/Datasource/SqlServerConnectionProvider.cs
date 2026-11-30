using System.Net;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Security;
using LitSSHmcp.Core.Services.SSH;
using LitSSHmcp.Core.Services.Storage;
using Microsoft.Data.SqlClient;

namespace LitSSHmcp.Core.Services.Datasource;

/// <summary>SQL Server 会话：持有连接与隧道/限流租约，生命周期由调用方 using 管理。</summary>
public interface ISqlServerSession : IDisposable
{
    SqlConnection Connection { get; }
    string AccessMode { get; }
    string? ViaTunnelServer { get; }
}

public interface ISqlServerConnectionProvider
{
    Task<ISqlServerSession> OpenAsync(DataSourceConfig ds, CancellationToken ct = default);
}

/// <summary>
/// SQL Server 连接 provider：复用 MySQL/PG 的限流租约 + SSH 动态转发链路。
/// 认证按决策仅 SQL 账号（IntegratedSecurity=false）；TLS 语义独立于 MySQL/PG 的 SslMode 映射。
/// </summary>
public class SqlServerConnectionProvider : ISqlServerConnectionProvider
{
    private const int DefaultSqlServerPort = 1433;
    private readonly IConfigService _configService;
    private readonly ISshKnownHostsStore _knownHosts;
    private readonly ISecurityOptionsProvider _securityOptions;
    private readonly ITargetLimiter _targetLimiter;

    public SqlServerConnectionProvider(
        IConfigService configService,
        ISshKnownHostsStore knownHosts,
        ISecurityOptionsProvider securityOptions,
        ITargetLimiter targetLimiter)
    {
        _configService = configService;
        _knownHosts = knownHosts;
        _securityOptions = securityOptions;
        _targetLimiter = targetLimiter;
    }

    /// <summary>命名实例名校验：仅字母数字/下划线/连字符/句点，长度 1-128；null/空表示默认实例。</summary>
    public static string? ValidateInstanceName(string? instanceName)
    {
        if (string.IsNullOrWhiteSpace(instanceName)) return null;
        var value = instanceName.Trim();
        if (value.Length > 128)
            return "SQL Server 实例名过长（最多 128 字符）。";
        if (value.Any(ch => !(char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.')))
            return "SQL Server 实例名只能包含字母、数字、下划线、连字符和句点。";
        return null;
    }

    /// <summary>
    /// 构建连接串。DataSource 格式：默认实例 host,port；命名实例 host\instance（非默认端口时附 ,port）。
    /// Encrypt/TrustServerCertificate 用索引器赋值，避免不同 SqlClient 版本的属性类型差异。
    /// </summary>
    public static SqlConnectionStringBuilder BuildConnectionString(
        DataSourceConfig ds, string host, int port, bool viaTunnel = false)
    {
        var dataSource = string.IsNullOrWhiteSpace(ds.InstanceName)
            ? $"{host},{port}"
            : port == DefaultSqlServerPort
                ? $"{host}\\{ds.InstanceName!.Trim()}"
                : $"{host}\\{ds.InstanceName!.Trim()},{port}";

        var builder = new SqlConnectionStringBuilder
        {
            DataSource = dataSource,
            InitialCatalog = ds.DefaultDatabase ?? string.Empty,
            UserID = ds.Username,
            Password = ds.Password ?? string.Empty,
            IntegratedSecurity = false,   // 本期仅 SQL 账号认证
            ConnectTimeout = 10,
            CommandTimeout = ds.TimeoutSeconds is > 0 ? ds.TimeoutSeconds.Value : 60,
            Pooling = ds.UsePooling && !viaTunnel,
            ApplicationName = "LitSSHmcp"
        };

        var (encrypt, trust) = ResolveEncryption(ds.SslMode, viaTunnel);
        builder["Encrypt"] = encrypt ? "True" : "False";
        builder["TrustServerCertificate"] = trust ? "True" : "False";
        // SslCaFile：SqlClient 不接受 CA 文件路径，VerifyCA/VerifyFull 依赖系统受信任根证书链。
        return builder;
    }

    /// <summary>
    /// SslMode → Encrypt/TrustServerCertificate。隧道场景连 127.0.0.1 无法校验证书主机名，
    /// 且隧道本身已加密，故强制 TrustServerCertificate=true。
    /// VerifyCA 在 SqlClient 无"仅校验链不校验主机名"开关，退化为完整校验（更安全）。
    /// </summary>
    internal static (bool Encrypt, bool TrustServerCertificate) ResolveEncryption(
        DataSourceSslMode mode, bool viaTunnel)
    {
        if (viaTunnel) return (true, true);
        return mode switch
        {
            DataSourceSslMode.None => (false, false),
            DataSourceSslMode.Required => (true, true),
            DataSourceSslMode.VerifyCA => (true, false),
            DataSourceSslMode.VerifyFull => (true, false),
            _ => (true, true)   // Preferred：加密但不校验（兼容自签证书）
        };
    }

    public async Task<ISqlServerSession> OpenAsync(DataSourceConfig ds, CancellationToken ct = default)
    {
        if (!_targetLimiter.TryAcquire($"ds:{ds.Id}", out var lease, out var limitReason))
            throw new InvalidOperationException(
                $"数据源调用被限流({limitReason})。该目标调用过于频繁或并发过高，请稍后重试。");

        SshTunnel? tunnel = null;
        var connectHost = ds.Host;
        var connectPort = ds.Port;

        try
        {
            if (ds.AccessMode == AccessMode.SshTunnel)
            {
                var config = await _configService.LoadConfigAsync();
                var server = TunnelServerResolver.Resolve(config, ds)
                    ?? throw new InvalidOperationException(
                        $"数据源 '{ds.Name}' {TunnelServerResolver.MissingServerMessage}");

                if (server.Disabled)
                    throw new InvalidOperationException($"数据源 '{ds.Name}' {TunnelServerResolver.DisabledMessage(server)}");

                tunnel = await SshTunnel.StartAsync(server, ds.Host, ds.Port, ct, _knownHosts, _securityOptions.SshHostKey.Mode);
                connectHost = IPAddress.Loopback.ToString();
                connectPort = (int)tunnel.LocalPort;
            }

            var builder = BuildConnectionString(ds, connectHost, connectPort, viaTunnel: tunnel is not null);
            var connection = new SqlConnection(builder.ConnectionString);
            await connection.OpenAsync(ct);
            return new SqlServerSession(connection, tunnel, ds, lease);
        }
        catch
        {
            tunnel?.Dispose();
            lease?.Dispose();
            throw;
        }
    }

    private sealed class SqlServerSession : ISqlServerSession
    {
        public SqlConnection Connection { get; }
        public string AccessMode { get; }
        public string? ViaTunnelServer { get; }
        private readonly SshTunnel? _tunnel;
        private readonly IDisposable? _lease;

        public SqlServerSession(SqlConnection connection, SshTunnel? tunnel, DataSourceConfig ds, IDisposable? lease)
        {
            Connection = connection;
            _tunnel = tunnel;
            _lease = lease;
            AccessMode = ds.AccessMode.ToString();
            ViaTunnelServer = tunnel?.ViaServer;
        }

        public void Dispose()
        {
            try { Connection.Dispose(); } catch { /* ignore */ }
            try { _tunnel?.Dispose(); } catch { /* ignore */ }
            try { _lease?.Dispose(); } catch { /* ignore */ }
        }
    }
}
