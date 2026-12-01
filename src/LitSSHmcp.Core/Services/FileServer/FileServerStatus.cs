namespace LitSSHmcp.Core.Services.FileServer;

/// <summary>文件服务器运行状态快照（UI 定时刷新）。</summary>
public sealed record FileServerStatus(
    bool Running,
    string? Endpoint,
    int ActiveRequests,
    long TotalRequests,
    long BytesIn,
    long BytesOut,
    long Uploads,
    DateTimeOffset? StartedAt,
    DateTimeOffset? ExpiresAt,
    string? LastError)
{
    public static FileServerStatus Stopped(string? lastError = null) =>
        new(false, null, 0, 0, 0, 0, 0, null, null, lastError);
}

/// <summary>热更新结果：Applied=false 表示服务未运行；RestartRequired 表示监听参数需重启。</summary>
public sealed record FileServerRuntimeUpdateResult(
    bool Applied,
    bool RestartRequired,
    string Message);
