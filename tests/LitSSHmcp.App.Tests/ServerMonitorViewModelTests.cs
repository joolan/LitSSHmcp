using System.IO;
using System.Reflection;
using LitSSHmcp.App.ViewModels;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Resource;
using Xunit;

namespace LitSSHmcp.App.Tests;

public class ServerMonitorViewModelTests
{
    [Fact]
    public async Task Refresh_parses_metrics_and_commands_invoke_callbacks()
    {
        var first = """
==OS==
PRETTY_NAME="Debian GNU/Linux 12"
==KERNEL==
6.1.0
==LOAD==
0.50 0.40 0.30 1/100 1234
==STAT==
cpu  100 0 50 850 0 0 0 0 0 0
==MEM==
              total        used        free      shared  buff/cache   available
Mem:           8000        5000        1000         100        2000        1500
Swap:          2000         500
==DISK==
/dev/sda1 104857600 89128960 15728640 85% /
==UP==
86400.00 100.00
==CPU==
8
""";
        var second = first.Replace("cpu  100 0 50 850", "cpu  200 0 100 1700");
        var calls = 0;
        var ssh = new FakeSshService
        {
            OutputResolver = _ => calls++ == 0 ? first : second
        };
        var analyzeMetrics = new List<ResourceMetric>();
        var aiMetrics = new List<ResourceMetric>();
        var viewModel = new ServerMonitorViewModel(
            new SshServerConfig { Name = "web01", Host = "127.0.0.1" },
            ssh,
            metric =>
            {
                analyzeMetrics.Add(metric);
                return Task.CompletedTask;
            },
            metric =>
            {
                aiMetrics.Add(metric);
                return Task.CompletedTask;
            });

        await StaTest.RunAsync(async () =>
        {
            await viewModel.RefreshAsync();
            await viewModel.RefreshAsync();

            Assert.Equal(15, viewModel.CpuPercent);
            Assert.Equal(62, viewModel.MemPercent);
            Assert.Equal("5000 / 8000 MB", viewModel.MemText);
            Assert.Equal(85, viewModel.DiskPercent);
            Assert.Equal("0.50 / 0.40 / 0.30", viewModel.LoadText.Replace("负载 ", string.Empty));
            Assert.Contains("1 天", viewModel.UptimeText);
            Assert.Contains("Debian", viewModel.SystemText);
            Assert.Contains("更新于", viewModel.StatusMessage);

            viewModel.AnalyzeCommand.Execute("Cpu");
            viewModel.AiAnalysisCommand.Execute("Memory");
            viewModel.AnalyzeCommand.Execute(ResourceMetric.Disk);

            Assert.Contains(ResourceMetric.Cpu, analyzeMetrics);
            Assert.Contains(ResourceMetric.Disk, analyzeMetrics);
            Assert.Contains(ResourceMetric.Memory, aiMetrics);
        });
    }

    [Fact]
    public async Task Refresh_lists_all_real_partitions_and_filters_pseudo_filesystems()
    {
        var output = """
==OS==
Debian GNU/Linux 12
==KERNEL==
6.1.0
==LOAD==
0.10 0.20 0.30 1/100 1
==STAT==
cpu  1 0 1 1 0 0 0 0 0 0
==MEM==
Mem:           1000        500        500         0          0        500
==DISK==
Filesystem 1024-blocks Used Available Capacity Mounted on
udev 8000 0 8000 0% /dev
tmpfs 1600 100 1500 7% /run
/dev/sda1 104857600 89128960 15728640 85% /
/dev/sdb1 209715200 52428800 157286400 25% /data
tmpfs 8000 0 8000 0% /dev/shm
overlay 100 50 50 50% /var/lib/docker/overlay2/abc
==UP==
100.00 1.00
==CPU==
4
""";
        var ssh = new FakeSshService { OutputResolver = _ => output };
        var viewModel = new ServerMonitorViewModel(
            new SshServerConfig { Name = "db01", Host = "127.0.0.1" }, ssh);

        await StaTest.RunAsync(async () => await viewModel.RefreshAsync());

        Assert.Equal(2, viewModel.Disks.Count);
        Assert.Equal("/", viewModel.Disks[0].Mount);
        Assert.Equal(85, viewModel.Disks[0].UsedPercent);
        Assert.Equal("/data", viewModel.Disks[1].Mount);
        Assert.Equal(25, viewModel.Disks[1].UsedPercent);
        Assert.Equal(85, viewModel.DiskPercent);
        Assert.Contains("GB", viewModel.Disks[0].DisplayText);
        Assert.Contains("/dev/sda1", viewModel.Disks[0].TooltipText);
    }

    [Fact]
    public void Monitor_collects_full_df_and_binds_disk_list()
    {
        var command = (string)typeof(ServerMonitorViewModel)
            .GetField("Command", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;
        Assert.Contains("df -P;", command);
        Assert.DoesNotContain("df -P /", command);

        var root = FindRepoRoot();
        var xaml = File.ReadAllText(Path.Combine(root,
            "src", "LitSSHmcp.App", "Views", "ServerMonitorWindow.xaml"));
        Assert.Contains("ItemsSource=\"{Binding Disks}\"", xaml);
        Assert.DoesNotContain("磁盘 (/)", xaml);
        Assert.Contains("Binding UsedPercent", xaml);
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
