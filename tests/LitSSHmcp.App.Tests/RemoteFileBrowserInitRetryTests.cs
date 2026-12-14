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
        public int ListCalls => _listCalls;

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

        public Task<RemoteFileListResult> ListRemoteFilesSftpOnlyAsync(SshServerConfig server, string remotePath,
            CancellationToken ct = default)
        {
            _listCalls++;
            if (_listCalls <= FailFirstNListCalls)
            {
                return Task.FromResult(new RemoteFileListResult
                {
                    Success = false,
                    Error = "连接竞争：SFTP 列目录超时"
                });
            }
            return Task.FromResult(new RemoteFileListResult
            {
                Success = true,
                Files = new[]
                {
                    new RemoteFileInfo { Name = "app.log", FullName = remotePath + "/app.log", Size = 10, IsDirectory = false },
                    new RemoteFileInfo { Name = "data", FullName = remotePath + "/data", IsDirectory = true }
                }
            });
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
        return (new RemoteFileBrowserViewModel(server, ssh), ssh);
    }

    [Fact]
    public async Task Initialize_first_list_failure_is_retried_on_next_call()
    {
        var (vm, ssh) = Build();
        ssh.FailFirstNListCalls = 1;

        await vm.InitializeAsync();
        // 首次失败：路径回退到初值 "."、列表为空，且不算初始化完成
        Assert.Equal(".", vm.CurrentPath);
        Assert.Empty(vm.Items);
        Assert.Equal(1, ssh.ListCalls);

        // 面板重新显示 / 再次触发初始化：应重试并成功
        await vm.InitializeAsync();
        Assert.Equal("/srv/app", vm.CurrentPath);
        Assert.Equal(2, vm.Items.Count);
        Assert.Equal(2, ssh.ListCalls);

        // 成功后幂等：第三次不再发起列目录
        await vm.InitializeAsync();
        Assert.Equal(2, ssh.ListCalls);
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
