using System.IO;
using LitSSHmcp.App.Services.Toolbox;
using LitSSHmcp.App.ViewModels;
using LitSSHmcp.Core.Services.DnsServer;
using LitSSHmcp.Core.Services.FileServer;
using LitSSHmcp.Core.Services.Proxy;
using Xunit;

namespace LitSSHmcp.App.Tests;

public class ToolboxLiveStatusTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);

    private static ToolboxServiceStatusProvider Provider(
        ProxyStatus? proxy = null,
        DnsStatus? dns = null,
        FileServerStatus? file = null,
        DateTimeOffset? now = null) =>
        new(
            () => proxy ?? ProxyStatus.Stopped(),
            () => dns ?? DnsStatus.Stopped(),
            () => file ?? FileServerStatus.Stopped(),
            () => now ?? Now);

    [Fact]
    public void Running_services_expose_endpoints_and_remaining_time()
    {
        var provider = Provider(
            proxy: ProxyStatus.Stopped() with
            {
                Running = true,
                HttpEndpoint = "127.0.0.1:1080",
                Socks5Endpoint = "127.0.0.1:1081",
                ExpiresAt = Now.AddHours(1)
            },
            dns: DnsStatus.Stopped() with
            {
                Running = true,
                UdpEndpoint = "127.0.0.1:53",
                TcpEndpoint = "127.0.0.1:53"
            },
            file: FileServerStatus.Stopped() with
            {
                Running = true,
                Endpoint = "http://127.0.0.1:8080/"
            });

        var statuses = provider.Refresh();

        Assert.Equal(3, statuses.Count);
        var proxy = statuses[ToolboxBuiltinIds.HttpProxy];
        Assert.Equal(ToolboxLiveState.Running, proxy.State);
        Assert.Equal("运行中", proxy.BadgeText);
        Assert.Contains("HTTP 127.0.0.1:1080", proxy.Detail);
        Assert.Contains("SOCKS5 127.0.0.1:1081", proxy.Detail);
        Assert.Contains("剩余 01:00:00", proxy.Detail);
        Assert.Contains("代理", proxy.ChipText);

        var dns = statuses[ToolboxBuiltinIds.DnsServer];
        Assert.Equal(ToolboxLiveState.Running, dns.State);
        Assert.Contains("UDP 127.0.0.1:53", dns.Detail);
        Assert.Contains("TCP 127.0.0.1:53", dns.Detail);
        Assert.DoesNotContain("剩余", dns.Detail);

        Assert.Equal("运行中", statuses[ToolboxBuiltinIds.FileServer].BadgeText);
        Assert.Contains("http://127.0.0.1:8080/", statuses[ToolboxBuiltinIds.FileServer].Detail);
    }

    [Fact]
    public void Expiring_and_error_services_use_distinct_states()
    {
        var provider = Provider(
            dns: DnsStatus.Stopped() with
            {
                Running = true,
                UdpEndpoint = "0.0.0.0:53",
                ExpiresAt = Now.AddMinutes(3)
            },
            file: FileServerStatus.Stopped() with
            {
                Running = true,
                Endpoint = "http://0.0.0.0:8080/",
                LastError = new string('E', 150)
            });

        var statuses = provider.Refresh();

        var dns = statuses[ToolboxBuiltinIds.DnsServer];
        Assert.Equal(ToolboxLiveState.Expiring, dns.State);
        Assert.Equal("即将到期", dns.BadgeText);
        Assert.Contains("剩余 03:00", dns.Detail);
        Assert.Contains("即将到期", dns.ChipText);

        var file = statuses[ToolboxBuiltinIds.FileServer];
        Assert.Equal(ToolboxLiveState.Error, file.State);
        Assert.Equal("异常", file.BadgeText);
        Assert.Contains("错误：", file.Detail);
        Assert.EndsWith("…", file.Detail);
        Assert.Contains("异常", file.ChipText);
    }

    [Fact]
    public void Expired_service_is_not_reported_as_running_normally()
    {
        var provider = Provider(
            proxy: ProxyStatus.Stopped() with
            {
                Running = true,
                HttpEndpoint = "127.0.0.1:1080",
                ExpiresAt = Now.AddSeconds(-5)
            });

        var status = provider.Refresh()[ToolboxBuiltinIds.HttpProxy];

        Assert.Equal(ToolboxLiveState.Expiring, status.State);
        Assert.Equal("已到期", status.BadgeText);
        Assert.Contains("已到期", status.ChipText);
    }

    [Fact]
    public void Stopped_services_are_hidden()
    {
        var statuses = Provider().Refresh();

        Assert.Equal(3, statuses.Count);
        Assert.All(statuses.Values, status =>
        {
            Assert.Equal(ToolboxLiveState.Stopped, status.State);
            Assert.False(status.IsActive);
            Assert.Equal(string.Empty, status.BadgeText);
        });
    }

    [Fact]
    public async Task View_model_applies_live_status_to_cards_and_reuses_summary_items()
    {
        var root = Path.Combine(Path.GetTempPath(), "litssh-live-status-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var service = new ToolboxService(new FakeDialogService(), Path.Combine(root, "toolbox.json"));
            await service.InitializeAsync();
            var provider = Provider(proxy: ProxyStatus.Stopped() with
            {
                Running = true,
                HttpEndpoint = "127.0.0.1:1080",
                ExpiresAt = Now.AddHours(1)
            });
            var vm = new ToolboxViewModel(service, new FakeDialogService(), statusProvider: provider);

            await vm.LoadAsync();

            var card = Assert.Single(vm.Items, i => i.Model.BuiltinId == ToolboxBuiltinIds.HttpProxy);
            Assert.True(card.HasLiveStatus);
            Assert.Equal("运行中", card.LiveBadgeText);
            Assert.Equal("Running", card.LiveStateKey);
            Assert.Contains("HTTP 127.0.0.1:1080", card.LiveDetail);
            Assert.Contains("运行状态：运行中", card.MetaToolTip);

            var other = Assert.Single(vm.Items, i => i.Model.BuiltinId == ToolboxBuiltinIds.DnsServer);
            Assert.False(other.HasLiveStatus);

            Assert.True(vm.HasRunningServices);
            var summary = Assert.Single(vm.RunningServices);
            Assert.Equal(ToolboxBuiltinIds.HttpProxy, summary.BuiltinId);
            Assert.Contains("剩余 01:00:00", summary.Detail);

            vm.RefreshLiveStatus();
            Assert.Same(summary, Assert.Single(vm.RunningServices));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void Badge_and_summary_are_wired_in_toolbox_xaml()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "LitSSHmcp.App")))
            dir = dir.Parent;
        Assert.NotNull(dir);

        var xaml = File.ReadAllText(Path.Combine(dir!.FullName,
            "src", "LitSSHmcp.App", "Views", "ToolboxView.xaml"));

        Assert.Contains("HasLiveStatus", xaml);
        Assert.Contains("LiveBadgeText", xaml);
        Assert.Contains("LiveDetail", xaml);
        Assert.Contains("RunningServices", xaml);
        Assert.Contains("OpenBuiltinStatusCommand", xaml);
    }
}
