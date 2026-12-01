using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace LitSSHmcp.Core.Services.FileServer;

/// <summary>参与 ZIP 的一个文件或文件夹；<see cref="EntryName"/> 为压缩包内名称。</summary>
public sealed record FileServerZipItem(string FullPath, string EntryName, bool IsDirectory);

public sealed record FileServerZipEntry(
    string FullPath,
    string EntryName,
    bool IsDirectory,
    long Length);

public sealed record FileServerZipMetrics(long Files, long Bytes);

/// <summary>多选 ZIP 的一次性票据：5 分钟有效，绑定客户端 IP，使用后立即作废。</summary>
public sealed record FileServerZipTicket(
    string Id,
    string ClientKey,
    string BaseRelativePath,
    IReadOnlyList<string> ItemRelativePaths,
    DateTimeOffset ExpiresAt);

public sealed class FileServerZipTickets
{
    private const int MaxTickets = 128;
    private readonly object _gate = new();
    private readonly Dictionary<string, FileServerZipTicket> _tickets = new(StringComparer.Ordinal);

    public FileServerZipTicket Create(string clientKey, string baseRelativePath,
        IReadOnlyList<string> itemRelativePaths, TimeSpan ttl)
    {
        var now = DateTimeOffset.UtcNow;
        var ticket = new FileServerZipTicket(
            Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant(),
            clientKey,
            baseRelativePath,
            itemRelativePaths.ToArray(),
            now.Add(ttl));

        lock (_gate)
        {
            Prune(now);
            if (_tickets.Count >= MaxTickets)
            {
                var oldest = _tickets.Values.OrderBy(item => item.ExpiresAt).FirstOrDefault();
                if (oldest is not null)
                    _tickets.Remove(oldest.Id);
            }
            _tickets[ticket.Id] = ticket;
        }

        return ticket;
    }

    public bool TryTake(string? id, string clientKey, out FileServerZipTicket ticket) =>
        TryGet(id, clientKey, remove: true, out ticket);

    public bool TryPeek(string? id, string clientKey, out FileServerZipTicket ticket) =>
        TryGet(id, clientKey, remove: false, out ticket);

    private bool TryGet(string? id, string clientKey, bool remove, out FileServerZipTicket ticket)
    {
        ticket = null!;
        if (string.IsNullOrWhiteSpace(id))
            return false;

        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            Prune(now);
            if (!_tickets.TryGetValue(id, out var found))
                return false;
            if (remove)
                _tickets.Remove(id);
            if (found.ExpiresAt <= now ||
                !string.Equals(found.ClientKey, clientKey, StringComparison.Ordinal))
                return false;
            ticket = found;
            return true;
        }
    }

    public void Clear()
    {
        lock (_gate)
            _tickets.Clear();
    }

    private void Prune(DateTimeOffset now)
    {
        var expired = _tickets
            .Where(pair => pair.Value.ExpiresAt <= now)
            .Select(pair => pair.Key)
            .ToArray();
        foreach (var key in expired)
            _tickets.Remove(key);
    }
}

/// <summary>流式 ZIP：直接写入响应流，不落临时文件；跳过重解析点与临时目录。</summary>
public static class FileServerZip
{
    public const string TempDirectoryName = ".litssh-tmp";

    public static FileServerZipMetrics Measure(IEnumerable<FileServerZipItem> items,
        bool includeHidden, CancellationToken ct)
    {
        long files = 0;
        long bytes = 0;
        foreach (var entry in Enumerate(items, includeHidden, ct))
        {
            if (entry.IsDirectory)
                continue;
            files++;
            bytes += entry.Length;
        }
        return new FileServerZipMetrics(files, bytes);
    }

    public static async Task WriteAsync(Stream output, IEnumerable<FileServerZipItem> items,
        bool includeHidden, CancellationToken ct)
    {
        using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true,
            entryNameEncoding: Encoding.UTF8);

        foreach (var entry in Enumerate(items, includeHidden, ct))
        {
            ct.ThrowIfCancellationRequested();

            if (entry.IsDirectory)
            {
                try
                {
                    var directoryEntry = archive.CreateEntry(
                        entry.EntryName.TrimEnd('/') + "/", CompressionLevel.NoCompression);
                    SetLastWriteTime(directoryEntry, entry.FullPath);
                }
                catch
                {
                    // 单个目录条目失败不影响其他文件
                }
                continue;
            }

            try
            {
                var archiveEntry = archive.CreateEntry(entry.EntryName, CompressionLevel.Fastest);
                SetLastWriteTime(archiveEntry, entry.FullPath);
                await using var input = new FileStream(entry.FullPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 64 * 1024, useAsync: true);
                await using var target = archiveEntry.Open();
                await input.CopyToAsync(target, 64 * 1024, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 枚举期间被占用/删除/无权限的文件跳过
            }
        }
    }

    private static IEnumerable<FileServerZipEntry> Enumerate(IEnumerable<FileServerZipItem> items,
        bool includeHidden, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();

            if (item.IsDirectory)
            {
                var prefix = NormalizeEntry(item.EntryName).TrimEnd('/') + "/";
                if (seen.Add(prefix))
                    yield return new FileServerZipEntry(item.FullPath, prefix, true, 0);

                foreach (var child in EnumerateDirectory(item.FullPath, prefix, includeHidden, seen, ct))
                    yield return child;
            }
            else
            {
                var name = NormalizeEntry(item.EntryName);
                if (name.Length == 0 || !seen.Add(name))
                    continue;
                var length = 0L;
                try { length = new FileInfo(item.FullPath).Length; }
                catch { /* 取不到大小按 0 处理 */ }
                yield return new FileServerZipEntry(item.FullPath, name, false, length);
            }
        }
    }

    private static IEnumerable<FileServerZipEntry> EnumerateDirectory(string directory,
        string prefix, bool includeHidden, HashSet<string> seen, CancellationToken ct)
    {
        var stack = new Stack<(string Directory, string Prefix)>();
        stack.Push((directory, prefix));

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (current, currentPrefix) = stack.Pop();

            FileSystemInfo[] entries;
            try
            {
                entries = new DirectoryInfo(current).GetFileSystemInfos();
            }
            catch
            {
                continue;
            }

            foreach (var info in entries)
            {
                ct.ThrowIfCancellationRequested();

                if (string.Equals(info.Name, TempDirectoryName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!includeHidden && FileServerPathPolicy.IsHiddenOrSystem(info))
                    continue;
                if (FileServerPathPolicy.IsReparsePoint(info))
                    continue;

                var entryName = currentPrefix + info.Name;
                if (info is DirectoryInfo)
                {
                    var directoryName = NormalizeEntry(entryName).TrimEnd('/') + "/";
                    if (seen.Add(directoryName))
                        yield return new FileServerZipEntry(info.FullName, directoryName, true, 0);
                    stack.Push((info.FullName, directoryName));
                }
                else if (info is FileInfo file)
                {
                    var fileName = NormalizeEntry(entryName);
                    if (!seen.Add(fileName))
                        continue;
                    long length;
                    try { length = file.Length; }
                    catch { length = 0; }
                    yield return new FileServerZipEntry(file.FullName, fileName, false, length);
                }
            }
        }
    }

    private static string NormalizeEntry(string entryName) =>
        (entryName ?? string.Empty).Replace('\\', '/').TrimStart('/');

    private static void SetLastWriteTime(ZipArchiveEntry entry, string fullPath)
    {
        try
        {
            var lastWrite = Directory.Exists(fullPath)
                ? Directory.GetLastWriteTime(fullPath)
                : File.GetLastWriteTime(fullPath);
            if (lastWrite.Year < 1980)
                lastWrite = new DateTime(1980, 1, 1);
            else if (lastWrite.Year > 2107)
                lastWrite = new DateTime(2107, 12, 31);
            entry.LastWriteTime = new DateTimeOffset(lastWrite);
        }
        catch
        {
            // 时间戳失败不影响内容
        }
    }
}
