using System.Globalization;
using System.IO;

namespace LitSSHmcp.Core.Services.FileServer;

public enum FileServerRangeState
{
    None,
    Valid,
    Unsatisfiable
}

public readonly record struct FileServerRangeResult(
    FileServerRangeState State,
    long Start,
    long End);

/// <summary>下载相关：Range、ETag、Last-Modified、Content-Type 与 Content-Disposition。</summary>
public static class FileServerRange
{
    public static FileServerRangeResult Parse(string? header, long length)
    {
        if (string.IsNullOrWhiteSpace(header) ||
            !header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            return new FileServerRangeResult(FileServerRangeState.None, 0, 0);

        var spec = header[6..].Trim();
        // 多区间请求不做 multipart/byteranges，按完整响应处理。
        if (spec.Length == 0 || spec.Contains(','))
            return new FileServerRangeResult(FileServerRangeState.None, 0, 0);
        if (length <= 0)
            return new FileServerRangeResult(FileServerRangeState.Unsatisfiable, 0, 0);

        var dash = spec.IndexOf('-');
        if (dash < 0)
            return new FileServerRangeResult(FileServerRangeState.Unsatisfiable, 0, 0);

        var startText = spec[..dash].Trim();
        var endText = spec[(dash + 1)..].Trim();

        if (startText.Length == 0)
        {
            if (!long.TryParse(endText, NumberStyles.None, CultureInfo.InvariantCulture, out var suffix) ||
                suffix <= 0)
                return new FileServerRangeResult(FileServerRangeState.Unsatisfiable, 0, 0);
            var start = Math.Max(0, length - suffix);
            return new FileServerRangeResult(FileServerRangeState.Valid, start, length - 1);
        }

        if (!long.TryParse(startText, NumberStyles.None, CultureInfo.InvariantCulture, out var from) ||
            from < 0 || from >= length)
            return new FileServerRangeResult(FileServerRangeState.Unsatisfiable, 0, 0);

        long to;
        if (endText.Length == 0)
        {
            to = length - 1;
        }
        else if (!long.TryParse(endText, NumberStyles.None, CultureInfo.InvariantCulture, out to) ||
                 to < from)
        {
            return new FileServerRangeResult(FileServerRangeState.Unsatisfiable, 0, 0);
        }

        if (to >= length)
            to = length - 1;
        return new FileServerRangeResult(FileServerRangeState.Valid, from, to);
    }

    public static string BuildETag(long length, DateTimeOffset lastWrite) =>
        $"\"{length:x}-{lastWrite.UtcTicks:x}\"";

    public static string FormatHttpDate(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("R", CultureInfo.InvariantCulture);

    public static bool TryParseHttpDate(string? value, out DateTimeOffset result)
    {
        result = default;
        return !string.IsNullOrWhiteSpace(value) &&
               DateTimeOffset.TryParseExact(value, "R", CultureInfo.InvariantCulture,
                   DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out result);
    }

    public static string BuildContentDisposition(string fileName)
    {
        var safeName = string.IsNullOrWhiteSpace(fileName) ? "download" : fileName;
        var ascii = new string(safeName
            .Select(ch => ch is >= ' ' and < (char)128 && ch != '"' && ch != '\\' ? ch : '_')
            .ToArray());
        if (ascii.Length == 0)
            ascii = "download";
        return $"attachment; filename=\"{ascii}\"; filename*=UTF-8''{Uri.EscapeDataString(safeName)}";
    }

    public static string ContentTypeFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".js" => "text/javascript; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".txt" or ".log" or ".md" => "text/plain; charset=utf-8",
        ".xml" => "application/xml; charset=utf-8",
        ".csv" => "text/csv; charset=utf-8",
        ".pdf" => "application/pdf",
        ".zip" => "application/zip",
        ".7z" => "application/x-7z-compressed",
        ".rar" => "application/vnd.rar",
        ".gz" or ".tgz" => "application/gzip",
        ".tar" => "application/x-tar",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".svg" => "image/svg+xml",
        ".ico" => "image/x-icon",
        ".bmp" => "image/bmp",
        ".mp3" => "audio/mpeg",
        ".wav" => "audio/wav",
        ".mp4" => "video/mp4",
        ".webm" => "video/webm",
        ".mkv" => "video/x-matroska",
        ".exe" or ".msi" => "application/octet-stream",
        _ => "application/octet-stream"
    };
}
