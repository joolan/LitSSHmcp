using System.IO;
using LitSSHmcp.App.Services;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>
/// 应用锁全局闸门：锁窗口存在期间所有终端输入入口必须被挡住。
/// </summary>
public class AppLockGateTests
{
    [Fact]
    public void Enter_exit_toggles_gate_and_raises_events()
    {
        var events = 0;
        AppLockGate.LockChanged += OnChanged;
        try
        {
            Assert.False(AppLockGate.IsLocked);

            AppLockGate.Enter();
            Assert.True(AppLockGate.IsLocked);
            Assert.Equal(1, events);

            // 嵌套锁定（多个锁窗口）不应提前放行
            AppLockGate.Enter();
            Assert.True(AppLockGate.IsLocked);
            Assert.Equal(1, events);

            AppLockGate.Exit();
            Assert.True(AppLockGate.IsLocked);
            Assert.Equal(1, events);

            AppLockGate.Exit();
            Assert.False(AppLockGate.IsLocked);
            Assert.Equal(2, events);
        }
        finally
        {
            while (AppLockGate.IsLocked)
                AppLockGate.Exit();
            AppLockGate.LockChanged -= OnChanged;
        }

        void OnChanged(object? sender, EventArgs args) => events++;
    }

    [Fact]
    public void Terminal_input_paths_check_app_lock_gate()
    {
        var root = FindRepoRoot();
        var terminal = File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.App", "Controls", "TerminalView.cs"))
            .Replace("\r\n", "\n");

        // 键盘 / IME / 粘贴 / 清屏 / 鼠标转发 / 聚焦输入：全部先检查闸门
        Assert.Contains("if (AppLockGate.IsLocked)", terminal, StringComparison.Ordinal);
        Assert.Contains("private void OnImePreviewKeyDown(object sender, KeyEventArgs e)\n    {\n        // 应用锁窗口存在期间", terminal, StringComparison.Ordinal);
        Assert.Contains("private void OnImeTextInput(object sender, TextCompositionEventArgs e)\n    {\n        if (AppLockGate.IsLocked)", terminal, StringComparison.Ordinal);
        Assert.Contains("private void SendMouse(int button, bool press, int row, int col, bool motion = false)\n    {\n        if (AppLockGate.IsLocked)", terminal, StringComparison.Ordinal);
        Assert.Contains("public void FocusInput()\n    {\n        if (AppLockGate.IsLocked)", terminal, StringComparison.Ordinal);
        Assert.Contains("private void Paste()\n    {\n        if (AppLockGate.IsLocked)", terminal, StringComparison.Ordinal);
    }

    [Fact]
    public void Lock_window_owns_scope_and_releases_it_on_close()
    {
        var root = FindRepoRoot();
        var code = File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.App", "Views", "AppLockWindow.xaml.cs"));
        var scope = File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.App", "Services", "AppLockWindowScope.cs"));

        Assert.Contains("_scope ??= new AppLockWindowScope(this)", code, StringComparison.Ordinal);
        Assert.Contains("Closed += (_, _) => _scope?.Dispose()", code, StringComparison.Ordinal);
        Assert.Contains("AppLockGate.Enter()", scope, StringComparison.Ordinal);
        Assert.Contains("AppLockGate.Exit()", scope, StringComparison.Ordinal);
        Assert.Contains("lockWindow.Topmost = true", scope, StringComparison.Ordinal);
        Assert.Contains("window.IsEnabled = false", scope, StringComparison.Ordinal);

        var app = File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.App", "App.xaml.cs"));
        Assert.Contains("AppLockWindowScope.DisableWindow(window)", app, StringComparison.Ordinal);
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
        throw new DirectoryNotFoundException("未找到仓库根目录(含 LitSSHmcp.slnx)");
    }
}
