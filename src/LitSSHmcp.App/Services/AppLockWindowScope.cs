using System.Windows;
using LitSSHmcp.App.Views;

namespace LitSSHmcp.App.Services;

/// <summary>
/// 应用锁窗口的生命周期守卫：锁窗口存在期间，禁用其它所有顶层窗口并置顶锁窗口。
/// 这样即使从任务栏激活 SSH 会话管理等独立窗口，也不会有控件可交互 / 可接收键盘输入。
/// </summary>
public sealed class AppLockWindowScope : IDisposable
{
    // 锁窗口创建之后才打开的窗口（后台任务等）也走这里禁用，解锁时统一恢复。
    private static readonly List<(Window Window, bool WasEnabled)> LateDisabled = new();

    private readonly Window _lockWindow;
    private readonly List<(Window Window, bool WasEnabled)> _disabled = new();
    private readonly bool _wasTopmost;
    private bool _disposed;

    public AppLockWindowScope(Window lockWindow)
    {
        _lockWindow = lockWindow;
        _wasTopmost = lockWindow.Topmost;
        AppLockGate.Enter();
        try
        {
            lockWindow.Topmost = true;
            foreach (var window in System.Windows.Application.Current?.Windows.OfType<Window>().ToList()
                     ?? new List<Window>())
                DisableWindow(window, _disabled);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>全局 Window.Loaded 处理器调用：锁定期间新建的窗口也要禁用。</summary>
    public static void DisableWindow(Window window) => DisableWindow(window, LateDisabled);

    private static void DisableWindow(Window window, List<(Window, bool)> sink)
    {
        if (!AppLockGate.IsLocked || window is AppLockWindow || !window.IsEnabled)
            return;
        sink.Add((window, true));
        window.IsEnabled = false;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        foreach (var (window, wasEnabled) in _disabled)
            Restore(window, wasEnabled);
        _disabled.Clear();

        if (!AppLockGate.IsLocked)
        {
            foreach (var (window, wasEnabled) in LateDisabled)
                Restore(window, wasEnabled);
            LateDisabled.Clear();
        }

        try { _lockWindow.Topmost = _wasTopmost; } catch { /* ignore */ }
        AppLockGate.Exit();
    }

    private static void Restore(Window window, bool wasEnabled)
    {
        try
        {
            if (window.IsLoaded)
                window.IsEnabled = wasEnabled;
        }
        catch
        {
            // 窗口已销毁：忽略
        }
    }
}
