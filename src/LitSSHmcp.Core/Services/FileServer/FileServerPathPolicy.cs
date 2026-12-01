using System.IO;

namespace LitSSHmcp.Core.Services.FileServer;

/// <summary>路径沙箱的解析结果。</summary>
public sealed record FileServerResolvedPath(
    bool Success,
    string FullPath,
    string RelativePath,
    string? Error)
{
    public static FileServerResolvedPath Ok(string fullPath, string relativePath) =>
        new(true, fullPath, relativePath, null);

    public static FileServerResolvedPath Fail(string error) =>
        new(false, string.Empty, string.Empty, error);
}

/// <summary>
/// 把浏览器传入的相对路径解析到根目录内，拒绝穿越、盘符、UNC、ADS、保留设备名、
/// 结尾点/空格与重解析点（符号链接/目录联接）。
/// </summary>
public static class FileServerPathPolicy
{
    private const int MaxRelativeLength = 400;
    private const int MaxSegments = 32;
    private const int MaxSegmentLength = 255;

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>
    /// 解析相对路径。空字符串表示根目录；<paramref name="allowRoot"/> 为 false 时拒绝根目录。
    /// 只做一次解码后的字符串处理，调用方不要再次 URL 解码。
    /// </summary>
    public static FileServerResolvedPath TryResolve(string rootDirectory, string? relativePath,
        bool allowRoot = true)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
            return FileServerResolvedPath.Fail("根目录为空。");

        string rootFull;
        try
        {
            rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        }
        catch (Exception ex)
        {
            return FileServerResolvedPath.Fail("根目录不合法：" + ex.Message);
        }

        var raw = (relativePath ?? string.Empty).Replace('\\', '/');
        if (raw.Length >= 2 && char.IsLetter(raw[0]) && raw[1] == ':')
            return FileServerResolvedPath.Fail("路径不能包含盘符。");
        if (raw.StartsWith("//", StringComparison.Ordinal))
            return FileServerResolvedPath.Fail("路径不能是 UNC 共享路径。");

        var value = raw.TrimStart('/');
        if (value.Length == 0)
        {
            return allowRoot
                ? FileServerResolvedPath.Ok(rootFull, string.Empty)
                : FileServerResolvedPath.Fail("路径不能为空。");
        }

        if (value.Length > MaxRelativeLength)
            return FileServerResolvedPath.Fail("路径过长。");
        if (value.IndexOf('\0') >= 0)
            return FileServerResolvedPath.Fail("路径包含非法字符。");

        var segments = new List<string>();
        foreach (var segment in value.Split('/'))
        {
            if (segment.Length == 0 || segment == ".")
                continue;
            if (string.IsNullOrWhiteSpace(segment))
                return FileServerResolvedPath.Fail("路径包含空白段。");

            var error = ValidateSegment(segment);
            if (error is not null)
                return FileServerResolvedPath.Fail(error);
            segments.Add(segment);
        }

        if (segments.Count == 0)
        {
            return allowRoot
                ? FileServerResolvedPath.Ok(rootFull, string.Empty)
                : FileServerResolvedPath.Fail("路径不能为空。");
        }

        if (segments.Count > MaxSegments)
            return FileServerResolvedPath.Fail("目录层级过深。");
        if (string.Equals(segments[0], FileServerZip.TempDirectoryName,
                StringComparison.OrdinalIgnoreCase))
            return FileServerResolvedPath.Fail("路径包含保留的临时目录。");

        var relative = string.Join("/", segments);
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(Path.Combine(rootFull,
                relative.Replace('/', Path.DirectorySeparatorChar)));
        }
        catch (Exception ex)
        {
            return FileServerResolvedPath.Fail("路径不合法：" + ex.Message);
        }

        if (!IsUnderRoot(rootFull, fullPath))
            return FileServerResolvedPath.Fail("路径超出根目录。");

        return FileServerResolvedPath.Ok(fullPath, relative);
    }

    /// <summary>按“根 + 分隔符”边界判断，避免 C:\share-evil 绕过 C:\share。</summary>
    public static bool IsUnderRoot(string rootFull, string fullPath)
    {
        var root = Path.TrimEndingDirectorySeparator(rootFull);
        var target = Path.TrimEndingDirectorySeparator(fullPath);
        if (string.Equals(root, target, StringComparison.OrdinalIgnoreCase))
            return true;

        // 盘符根（C:\）本身以分隔符结尾，不能再重复拼接。
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ||
                     root.EndsWith(Path.AltDirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        return target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>检查根目录与目标之间是否存在重解析点；根目录本身允许是用户选择的目录。</summary>
    public static bool HasReparsePoint(string rootFull, string fullPath)
    {
        var root = Path.TrimEndingDirectorySeparator(rootFull);
        var current = Path.TrimEndingDirectorySeparator(fullPath);
        try
        {
            while (!string.Equals(current, root, StringComparison.OrdinalIgnoreCase))
            {
                if (Directory.Exists(current) || File.Exists(current))
                {
                    var attributes = File.GetAttributes(current);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        return true;
                }

                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || parent.Length < root.Length)
                    break;
                current = parent;
            }
        }
        catch
        {
            return true;
        }

        return false;
    }

    public static bool IsReparsePoint(FileSystemInfo info) =>
        (info.Attributes & FileAttributes.ReparsePoint) != 0;

    public static bool IsHiddenOrSystem(FileSystemInfo info) =>
        (info.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;

    /// <summary>上传目录/文件名的单段校验；返回 null 表示合法。</summary>
    public static string? ValidateSegment(string segment)
    {
        if (segment.Length == 0)
            return "路径包含空段。";
        if (segment.Length > MaxSegmentLength)
            return "文件名过长。";
        if (segment is "." or "..")
            return "路径包含非法的相对段。";
        if (segment.IndexOf(':') >= 0)
            return "路径包含非法的冒号（数据流）。";
        if (segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return "路径包含非法字符。";
        if (segment.EndsWith('.') || segment.EndsWith(' '))
            return "文件名不能以点或空格结尾。";

        var baseName = segment;
        var dot = baseName.IndexOf('.');
        if (dot >= 0)
            baseName = baseName[..dot];
        if (ReservedNames.Contains(baseName))
            return $"文件名“{segment}”是系统保留设备名。";

        return null;
    }
}
