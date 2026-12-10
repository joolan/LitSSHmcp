using LitSSHmcp.Core.Models;

namespace LitSSHmcp.Core.Services.SSH;

public interface ISshService
{
    Task<bool> TestConnectionAsync(SshServerConfig server, CancellationToken ct = default);

    /// <summary>
    /// 连通性探测并返回失败根因（auth / host_key / timeout / network / unknown）。
    /// 只返回 bool 会让"密码错 / 超时 / 主机密钥被换"三者不可分，
    /// 模型无法给出正确处置建议（主机密钥变化还可能是安全事件）。
    /// </summary>
    Task<ConnectionProbeResult> ProbeConnectionAsync(SshServerConfig server, CancellationToken ct = default);

    Task<CommandResult> ExecuteCommandAsync(SshServerConfig server, string command, CancellationToken ct = default, int timeoutSeconds = 60);
    /// <param name="timeoutSeconds">命令超时秒数(1-3600)。提权路径默认 60；长提权(装包等)由调用方调大。</param>
    Task<CommandResult> ExecuteWithSudoAsync(SshServerConfig server, string command, CancellationToken ct = default, int timeoutSeconds = 60);

    /// <summary>打开一条交互式 shell（PTY）会话，供终端标签使用。调用方负责释放。</summary>
    Task<SshShellSession> OpenShellAsync(SshServerConfig server, string terminalType, uint columns, uint rows, CancellationToken ct = default);
    Task<FileTransferResult> UploadFileAsync(SshServerConfig server, string localPath, string remotePath, IProgress<FileTransferProgress>? progress = null, CancellationToken ct = default);
    Task<FileTransferResult> DownloadFileAsync(SshServerConfig server, string remotePath, string localPath, IProgress<FileTransferProgress>? progress = null, CancellationToken ct = default);
    Task<RemoteFileListResult> ListRemoteFilesAsync(SshServerConfig server, string remotePath, CancellationToken ct = default);

    /// <summary>
    /// 纯 SFTP 列目录：不执行任何 shell 命令（不用 ls 补属主、不在失败时回退 exec）。
    /// 供无 shell 权限账号（如 /sbin/nologin、受限网关）的文件管理使用——这类账号的
    /// exec 请求往往挂起直到超时，会占满连接池并拖垮后续的 SFTP 调用。
    /// 默认实现保持与 ListRemoteFilesAsync 一致，兼容既有测试替身。
    /// </summary>
    Task<RemoteFileListResult> ListRemoteFilesSftpOnlyAsync(SshServerConfig server, string remotePath, CancellationToken ct = default)
        => ListRemoteFilesAsync(server, remotePath, ct);

    /// <summary>
    /// 通过 SFTP 解析登录后的 home 目录：用 ListDirectory(".") 返回项的绝对路径反推，
    /// 不执行 printf/echo 等 shell 命令。失败返回 null，调用方回退到 "."。
    /// 默认实现返回 null，兼容既有测试替身。
    /// </summary>
    Task<string?> ResolveHomeViaSftpAsync(SshServerConfig server, CancellationToken ct = default)
        => Task.FromResult<string?>(null);

    /// <summary>远程路径是否存在（文件或目录）。</summary>
    Task<bool> RemoteFileExistsAsync(SshServerConfig server, string remotePath, CancellationToken ct = default);

    /// <summary>单条 SFTP 连接批量下载（多个文件 / 目录，可递归）；用于"下载文件夹"避免每个文件重新建连。
    /// <paramref name="overwriteResolver"/> 在目标文件已存在时被调用（参数=本地目标路径），返回 true=覆盖，false=跳过；null=一律覆盖。</summary>
    Task<BatchTransferResult> DownloadBatchAsync(SshServerConfig server, IReadOnlyList<string> remotePaths, string localDirectory,
        bool recursive, int maxFiles, long maxTotalBytes, Func<string, bool>? overwriteResolver = null, CancellationToken ct = default,
        IProgress<BatchTransferFileProgress>? progress = null);

    /// <summary>单条 SFTP 连接批量上传（多个文件 / 目录，可递归，保持子目录结构）；用于"上传文件夹"避免每个文件重新建连。
    /// <paramref name="overwriteResolver"/> 在目标文件已存在时被调用（参数=远程目标路径），返回 true=覆盖，false=跳过；null=一律覆盖。</summary>
    Task<BatchTransferResult> UploadBatchAsync(SshServerConfig server, IReadOnlyList<string> localPaths, string remoteDirectory,
        bool recursive, int maxFiles, long maxFileBytes, long maxTotalBytes, Func<string, bool>? overwriteResolver = null, CancellationToken ct = default,
        IProgress<BatchTransferFileProgress>? progress = null);

    /// <summary>
    /// 执行命令并实时回调 stdout / stderr 的行（用于解析传输进度）。
    /// <paramref name="stdinText"/> 非空时写入命令的标准输入后关闭（用于把密码安全传给 sshpass 临时文件，避免进 argv）。
    /// </summary>
    Task<CommandResult> ExecuteStreamingAsync(SshServerConfig server, string command,
        Action<string>? onStdout = null, Action<string>? onStderr = null,
        string? stdinText = null, CancellationToken ct = default, int timeoutSeconds = 120);

    /// <summary>
    /// 跨机复制：让「源服务器」直接把所选路径推送到「目标服务器」（数据走服务器间通道，不经本机磁盘）。
    /// 直连不可用且允许时，回退为经本机内存中转。固定方向：源 → 目标。
    /// </summary>
    Task<RemoteCopyResult> CopyRemoteToRemoteAsync(RemoteCopyRequest request,
        IProgress<FileTransferProgress>? progress = null, CancellationToken ct = default);
}

/// <summary>连通性探测结果。</summary>
public class ConnectionProbeResult
{
    public bool Success { get; set; }

    /// <summary>失败分类: auth(认证失败) / host_key(主机密钥不匹配, 可能是安全事件) / timeout(超时) / network(网络不可达) / unknown。</summary>
    public string ErrorKind { get; set; } = "unknown";

    public string Error { get; set; } = string.Empty;

    public TimeSpan Duration { get; set; }
}

public class CommandResult
{
    public bool Success { get; set; }
    public string Output { get; set; } = string.Empty;
    public string Error { get; set; } = string.Empty;
    public int ExitCode { get; set; }
    public TimeSpan Duration { get; set; }

    /// <summary>
    /// 失败分类（会被工具层映射为 status，让模型区分“可重试”与“不可重试”）。
    /// rate_limited / timeout / auth / host_key / network / unknown；null 表示命令本身执行失败（exit != 0）。
    /// </summary>
    public string? ErrorKind { get; set; }

    /// <summary>
    /// 本次提权实际使用的机制（不敏感）：<c>direct</c>(未提权/已是目标用户) / <c>sudo</c> / <c>su</c>
    /// / <c>auto:sudo</c> / <c>auto:su</c> / <c>auto:failed</c>。仅提权工具会透出给客户端，便于排障与透明说明。
    /// </summary>
    public string? Escalation { get; set; }

    /// <summary>是否因被限流而未执行（模型据此应退避重试，而非判定命令失败）。</summary>
    public bool RateLimited => ErrorKind == "rate_limited";
}

public class FileTransferResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public long BytesTransferred { get; set; }
    public TimeSpan Duration { get; set; }
}

public class FileTransferProgress
{
    public long BytesTransferred { get; set; }
    public long TotalBytes { get; set; }
    public double Percentage => TotalBytes > 0 ? (double)BytesTransferred / TotalBytes * 100 : 0;
}

/// <summary>
/// 批量传输逐文件进度（供 UI/MCP progress notification 使用）：
/// 每完成一个文件上报一次（成功或失败），累计字节让客户端可以算总量与均速。
/// </summary>
public sealed record BatchTransferFileProgress(
    int Completed,
    int Total,
    string Path,
    string RemotePath,
    bool Success,
    string? Error,
    long Bytes,
    long CumulativeBytes);

public class RemoteFileInfo
{
    public string Name { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public long Size { get; set; }
    /// <summary>最后修改时间（UTC，Kind=Utc；源自 SFTP epoch mtime）。</summary>
    public DateTime LastModified { get; set; }
    public bool IsDirectory { get; set; }
    public bool IsSymbolicLink { get; set; }

    /// <summary>权限字符串（如 <c>-rw-r--r--</c> / <c>drwxr-xr-x</c>）；无法获取时为空。</summary>
    public string Permissions { get; set; } = string.Empty;

    /// <summary>属主（user/group 或数字 uid）；无法获取时为空。</summary>
    public string Owner { get; set; } = string.Empty;
}

/// <summary>
/// 远程列目录结果。刻意区分"目录为空"与"列目录失败"——
/// 此前失败一律返回空数组，凭据错/权限不足/断网都会被模型读成"这个目录是空的"。
/// </summary>
public class RemoteFileListResult
{
    public bool Success { get; set; }
    public string Error { get; set; } = string.Empty;
    public string ErrorKind { get; set; } = "unknown";
    public RemoteFileInfo[] Files { get; set; } = Array.Empty<RemoteFileInfo>();

    /// <summary>true=目录条目过多已截断。</summary>
    public bool Truncated { get; set; }
}

public class BatchFileResult
{
    public string RemotePath { get; set; } = string.Empty;
    public string LocalPath { get; set; } = string.Empty;
    public bool Success { get; set; }
    public long Bytes { get; set; }
    public string? Error { get; set; }
}

/// <summary>批量下载结果（一条 SFTP 连接完成多个文件）。</summary>
public class BatchTransferResult
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public string ErrorKind { get; set; } = "unknown";

    /// <summary>true=因文件数/总量上限被截断。</summary>
    public bool Truncated { get; set; }

    public int Total { get; set; }
    public int Succeeded { get; set; }
    public int Failed { get; set; }
    public long TotalBytes { get; set; }
    public TimeSpan Duration { get; set; }
    public List<BatchFileResult> Files { get; set; } = new();
}