using System.IO;
using LitSSHmcp.App.ViewModels;
using LitSSHmcp.Core.Models;
using Xunit;

namespace LitSSHmcp.App.Tests;

public class RemoteFileBrowserDirectorySizeTests
{
    private static (RemoteFileBrowserViewModel Vm, FakeSshService Ssh) BuildVm(Func<string, string> resolver)
    {
        var ssh = new FakeSshService { OutputResolver = resolver };
        var vm = new RemoteFileBrowserViewModel(
            new SshServerConfig { Id = "s1", Name = "web-01", Host = "127.0.0.1" }, ssh);
        return (vm, ssh);
    }

    private static RemoteFileItem DirItem() => new()
    {
        Name = "data", FullName = "/data", IsDirectory = true
    };

    [Fact]
    public async Task GetDirectorySize_uses_du_bytes_and_returns_byte_count()
    {
        var (vm, ssh) = BuildVm(_ => "12345\t/data\n");

        var (bytes, error) = await vm.GetDirectorySizeAsync(DirItem());

        Assert.Equal(12345, bytes);
        Assert.Null(error);
        Assert.Single(ssh.CommandLines);
        Assert.Contains("du -sb", ssh.CommandLines[0]);
        Assert.Contains("'/data'", ssh.CommandLines[0]);
    }

    [Fact]
    public async Task GetDirectorySize_falls_back_to_du_kilobytes_when_bytes_unsupported()
    {
        var (vm, ssh) = BuildVm(cmd => cmd.Contains("-sb") ? "du: invalid option -- 'b'" : "20\t/data");

        var (bytes, error) = await vm.GetDirectorySizeAsync(DirItem());

        Assert.Equal(20 * 1024, bytes);
        Assert.Null(error);
        Assert.Equal(2, ssh.CommandLines.Count);
        Assert.Contains("du -sk", ssh.CommandLines[1]);
    }

    [Fact]
    public async Task GetDirectorySize_returns_error_when_no_usable_output()
    {
        var (vm, _) = BuildVm(_ => "du: cannot access '/data': No such file or directory");

        var (bytes, error) = await vm.GetDirectorySizeAsync(DirItem());

        Assert.Null(bytes);
        Assert.Contains("du", error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Properties_window_exposes_calculate_button_and_calls_vm()
    {
        var root = FindRepoRoot();
        var xaml = File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.App", "Views", "RemoteFilePropertiesWindow.xaml"));
        var cs = File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.App", "Views", "RemoteFilePropertiesWindow.xaml.cs"));

        Assert.Contains("x:Name=\"CalcSizeButton\"", xaml);
        Assert.Contains("Click=\"OnCalcSize\"", xaml);
        Assert.Contains("GetDirectorySizeAsync", cs);
        Assert.Contains("RemoteFileItem.FormatSize", cs);
    }

    [Fact]
    public void Download_paths_sanitize_illegal_file_names()
    {
        var root = FindRepoRoot();
        var view = File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.App", "Controls", "RemoteFileBrowserView.xaml.cs"));
        var vm = File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.App", "ViewModels", "RemoteFileBrowserViewModel.cs"));

        Assert.Contains("RemotePathGuard.SanitizeFileName(item.Name)", view);
        Assert.Contains("RemotePathGuard.SanitizeFileName(Path.GetFileName(localPath))", vm);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LitSSHmcp.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("未找到仓库根目录(缺少 LitSSHmcp.slnx)");
    }
}
