using System.Diagnostics;

namespace LitSSHmcp.App.Services;

public enum PlaintextExportGateState
{
    /// <summary>未申请（或已到期/失败次数耗尽），需重新点击「导出明文配置」。</summary>
    Idle,

    /// <summary>已申请，正在累计连续运行时间。</summary>
    Arming,

    /// <summary>已满足 RequiredUptime，处于 WindowDuration 可导出窗口。</summary>
    Window
}

/// <summary>闸门当前状态快照。</summary>
public sealed record PlaintextExportGateStatus(
    PlaintextExportGateState State,
    TimeSpan Remaining,
    int FailedAttempts,
    bool IsWindowOpen)
{
    /// <summary>剩余失败次数（窗口期内才有意义）。</summary>
    public int RemainingAttempts => Math.Max(0, PlaintextConfigExportGate.MaxFailedAttempts - FailedAttempts);

    public string DisplayText => State switch
    {
        PlaintextExportGateState.Arming =>
            $"明文导出倒计时中：剩余 {Format(Remaining)}，需连续运行满 {PlaintextConfigExportGate.RequiredUptimeLabel}（重启程序会重置）",
        PlaintextExportGateState.Window =>
            $"明文导出窗口期：剩余 {Format(Remaining)}，到期需重新申请并再等 {PlaintextConfigExportGate.RequiredUptimeLabel}；密码错误 {FailedAttempts}/{PlaintextConfigExportGate.MaxFailedAttempts} 次",
        _ => $"明文导出未申请。点击「导出明文配置…」开始 {PlaintextConfigExportGate.RequiredUptimeLabel}连续运行计时。"
    };

    private static string Format(TimeSpan value)
        => $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}";
}

/// <summary>
/// 明文配置导出的时间闸门：纯内存、进程级，不写任何状态到磁盘。
///
/// 计时以 Environment.TickCount64（系统启动以来的单调毫秒数）为准：改系统时间不会影响它，
/// 机器睡眠期间继续累计；进程退出后内存状态消失，再次申请必须重新等满 RequiredUptime。
/// 另外用 Stopwatch/QPC 作为第二单调源做回退检测，任一源出现倒退即视为被篡改并重置。
/// </summary>
public sealed class PlaintextConfigExportGate
{
    public const int MaxFailedAttempts = 5;
    public static readonly TimeSpan RequiredUptime = TimeSpan.FromHours(24);
    public static readonly TimeSpan WindowDuration = TimeSpan.FromMinutes(30);

    /// <summary>给 UI / 提示语用的 RequiredUptime 可读文本。</summary>
    public static string RequiredUptimeLabel => RequiredUptime >= TimeSpan.FromHours(1)
        ? $"{(int)RequiredUptime.TotalHours} 小时"
        : $"{(int)RequiredUptime.TotalMinutes} 分钟";

    private readonly object _gate = new();
    private readonly Func<long> _stopwatchTicks;
    private readonly Func<long> _tickCountMillis;

    private long _startStopwatchTicks;
    private long _startTickCountMillis;
    private long _lastStopwatchTicks;
    private long _lastTickCountMillis;
    private long? _windowStartMillis;
    private PlaintextExportGateState _state = PlaintextExportGateState.Idle;
    private int _failedAttempts;

    /// <summary>进程级单例：设置窗口开关、标签切换都不会重置倒计时。</summary>
    public static PlaintextConfigExportGate Default { get; } = new();

    public PlaintextConfigExportGate(Func<long>? stopwatchTicks = null, Func<long>? tickCountMillis = null)
    {
        _stopwatchTicks = stopwatchTicks ?? Stopwatch.GetTimestamp;
        _tickCountMillis = tickCountMillis ?? (() => Environment.TickCount64);
    }

    /// <summary>点击「导出明文配置」时申请；重复调用视为主动重新计时。</summary>
    public void Arm()
    {
        lock (_gate)
        {
            _startStopwatchTicks = _stopwatchTicks();
            _startTickCountMillis = _tickCountMillis();
            _lastStopwatchTicks = _startStopwatchTicks;
            _lastTickCountMillis = _startTickCountMillis;
            _windowStartMillis = null;
            _failedAttempts = 0;
            _state = PlaintextExportGateState.Arming;
        }
    }

    /// <summary>取消申请 / 到期 / 失败次数耗尽，回到未申请状态。</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _startStopwatchTicks = 0;
            _startTickCountMillis = 0;
            _lastStopwatchTicks = 0;
            _lastTickCountMillis = 0;
            _windowStartMillis = null;
            _failedAttempts = 0;
            _state = PlaintextExportGateState.Idle;
        }
    }

    public PlaintextExportGateStatus GetStatus()
    {
        lock (_gate)
        {
            Refresh();
            var remaining = _state switch
            {
                PlaintextExportGateState.Arming =>
                    RequiredUptime - ElapsedMillis(_tickCountMillis(), _startTickCountMillis),
                PlaintextExportGateState.Window when _windowStartMillis is { } started =>
                    WindowDuration - ElapsedMillis(_tickCountMillis(), started),
                _ => TimeSpan.Zero
            };
            return new PlaintextExportGateStatus(
                _state,
                remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero,
                _failedAttempts,
                _state == PlaintextExportGateState.Window);
        }
    }

    /// <summary>窗口期内密码校验成功：不结束窗口，30 分钟内可重复导出（每次仍要校验）。</summary>
    public bool Authorize()
    {
        lock (_gate)
        {
            Refresh();
            if (_state != PlaintextExportGateState.Window)
                return false;
            _failedAttempts = 0;
            return true;
        }
    }

    /// <summary>窗口期内密码校验失败。返回 true 表示已因达到 5 次而重置，需重新申请。</summary>
    public bool RecordFailure()
    {
        lock (_gate)
        {
            Refresh();
            if (_state != PlaintextExportGateState.Window)
                return false;
            _failedAttempts++;
            if (_failedAttempts < MaxFailedAttempts)
                return false;
            Reset();
            return true;
        }
    }

    private void Refresh()
    {
        if (_state == PlaintextExportGateState.Idle)
            return;

        var swNow = _stopwatchTicks();
        var tcNow = _tickCountMillis();

        // 单调源相对上次观察值倒退只可能来自篡改（或极端计数器回绕），直接重置。
        if (swNow < _lastStopwatchTicks || tcNow < _lastTickCountMillis)
        {
            Reset();
            return;
        }
        _lastStopwatchTicks = swNow;
        _lastTickCountMillis = tcNow;

        var elapsed = ElapsedMillis(tcNow, _startTickCountMillis);
        if (_state == PlaintextExportGateState.Arming && elapsed >= RequiredUptime)
        {
            _state = PlaintextExportGateState.Window;
            _windowStartMillis = tcNow;
        }
        else if (_state == PlaintextExportGateState.Window && _windowStartMillis is { } started &&
                 ElapsedMillis(tcNow, started) >= WindowDuration)
        {
            Reset();
        }
    }

    private static TimeSpan ElapsedMillis(long now, long start)
        => TimeSpan.FromMilliseconds(Math.Max(0, now - start));
}
