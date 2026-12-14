using System.IO;
using LitSSHmcp.Core.Services.Snapshot;
using LitSSHmcp.Core.Services.Snapshot.Collectors;
using Xunit;

namespace LitSSHmcp.Tests;

/// <summary>
/// 快照覆盖"业务服务全在 systemd --user + sudo 命令白名单"机型的解析测试：
/// user manager 9 个服务 + Linger + @reboot crontab，以及 sudo -n -l 的限定授权。
/// </summary>
public class SnapshotUserSystemdSudoTests
{
    [Fact]
    public void User_manager_parses_linger_services_and_reboot_crontab()
    {
        var sections = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["userctx"] = "USER=mydebian\nUID=1000",
            ["userstmt"] = "running",
            ["linger"] = "yes",
            ["userunits"] = string.Join("\n", new[]
            {
                "nginx-user.service loaded active running SCMC Test Nginx (反向代理)",
                "scmc-cms.service loaded active running SCMC Test App: cms",
                "scmc-cms-applets.service loaded active running SCMC Test App: cms-applets",
                "scmc-operate-task.service loaded active running SCMC Test App: operate-task",
                "scmc-uiap.service loaded active running SCMC Test App: uiap",
                "ssh-agent.socket loaded active running SSH key agent",   // 非 .service 应被忽略
                "scmc-yxch.service loaded failed failed SCMC Test App: yxch"
            }),
            ["userfiles"] = string.Join("\n", new[]
            {
                "nginx-user.service enabled enabled",
                "scmc-cms.service enabled enabled",
                "systemd-tmpfiles-clean.timer disabled disabled",   // 非 .service 应被忽略
                "ssh-agent.socket static enabled",
                "scmc-yxch.service enabled enabled"
            }),
            ["crontab"] = "@reboot sleep 20; XDG_RUNTIME_DIR=/run/user/$(id -u) systemctl --user start nginx-user 2>/dev/null || /home/mydebian/bin/ngx.sh start >/dev/null 2>&1"
        };

        var info = SystemdHealthSnapshotCollector.ParseUserManager(sections);

        Assert.True(info.Available);
        Assert.Equal("mydebian", info.User);
        Assert.Equal(1000, info.Uid);
        Assert.True(info.Linger);
        Assert.Equal("running", info.SystemState);
        Assert.Equal(6, info.Units.Count);                 // 5 running + 1 failed, socket 不计
        Assert.Contains(info.Units, u => u.Name == "nginx-user.service" && u.Active == "active");
        Assert.Contains(info.Units, u => u.Name == "scmc-yxch.service" && u.Active == "failed");
        Assert.DoesNotContain(info.Units, u => u.Name.EndsWith(".socket"));
        Assert.Equal(3, info.UnitFiles.Count);             // 3 个 .service, timer/socket 不计
        Assert.Single(info.CrontabReboot);
        Assert.Contains("systemctl --user start nginx-user", info.CrontabReboot[0]);

        var dict = info.ToDictionary();
        var summary = (Dictionary<string, object?>)dict["summary"]!;
        Assert.Equal(6, summary["total"]);
        Assert.Equal(3, summary["enabled"]);               // nginx-user + scmc-cms + scmc-yxch
        Assert.Equal(5, summary["running"]);
    }

    [Fact]
    public void User_manager_unavailable_when_no_units_and_no_state()
    {
        var sections = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["userctx"] = "USER=root\nUID=0",
            ["linger"] = "no"
        };
        var info = SystemdHealthSnapshotCollector.ParseUserManager(sections);
        Assert.False(info.Available);
        Assert.Empty(info.Units);
    }

    [Fact]
    public void Sudo_l_output_parses_scoped_wg_quick_and_systemctl_grants()
    {
        var output = string.Join("\n", new[]
        {
            "User mydebian may run the following commands on deb-host:",
            "    (root) NOPASSWD: /usr/bin/systemctl start wg-quick@wg0, /usr/bin/systemctl stop wg-quick@wg0, /usr/bin/systemctl restart wg-quick@wg0, /usr/bin/systemctl status wg-quick@wg0, /usr/bin/systemctl is-active wg-quick@wg0, /usr/bin/wg show wg0"
        });

        var grants = SudoGrantParser.Parse(output);

        Assert.Equal(6, grants.Count);
        Assert.All(grants, g =>
        {
            Assert.Equal("mydebian", g.Subject);
            Assert.Equal("root", g.RunAs);
            Assert.True(g.NoPassword);
            Assert.True(g.Scoped);
        });
        Assert.Contains(grants, g => g.Command.Contains("start wg-quick@wg0") && g.Category == "service-control" && g.Risk == "medium");
        Assert.Contains(grants, g => g.Command.Contains("status wg-quick@wg0") && g.Category == "service-read" && g.Risk == "low");
        Assert.Contains(grants, g => g.Command.Contains("wg show wg0") && g.Category == "network-read");
    }

    [Fact]
    public void Sudoers_line_parses_subject_and_full_root()
    {
        var grants = SudoGrantParser.Parse("mydebian ALL=(ALL) NOPASSWD: ALL");
        Assert.NotNull(grants);
        Assert.Single(grants);
        Assert.Equal("mydebian", grants![0].Subject);
        Assert.Equal("full-root", grants[0].Category);
        Assert.Equal("high", grants[0].Risk);
    }

    [Fact]
    public void Systemd_collector_probe_uses_non_elevated_user_commands()
    {
        var src = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "LitSSHmcp.Core", "Services", "Snapshot", "Collectors", "SystemdHealthSnapshotCollector.cs"));
        Assert.Contains("systemctl --user list-units", src);
        Assert.Contains("systemctl --user list-unit-files", src);
        Assert.Contains("context.ExecuteAsync(ProbeCommand, false, ct)", src);   // --user 必须普通账号执行
        Assert.Contains("[ -f /var/lib/systemd/linger/", src);
    }

    [Fact]
    public void Security_collector_probe_runs_sudo_n_l_as_current_user()
    {
        var src = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "LitSSHmcp.Core", "Services", "Snapshot", "Collectors", "SecurityAuditSnapshotCollector.cs"));
        Assert.Contains("sudo -n -l", src);
        Assert.Contains("context.ExecuteAsync(SudoListCommand, false, ct)", src);   // 不能被 sudo 包裹
        Assert.Contains("SudoGrantParser.Parse", src);
        Assert.Contains("sudoGrants", src);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null &&
               !File.Exists(Path.Combine(dir.FullName, "LitSSHmcp.slnx")) &&
               !File.Exists(Path.Combine(dir.FullName, "LitSSHmcp.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("repo root not found");
    }
}
