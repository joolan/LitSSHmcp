using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;
using LitSSHmcp.App.Services.Toolbox;
using Xunit;

namespace LitSSHmcp.App.Tests;

public class ToolboxBuiltinLauncherTests
{
    [Fact]
    public void Launcher_covers_every_registered_builtin_id()
    {
        var launcher = new ToolboxBuiltinWindowLauncher();
        foreach (var id in ToolboxBuiltinIds.All)
            Assert.Contains(id, launcher.SupportedIds);
    }

    [Fact]
    public async Task Service_registers_exactly_the_defined_builtin_ids()
    {
        var root = Path.Combine(Path.GetTempPath(), "litssh-builtin-ids-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var service = new ToolboxService(new FakeDialogService(), Path.Combine(root, "toolbox.json"));
            await service.InitializeAsync();

            var registered = service.Items
                .Where(i => i.Type == ToolboxItemType.Builtin)
                .Select(i => i.BuiltinId)
                .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var expected = ToolboxBuiltinIds.All
                .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            Assert.Equal(expected, registered);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void Unknown_id_is_not_handled()
    {
        var launcher = new ToolboxBuiltinWindowLauncher();

        Assert.False(launcher.Open("no-such-tool", null));
        Assert.DoesNotContain("no-such-tool", launcher.SupportedIds);
    }

    [Fact]
    public void Both_entry_points_delegate_to_the_shared_launcher()
    {
        var root = FindRepoRoot();
        var quick = File.ReadAllText(Path.Combine(root,
            "src", "LitSSHmcp.App", "Views", "ToolboxQuickLaunchWindow.xaml.cs"));
        var main = File.ReadAllText(Path.Combine(root,
            "src", "LitSSHmcp.App", "Views", "ToolboxView.xaml.cs"));

        // 任何入口重新硬编码 id 分支都会让新增工具再次“点了没反应”。
        Assert.Contains(".BuiltinWindows.Open(", quick);
        Assert.Contains(".BuiltinWindows.Open(", main);
        Assert.DoesNotContain("string.Equals(id,", quick);
        Assert.DoesNotContain("string.Equals(id,", main);
    }

    [Fact]
    public void Opened_builtin_window_stays_visible_and_is_tracked()
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                var launcher = new ToolboxBuiltinWindowLauncher();
                Assert.True(launcher.Open(ToolboxBuiltinIds.Certificate, null));

                var windows = (Dictionary<string, Window>)typeof(ToolboxBuiltinWindowLauncher)
                    .GetField("_windows", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(launcher)!;
                Assert.True(windows.TryGetValue(ToolboxBuiltinIds.Certificate, out var window));
                Assert.True(window!.IsVisible);

                window.Close();
                Assert.False(windows.ContainsKey(ToolboxBuiltinIds.Certificate));
            }
            catch (Exception ex) { captured = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(captured);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "LitSSHmcp.App")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("找不到仓库根目录（src/LitSSHmcp.App）");
    }
}
