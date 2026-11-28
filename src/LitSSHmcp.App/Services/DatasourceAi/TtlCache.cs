namespace LitSSHmcp.App.Services.DatasourceAi;

/// <summary>
/// 极简 TTL 缓存（单线程/低并发场景）：用于缓存数据库元数据（表清单、表列），
/// 避免数据源 AI 每次刷新上下文都全量查 information_schema。
/// 时钟可注入，便于测试推进时间；过期条目在读取时惰性剔除。
/// </summary>
internal sealed class TtlCache<T> where T : class
{
    private readonly TimeSpan _ttl;
    private readonly Func<DateTime> _clock;
    private readonly Dictionary<string, (T Value, DateTime At)> _items = new(StringComparer.Ordinal);

    public TtlCache(TimeSpan? ttl = null, Func<DateTime>? clock = null)
    {
        _ttl = ttl ?? TimeSpan.FromMinutes(5);
        _clock = clock ?? (static () => DateTime.UtcNow);
    }

    /// <summary>命中且未过期返回缓存值；否则 null（调用方负责重新查询并 Set）。</summary>
    public T? TryGet(string key)
    {
        if (!_items.TryGetValue(key, out var item))
            return null;
        if (_clock() - item.At >= _ttl)
        {
            _items.Remove(key); // 惰性剔除，不引入定时器
            return null;
        }
        return item.Value;
    }

    public void Set(string key, T value) => _items[key] = (value, _clock());

    public void Clear() => _items.Clear();

    /// <summary>当前有效条目数（仅供测试/诊断）。</summary>
    public int Count
    {
        get
        {
            var now = _clock();
            return _items.Values.Count(v => now - v.At < _ttl);
        }
    }
}
