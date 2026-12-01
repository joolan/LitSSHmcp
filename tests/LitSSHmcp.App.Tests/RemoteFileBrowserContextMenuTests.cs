using System.IO;
using LitSSHmcp.App.ViewModels;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.SSH;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>左侧文件列表空白处（含空文件夹）右键菜单的目录级操作守门。</summary>
public class RemoteFileBrowserContextMenuTests
{
    [Fact]
    public void Blank_area_menu_keeps_directory_level_actions()
    {
        var xaml = ReadControl("RemoteFileBrowserView.xaml");
        var cs = ReadControl("RemoteFileBrowserView.xaml.cs");

        // 三个原先没有名字的菜单项必须在 XAML 中可引用
        Assert.Contains("x:Name=\"PasteMenuItem\"", xaml);
        Assert.Contains("x:Name=\"CdMenuItem\"", xaml);
        Assert.Contains("x:Name=\"OpenTrashMenuItem\"", xaml);

        // 空白处右键保留集合：新建文件 / 粘贴 / 切换到所在目录 / 打开回收站
        Assert.Contains("var keep = new HashSet<UIElement>", cs);
        Assert.Contains("NewFileMenuItem,", cs);
        Assert.Contains("PasteMenuItem,", cs);
        Assert.Contains("CdMenuItem,", cs);
        Assert.Contains("OpenTrashMenuItem", cs);
        Assert.Contains("FileList.SelectedItem = null", cs);
        Assert.Contains("element.Visibility = keep.Contains(element)", cs);
    }

    [Fact]
    public void Paste_availability_follows_clipboard_not_selection()
    {
        var cs = ReadControl("RemoteFileBrowserView.xaml.cs");
        Assert.Contains("PasteMenuItem.IsEnabled = vm?.HasClipboard == true", cs);
    }

    [Fact]
    public void Cd_falls_back_to_current_path_without_selection()
    {
        var cs = ReadControl("RemoteFileBrowserView.xaml.cs");
        Assert.Contains("vm.RequestCdToPath(vm.CurrentPath)", cs);
    }

    [Fact]
    public void RequestCdToPath_uses_given_directory_and_raises_event()
    {
        var vm = NewVm();
        string? directory = null;
        var fired = 0;
        vm.CdRequested = path => directory = path;
        vm.TerminalCommandSent += () => fired++;

        vm.RequestCdToPath("/opt/empty");

        Assert.Equal("/opt/empty", directory);
        Assert.Equal(1, fired);
        Assert.Contains("/opt/empty", vm.StatusMessage);
    }

    [Fact]
    public void RequestCdToPath_ignores_blank_path()
    {
        var vm = NewVm();
        string? directory = null;
        var fired = 0;
        vm.CdRequested = path => directory = path;
        vm.TerminalCommandSent += () => fired++;

        vm.RequestCdToPath("   ");

        Assert.Null(directory);
        Assert.Equal(0, fired);
    }

    [Fact]
    public void RequestCd_item_still_resolves_item_directory()
    {
        // 回归：原有“文件的父目录 / 目录本身”语义不因抽出 RequestCdToPath 而改变
        var vm = NewVm();
        string? directory = null;
        vm.CdRequested = path => directory = path;

        vm.RequestCd(new RemoteFileItem { Name = "a.log", FullName = "/var/log/a.log", IsDirectory = false });

        Assert.Equal("/var/log", directory);

        vm.RequestCd(new RemoteFileItem { Name = "logs", FullName = "/var/log", IsDirectory = true });

        Assert.Equal("/var/log", directory);
    }

    private static RemoteFileBrowserViewModel NewVm()
        => new(new SshServerConfig { Name = "t", Host = "127.0.0.1" }, new SshService());

    private static string ReadControl(string name)
        => File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "LitSSHmcp.App", "Controls", name));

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
