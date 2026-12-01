using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.FileServer;
using LitSSHmcp.Core.Services.Storage;

namespace LitSSHmcp.App.Services;

/// <summary>
/// 简易 HTTP 文件服务器配置与进程级宿主：App 启动时按配置自动开启，退出时统一停止。
/// 工具箱窗口与管理流程都通过该单例读写，避免多个窗口各自监听同一端口。
/// </summary>
public sealed class FileServerHostService : IDisposable
{
    private readonly FileServerStore _store;
    private readonly FileServerHost _host;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _errorGate = new();
    private string? _lastError;

    public FileServerHostService(string? storePath = null, FileServerHost? host = null)
    {
        _store = new FileServerStore(storePath);
        _host = host ?? new FileServerHost();
    }

    public string ConfigPath => _store.Path;
    public FileServerRequestLog Log => _host.Log;
    public FileServerStatus Status => _host.Status;

    public string? LastError
    {
        get { lock (_errorGate) return _lastError; }
    }

    /// <summary>注销所有上传登录会话（UI 中的安全操作）。</summary>
    public void ClearSessions() => _host.ClearSessions();

    public event EventHandler? StateChanged
    {
        add => _host.StateChanged += value;
        remove => _host.StateChanged -= value;
    }

    public async Task<FileServerDocument> LoadAsync(CancellationToken ct = default) =>
        await _store.LoadAsync(ct).ConfigureAwait(false);

    public async Task SaveAsync(FileServerDocument document, CancellationToken ct = default)
    {
        document.Normalize();
        ValidateDocument(document);
        await _store.SaveAsync(document, ct).ConfigureAwait(false);
    }

    /// <summary>保存并对运行中的文件服务器热更新；监听地址/端口变化会返回 RestartRequired。</summary>
    public async Task<FileServerRuntimeUpdateResult> SaveAndApplyAsync(FileServerDocument document,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            document.Normalize();
            ValidateDocument(document);
            await _store.SaveAsync(document, ct).ConfigureAwait(false);

            if (!_host.Status.Running)
                return new FileServerRuntimeUpdateResult(false, false,
                    "设置已保存；文件服务器未运行，下次启动生效。");

            var result = _host.UpdateRuntime(document.Options);
            SetError(null);
            await LocalAudit.LogAsync("file_server_config_update", "热更新 HTTP 文件服务器配置",
                CommandStatus.Executed, result: result.Message).ConfigureAwait(false);
            return result;
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>保存并启动；配置不合法或端口被占用时抛出。</summary>
    public async Task StartAsync(FileServerDocument document, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            document.Normalize();
            ValidateDocument(document);
            await _store.SaveAsync(document, ct).ConfigureAwait(false);
            await _host.StartAsync(document.Options, ct).ConfigureAwait(false);
            SetError(null);
            await LocalAudit.LogAsync("file_server_start",
                $"http://{document.Options.BindAddress}:{document.Options.Port}/ → {document.Options.RootDirectory}",
                CommandStatus.Executed, result: "HTTP 文件服务器已启动").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
            await LocalAudit.LogAsync("file_server_start", "启动 HTTP 文件服务器",
                CommandStatus.Failed, result: ex.Message).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await _host.StopAsync().ConfigureAwait(false);
            SetError(null);
            await LocalAudit.LogAsync("file_server_stop", "停止 HTTP 文件服务器",
                CommandStatus.Executed).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>App 启动时调用：读取配置，只有 Enabled=true 才启动；失败只记录错误，不阻断 App。</summary>
    public async Task<bool> StartIfEnabledAsync(CancellationToken ct = default)
    {
        try
        {
            var document = await LoadAsync(ct).ConfigureAwait(false);
            if (!document.Options.Enabled)
                return false;
            await StartAsync(document, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            SetError(ex.Message);
            return false;
        }
    }

    public void Dispose()
    {
        try { _host.Dispose(); } catch { /* ignore */ }
        _gate.Dispose();
    }

    private void SetError(string? message)
    {
        lock (_errorGate)
            _lastError = message;
    }

    private static void ValidateDocument(FileServerDocument document)
    {
        var errors = document.Options.Validate();
        if (errors.Count > 0)
            throw new InvalidOperationException(string.Join("；", errors));
    }
}
