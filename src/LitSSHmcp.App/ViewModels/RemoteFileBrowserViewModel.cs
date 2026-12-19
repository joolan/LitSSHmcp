using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using LitSSHmcp.App.Services;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Security;
using LitSSHmcp.Core.Services.SSH;

namespace LitSSHmcp.App.ViewModels;

/// <summary>
/// 远程文件浏览器（SFTP）：目录导航、上传/下载（支持文件夹）、新建/重命名/删除、编辑并回传。
/// 与交互式终端共用一个服务器的连接信息，但文件操作走独立的 SFTP 连接。
/// </summary>
public sealed class RemoteFileBrowserViewModel : INotifyPropertyChanged
{
    private readonly ISshService _ssh;
    private readonly SshServerConfig _server;
    private readonly IUserDialogService _dialogs;
    private bool _initialized;
    private readonly object _initGate = new();
    private Task? _initializeTask;
    private readonly IReadOnlyList<int> _initRetryDelaysMs;

    private FileSystemWatcher? _editWatch;
    private string? _editLocalPath;
    private string? _editRemotePath;
    private CancellationTokenSource? _editDebounce;
    private readonly string _editTempScope = Guid.NewGuid().ToString("N")[..8];

    /// <summary>默认重试间隔（毫秒）：覆盖启动瞬间 SSH 终端 shell 与文件面板抢 SFTP 连接的竞争窗口。</summary>
    private static readonly int[] DefaultInitRetryDelaysMs = [200, 450, 900];

    /// <param name="initRetryDelaysMs">初始化列目录失败后的重试间隔；测试可传空数组关闭等待。</param>
    public RemoteFileBrowserViewModel(SshServerConfig server, ISshService ssh,
        IUserDialogService? dialogs = null, IReadOnlyList<int>? initRetryDelaysMs = null)
    {
        _server = server;
        _ssh = ssh;
        _dialogs = dialogs ?? new UserDialogService();
        _initRetryDelaysMs = initRetryDelaysMs ?? DefaultInitRetryDelaysMs;
        Trash = new RemoteTrashService(server, ssh);
        CurrentPath = ".";
    }

    public SshServerConfig Server => _server;
    public ISshService SshService => _ssh;
    public RemoteTrashService Trash { get; }

    public ObservableCollection<RemoteFileItem> Items { get; } = new();

    private RemoteFileItem? _selectedItem;
    public RemoteFileItem? SelectedItem
    {
        get => _selectedItem;
        set { _selectedItem = value; OnPropertyChanged(); }
    }

    private IReadOnlyList<RemoteFileItem> _selectedItems = Array.Empty<RemoteFileItem>();

    /// <summary>当前多选项（由视图在 SelectionChanged 时回写；供"远程互传"等读取）。</summary>
    public IReadOnlyList<RemoteFileItem> SelectedItems
    {
        get => _selectedItems;
        set { _selectedItems = value; OnPropertyChanged(); }
    }

    private string _currentPath = ".";
    public string CurrentPath
    {
        get => _currentPath;
        set { _currentPath = value; OnPropertyChanged(); }
    }

    private string _statusMessage = string.Empty;
    public string StatusMessage
    {
        get => _statusMessage;
        set { _statusMessage = value; OnPropertyChanged(); }
    }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set { _isBusy = value; OnPropertyChanged(); }
    }

    private bool _isTransferring;
    /// <summary>上传/下载进行中（用于进度条显示）。</summary>
    public bool IsTransferring
    {
        get => _isTransferring;
        set { _isTransferring = value; OnPropertyChanged(); }
    }

    private bool _isTransferIndeterminate;
    /// <summary>批量/目录传输没有单文件进度时显示不确定进度。</summary>
    public bool IsTransferIndeterminate
    {
        get => _isTransferIndeterminate;
        set { _isTransferIndeterminate = value; OnPropertyChanged(); }
    }

    private double _transferProgress;
    /// <summary>单文件传输进度 0-100。</summary>
    public double TransferProgress
    {
        get => _transferProgress;
        set { _transferProgress = value; OnPropertyChanged(); }
    }

    private string PathKey => "ssh.files.lastdir." + _server.Id;

    /// <summary>
    /// 首次打开：优先上次目录，其次用户 home（避免因权限打不开根目录）。
    /// Loaded / DataContextChanged / 面板显示可能同时触发，这里合并为同一初始化任务，
    /// 并对首次列目录失败（启动瞬间终端 shell 与文件面板抢 SFTP 连接）做有限退避重试。
    /// </summary>
    public Task InitializeAsync()
    {
        lock (_initGate)
        {
            if (_initialized)
                return Task.CompletedTask;
            if (_initializeTask is { IsCompleted: false })
                return _initializeTask;

            // 先在锁内占位（未完成任务），再异步启动初始化主体：
            // 否则核心逻辑可能在占位赋值前完成并在 finally 清空占位，
            // 导致并发的 Loaded / DataContextChanged / 面板显示各自发起一轮重试。
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _initializeTask = tcs.Task;
            _ = RunInitializeAsync(tcs);
            return tcs.Task;
        }
    }

    private async Task RunInitializeAsync(TaskCompletionSource tcs)
    {
        try
        {
            // 让出调用线程：保证 InitializeAsync 先返回占位任务并释放锁。
            await Task.Yield();
            await InitializeCoreAsync();
            tcs.TrySetResult();
        }
        catch (OperationCanceledException ex)
        {
            tcs.TrySetCanceled(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            tcs.TrySetException(ex);
        }
        finally
        {
            lock (_initGate)
            {
                // 仅清空本轮占位，避免误清后续尝试的任务。
                if (ReferenceEquals(_initializeTask, tcs.Task))
                    _initializeTask = null;
            }
        }
    }

    private async Task InitializeCoreAsync()
    {
        var maxAttempts = _initRetryDelaysMs.Count + 1;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            var saved = UiPrefs.GetString(PathKey, string.Empty);
            var target = string.IsNullOrWhiteSpace(saved) ? await ResolveHomeAsync() : saved;
            var ok = await LoadAsync(target);
            if (ok)
            {
                _initialized = true;
                return;
            }

            // 只有真正加载成功才算初始化完成；失败则退避重试，覆盖连接竞争窗口。
            if (attempt < _initRetryDelaysMs.Count)
            {
                StatusMessage = $"读取失败，正在重试（{attempt + 1}/{_initRetryDelaysMs.Count}）…";
                var delay = _initRetryDelaysMs[attempt];
                if (delay > 0)
                    await Task.Delay(delay);
            }
        }
        // 全部重试仍失败：占位在 RunInitializeAsync 的 finally 清空，保留下次触发自愈的机会。
    }

    private async Task<string> ResolveHomeAsync()
    {
        // 优先用纯 SFTP 解析：无 shell 权限账号执行 printf 会挂起到超时，
        // 占住连接池后连锁导致后续列目录全部失败。SFTP 解析失败回退 "."。
        try
        {
            var home = await _ssh.ResolveHomeViaSftpAsync(_server);
            if (!string.IsNullOrWhiteSpace(home) && home!.StartsWith('/'))
                return home!;
        }
        catch
        {
            // 忽略，回退 "."
        }
        return ".";
    }

    /// <summary>加载目录；返回是否成功。失败时保留原列表与原路径，便于重试与自愈。</summary>
    public async Task<bool> LoadAsync(string? path = null)
    {
        var previousPath = CurrentPath;
        if (!string.IsNullOrWhiteSpace(path))
            CurrentPath = path!;

        IsBusy = true;
        StatusMessage = "读取中…";
        try
        {
            // 文件管理全程走纯 SFTP：不执行 ls 补属主、失败不回退 shell exec，
            // 避免无 shell 权限账号的挂起命令占满连接池。
            var result = await _ssh.ListRemoteFilesSftpOnlyAsync(_server, CurrentPath);
            if (!result.Success)
            {
                // 列目录失败（连接竞争/超时）时不要把列表清空、也不要把路径停在
                // 目标值（尤其 home 解析失败回退的 "."），否则界面会显示 ". + 空列表"。
                CurrentPath = previousPath;
                StatusMessage = "读取失败: " + result.Error;
                return false;
            }

            var loaded = result.Files
                .OrderByDescending(f => f.IsDirectory)
                .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .Select(f => new RemoteFileItem
                {
                    Name = f.Name,
                    FullName = f.FullName,
                    IsDirectory = f.IsDirectory,
                    IsSymbolicLink = f.IsSymbolicLink,
                    Size = f.Size,
                    LastModified = f.LastModified,
                    Permissions = f.Permissions,
                    Owner = f.Owner
                })
                .ToList();

            Items.Clear();
            foreach (var item in loaded)
                Items.Add(item);

            StatusMessage = result.Truncated ? $"{Items.Count} 项（已截断）" : $"{Items.Count} 项";
            UiPrefs.SetString(PathKey, CurrentPath);
            return true;
        }
        catch (Exception ex)
        {
            CurrentPath = previousPath;
            StatusMessage = "读取失败: " + ex.Message;
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public Task GoUpAsync() => LoadAsync(ParentOf(CurrentPath));

    public async Task NewFolderAsync(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return;
        var target = JoinPath(CurrentPath, name);
        await RunCommandAsync($"mkdir -p -- {Quote(target)}", $"已新建文件夹: {name}");
        await LoadAsync();
    }

    public async Task RenameAsync(RemoteFileItem item, string newName)
    {
        if (string.IsNullOrWhiteSpace(newName))
            return;
        var target = JoinPath(CurrentPath, newName);
        await RunCommandAsync($"mv -- {Quote(item.FullName)} {Quote(target)}", $"已重命名: {item.Name} → {newName}");
        await LoadAsync();
    }

    /// <summary>删除到远程回收站；回收站未清空前不会释放空间。</summary>
    public async Task DeleteAsync(IReadOnlyList<RemoteFileItem> items)
    {
        if (items.Count == 0)
            return;

        var result = await Trash.MoveToTrashAsync(items);
        await LoadAsync();
        StatusMessage = result.Errors.Count == 0
            ? $"已将 {result.Moved} 项移到回收站；清空回收站前不会释放空间。"
            : $"已移入回收站 {result.Moved} 项，失败 {result.Errors.Count} 项：" + string.Join("；", result.Errors);
    }

    /// <summary>
    /// 上传本地文件/文件夹（递归）到当前目录。
    /// 单个大文件走 UploadFileAsync（带进度、无 512MB 单文件限制，与 SFTP 文件管理一致）；
    /// 多文件/目录走 UploadBatchAsync（有单文件/总量保护），失败时给出具体原因。
    /// </summary>
    public async Task UploadPathsAsync(IEnumerable<string> localPaths)
    {
        var paths = localPaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (paths.Count == 0)
            return;
        if (IsBusy)
            return;

        IsBusy = true;
        IsTransferring = true;
        TransferProgress = 0;
        IsTransferIndeterminate = false;
        string? resultMessage = null;
        try
        {
            if (paths.Count == 1 && File.Exists(paths[0]))
            {
                resultMessage = await UploadSingleFileAsync(paths[0]);
                return;
            }

            IsTransferIndeterminate = true;
            StatusMessage = $"上传中（{paths.Count} 项，文件夹会递归）…";
            var result = await _ssh.UploadBatchAsync(_server, paths, CurrentPath,
                recursive: true, maxFiles: 5000, maxFileBytes: 512L * 1024 * 1024, maxTotalBytes: 2L * 1024 * 1024 * 1024);

            var firstError = result.Files.FirstOrDefault(f => !f.Success)?.Error;
            var reason = firstError ?? result.Error;
            resultMessage = result.Success
                ? $"已上传 {result.Succeeded} 项"
                  + (result.Failed > 0 ? $"，失败 {result.Failed} 项" + (reason is null ? string.Empty : $"（{reason}）") : string.Empty)
                  + (result.Truncated ? "；文件数/总量达到上限" : string.Empty)
                : "上传失败：" + (reason ?? "未知错误");
        }
        catch (Exception ex)
        {
            resultMessage = "上传失败: " + ex.Message;
        }
        finally
        {
            IsTransferring = false;
            IsTransferIndeterminate = false;
            TransferProgress = 0;
            IsBusy = false;
            await LoadAsync();
            // LoadAsync 会把状态改成“N 项”，这里恢复上传结果，避免失败原因被刷新覆盖。
            if (!string.IsNullOrWhiteSpace(resultMessage))
                StatusMessage = resultMessage;
        }
    }

    /// <summary>单文件上传：带进度，避免大文件看起来“没反应”；不施加 512MB 单文件上限。</summary>
    private async Task<string> UploadSingleFileAsync(string localPath)
    {
        var info = new FileInfo(localPath);
        var remote = JoinPath(CurrentPath, info.Name);
        IsTransferIndeterminate = false;
        TransferProgress = 0;
        StatusMessage = $"上传中: {info.Name}（{FormatSize(info.Length)}）…";

        long lastReportTicks = 0;
        var progress = new Progress<FileTransferProgress>(p =>
        {
            TransferProgress = p.Percentage;
            var now = DateTime.UtcNow.Ticks;
            if (now - lastReportTicks < TimeSpan.FromMilliseconds(200).Ticks && p.Percentage < 100)
                return;
            lastReportTicks = now;
            SetStatus($"上传中: {info.Name} {p.Percentage:F0}%（{FormatSize(p.BytesTransferred)} / {FormatSize(p.TotalBytes)}）");
        });

        var result = await _ssh.UploadFileAsync(_server, localPath, remote, progress);
        TransferProgress = result.Success ? 100 : 0;
        return result.Success
            ? $"已上传: {info.Name}（{FormatSize(result.BytesTransferred)}）"
            : "上传失败: " + result.Message;
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024L * 1024 => $"{bytes / 1024.0:F1} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:F1} MB",
        _ => $"{bytes / 1024.0 / 1024 / 1024:F2} GB"
    };

    /// <summary>
    /// 在远端统计目录大小：优先 GNU du -sb（字节），不支持时回退 du -sk（KB×1024）。
    /// 单条命令 30 秒超时；失败返回错误文案交给 UI 展示，不抛异常。
    /// </summary>
    public async Task<(long? Bytes, string? Error)> GetDirectorySizeAsync(RemoteFileItem item)
    {
        var target = Quote(item.FullName);
        var commands = new[] { $"du -sb -- {target}", $"du -sk -- {target}" };
        for (var i = 0; i < commands.Length; i++)
        {
            try
            {
                var result = await _ssh.ExecuteCommandAsync(_server, commands[i], timeoutSeconds: 30);
                if (!result.Success || string.IsNullOrWhiteSpace(result.Output))
                    continue;

                var firstLine = result.Output.Replace("\r\n", "\n").Split('\n')[0].Trim();
                var number = firstLine.Split(new[] { ' ', '\t' }, 2, StringSplitOptions.RemoveEmptyEntries)[0];
                if (long.TryParse(number, out var value) && value >= 0)
                    return (i == 0 ? value : value * 1024, null);
            }
            catch
            {
                // 命令异常/超时：尝试下一种 du 写法
            }
        }
        return (null, "远端 du 不可用或超时");
    }

    /// <summary>
    /// 读取符号链接指向的原始路径：优先 readlink --，busybox 不支持 -- 时回退不带 --。
    /// 单条命令 30 秒超时；失败返回错误文案交给 UI 展示，不抛异常。
    /// 保留 readlink 的原始输出（相对路径不改写），仅去掉行尾换行。
    /// </summary>
    public async Task<(string? Target, string? Error)> GetSymbolicLinkTargetAsync(RemoteFileItem item)
    {
        var target = Quote(item.FullName);
        var commands = new[] { $"readlink -- {target}", $"readlink {target}" };
        for (var i = 0; i < commands.Length; i++)
        {
            try
            {
                var result = await _ssh.ExecuteCommandAsync(_server, commands[i], timeoutSeconds: 30);
                if (!result.Success)
                    continue;
                var value = result.Output.TrimEnd('\r', '\n');
                // 某些 readlink 实现不支持 -- 时仍以 0 退出并把错误写到 stdout，
                // 这种输出不能当成链接目标，继续尝试不带 -- 的写法。
                if (!string.IsNullOrWhiteSpace(value) &&
                    !value.StartsWith("readlink: ", StringComparison.OrdinalIgnoreCase))
                    return (value, null);
            }
            catch
            {
                // 命令异常/超时：尝试下一种 readlink 写法
            }
        }
        return (null, "远端 readlink 不可用、超时或链接无目标");
    }

    public async Task DownloadAsync(RemoteFileItem item, string localPath)
    {
        // 保存对话框允许手输非法字符，落盘前再清洗一次文件名（目录部分不动）。
        var directory = Path.GetDirectoryName(localPath);
        var fileName = RemotePathGuard.SanitizeFileName(Path.GetFileName(localPath));
        localPath = string.IsNullOrEmpty(directory) ? fileName : Path.Combine(directory, fileName);

        IsBusy = true;
        StatusMessage = $"下载中: {item.Name}…";
        try
        {
            var result = await _ssh.DownloadFileAsync(_server, item.FullName, localPath);
            StatusMessage = result.Success ? $"已下载: {localPath}" : "下载失败: " + result.Message;
        }
        catch (Exception ex)
        {
            StatusMessage = "下载失败: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>批量下载所选（含文件夹，递归）到本地目录。</summary>
    public async Task<bool> DownloadToDirectoryAsync(IReadOnlyList<RemoteFileItem> items, string localDirectory)
    {
        if (items.Count == 0)
            return false;
        if (IsBusy)
            return false;

        IsBusy = true;
        StatusMessage = $"下载 {items.Count} 项…";
        try
        {
            var result = await _ssh.DownloadBatchAsync(_server, items.Select(i => i.FullName).ToList(), localDirectory,
                recursive: true, maxFiles: 5000, maxTotalBytes: 2L * 1024 * 1024 * 1024);
            StatusMessage = result.Success
                ? $"已下载 {result.Succeeded} 项" + (result.Failed > 0 ? $"，失败 {result.Failed}" : string.Empty)
                : "下载失败: " + result.Error;
            return result.Success && result.Succeeded > 0;
        }
        catch (Exception ex)
        {
            StatusMessage = "下载失败: " + ex.Message;
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ---- 复制 / 剪切 / 粘贴 ----

    private readonly List<string> _clipboard = new();
    private bool _clipboardCut;

    public bool HasClipboard => _clipboard.Count > 0;

    /// <summary>请求在终端中 cd 到某目录（由终端标签注入）。</summary>
    public Action<string>? CdRequested { get; set; }

    /// <summary>向右侧终端发送命令；返回 null 表示已发送，否则为不可发送的原因（未连接 / 终端忙等）。</summary>
    public Func<string, string?>? TerminalCommandSender { get; set; }

    /// <summary>命令成功写入终端后触发，供终端标签把键盘焦点移回终端。</summary>
    public event Action? TerminalCommandSent;

    /// <summary>把拼好的日志命令发送到右侧终端（终端须处于空闲提示符）。</summary>
    public string? SendTerminalCommand(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return "命令为空。";

        var sender = TerminalCommandSender;
        if (sender is null)
            return "当前会话未连接交互式终端，无法发送命令。";

        var error = sender(command);
        if (error is null)
        {
            StatusMessage = "已发送到终端: " + command;
            TerminalCommandSent?.Invoke();
        }
        return error;
    }

    /// <summary>切换到该项所在目录（目录本身 / 文件的父目录）并在终端执行 cd。</summary>
    public void RequestCd(RemoteFileItem item)
    {
        var dir = item.IsDirectory ? item.FullName : ParentOf(item.FullName);
        RequestCdToPath(dir);
    }

    /// <summary>切换到指定目录并在终端执行 cd（空白处 / 空目录右键时用当前目录）。</summary>
    public void RequestCdToPath(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
            return;
        if (CdRequested is { } cd)
        {
            cd(dir);
            TerminalCommandSent?.Invoke();
        }
        StatusMessage = $"已在终端切换目录: {dir}";
    }

    public void CopyItems(IEnumerable<RemoteFileItem> items)
    {
        _clipboard.Clear();
        _clipboard.AddRange(items.Select(i => i.FullName));
        _clipboardCut = false;
        StatusMessage = $"已复制 {_clipboard.Count} 项到剪贴板";
    }

    public void CutItems(IEnumerable<RemoteFileItem> items)
    {
        _clipboard.Clear();
        _clipboard.AddRange(items.Select(i => i.FullName));
        _clipboardCut = true;
        StatusMessage = $"已剪切 {_clipboard.Count} 项";
    }

    public async Task PasteAsync()
    {
        if (_clipboard.Count == 0)
        {
            StatusMessage = "剪贴板为空";
            return;
        }
        if (IsBusy)
            return;

        var jobs = new List<(string Source, string Target, bool Conflict)>();
        foreach (var source in _clipboard)
        {
            var name = BaseName(source);
            var parent = ParentOf(source);
            var sameDir = string.Equals(parent, CurrentPath, StringComparison.Ordinal);

            if (sameDir && !_clipboardCut)
                continue; // 复制到原目录会产生嵌套，跳过
            if (sameDir && _clipboardCut)
                continue; // 剪切到原目录无意义

            var target = JoinPath(CurrentPath, name);
            var conflict = Items.Any(i => string.Equals(i.Name, name, StringComparison.Ordinal));
            jobs.Add((source, target, conflict));
        }

        if (jobs.Count == 0)
        {
            StatusMessage = "无需粘贴（与原目录相同）";
            return;
        }

        var conflicts = jobs.Count(j => j.Conflict);
        var overwrite = false;
        if (conflicts > 0)
        {
            overwrite = _dialogs.Confirm(
                $"目标目录已存在 {conflicts} 个同名文件/文件夹，是否覆盖？", "粘贴");
        }

        var commands = new List<string>();
        foreach (var (source, target, conflict) in jobs)
        {
            if (conflict && !overwrite)
                continue;
            var prefix = conflict ? $"rm -rf -- {Quote(target)} && " : string.Empty;
            commands.Add(_clipboardCut
                ? $"{prefix}mv -- {Quote(source)} {Quote(target)}"
                : $"{prefix}cp -a -- {Quote(source)} {Quote(target)}");
        }

        if (commands.Count == 0)
        {
            StatusMessage = "已取消粘贴";
            return;
        }

        await RunCommandAsync(string.Join(" && ", commands), _clipboardCut ? "已剪切粘贴" : "已复制粘贴");
        if (_clipboardCut)
            _clipboard.Clear();
        await LoadAsync();
    }

    /// <summary>应用权限（chmod）与属主/属组（chown）；返回是否成功。</summary>
    public async Task<bool> ApplyPermissionsAsync(RemoteFileItem item, string mode, string? owner, string? group, bool recursive)
    {
        var commands = new List<string>();
        var flag = recursive ? "-R " : string.Empty;

        if (!string.IsNullOrWhiteSpace(mode))
        {
            if (!IsValidMode(mode))
            {
                StatusMessage = "权限格式应为 3~4 位八进制（如 755 / 644）";
                return false;
            }
            commands.Add($"chmod {flag}{Quote(mode.Trim())} {Quote(item.FullName)}");
        }

        if (!string.IsNullOrWhiteSpace(owner))
        {
            var ownerGroup = owner.Trim() + (string.IsNullOrWhiteSpace(group) ? string.Empty : ":" + group.Trim());
            commands.Add($"chown {flag}{Quote(ownerGroup)} {Quote(item.FullName)}");
        }

        if (commands.Count == 0)
        {
            StatusMessage = "没有需要修改的属性";
            return false;
        }

        IsBusy = true;
        try
        {
            var result = await _ssh.ExecuteCommandAsync(_server, string.Join(" && ", commands), timeoutSeconds: 30);
            if (result.Success)
            {
                StatusMessage = "属性已更新";
                await LoadAsync();
                return true;
            }

            StatusMessage = "修改失败: " + (string.IsNullOrEmpty(result.Error) ? result.Output : result.Error);
            return false;
        }
        catch (Exception ex)
        {
            StatusMessage = "修改失败: " + ex.Message;
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>读取服务器上的真实账号/用户组名（属主下拉用）。</summary>
    public async Task<(List<string> Users, List<string> Groups)> LoadAccountsAsync()
    {
        var users = new List<string>();
        var groups = new List<string>();
        try
        {
            users = await ReadNamesAsync("getent passwd | cut -d: -f1", "cut -d: -f1 /etc/passwd");
            groups = await ReadNamesAsync("getent group | cut -d: -f1", "cut -d: -f1 /etc/group");
        }
        catch
        {
            // 读取失败：返回空列表
        }
        return (users, groups);
    }

    private async Task<List<string>> ReadNamesAsync(string primary, string fallback)
    {
        var result = await _ssh.ExecuteCommandAsync(_server, primary, timeoutSeconds: 15);
        var names = ParseNames(result.Success ? result.Output : string.Empty);
        if (names.Count == 0)
        {
            var fallbackResult = await _ssh.ExecuteCommandAsync(_server, fallback, timeoutSeconds: 15);
            names = ParseNames(fallbackResult.Success ? fallbackResult.Output : string.Empty);
        }
        return names;
    }

    private static List<string> ParseNames(string output)
        => output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

    private static bool IsValidMode(string mode)
        => mode.Trim().Length is 3 or 4 && mode.Trim().All(c => c >= '0' && c <= '7');

    private static string BaseName(string path)
    {
        var trimmed = path.TrimEnd('/');
        var idx = trimmed.LastIndexOf('/');
        return idx >= 0 ? trimmed[(idx + 1)..] : trimmed;
    }

    /// <summary>检查服务器是否安装了某命令（command -v）。</summary>
    public async Task<bool> HasCommandAsync(string command)
    {
        try
        {
            var result = await _ssh.ExecuteCommandAsync(_server, $"command -v {command}");
            return result.Success && !string.IsNullOrWhiteSpace(result.Output);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>压缩所选文件/文件夹（.zip 用 zip，.tar.gz/.tgz 用 tar）。返回是否成功。</summary>
    public async Task<(bool Ok, string Message)> CompressAsync(IReadOnlyList<RemoteFileItem> items, string archiveName)
    {
        if (items.Count == 0)
            return (false, "请先选择要压缩的文件/文件夹");
        if (string.IsNullOrWhiteSpace(archiveName))
            return (false, "请输入压缩文件名");

        var name = archiveName.Trim();
        var isZip = name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        var isTar = name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase);
        if (!isZip && !isTar)
        {
            name += ".zip";
            isZip = true;
        }

        if (Items.Any(i => string.Equals(i.Name, name, StringComparison.Ordinal)))
            return (false, "当前目录已存在同名文件: " + name);

        var names = string.Join(' ', items.Select(i => Quote(i.Name)));
        string command;
        if (isZip)
        {
            if (!await HasCommandAsync("zip"))
                return (false, "服务器未安装 zip，无法压缩为 .zip（可改用 .tar.gz）");
            command = $"cd {Quote(CurrentPath)} && zip -r {Quote(name)} {names}";
        }
        else
        {
            if (!await HasCommandAsync("tar"))
                return (false, "服务器未安装 tar，无法压缩为 .tar.gz");
            command = $"cd {Quote(CurrentPath)} && tar -czf {Quote(name)} {names}";
        }

        await RunCommandAsync(command, $"已压缩为 {name}");
        await LoadAsync();
        return (true, $"已压缩为 {name}");
    }

    /// <summary>列出压缩包内的条目名（用于解压前检测同名冲突）；失败返回 null。</summary>
    public async Task<List<string>?> ListArchiveEntriesAsync(RemoteFileItem archive)
    {
        string command;
        if (IsZip(archive.Name))
            command = $"cd {Quote(CurrentPath)} && unzip -Z1 {Quote(archive.Name)}";
        else if (IsTarGz(archive.Name))
            command = $"cd {Quote(CurrentPath)} && tar -tzf {Quote(archive.Name)}";
        else
            return null;

        try
        {
            var result = await _ssh.ExecuteCommandAsync(_server, command, timeoutSeconds: 30);
            if (!result.Success)
                return null;
            return result.Output
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(n => n.TrimStart('.', '/'))
                .Where(n => n.Length > 0)
                .ToList();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>解压 .zip / .tar.gz 到当前目录；overwrite=false 时跳过同名项。</summary>
    public async Task<(bool Ok, string Message)> ExtractAsync(RemoteFileItem archive, bool overwrite)
    {
        string command;
        if (IsZip(archive.Name))
        {
            if (!await HasCommandAsync("unzip"))
                return (false, "服务器未安装 unzip，无法解压 .zip");
            command = $"cd {Quote(CurrentPath)} && unzip {(overwrite ? "-o" : "-n")} {Quote(archive.Name)}";
        }
        else if (IsTarGz(archive.Name))
        {
            if (!await HasCommandAsync("tar"))
                return (false, "服务器未安装 tar，无法解压 .tar.gz");
            var flag = overwrite ? string.Empty : "--skip-old-files ";
            command = $"cd {Quote(CurrentPath)} && tar -xzf {flag}{Quote(archive.Name)}";
        }
        else
        {
            return (false, "仅支持解压 .zip / .tar.gz / .tgz");
        }

        await RunCommandAsync(command, $"已解压 {archive.Name}");
        await LoadAsync();
        return (true, $"已解压 {archive.Name}");
    }

    public static bool IsZip(string name) => name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    public static bool IsTarGz(string name)
        => name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase);

    public static bool IsArchive(string name) => IsZip(name) || IsTarGz(name);

    /// <summary>下载到临时目录、交给用户选择程序打开，并监视改动自动回传 SFTP。</summary>
    public async Task<string?> OpenFileForEditAsync(RemoteFileItem item)
    {
        if (!RemotePathGuard.TryFileName(item.Name, out var safeName))
        {
            StatusMessage = $"远端文件名不安全，已拒绝打开: {item.Name}";
            return null;
        }

        // 每个终端实例独立目录：同服务器多终端编辑同名文件时互不覆盖。
        var dir = Path.Combine(Path.GetTempPath(), "litssh-remote", _editTempScope);
        Directory.CreateDirectory(dir);
        var local = RemotePathGuard.ResolveLocalUnder(dir, safeName);
        if (local is null)
        {
            StatusMessage = $"远端文件名无法安全落盘，已拒绝打开: {item.Name}";
            return null;
        }

        await DownloadAsync(item, local);
        if (!File.Exists(local))
            return null;

        StartEditWatch(local, item.FullName);
        return local;
    }

    private void StartEditWatch(string localPath, string remotePath)
    {
        StopEditWatch();
        _editLocalPath = localPath;
        _editRemotePath = remotePath;
        try
        {
            var dir = Path.GetDirectoryName(localPath);
            var name = Path.GetFileName(localPath);
            if (string.IsNullOrEmpty(dir))
                return;
            _editWatch = new FileSystemWatcher(dir, name)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName
            };
            _editWatch.Changed += OnEdited;
            _editWatch.Created += OnEdited;
            _editWatch.Renamed += OnRenamed;
            _editWatch.EnableRaisingEvents = true;
        }
        catch
        {
            // 监视失败不影响编辑（用户可手动「回传」）
        }
    }

    private void OnEdited(object sender, FileSystemEventArgs e) => ScheduleUploadBack();
    private void OnRenamed(object sender, RenamedEventArgs e) => ScheduleUploadBack();

    private void ScheduleUploadBack()
    {
        _editDebounce?.Cancel();
        var cts = new CancellationTokenSource();
        _editDebounce = cts;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(1500, cts.Token); }
            catch (TaskCanceledException) { return; }
            if (cts.IsCancellationRequested)
                return;
            await PromptUploadBackAsync();
        });
    }

    /// <summary>编辑后询问是否回传覆盖（不再自动上传）。</summary>
    private async Task PromptUploadBackAsync()
    {
        var local = _editLocalPath;
        var remote = _editRemotePath;
        if (local is null || remote is null || !File.Exists(local))
            return;

        var dispatcher = Application.Current?.Dispatcher;
        var yes = false;
        if (dispatcher is not null)
        {
            yes = dispatcher.Invoke(() => _dialogs.Confirm(
                $"文件已被修改：\n{Path.GetFileName(remote)}\n\n是否回传覆盖服务器上的文件？",
                "回写修改", warning: false));
        }

        // 无论选择如何，本次编辑会话不再重复提示
        StopEditWatch();
        if (yes)
            await UploadEditBackAsync();
    }

    /// <summary>把当前编辑的临时文件回传到原远程路径。</summary>
    public async Task UploadEditBackAsync()
    {
        var local = _editLocalPath;
        var remote = _editRemotePath;
        if (local is null || remote is null || !File.Exists(local))
            return;

        try
        {
            var result = await _ssh.UploadFileAsync(_server, local, remote);
            SetStatus(result.Success ? $"已回传: {Path.GetFileName(remote)}" : "回传失败: " + result.Message);
        }
        catch (Exception ex)
        {
            SetStatus("回传失败: " + ex.Message);
        }
    }

    private void StopEditWatch()
    {
        try { if (_editWatch is not null) _editWatch.EnableRaisingEvents = false; } catch { /* ignore */ }
        try { _editWatch?.Dispose(); } catch { /* ignore */ }
        _editWatch = null;
    }

    private void SetStatus(string message)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
            _ = dispatcher.BeginInvoke(new Action(() => StatusMessage = message));
        else
            StatusMessage = message;
    }

    private async Task RunCommandAsync(string command, string successMessage)
    {
        IsBusy = true;
        StatusMessage = "执行中…";
        try
        {
            var result = await _ssh.ExecuteCommandAsync(_server, command, timeoutSeconds: 30);
            StatusMessage = result.Success ? successMessage : "操作失败: " + (string.IsNullOrEmpty(result.Error) ? result.Output : result.Error);
        }
        catch (Exception ex)
        {
            StatusMessage = "操作失败: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static string JoinPath(string dir, string name)
    {
        if (string.IsNullOrEmpty(dir) || dir == ".")
            return name;
        return dir.EndsWith('/') ? dir + name : dir + "/" + name;
    }

    private static string ParentOf(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path == "." || path == "/")
            return "/";
        var trimmed = path.TrimEnd('/');
        var idx = trimmed.LastIndexOf('/');
        if (idx < 0)
            return ".";
        if (idx == 0)
            return "/";
        return trimmed[..idx];
    }

    private static string Quote(string path) => "'" + path.Replace("'", "'\\''") + "'";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
