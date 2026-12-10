using System.IO;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.SSH;
using LitSSHmcp.App.ViewModels;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>
/// 无 shell 权限账号：SFTP 文件管理初始化与列目录不得执行任何 shell 命令。
/// 日志证据：printf %s "$HOME" / ls -la 挂起占满连接池，连锁导致 SFTP 列目录全部失败。
/// </summary>
public class RemoteFileBrowserSftpOnlyTests
{
    private sealed class TrackingSshService : ISshService
    {
        public List<string> CommandLines { get; } = new();
        public int PlainListCalls { get; private set; }
        public int SftpOnlyListCalls { get; private set; }
        public int ResolveHomeViaSftpCalls { get; private set; }
        public string? SftpHome { get; set; }

        public Task<bool> TestConnectionAsync(SshServerConfig server, CancellationToken ct = default)
            => Task.FromResult(true);

        public Task<ConnectionProbeResult> ProbeConnectionAsync(SshServerConfig server, CancellationToken ct = default)
            => Task.FromResult(new ConnectionProbeResult { Success = true });

        public Task<CommandResult> ExecuteCommandAsync(SshServerConfig server, string command,
            CancellationToken ct = default, int timeoutSeconds = 60)
        {
            CommandLines.Add(command);
            return Task.FromResult(new CommandResult { Success = true, Output = string.Empty });
        }

        public Task<CommandResult> ExecuteWithSudoAsync(SshServerConfig server, string command,
            CancellationToken ct = default, int timeoutSeconds = 60)
        {
            CommandLines.Add(command);
            return Task.FromResult(new CommandResult { Success = true, Output = string.Empty });
        }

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
        {
            PlainListCalls++;
            return Task.FromResult(new RemoteFileListResult { Success = true });
        }

        public Task<RemoteFileListResult> ListRemoteFilesSftpOnlyAsync(SshServerConfig server, string remotePath,
            CancellationToken ct = default)
        {
            SftpOnlyListCalls++;
            return Task.FromResult(new RemoteFileListResult
            {
                Success = true,
                Files = new[]
                {
                    new RemoteFileInfo { Name = "app.log", FullName = "/srv/app/app.log", Size = 10, IsDirectory = false },
                    new RemoteFileInfo { Name = "data", FullName = "/srv/app/data", IsDirectory = true }
                }
            });
        }

        public Task<string?> ResolveHomeViaSftpAsync(SshServerConfig server, CancellationToken ct = default)
        {
            ResolveHomeViaSftpCalls++;
            return Task.FromResult(SftpHome);
        }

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

    private static (RemoteFileBrowserViewModel Vm, TrackingSshService Ssh) Create(
        string? sftpHome = "/srv/app", string serverId = "noshell")
    {
        var server = new SshServerConfig { Id = serverId, Host = "gw.example.com", Username = "sftpuser" };
        var ssh = new TrackingSshService { SftpHome = sftpHome };
        return (new RemoteFileBrowserViewModel(server, ssh), ssh);
    }

    [Fact]
    public async Task Initialize_uses_sftp_home_without_shell_command()
    {
        var (vm, ssh) = Create("/srv/app", "noshell-home-" + Guid.NewGuid().ToString("N"));

        await vm.InitializeAsync();

        Assert.Equal("/srv/app", vm.CurrentPath);
        Assert.Equal(1, ssh.ResolveHomeViaSftpCalls);
        Assert.Empty(ssh.CommandLines);
    }

    [Fact]
    public async Task Initialize_falls_back_to_dot_when_sftp_home_unavailable_without_shell()
    {
        var (vm, ssh) = Create(null, "noshell-nohome-" + Guid.NewGuid().ToString("N"));

        await vm.InitializeAsync();

        Assert.Equal(".", vm.CurrentPath);
        Assert.Empty(ssh.CommandLines);
    }

    [Fact]
    public async Task Load_uses_sftp_only_listing_and_never_plain_list()
    {
        var (vm, ssh) = Create();

        await vm.LoadAsync("/srv/app");

        Assert.Equal(1, ssh.SftpOnlyListCalls);
        Assert.Equal(0, ssh.PlainListCalls);
        Assert.Equal(2, vm.Items.Count);
        Assert.Empty(ssh.CommandLines);
    }

    [Fact]
    public void Source_guard_no_shell_commands_in_home_or_list_path()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "src", "LitSSHmcp.App", "ViewModels", "RemoteFileBrowserViewModel.cs")))
            root = Directory.GetParent(root)?.FullName ?? throw new DirectoryNotFoundException();

        var vmSource = File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.App", "ViewModels", "RemoteFileBrowserViewModel.cs"));
        Assert.DoesNotContain("printf %s", vmSource);
        Assert.Contains("ResolveHomeViaSftpAsync", vmSource);
        Assert.Contains("ListRemoteFilesSftpOnlyAsync", vmSource);

        var sshSource = File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.Core", "Services", "SSH", "SshService.cs"));
        var sftpOnlyStart = sshSource.IndexOf("ListRemoteFilesSftpOnlyAsync", StringComparison.Ordinal);
        Assert.True(sftpOnlyStart > 0);
        var sftpOnlyBody = sshSource.Substring(sftpOnlyStart, 2200);
        Assert.DoesNotContain("CreateCommand", sftpOnlyBody);
        Assert.DoesNotContain("EnrichOwners", sftpOnlyBody);
    }
}
