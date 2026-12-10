using System;
using System.IO;
using LitSSHmcp.App.Services;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>明文导出时间闸门：RequiredUptime 倒计时 + WindowDuration 窗口 + 5 次失败重置。</summary>
public class PlaintextConfigExportGateTests
{
    [Fact]
    public void Required_uptime_is_production_24_hours()
    {
        Assert.Equal(TimeSpan.FromHours(24), PlaintextConfigExportGate.RequiredUptime);
        Assert.Equal(TimeSpan.FromMinutes(30), PlaintextConfigExportGate.WindowDuration);
        Assert.Equal("24 小时", PlaintextConfigExportGate.RequiredUptimeLabel);
    }

    [Fact]
    public void Starts_idle_and_arm_begins_required_uptime_countdown()
    {
        var (gate, advance) = Create();

        Assert.Equal(PlaintextExportGateState.Idle, gate.GetStatus().State);
        Assert.False(gate.GetStatus().IsWindowOpen);

        gate.Arm();
        var status = gate.GetStatus();

        Assert.Equal(PlaintextExportGateState.Arming, status.State);
        Assert.True(status.Remaining > TimeSpan.Zero && status.Remaining <= PlaintextConfigExportGate.RequiredUptime);
        Assert.Contains(PlaintextConfigExportGate.RequiredUptimeLabel, status.DisplayText);
    }

    [Fact]
    public void Window_opens_after_required_uptime_and_expires_after_window_duration()
    {
        var (gate, advance) = Create();
        gate.Arm();

        advance(PlaintextConfigExportGate.RequiredUptime - TimeSpan.FromMilliseconds(1));
        Assert.Equal(PlaintextExportGateState.Arming, gate.GetStatus().State);

        advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(PlaintextExportGateState.Window, gate.GetStatus().State);
        Assert.True(gate.GetStatus().IsWindowOpen);

        advance(PlaintextConfigExportGate.WindowDuration - TimeSpan.FromMilliseconds(1));
        Assert.Equal(PlaintextExportGateState.Window, gate.GetStatus().State);

        advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(PlaintextExportGateState.Idle, gate.GetStatus().State);
        Assert.False(gate.GetStatus().IsWindowOpen);
    }

    [Fact]
    public void Five_failures_reset_gate_to_idle()
    {
        var (gate, advance) = Create();
        gate.Arm();
        advance(PlaintextConfigExportGate.RequiredUptime);

        for (var i = 0; i < 4; i++)
            Assert.False(gate.RecordFailure());
        Assert.Equal(4, gate.GetStatus().FailedAttempts);

        Assert.True(gate.RecordFailure());
        Assert.Equal(PlaintextExportGateState.Idle, gate.GetStatus().State);
        Assert.False(gate.GetStatus().IsWindowOpen);
    }

    [Fact]
    public void Success_keeps_window_open_and_clears_failure_count()
    {
        var (gate, advance) = Create();
        gate.Arm();
        advance(PlaintextConfigExportGate.RequiredUptime);
        gate.RecordFailure();
        gate.RecordFailure();

        Assert.True(gate.Authorize());
        Assert.Equal(0, gate.GetStatus().FailedAttempts);
        Assert.Equal(PlaintextExportGateState.Window, gate.GetStatus().State);

        advance(TimeSpan.FromMinutes(5));
        Assert.True(gate.Authorize());
    }

    [Fact]
    public void Authorize_outside_window_is_denied()
    {
        var (gate, _) = Create();
        Assert.False(gate.Authorize());
        gate.Arm();
        Assert.False(gate.Authorize());
    }

    [Fact]
    public void Counter_going_backwards_resets_gate()
    {
        long sw = 1_000, tc = 5_000;
        var gate = new PlaintextConfigExportGate(() => sw, () => tc);
        gate.Arm();
        var requiredMillis = (long)PlaintextConfigExportGate.RequiredUptime.TotalMilliseconds;
        tc += requiredMillis;
        sw += requiredMillis * 10_000;
        Assert.Equal(PlaintextExportGateState.Window, gate.GetStatus().State);

        tc -= 1000;
        Assert.Equal(PlaintextExportGateState.Idle, gate.GetStatus().State);
    }

    [Fact]
    public void Gate_is_memory_only_and_never_reads_system_clock()
    {
        var source = File.ReadAllText(Path.Combine(FindRepoRoot(),
            "src", "LitSSHmcp.App", "Services", "PlaintextConfigExportGate.cs"));

        Assert.DoesNotContain("DateTime", source);
        Assert.DoesNotContain("File.Write", source);
        Assert.Contains("public static PlaintextConfigExportGate Default", source);
        Assert.Contains("Environment.TickCount64", source);
        Assert.Contains("Stopwatch.GetTimestamp", source);
    }

    private static (PlaintextConfigExportGate Gate, Action<TimeSpan> Advance) Create()
    {
        long sw = 1_000, tc = 5_000;
        var gate = new PlaintextConfigExportGate(() => sw, () => tc);
        return (gate, delta =>
        {
            tc += (long)delta.TotalMilliseconds;
            sw += (long)delta.TotalMilliseconds * 10_000;
        });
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
        throw new DirectoryNotFoundException("找不到仓库根目录");
    }
}
