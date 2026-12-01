using LitSSHmcp.Core.Services.Security;
using LitSSHmcp.Core.Services.SSH;
using Xunit;

namespace LitSSHmcp.Tests;

/// <summary>SFTP 下载文件名清洗：不放松安全守卫，只在落盘前把非法名转成合法名。</summary>
public class DownloadFileNameTests
{
    [Theory]
    [InlineData("2022-07-26-10:58:01-fengli.sq", "2022-07-26-10_58_01-fengli.sq")]
    [InlineData("a<b>c:d\"e|f?g*h.txt", "a_b_c_d_e_f_g_h.txt")]
    [InlineData("CON.txt", "_CON.txt")]
    [InlineData("COM1.log", "_COM1.log")]
    [InlineData("trailing. ", "trailing")]
    [InlineData("   ", "download")]
    [InlineData("", "download")]
    [InlineData("正常 文件.tar.gz", "正常 文件.tar.gz")]
    [InlineData(".hidden", ".hidden")]
    public void SanitizeFileName_produces_name_that_passes_guard(string input, string expected)
    {
        var clean = RemotePathGuard.SanitizeFileName(input);

        Assert.Equal(expected, clean);
        Assert.True(RemotePathGuard.TryFileName(clean, out var validated));
        Assert.Equal(clean, validated);
    }

    [Fact]
    public void SanitizeFileName_truncates_long_names()
    {
        var clean = RemotePathGuard.SanitizeFileName(new string('a', 300) + ".txt");

        Assert.Equal(200, clean.Length);
        Assert.True(RemotePathGuard.TryFileName(clean, out _));
    }

    [Fact]
    public void SanitizeRelativePath_cleans_every_segment_and_keeps_escape_guard()
    {
        var clean = RemotePathGuard.SanitizeRelativePath(
            "mysql.backup/fengli.backup/2022-07-26-10:58:01-fengli.sq");

        Assert.Equal("mysql.backup/fengli.backup/2022-07-26-10_58_01-fengli.sq", clean);
        Assert.True(RemotePathGuard.TryRelativePath(clean!, out _));

        Assert.Null(RemotePathGuard.SanitizeRelativePath("../evil.txt"));
        Assert.Null(RemotePathGuard.SanitizeRelativePath("a/../b"));
        Assert.Null(RemotePathGuard.SanitizeRelativePath("/opt/absolute.txt"));
    }

    [Fact]
    public void MakeUniquePath_appends_number_only_when_target_exists()
    {
        var dir = Path.Combine(Path.GetTempPath(), "litssh-unique-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var first = Path.Combine(dir, "2022-07-26-10_58_01-fengli.sq");
            var second = Path.Combine(dir, "2022-07-26-10_58_01-fengli (1).sq");
            var third = Path.Combine(dir, "2022-07-26-10_58_01-fengli (2).sq");

            Assert.Equal(first, SshService.MakeUniquePath(first));
            File.WriteAllText(first, "x");
            Assert.Equal(second, SshService.MakeUniquePath(first));
            File.WriteAllText(second, "x");
            Assert.Equal(third, SshService.MakeUniquePath(first));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
