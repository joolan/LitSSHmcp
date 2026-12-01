using System.IO;
using LitSSHmcp.App.ViewModels;
using LitSSHmcp.Core.Models;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>文件属性中符号链接「指向」的读取行为与 UI 守门。</summary>
public class RemoteFileBrowserLinkTargetTests
{
    private static (RemoteFileBrowserViewModel Vm, FakeSshService Ssh) BuildVm(Func<string, string> resolver)
    {
        var ssh = new FakeSshService { OutputResolver = resolver };
        var vm = new RemoteFileBrowserViewModel(
            new SshServerConfig { Id = "s1", Name = "web-01", Host = "127.0.0.1" }, ssh);
        return (vm, ssh);
    }

    private static RemoteFileItem LinkItem() => new()
    {
        Name = "current", FullName = "/var/www/current", IsSymbolicLink = true
    };

    [Fact]
    public async Task GetSymbolicLinkTarget_returns_raw_target_without_rewriting_relative_path()
    {
        var (vm, ssh) = BuildVm(_ => "releases/2026-12-01\n");

        var (target, error) = await vm.GetSymbolicLinkTargetAsync(LinkItem());

        Assert.Equal("releases/2026-12-01", target);
        Assert.Null(error);
        Assert.Single(ssh.CommandLines);
        Assert.Contains("readlink --", ssh.CommandLines[0]);
        Assert.Contains("'/var/www/current'", ssh.CommandLines[0]);
    }

    [Fact]
    public async Task GetSymbolicLinkTarget_falls_back_without_double_dash_for_busybox()
    {
        var (vm, ssh) = BuildVm(cmd => cmd.Contains("--") ? "readlink: unrecognized option '--'" : "/opt/app\n");

        var (target, error) = await vm.GetSymbolicLinkTargetAsync(LinkItem());

        Assert.Equal("/opt/app", target);
        Assert.Null(error);
        Assert.Equal(2, ssh.CommandLines.Count);
        Assert.DoesNotContain("--", ssh.CommandLines[1]);
    }

    [Fact]
    public async Task GetSymbolicLinkTarget_returns_error_when_no_usable_output()
    {
        var (vm, ssh) = BuildVm(_ => string.Empty);

        var (target, error) = await vm.GetSymbolicLinkTargetAsync(LinkItem());

        Assert.Null(target);
        Assert.Contains("readlink", error!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, ssh.CommandLines.Count);
    }

    [Fact]
    public void Properties_window_shows_link_target_row_only_for_symlinks()
    {
        var root = FindRepoRoot();
        var xaml = File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.App", "Views", "RemoteFilePropertiesWindow.xaml"));
        var cs = File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.App", "Views", "RemoteFilePropertiesWindow.xaml.cs"));

        Assert.Contains("x:Name=\"LinkTargetLabel\"", xaml);
        Assert.Contains("x:Name=\"LinkTargetText\"", xaml);
        Assert.Contains("Text=\"指向:\"", xaml);

        Assert.Contains("if (item.IsSymbolicLink)", cs);
        Assert.Contains("LinkTargetText.Text = \"读取中…\"", cs);
        Assert.Contains("GetSymbolicLinkTargetAsync(_item)", cs);
        Assert.Contains("读取失败：", cs);
        Assert.Contains("Task.WhenAll(LoadAccountsAsync(), LoadLinkTargetAsync())", cs);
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
