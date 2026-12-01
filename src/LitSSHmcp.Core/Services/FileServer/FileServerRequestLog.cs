namespace LitSSHmcp.Core.Services.FileServer;

public sealed record FileServerLogEntry(
    DateTimeOffset Timestamp,
    string Client,
    string Method,
    string Path,
    int Status,
    long Bytes,
    int DurationMs,
    string Note);

/// <summary>最近请求日志的环形缓冲；只保留 UI 展示所需字段，不记录口令/上传内容。</summary>
public sealed class FileServerRequestLog
{
    private readonly object _gate = new();
    private readonly Queue<FileServerLogEntry> _items;

    public FileServerRequestLog(int capacity = 500)
    {
        Capacity = Math.Clamp(capacity, 10, 10_000);
        _items = new Queue<FileServerLogEntry>(Capacity);
    }

    public int Capacity { get; }

    public void Add(FileServerLogEntry entry)
    {
        lock (_gate)
        {
            if (_items.Count >= Capacity)
                _items.Dequeue();
            _items.Enqueue(entry);
        }
    }

    public FileServerLogEntry[] Snapshot()
    {
        lock (_gate)
            return _items.ToArray();
    }

    public void Clear()
    {
        lock (_gate)
            _items.Clear();
    }
}
