namespace LitSSHmcp.App.Services;

/// <summary>
/// 应用锁全局状态。WPF 的 ShowDialog 只对 Owner 窗口生效，独立窗口（SSH 会话管理、
/// 分离终端等）仍可从任务栏激活；所有向 SSH / 本地终端发送输入的入口必须检查本标志。
/// </summary>
public static class AppLockGate
{
    private static int _lockCount;

    /// <summary>当前是否有应用锁窗口处于活动状态。</summary>
    public static bool IsLocked => Volatile.Read(ref _lockCount) > 0;

    /// <summary>锁状态变化（进入 / 退出），UI 线程触发。</summary>
    public static event EventHandler? LockChanged;

    /// <summary>进入锁定。支持嵌套（多个锁窗口共存时只在第一个 / 最后一个触发事件）。</summary>
    public static void Enter()
    {
        if (Interlocked.Increment(ref _lockCount) == 1)
            LockChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>退出锁定（必须和 <see cref="Enter"/> 成对调用）。</summary>
    public static void Exit()
    {
        if (Volatile.Read(ref _lockCount) == 0)
            return;
        if (Interlocked.Decrement(ref _lockCount) == 0)
            LockChanged?.Invoke(null, EventArgs.Empty);
    }
}
