namespace LitSSHmcp.Core.Services.Storage;

/// <summary>
/// 绝对路径前缀映射：长前缀优先、按路径段边界匹配、Windows 大小写不敏感；
/// 用于迁移 staging 内重写 config.json / agent.db 中的旧绝对路径。
/// </summary>
public sealed class PathPrefixMap
{
    private readonly (string OldPrefix, string NewPrefix)[] _entries;

    private PathPrefixMap((string OldPrefix, string NewPrefix)[] entries) => _entries = entries;

    public static PathPrefixMap Empty { get; } = new(Array.Empty<(string, string)>());

    public static PathPrefixMap Create(IEnumerable<(string OldPrefix, string NewPrefix)> mappings)
    {
        var list = new List<(string OldPrefix, string NewPrefix)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (oldPrefix, newPrefix) in mappings)
        {
            if (string.IsNullOrWhiteSpace(oldPrefix) || string.IsNullOrWhiteSpace(newPrefix))
                continue;
            string oldNorm;
            string newNorm;
            try
            {
                oldNorm = NormalizePrefix(oldPrefix);
                newNorm = NormalizePrefix(newPrefix);
            }
            catch
            {
                continue;
            }

            if (!Path.IsPathFullyQualified(oldNorm) || !Path.IsPathFullyQualified(newNorm))
                continue;
            if (!seen.Add(oldNorm))
                continue;
            list.Add((oldNorm, newNorm));
        }

        return new PathPrefixMap(list
            .OrderByDescending(item => item.OldPrefix.Length)
            .ToArray());
    }

    public bool IsEmpty => _entries.Length == 0;

    public bool TryMap(string? path, out string mapped)
    {
        mapped = path ?? string.Empty;
        if (_entries.Length == 0 || string.IsNullOrWhiteSpace(path))
            return false;

        var trimmed = path.Trim();
        if (!Path.IsPathFullyQualified(trimmed))
            return false;

        string full;
        try
        {
            full = Path.GetFullPath(trimmed);
        }
        catch
        {
            return false;
        }

        foreach (var (oldPrefix, newPrefix) in _entries)
        {
            if (string.Equals(full, oldPrefix, StringComparison.OrdinalIgnoreCase))
            {
                mapped = newPrefix;
                return true;
            }

            var separator = oldPrefix.EndsWith(Path.DirectorySeparatorChar);
            var boundaryPrefix = separator ? oldPrefix : oldPrefix + Path.DirectorySeparatorChar;
            if (full.StartsWith(boundaryPrefix, StringComparison.OrdinalIgnoreCase))
            {
                mapped = newPrefix + full[oldPrefix.Length..];
                return true;
            }

            if (Path.AltDirectorySeparatorChar != Path.DirectorySeparatorChar &&
                full.StartsWith(oldPrefix + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                mapped = newPrefix + full[oldPrefix.Length..];
                return true;
            }
        }

        return false;
    }

    private static string NormalizePrefix(string value)
    {
        var full = Path.GetFullPath(value.Trim());
        var root = Path.GetPathRoot(full);
        if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            return full;
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}
