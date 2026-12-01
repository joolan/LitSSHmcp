using System.Security.Cryptography;

namespace LitSSHmcp.Core.Services.FileServer;

public sealed record FileServerSession(
    string Token,
    string ClientKey,
    string CsrfToken,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt);

/// <summary>
/// 上传登录会话：只存内存，绑定客户端 IP，默认 8 小时。
/// 会话 ID 与 CSRF token 均为 32 字节随机数，Cookie 使用 HttpOnly + SameSite=Strict。
/// </summary>
public sealed class FileServerSessions
{
    private const int MaxSessions = 256;

    private readonly object _gate = new();
    private readonly Dictionary<string, FileServerSession> _sessions = new(StringComparer.Ordinal);

    public int Count
    {
        get { lock (_gate) return _sessions.Count; }
    }

    public FileServerSession Create(string clientKey, int minutes)
    {
        var now = DateTimeOffset.UtcNow;
        var session = new FileServerSession(
            NewToken(),
            clientKey,
            NewToken(),
            now,
            now.AddMinutes(Math.Clamp(minutes, 5, 10080)));

        lock (_gate)
        {
            Prune(now);
            if (_sessions.Count >= MaxSessions)
            {
                var oldest = _sessions.Values.OrderBy(item => item.CreatedAt).FirstOrDefault();
                if (oldest is not null)
                    _sessions.Remove(oldest.Token);
            }
            _sessions[session.Token] = session;
        }

        return session;
    }

    public bool TryGet(string? token, string clientKey, out FileServerSession session)
    {
        session = null!;
        if (string.IsNullOrWhiteSpace(token))
            return false;

        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            Prune(now);
            if (!_sessions.TryGetValue(token, out var found))
                return false;
            if (found.ExpiresAt <= now)
            {
                _sessions.Remove(token);
                return false;
            }
            if (!string.Equals(found.ClientKey, clientKey, StringComparison.Ordinal))
                return false;
            session = found;
            return true;
        }
    }

    public void Remove(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return;
        lock (_gate)
            _sessions.Remove(token);
    }

    public void Clear()
    {
        lock (_gate)
            _sessions.Clear();
    }

    private void Prune(DateTimeOffset now)
    {
        if (_sessions.Count == 0)
            return;
        var expired = _sessions
            .Where(pair => pair.Value.ExpiresAt <= now)
            .Select(pair => pair.Key)
            .ToArray();
        foreach (var key in expired)
            _sessions.Remove(key);
    }

    private static string NewToken() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
}
