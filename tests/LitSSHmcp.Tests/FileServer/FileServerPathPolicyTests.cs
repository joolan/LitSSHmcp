using System.IO;
using LitSSHmcp.Core.Services.FileServer;
using Xunit;

namespace LitSSHmcp.Tests.FileServer;

public class FileServerPathPolicyTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "litssh-fs-root");

    [Theory]
    [InlineData("a.txt", "a.txt")]
    [InlineData("sub/a.txt", "sub/a.txt")]
    [InlineData("sub\\a.txt", "sub/a.txt")]
    [InlineData("/sub/a.txt", "sub/a.txt")]
    [InlineData("sub/./a.txt", "sub/a.txt")]
    public void Resolves_normal_paths(string input, string expected)
    {
        var result = FileServerPathPolicy.TryResolve(Root, input, allowRoot: false);
        Assert.True(result.Success, result.Error);
        Assert.Equal(expected, result.RelativePath);
        Assert.True(FileServerPathPolicy.IsUnderRoot(Root, result.FullPath));
    }

    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("sub/../../secret.txt")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("C:\\Windows\\win.ini")]
    [InlineData("//server/share/file.txt")]
    [InlineData("sub:stream.txt")]
    [InlineData("CON")]
    [InlineData("sub/aux.txt")]
    [InlineData("trailing.")]
    [InlineData("trailing ")]
    [InlineData(".litssh-tmp/a.txt")]
    [InlineData(".LITSSH-TMP/sub/b.txt")]
    public void Rejects_escape_and_windows_special_names(string input)
    {
        var result = FileServerPathPolicy.TryResolve(Root, input, allowRoot: false);
        Assert.False(result.Success);
    }

    [Fact]
    public void Root_only_allowed_when_requested()
    {
        Assert.True(FileServerPathPolicy.TryResolve(Root, "", allowRoot: true).Success);
        Assert.False(FileServerPathPolicy.TryResolve(Root, "", allowRoot: false).Success);
    }

    [Fact]
    public void IsUnderRoot_uses_separator_boundary()
    {
        Assert.True(FileServerPathPolicy.IsUnderRoot(@"C:\share", @"C:\share\a.txt"));
        Assert.True(FileServerPathPolicy.IsUnderRoot(@"C:\share", @"C:\share"));
        Assert.False(FileServerPathPolicy.IsUnderRoot(@"C:\share", @"C:\share-evil\a.txt"));
        Assert.False(FileServerPathPolicy.IsUnderRoot(@"C:\share", @"C:\other\a.txt"));
    }

    [Fact]
    public void IsUnderRoot_supports_drive_root()
    {
        var driveRoot = Path.GetPathRoot(Path.GetTempPath());
        Assert.NotNull(driveRoot);
        Assert.True(FileServerPathPolicy.IsUnderRoot(driveRoot!, Path.Combine(driveRoot!, "a.txt")));
        Assert.True(FileServerPathPolicy.TryResolve(driveRoot!, "a.txt").Success);
    }
}
