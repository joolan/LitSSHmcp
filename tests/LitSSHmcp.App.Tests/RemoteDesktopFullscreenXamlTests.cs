using System.IO;
using System.Reflection;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>
/// 远程桌面全屏交互守门：tab 右键菜单、Popup 浮现操作栏、窗口内零重连切换，
/// 以及 VNC 顶部条 / Ctrl+Alt+Del 的脚本注入路径。
/// </summary>
public class RemoteDesktopFullscreenXamlTests
{
    private static string ReadSource(params string[] parts) =>
        File.ReadAllText(Path.Combine(FindRepoRoot(), Path.Combine(parts)));

    [Fact]
    public void Session_window_has_fullscreen_menu_and_floating_bar()
    {
        var xaml = ReadSource("src", "LitSSHmcp.App", "Views", "RemoteDesktopSessionWindow.xaml");

        Assert.Contains("Header=\"进入全屏\"", xaml);
        Assert.Contains("Click=\"OnFullscreenItem\"", xaml);
        Assert.Contains("Header=\"分离为独立窗口\"", xaml);   // 原有菜单项保持
        Assert.Contains("x:Name=\"FullscreenBar\"", xaml);     // Popup = 独立 HWND，可覆盖 airspace
        Assert.Contains("x:Name=\"TitleBarChrome\"", xaml);
        Assert.Contains("x:Name=\"TabBarChrome\"", xaml);
        Assert.Contains("x:Name=\"StatusBarChrome\"", xaml);
        Assert.Contains("Click=\"OnExitFullscreen\"", xaml);
        Assert.Contains("Click=\"OnFullscreenSendCtrlAltDel\"", xaml);
        Assert.Contains("Click=\"OnFullscreenMinimize\"", xaml);
        Assert.Contains("MouseDoubleClick=\"OnTabsMouseDoubleClick\"", xaml);
        Assert.Contains("ShowInTaskbar=\"True\"", xaml);
        Assert.Contains("PreviewKeyDown=\"OnWindowPreviewKeyDown\"", xaml);
    }

    [Fact]
    public void Tab_tooltip_shows_operation_hints_instead_of_connection_status()
    {
        var xaml = ReadSource("src", "LitSSHmcp.App", "Views", "RemoteDesktopSessionWindow.xaml");

        Assert.Contains("ToolTip=\"右键查看操作（进入全屏 / 分离为独立窗口），双击进入全屏\"", xaml);
        Assert.DoesNotContain("ToolTip=\"{Binding Status}\"", xaml);  // 不再悬浮显示连接状态
        // 连接状态仍在底部状态栏（选中标签）与全屏操作栏可读
        Assert.Contains("Text=\"{Binding SelectedSession.Status, TargetNullValue=就绪}\"", xaml);
        Assert.Contains("x:Name=\"FullscreenStatus\"", xaml);
    }

    [Fact]
    public void Fullscreen_switches_window_in_place_without_recreating_viewer()
    {
        var cs = ReadSource("src", "LitSSHmcp.App", "Views", "RemoteDesktopSessionWindow.xaml.cs");

        Assert.Contains("private void EnterFullscreen(", cs);
        Assert.Contains("private void ExitFullscreen()", cs);
        Assert.Contains("WindowStyle = WindowStyle.None", cs);
        Assert.Contains("Topmost = true", cs);
        Assert.Contains("MonitorFromWindow", cs);            // 铺满所在显示器（含任务栏）
        Assert.Contains("WindowChrome.GetWindowChrome", cs); // 全屏时移除 caption 命中测试，避免吞掉顶部鼠标
        Assert.Contains("GetCursorPos", cs);                 // 热区轮询不受 WebView2 airspace 影响
        Assert.Contains("ClearValue(UIElement.VisibilityProperty)", cs); // 恢复标签栏的 HasSessions 绑定
        Assert.Contains("关窗前恢复", cs);   // OnClosing 里先恢复，避免布局记忆全屏尺寸

        var tab = ReadSource("src", "LitSSHmcp.App", "Views", "RemoteDesktopTabView.xaml.cs");
        Assert.Contains("public void SetFullscreenChrome(bool fullscreen)", tab);
        Assert.Contains("public void SendCtrlAltDel()", tab);
    }

    [Fact]
    public void Double_click_enters_fullscreen_and_minimize_keeps_fullscreen_state()
    {
        var cs = ReadSource("src", "LitSSHmcp.App", "Views", "RemoteDesktopSessionWindow.xaml.cs");

        Assert.Contains("private void OnTabsMouseDoubleClick(", cs);
        Assert.Contains("_dragItem = null", cs);                       // 双击不启动拖拽分离
        Assert.Contains("private void OnFullscreenMinimize(", cs);
        Assert.Contains("WindowState = WindowState.Minimized", cs);
        Assert.Contains("SW_MINIMIZE", cs);                            // 无边框窗口的 Win32 兜底
        Assert.Contains("StateChanged += OnWindowStateChanged", cs);
        Assert.Contains("private void OnWindowStateChanged(", cs);

        // 最小化只是隐藏窗口，不能退出全屏（否则查看器 chrome / 窗口样式会被恢复）
        var start = cs.IndexOf("private void OnFullscreenMinimize(");
        var end = cs.IndexOf("private void OnWindowStateChanged(", start);
        Assert.True(start >= 0 && end > start, "缺少最小化或状态恢复方法");
        Assert.DoesNotContain("ExitFullscreen", cs[start..end]);
        Assert.Contains("ApplyFullscreenBounds", cs[end..]);           // 任务栏恢复后重新铺满显示器
    }

    [Fact]
    public void Vnc_chrome_and_cad_are_driven_by_script_injection()
    {
        var vnc = ReadSource("src", "LitSSHmcp.App", "Controls", "VncView.xaml.cs");
        Assert.Contains("public void SetChromeVisible(bool visible)", vnc);
        Assert.Contains("public void SendCtrlAltDel()", vnc);
        Assert.Contains("ExecuteScriptAsync", vnc);
        Assert.Contains("__litsshSendCtrlAltDel", vnc);

        var html = ReadSource("src", "LitSSHmcp.App", "Assets", "novnc", "vnc_lite.html");
        Assert.Contains("window.__litsshSendCtrlAltDel = sendCtrlAltDel", html);
        Assert.Contains("id=\"top_bar\"", html);
    }

    private static string FindRepoRoot()
    {
        var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;
        while (dir is not null && !File.Exists(Path.Combine(dir, "LitSSHmcp.slnx")))
            dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("未找到仓库根（LitSSHmcp.slnx）");
    }
}
