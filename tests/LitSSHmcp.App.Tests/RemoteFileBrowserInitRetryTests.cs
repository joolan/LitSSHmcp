using LitSSHmcp.App.ViewModels;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.SSH;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>
/// 回归：面板首次列目录失败（SFTP 连接池竞争 / 无 shell 权限账号）后
/// 不应永久停在 "." + 空列表。失败要保留旧列表与路径，并允许下次初始化重试。
/// </summary>
public class RemoteFileBrowserInitRetryTests
{
    /// <summary>按调用序号决定列目录结果：1=失败表示"首次失败、之后成功"。</summary>
    private sealed class FlakySshService : ISshService
    {
        private int _listCalls;
        public int FailFirstNListCalls { get; set; }
        public string? SftpHome { get; set; }
        public int ListCalls => Volatile.Read(ref _listCalls);

        /// <summary>非空时列目录调用会挂起，直到测试放行，用于确定性地构造并发重叠。</summary>
        public TaskCompletionSource? ListCallGate { get; set; }

        public Task<bool> TestConnectionAsync(SshServerConfig server, CancellationToken ct = default)
            => Task.FromResult(true);

        public Task<ConnectionProbeResult> ProbeConnectionAsync(SshServerConfig server, CancellationToken ct = default)
            => Task.FromResult(new ConnectionProbeResult { Success = true });

        public Task<CommandResult> ExecuteCommandAsync(SshServerConfig server, string command,
            CancellationToken ct = default, int timeoutSeconds = 60)
            => Task.FromResult(new CommandResult { Success = true, Output = string.Empty });

        public Task<CommandResult> ExecuteWithSudoAsync(SshServerConfig server, string command,
            CancellationToken ct = default, int timeoutSeconds = 60)
            => Task.FromResult(new CommandResult { Success = true, Output = string.Empty });

        public Task<SshShellSession> OpenShellAsync(SshServerConfig server, string terminalType, uint columns, uint rows,
            CancellationToken ct = default)
            => Task.FromException<SshShellSession>(new NotSupportedException());

        public Task<FileTransferResult> UploadFileAsync(SshServerConfig server, string localPath, string remotePath,
            IProgress<FileTransferProgress>? progress = null, CancellationToken ct = default)
            => Task.FromResult(new FileTransferResult { Success = true });

        public Task<FileTransferResult> DownloadFileAsync(SshServerConfig server, string remotePath, string localPath,
            IProgress<FileTransferProgress>? progress = null, CancellationToken ct = default)
            => Task.FromResult(new FileTransferResult { Success = true });

        public Task<RemoteFileListResult> ListRemoteFilesAsync(SshServerConfig server, string remotePath,
            CancellationToken ct = default)
            => Task.FromResult(new RemoteFileListResult { Success = true });

        public async Task<RemoteFileListResult> ListRemoteFilesSftpOnlyAsync(SshServerConfig server, string remotePath,
            CancellationToken ct = default)
        {
            var call = Interlocked.Increment(ref _listCalls);
            if (ListCallGate is { } gate)
                await gate.Task;
            if (call <= FailFirstNListCalls)
            {
                return new RemoteFileListResult
                {
                    Success = false,
                    Error = "连接竞争：SFTP 列目录超时"
                };
            }
            return new RemoteFileListResult
            {
                Success = true,
                Files = new[]
                {
                    new RemoteFileInfo { Name = "app.log", FullName = remotePath + "/app.log", Size = 10, IsDirectory = false },
                    new RemoteFileInfo { Name = "data", FullName = remotePath + "/data", IsDirectory = true }
                }
            };
        }

        public Task<string?> ResolveHomeViaSftpAsync(SshServerConfig server, CancellationToken ct = default)
            => Task.FromResult(SftpHome);

        public Task<bool> RemoteFileExistsAsync(SshServerConfig server, string remotePath, CancellationToken ct = default)
            => Task.FromResult(true);

        public Task<BatchTransferResult> DownloadBatchAsync(SshServerConfig server, IReadOnlyList<string> remotePaths,
            string localDirectory, bool recursive, int maxFiles, long maxTotalBytes,
            Func<string, bool>? overwriteResolver = null, CancellationToken ct = default,
            IProgress<BatchTransferFileProgress>? progress = null)
            => Task.FromResult(new BatchTransferResult { Success = true });

        public Task<BatchTransferResult> UploadBatchAsync(SshServerConfig server, IReadOnlyList<string> localPaths,
            string remoteDirectory, bool recursive, int maxFiles, long maxFileBytes, long maxTotalBytes,
            Func<string, bool>? overwriteResolver = null, CancellationToken ct = default,
            IProgress<BatchTransferFileProgress>? progress = null)
            => Task.FromResult(new BatchTransferResult { Success = true });

        public Task<CommandResult> ExecuteStreamingAsync(SshServerConfig server, string command,
            Action<string>? onStdout = null, Action<string>? onStderr = null, string? stdinText = null,
            CancellationToken ct = default, int timeoutSeconds = 120)
            => Task.FromResult(new CommandResult { Success = true });

        public Task<RemoteCopyResult> CopyRemoteToRemoteAsync(RemoteCopyRequest request,
            IProgress<FileTransferProgress>? progress = null, CancellationToken ct = default)
            => Task.FromResult(new RemoteCopyResult { Success = false });
    }

    private static (RemoteFileBrowserViewModel Vm, FlakySshService Ssh) Build(string? home = "/srv/app")
    {
        // 唯一 serverId：避免 UiPrefs 中残留的 lastDir 干扰初始化路径判定。
        var server = new SshServerConfig
        {
            Id = "init-retry-" + Guid.NewGuid().ToString("N"),
            Host = "gw.example.com",
            Username = "sftpuser"
        };
        var ssh = new FlakySshService { SftpHome = home };
        // 重试间隔给 0：测试不等待真实退避时间，但仍执行重试逻辑。
        var vm = new RemoteFileBrowserViewModel(server, ssh, initRetryDelaysMs: new[] { 0, 0, 0 });
        return (vm, ssh);
    }

    [Fact]
    public async Task Initialize_first_list_failure_is_auto_retried_within_one_call()
    {
        var (vm, ssh) = Build();
        ssh.FailFirstNListCalls = 1;

        // 一次初始化调用内部自动重试：启动瞬间列目录失败不应让用户看到 "." + 空列表。
        await vm.InitializeAsync();
        Assert.Equal("/srv/app", vm.CurrentPath);
        Assert.Equal(2, vm.Items.Count);
        Assert.Equal(2, ssh.ListCalls);

        // 成功后幂等：后续触发不再发起列目录
        await vm.InitializeAsync();
        Assert.Equal(2, ssh.ListCalls);
    }

    [Fact]
    public async Task Initialize_all_retries_failed_keeps_retry_opportunity()
    {
        var (vm, ssh) = Build();
        ssh.FailFirstNListCalls = int.MaxValue;

        // 首次 + 3 次重试用尽：仍未初始化，路径停在 "."、列表为空。
        await vm.InitializeAsync();
        Assert.Equal(".", vm.CurrentPath);
        Assert.Empty(vm.Items);
        Assert.Equal(4, ssh.ListCalls);

        // 竞争窗口过去后再次触发（面板重新显示）：应能重试成功。
        ssh.FailFirstNListCalls = 0;
        await vm.InitializeAsync();
        Assert.Equal("/srv/app", vm.CurrentPath);
        Assert.Equal(2, vm.Items.Count);
        Assert.Equal(5, ssh.ListCalls);
    }

    [Fact]
    public async Task Concurrent_initialize_calls_share_one_attempt()
    {
        var (vm, ssh) = Build();
        ssh.FailFirstNListCalls = int.MaxValue;
        // 用闸门把首轮初始化挂在列目录上，确保三次触发确实重叠，
        // 不受 Release/CI 上续体抢先跑完的调度时序影响。
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ssh.ListCallGate = gate;

        // Loaded / DataContextChanged / 面板显示可能同时到达，不能并发列三次目录。
        var first = vm.InitializeAsync();
        var second = vm.InitializeAsync();
        var third = vm.InitializeAsync();
        gate.SetResult();
        await Task.WhenAll(first, second, third);
        Assert.Equal(4, ssh.ListCalls);
    }

    [Fact]
    public async Task LoadAsync_failure_preserves_previous_items_and_path()
    {
        var (vm, ssh) = Build();

        // 先成功加载一次，建立基线列表与路径
        var ok = await vm.LoadAsync("/srv/app");
        Assert.True(ok);
        Assert.Equal("/srv/app", vm.CurrentPath);
        Assert.Equal(2, vm.Items.Count);

        // 让下一次列目录失败
        ssh.FailFirstNListCalls = int.MaxValue;
        var failed = await vm.LoadAsync("/other/dir");

        Assert.False(failed);
        // 失败必须保留旧列表和旧路径，而不是停在目标值 + 空列表
        Assert.Equal("/srv/app", vm.CurrentPath);
        Assert.Equal(2, vm.Items.Count);
        Assert.All(vm.Items, i => Assert.Equal("/srv/app", i.FullName[.."/srv/app".Length]));
    }

    [Fact]
    public async Task LoadAsync_returns_true_on_success()
    {
        var (vm, _) = Build();
        Assert.True(await vm.LoadAsync("/srv/app"));
        Assert.False(vm.IsBusy);
    }
}
