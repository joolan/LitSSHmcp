using LitSSHmcp.Core.Services.FileServer;
using Xunit;

namespace LitSSHmcp.Tests.FileServer;

public class FileServerRangeTests
{
    [Theory]
    [InlineData("bytes=0-4", 10, 0, 4)]
    [InlineData("bytes=5-", 10, 5, 9)]
    [InlineData("bytes=-3", 10, 7, 9)]
    [InlineData("bytes=0-999", 10, 0, 9)]
    [InlineData("BYTES=2-3", 10, 2, 3)]
    public void Parses_valid_ranges(string header, long length, long start, long end)
    {
        var result = FileServerRange.Parse(header, length);
        Assert.Equal(FileServerRangeState.Valid, result.State);
        Assert.Equal(start, result.Start);
        Assert.Equal(end, result.End);
    }

    [Theory]
    [InlineData("bytes=10-", 10)]
    [InlineData("bytes=5-3", 10)]
    [InlineData("bytes=-0", 10)]
    [InlineData("bytes=abc-def", 10)]
    [InlineData("bytes=0-1", 0)]
    public void Rejects_unsatisfiable_ranges(string header, long length)
    {
        Assert.Equal(FileServerRangeState.Unsatisfiable,
            FileServerRange.Parse(header, length).State);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("items=0-4")]
    [InlineData("bytes=0-1,4-5")]
    public void Treats_other_ranges_as_full_response(string? header)
    {
        Assert.Equal(FileServerRangeState.None, FileServerRange.Parse(header, 10).State);
    }

    [Fact]
    public void Content_disposition_encodes_unicode_name()
    {
        var header = FileServerRange.BuildContentDisposition("中文 文件.txt");
        Assert.Contains("filename*=", header);
        Assert.Contains(Uri.EscapeDataString("中文 文件.txt"), header);
        Assert.Contains("attachment", header);
    }

    [Fact]
    public void Content_type_maps_common_extensions()
    {
        Assert.StartsWith("text/html", FileServerRange.ContentTypeFor("a.html"));
        Assert.Equal("application/zip", FileServerRange.ContentTypeFor("a.ZIP"));
        Assert.Equal("application/octet-stream", FileServerRange.ContentTypeFor("a.unknown"));
    }

    [Fact]
    public void ETag_is_stable_for_same_metadata()
    {
        var lastWrite = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        Assert.Equal(FileServerRange.BuildETag(123, lastWrite),
            FileServerRange.BuildETag(123, lastWrite));
        Assert.NotEqual(FileServerRange.BuildETag(123, lastWrite),
            FileServerRange.BuildETag(124, lastWrite));
    }
}
