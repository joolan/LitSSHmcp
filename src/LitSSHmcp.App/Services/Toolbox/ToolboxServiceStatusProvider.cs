using LitSSHmcp.Core.Services.DnsServer;
using LitSSHmcp.Core.Services.FileServer;
using LitSSHmcp.Core.Services.Proxy;

namespace LitSSHmcp.App.Services.Toolbox;

/// <summary>工具箱内置服务的运行态：未运行 / 运行中 / 即将到期 / 异常。</summary>
public enum ToolboxLiveState
{
    Stopped,
    Running,
    Expiring,
    Error
}

/// <summary>单个内置服务的卡片徽章与汇总条数据。</summary>
public sealed record ToolboxLiveStatus(
    string BuiltinId,
    string Name,
    ToolboxLiveState State,
    string BadgeText,
    string Detail,
    string ChipText)
{
    public bool IsActive => State != ToolboxLiveState.Stopped;
}

/// <summary>
/// 工具箱运行态来源：代理 / DNS / 文件服务器都是进程级单例，状态由各自服务维护，
/// 关闭工具窗口不会停止服务。这里只读取状态并映射为 UI 数据，不探测端口、不改服务行为。
/// 委托注入仅用于测试，生产环境直接读 AppServiceFactory。
/// </summary>
public sealed class ToolboxServiceStatusProvider
{
    private readonly Func<ProxyStatus> _proxy;
    private readonly Func<DnsStatus> _dns;
    private readonly Func<FileServerStatus> _fileServer;
    private readonly Func<DateTimeOffset> _now;

    public ToolboxServiceStatusProvider(
        Func<ProxyStatus>? proxy = null,
        Func<DnsStatus>? dns = null,
        Func<FileServerStatus>? fileServer = null,
        Func<DateTimeOffset>? now = null)
    {
        _proxy = proxy ?? (() => AppServiceFactory.ProxyHost.Status);
        _dns = dns ?? (() => AppServiceFactory.DnsHost.Status);
        _fileServer = fileServer ?? (() => AppServiceFactory.FileServerHost.Status);
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>按内置工具 ID 返回运行态；只含三个会监听端口的工具。</summary>
    public IReadOnlyDictionary<string, ToolboxLiveStatus> Refresh()
    {
        var result = new Dictionary<string, ToolboxLiveStatus>(StringComparer.OrdinalIgnoreCase);

        var proxy = Read(() => _proxy());
        if (proxy is not null)
        {
            result[ToolboxBuiltinIds.HttpProxy] = Build(
                ToolboxBuiltinIds.HttpProxy, "代理",
                proxy.Running, proxy.ExpiresAt, proxy.LastError,
                Endpoints(
                    proxy.HttpEndpoint is null ? null : "HTTP " + proxy.HttpEndpoint,
                    proxy.Socks5Endpoint is null ? null : "SOCKS5 " + proxy.Socks5Endpoint));
        }

        var dns = Read(() => _dns());
        if (dns is not null)
        {
            result[ToolboxBuiltinIds.DnsServer] = Build(
                ToolboxBuiltinIds.DnsServer, "DNS",
                dns.Running, dns.ExpiresAt, dns.LastError,
                Endpoints(
                    dns.UdpEndpoint is null ? null : "UDP " + dns.UdpEndpoint,
                    dns.TcpEndpoint is null ? null : "TCP " + dns.TcpEndpoint));
        }

        var file = Read(() => _fileServer());
        if (file is not null)
        {
            result[ToolboxBuiltinIds.FileServer] = Build(
                ToolboxBuiltinIds.FileServer, "文件服务器",
                file.Running, file.ExpiresAt, file.LastError,
                Endpoints(file.Endpoint));
        }

        return result;
    }

    private ToolboxLiveStatus Build(
        string id, string name, bool running, DateTimeOffset? expiresAt, string? lastError, string endpoints)
    {
        if (!running)
            return new ToolboxLiveStatus(id, name, ToolboxLiveState.Stopped, string.Empty, string.Empty, string.Empty);

        var remaining = expiresAt - _now();
        var hasError = !string.IsNullOrWhiteSpace(lastError);
        var expiring = remaining <= TimeSpan.FromMinutes(5);
        var state = hasError ? ToolboxLiveState.Error
            : expiring ? ToolboxLiveState.Expiring
            : ToolboxLiveState.Running;
        var badge = hasError ? "异常"
            : remaining <= TimeSpan.Zero ? "已到期"
            : expiring ? "即将到期"
            : "运行中";

        var detail = endpoints;
        if (remaining.HasValue)
            detail += " · 剩余 " + FormatRemaining(remaining.Value);
        if (hasError)
            detail += " · 错误：" + Truncate(lastError);

        var chip = name + (state switch
        {
            ToolboxLiveState.Error => " · 异常",
            ToolboxLiveState.Expiring when remaining <= TimeSpan.Zero => " · 已到期",
            ToolboxLiveState.Expiring => " · 即将到期",
            _ => string.Empty
        });
        // 普通运行中显示剩余时间；异常/到期时仍然保留剩余信息在 Tooltip 里。
        if (state == ToolboxLiveState.Running && remaining.HasValue)
            chip += " · " + FormatRemaining(remaining.Value);

        return new ToolboxLiveStatus(id, name, state, badge, detail, chip);
    }

    private static T? Read<T>(Func<T> read) where T : class
    {
        try { return read(); }
        catch { return null; }
    }

    private static string Endpoints(params string?[] values)
    {
        var parts = values
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!.Trim())
            .ToArray();
        return parts.Length == 0 ? "已监听（端点未报告）" : string.Join(" · ", parts);
    }

    private static string FormatRemaining(TimeSpan remaining)
    {
        if (remaining <= TimeSpan.Zero)
            return "已到期";
        return remaining.TotalHours >= 1
            ? $"{(int)remaining.TotalHours:00}:{remaining.Minutes:00}:{remaining.Seconds:00}"
            : $"{remaining.Minutes:00}:{remaining.Seconds:00}";
    }

    private static string Truncate(string? text, int max = 100)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        var value = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return value.Length <= max ? value : value[..max] + "…";
    }
}
