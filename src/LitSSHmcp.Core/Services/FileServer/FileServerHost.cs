using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LitSSHmcp.Core.Services.Proxy;

namespace LitSSHmcp.Core.Services.FileServer;

/// <summary>
/// 简易 HTTP 文件服务器宿主：HttpListener 生命周期、路由、路径沙箱、会话、Range、ZIP 与上传。
/// 只负责 HTTP 层；配置保存、URL ACL、防火墙与审计由 App 侧服务处理。
/// </summary>
public sealed class FileServerHost : IDisposable, IAsyncDisposable
{
    public const string CookieName = "litssh_fs";
    public const string CsrfHeaderName = "X-CSRF-Token";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private static readonly Lazy<byte[]> IndexHtml = new(() => LoadAsset("index.html"));
    private static readonly Lazy<byte[]> AppCss = new(() => LoadAsset("app.css"));
    private static readonly Lazy<byte[]> AppJs = new(() => LoadAsset("app.js"));

    private readonly object _gate = new();
    private readonly FileServerRequestLog _log = new(500);
    private readonly FileServerSessions _sessions = new();
    private readonly ProxyAuthFailureTracker _authFailures = new();
    private readonly FileServerZipTickets _tickets = new();

    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private FileServerOptions? _options;
    private string _rootFull = string.Empty;
    private string? _endpoint;
    private DateTimeOffset? _startedAt;
    private DateTimeOffset? _expiresAt;
    private string? _lastError;
    private bool _running;
    private int _active;
    private int _activeUploads;
    private long _totalRequests;
    private long _bytesIn;
    private long _bytesOut;
    private long _uploads;

    public event EventHandler? StateChanged;

    public FileServerRequestLog Log => _log;

    /// <summary>注销所有上传登录会话（管理员在 UI 中主动执行）。</summary>
    public void ClearSessions() => _sessions.Clear();

    public FileServerStatus Status
    {
        get
        {
            lock (_gate)
            {
                if (!_running)
                    return FileServerStatus.Stopped(_lastError);

                return new FileServerStatus(true, _endpoint,
                    Volatile.Read(ref _active),
                    Interlocked.Read(ref _totalRequests),
                    Interlocked.Read(ref _bytesIn),
                    Interlocked.Read(ref _bytesOut),
                    Interlocked.Read(ref _uploads),
                    _startedAt, _expiresAt, _lastError);
            }
        }
    }

    public async Task StartAsync(FileServerOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        options.Normalize();
        var errors = options.Validate();
        if (errors.Count > 0)
            throw new ArgumentException(string.Join("；", errors));

        await StopAsync().ConfigureAwait(false);

        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.RootDirectory));
        var prefix = BuildPrefix(options);
        var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.IgnoreWriteExceptions = true;

        try
        {
            listener.Start();
        }
        catch (HttpListenerException ex)
        {
            try { listener.Close(); } catch { /* ignore */ }
            throw new InvalidOperationException(BuildStartError(prefix, ex), ex);
        }
        catch (Exception ex)
        {
            try { listener.Close(); } catch { /* ignore */ }
            throw new InvalidOperationException($"文件服务器监听失败（{prefix}）：{ex.Message}", ex);
        }

        PrepareTempDirectory(rootFull);

        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var startedAt = DateTimeOffset.Now;
        DateTimeOffset? expiresAt = options.TemporaryEnableMinutes > 0
            ? startedAt.AddMinutes(options.TemporaryEnableMinutes)
            : null;

        lock (_gate)
        {
            _options = options.Clone();
            _rootFull = rootFull;
            _listener = listener;
            _cts = cts;
            _endpoint = BuildAdvertisedEndpoint(options);
            _startedAt = startedAt;
            _expiresAt = expiresAt;
            _lastError = null;
            _running = true;
            _sessions.Clear();
            _authFailures.Clear();
            _tickets.Clear();
            Interlocked.Exchange(ref _totalRequests, 0);
            Interlocked.Exchange(ref _bytesIn, 0);
            Interlocked.Exchange(ref _bytesOut, 0);
            Interlocked.Exchange(ref _uploads, 0);
            Interlocked.Exchange(ref _activeUploads, 0);
            Volatile.Write(ref _active, 0);
            _acceptTask = AcceptLoopAsync(listener, cts.Token);
        }

        AddSystemLog($"文件服务器已启动（{_endpoint}），根目录：{rootFull}");

        if (expiresAt is { } expiry)
            _ = ExpireAsync(expiry, cts.Token);

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 热更新权限、上传、ZIP 与限速配置；监听地址/端口变化返回 RestartRequired。
    /// 修改上传口令会立即注销所有已有会话。
    /// </summary>
    public FileServerRuntimeUpdateResult UpdateRuntime(FileServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        options.Normalize();
        var errors = options.Validate();
        if (errors.Count > 0)
            throw new ArgumentException(string.Join("；", errors));

        bool restartRequired;
        lock (_gate)
        {
            if (!_running || _options is null)
                return new FileServerRuntimeUpdateResult(false, false,
                    "设置已保存；文件服务器未运行，下次启动生效。");

            restartRequired = ListenerChanged(_options, options);
            var previous = _options;
            var applied = options.Clone();
            if (restartRequired)
            {
                applied.BindAddress = previous.BindAddress;
                applied.Port = previous.Port;
                applied.Enabled = previous.Enabled;
            }

            var passwordChanged =
                !string.Equals(previous.PasswordSalt, applied.PasswordSalt, StringComparison.Ordinal) ||
                !string.Equals(previous.PasswordHash, applied.PasswordHash, StringComparison.Ordinal);
            var rootChanged = !string.Equals(previous.RootDirectory, applied.RootDirectory,
                StringComparison.OrdinalIgnoreCase);

            _options = applied;
            _rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(applied.RootDirectory));
            if (passwordChanged)
                _sessions.Clear();
            if (rootChanged)
                _tickets.Clear();
        }

        AddSystemLog(restartRequired
            ? "文件服务器配置已热更新；监听地址或端口变化需重启后生效"
            : "文件服务器权限/上传/ZIP 配置已热更新");
        StateChanged?.Invoke(this, EventArgs.Empty);

        return new FileServerRuntimeUpdateResult(true, restartRequired,
            restartRequired
                ? "配置已热更新；监听地址或端口变化需停止后重新启动文件服务器。"
                : "配置已热更新，新请求立即生效。");
    }

    public async Task StopAsync()
    {
        HttpListener? listener;
        CancellationTokenSource? cts;
        Task? task;
        bool wasRunning;

        lock (_gate)
        {
            wasRunning = _running || _cts is not null;
            listener = _listener;
            cts = _cts;
            task = _acceptTask;
            _listener = null;
            _cts = null;
            _acceptTask = null;
            _running = false;
            _endpoint = null;
            _startedAt = null;
            _expiresAt = null;
            _activeUploads = 0;
        }

        if (!wasRunning)
            return;

        try { cts?.Cancel(); } catch { /* ignore */ }
        try { listener?.Stop(); } catch { /* ignore */ }
        try { listener?.Close(); } catch { /* ignore */ }

        if (task is not null)
        {
            try { await task.ConfigureAwait(false); }
            catch { /* 停止过程中的取消/IO 错误忽略 */ }
        }

        cts?.Dispose();
        _sessions.Clear();
        _tickets.Clear();

        AddSystemLog("文件服务器已停止");
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() =>
        StopAsync().ConfigureAwait(false).GetAwaiter().GetResult();

    public ValueTask DisposeAsync() => new(StopAsync());

    private async Task ExpireAsync(DateTimeOffset expires, CancellationToken ct)
    {
        var delay = expires - DateTimeOffset.Now;
        if (delay > TimeSpan.Zero)
        {
            try { await Task.Delay(delay, ct).ConfigureAwait(false); }
            catch { return; }
        }

        if (ct.IsCancellationRequested)
            return;

        lock (_gate)
            _lastError = "临时开启已到期，文件服务器已自动停止。";

        await StopAsync().ConfigureAwait(false);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private static bool ListenerChanged(FileServerOptions current, FileServerOptions next) =>
        !string.Equals(current.BindAddress, next.BindAddress, StringComparison.OrdinalIgnoreCase) ||
        current.Port != next.Port;

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (HttpListenerException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (InvalidOperationException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                lock (_gate)
                    _lastError = ex.Message;
                try { await Task.Delay(100, ct).ConfigureAwait(false); }
                catch { return; }
                continue;
            }

            _ = HandleAsync(ctx, ct);
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        var request = ctx.Request;
        var response = ctx.Response;
        var stopwatch = Stopwatch.StartNew();
        var clientText = ClientKey(request);
        var method = (request.HttpMethod ?? "GET").ToUpperInvariant();
        var path = request.Url?.AbsolutePath ?? "/";
        var status = 500;
        var bytes = 0L;
        string? note = null;
        FileServerOptions? options = null;

        try
        {
            ApplySecurityHeaders(response);

            FileServerSnapshot? snapshot;
            lock (_gate)
            {
                snapshot = _running && _options is not null
                    ? new FileServerSnapshot(_options, _rootFull)
                    : null;
            }
            if (snapshot is null)
            {
                status = (int)HttpStatusCode.ServiceUnavailable;
                await WriteErrorAsync(ctx, status, "文件服务器未运行。", ct).ConfigureAwait(false);
                return;
            }
            options = snapshot.Options;

            var client = request.RemoteEndPoint?.Address;
            if (!IsClientEndpointAllowed(request, client, options))
            {
                status = (int)HttpStatusCode.Forbidden;
                note = "客户端不在允许范围";
                await WriteErrorAsync(ctx, status, "当前客户端不在允许访问的范围。", ct)
                    .ConfigureAwait(false);
                return;
            }

            var active = Interlocked.Increment(ref _active);
            if (active > options.MaxConcurrentRequests)
            {
                Interlocked.Decrement(ref _active);
                status = (int)HttpStatusCode.ServiceUnavailable;
                note = "并发请求超限";
                await WriteErrorAsync(ctx, status, "服务器繁忙，请稍后重试。", ct).ConfigureAwait(false);
                return;
            }

            try
            {
                Interlocked.Increment(ref _totalRequests);
                var result = await RouteAsync(ctx, snapshot, ct).ConfigureAwait(false);
                status = result.Status;
                bytes = result.Bytes;
                note = result.Note;
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }
        catch (OperationCanceledException)
        {
            status = 499;
            note = "客户端取消或服务停止";
        }
        catch (HttpListenerException ex)
        {
            status = 500;
            note = ex.Message;
        }
        catch (IOException ex)
        {
            status = 500;
            note = ex.Message;
        }
        catch (Exception ex)
        {
            status = 500;
            note = ex.Message;
            try
            {
                if (!response.OutputStream.CanWrite)
                    return;
                await WriteErrorAsync(ctx, 500, "服务器内部错误：" + ex.Message, ct)
                    .ConfigureAwait(false);
            }
            catch
            {
                try { response.Abort(); } catch { /* ignore */ }
            }
        }
        finally
        {
            stopwatch.Stop();
            try { response.Close(); } catch { /* ignore */ }
            if (options?.LogRequests ?? true)
            {
                _log.Add(new FileServerLogEntry(DateTimeOffset.Now, clientText, method,
                    Truncate(path, 300), status, bytes, (int)stopwatch.ElapsedMilliseconds,
                    note ?? string.Empty));
            }
        }
    }

    private async Task<RouteResult> RouteAsync(HttpListenerContext ctx, FileServerSnapshot snapshot,
        CancellationToken ct)
    {
        var request = ctx.Request;
        var method = (request.HttpMethod ?? "GET").ToUpperInvariant();
        var path = request.Url?.AbsolutePath ?? "/";

        if (method == "GET" && (path is "/" or "/index.html"))
            return await ServeAssetAsync(ctx, IndexHtml.Value, "text/html; charset=utf-8", ct)
                .ConfigureAwait(false);
        if (method == "GET" && path == "/assets/app.css")
            return await ServeAssetAsync(ctx, AppCss.Value, "text/css; charset=utf-8", ct)
                .ConfigureAwait(false);
        if (method == "GET" && path == "/assets/app.js")
            return await ServeAssetAsync(ctx, AppJs.Value, "text/javascript; charset=utf-8", ct)
                .ConfigureAwait(false);
        if (method == "GET" && path == "/favicon.ico")
        {
            ctx.Response.StatusCode = (int)HttpStatusCode.NoContent;
            return new RouteResult(204, 0, "favicon");
        }

        if (path == "/api/session" && method == "GET")
            return await HandleSessionAsync(ctx, snapshot, ct).ConfigureAwait(false);
        if (path == "/api/login" && method == "POST")
            return await HandleLoginAsync(ctx, snapshot.Options, ct).ConfigureAwait(false);
        if (path == "/api/logout" && method == "POST")
            return await HandleLogoutAsync(ctx, ct).ConfigureAwait(false);
        if (path == "/api/list" && method == "GET")
            return await HandleListAsync(ctx, snapshot, ct).ConfigureAwait(false);
        if (path == "/api/download" && method is "GET" or "HEAD")
            return await HandleDownloadAsync(ctx, snapshot, method == "HEAD", ct).ConfigureAwait(false);
        if (path == "/api/zip" && method is "GET" or "HEAD")
            return await HandleZipAsync(ctx, snapshot, method == "HEAD", ct).ConfigureAwait(false);
        if (path == "/api/zip-ticket" && method == "POST")
            return await HandleZipTicketAsync(ctx, snapshot, ct).ConfigureAwait(false);
        if (path == "/api/upload" && method == "PUT")
            return await HandleUploadAsync(ctx, snapshot, ct).ConfigureAwait(false);

        await WriteErrorAsync(ctx, (int)HttpStatusCode.NotFound, "未找到请求的资源。", ct)
            .ConfigureAwait(false);
        return new RouteResult(404, 0, "路由不存在");
    }

    private async Task<RouteResult> HandleSessionAsync(HttpListenerContext ctx,
        FileServerSnapshot snapshot, CancellationToken ct)
    {
        var options = snapshot.Options;
        var authenticated = TryAuthenticate(ctx.Request, out var session);
        var passwordRequired = options.UploadRequiresPassword;
        var canUpload = options.AllowUpload && (!passwordRequired || authenticated);
        var rootName = Path.GetFileName(Path.TrimEndingDirectorySeparator(snapshot.RootFull));
        if (string.IsNullOrWhiteSpace(rootName))
            rootName = snapshot.RootFull;

        var payload = new
        {
            authenticated,
            canUpload,
            allowUpload = options.AllowUpload,
            passwordRequired,
            anonymousUpload = options.AllowAnonymousUpload,
            hasPassword = options.HasPassword,
            allowDownload = options.AllowDownload,
            allowFolderZip = options.AllowFolderZip,
            folderDownloadMode = options.FolderDownloadMode,
            csrfToken = authenticated ? session.CsrfToken : null,
            rootName,
            maxUploadBytes = options.MaxUploadBytes,
            zipWarnEntries = options.ZipWarnEntries,
            zipWarnBytes = options.ZipWarnBytes,
            maxConcurrentUploads = options.MaxConcurrentUploads,
            serverTime = DateTimeOffset.Now
        };

        await WriteJsonAsync(ctx, 200, payload, ct).ConfigureAwait(false);
        return new RouteResult(200, 0, string.Empty);
    }

    private async Task<RouteResult> HandleLoginAsync(HttpListenerContext ctx,
        FileServerOptions options, CancellationToken ct)
    {
        if (!IsSameOrigin(ctx.Request))
        {
            await WriteErrorAsync(ctx, (int)HttpStatusCode.Forbidden, "跨站请求已被拒绝。", ct)
                .ConfigureAwait(false);
            return new RouteResult(403, 0, "登录跨站请求");
        }

        var clientKey = ClientKey(ctx.Request);
        if (_authFailures.IsBlocked(clientKey, out var retryAfter))
        {
            ctx.Response.Headers["Retry-After"] = ((int)Math.Ceiling(retryAfter.TotalSeconds))
                .ToString(CultureInfo.InvariantCulture);
            await WriteJsonAsync(ctx, (int)HttpStatusCode.TooManyRequests,
                new { error = $"口令错误次数过多，请在 {FormatRetry(retryAfter)} 后重试。" }, ct)
                .ConfigureAwait(false);
            return new RouteResult(429, 0, "登录已锁定");
        }

        if (!options.HasPassword)
        {
            await WriteErrorAsync(ctx, (int)HttpStatusCode.BadRequest, "尚未设置上传口令。", ct)
                .ConfigureAwait(false);
            return new RouteResult(400, 0, "未设置口令");
        }

        var body = await ReadJsonAsync<LoginRequest>(ctx.Request, 8 * 1024, ct).ConfigureAwait(false);
        if (body?.Password is null)
        {
            await WriteErrorAsync(ctx, (int)HttpStatusCode.BadRequest, "请求内容不合法。", ct)
                .ConfigureAwait(false);
            return new RouteResult(400, 0, "登录请求不合法");
        }

        if (!options.VerifyPassword(body.Password))
        {
            var result = _authFailures.RecordFailure(clientKey, options.AuthFailureLimit,
                options.AuthFailureWindowSeconds, options.AuthFailureBlockSeconds);
            if (result.Blocked)
            {
                ctx.Response.Headers["Retry-After"] =
                    ((int)Math.Ceiling(result.RetryAfter.TotalSeconds))
                    .ToString(CultureInfo.InvariantCulture);
                await WriteJsonAsync(ctx, (int)HttpStatusCode.TooManyRequests,
                    new { error = $"口令错误次数过多，请在 {FormatRetry(result.RetryAfter)} 后重试。" },
                    ct).ConfigureAwait(false);
                return new RouteResult(429, 0, "登录失败次数超限");
            }

            await WriteErrorAsync(ctx, (int)HttpStatusCode.Unauthorized, "口令错误。", ct)
                .ConfigureAwait(false);
            return new RouteResult(401, 0, "口令错误");
        }

        _authFailures.Reset(clientKey);
        var session = _sessions.Create(clientKey, options.SessionMinutes);
        var maxAge = Math.Max(60, options.SessionMinutes * 60);
        ctx.Response.AppendHeader("Set-Cookie",
            $"{CookieName}={session.Token}; Path=/; HttpOnly; SameSite=Strict; Max-Age={maxAge}");

        await WriteJsonAsync(ctx, 200, new
        {
            authenticated = true,
            csrfToken = session.CsrfToken,
            expiresAt = session.ExpiresAt
        }, ct).ConfigureAwait(false);
        return new RouteResult(200, 0, "登录成功");
    }

    private async Task<RouteResult> HandleLogoutAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        if (!IsSameOrigin(ctx.Request))
        {
            await WriteErrorAsync(ctx, (int)HttpStatusCode.Forbidden, "跨站请求已被拒绝。", ct)
                .ConfigureAwait(false);
            return new RouteResult(403, 0, "退出跨站请求");
        }

        var token = GetCookie(ctx.Request, CookieName);
        _sessions.Remove(token);
        ctx.Response.AppendHeader("Set-Cookie",
            $"{CookieName}=; Path=/; HttpOnly; SameSite=Strict; Max-Age=0");
        await WriteJsonAsync(ctx, 200, new { ok = true }, ct).ConfigureAwait(false);
        return new RouteResult(200, 0, "退出登录");
    }

    private async Task<RouteResult> HandleListAsync(HttpListenerContext ctx,
        FileServerSnapshot snapshot, CancellationToken ct)
    {
        var options = snapshot.Options;
        var relative = ctx.Request.QueryString["path"];
        var resolved = FileServerPathPolicy.TryResolve(snapshot.RootFull, relative);
        if (!resolved.Success || !Directory.Exists(resolved.FullPath) ||
            FileServerPathPolicy.HasReparsePoint(snapshot.RootFull, resolved.FullPath))
        {
            await WriteErrorAsync(ctx, (int)HttpStatusCode.NotFound, "目录不存在。", ct)
                .ConfigureAwait(false);
            return new RouteResult(404, 0, "目录不存在");
        }

        var info = new DirectoryInfo(resolved.FullPath);
        if (!options.ShowHiddenFiles && FileServerPathPolicy.IsHiddenOrSystem(info))
        {
            await WriteErrorAsync(ctx, (int)HttpStatusCode.NotFound, "目录不存在。", ct)
                .ConfigureAwait(false);
            return new RouteResult(404, 0, "隐藏目录");
        }

        var entries = new List<DirectoryListEntry>();
        try
        {
            foreach (var child in info.GetFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if (string.Equals(child.Name, FileServerZip.TempDirectoryName,
                        StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!options.ShowHiddenFiles && FileServerPathPolicy.IsHiddenOrSystem(child))
                    continue;
                if (FileServerPathPolicy.IsReparsePoint(child))
                    continue;

                var isDirectory = child is DirectoryInfo;
                var size = child is FileInfo file ? SafeLength(file) : 0;
                var childRelative = string.IsNullOrEmpty(resolved.RelativePath)
                    ? child.Name
                    : resolved.RelativePath + "/" + child.Name;
                entries.Add(new DirectoryListEntry(child.Name, childRelative, isDirectory,
                    size, child.LastWriteTime));
            }
        }
        catch (UnauthorizedAccessException)
        {
            await WriteErrorAsync(ctx, (int)HttpStatusCode.Forbidden, "没有权限读取该目录。", ct)
                .ConfigureAwait(false);
            return new RouteResult(403, 0, "无权限");
        }

        entries.Sort((left, right) =>
        {
            if (left.Directory != right.Directory)
                return left.Directory ? -1 : 1;
            return string.Compare(left.Name, right.Name, StringComparison.CurrentCultureIgnoreCase);
        });

        var parent = ParentOf(resolved.RelativePath);
        var rootName = Path.GetFileName(snapshot.RootFull);
        if (string.IsNullOrWhiteSpace(rootName))
            rootName = snapshot.RootFull;

        await WriteJsonAsync(ctx, 200, new
        {
            path = resolved.RelativePath,
            parent,
            name = string.IsNullOrEmpty(resolved.RelativePath)
                ? rootName
                : Path.GetFileName(resolved.FullPath),
            rootName,
            entries
        }, ct).ConfigureAwait(false);
        return new RouteResult(200, 0, string.Empty);
    }

    private async Task<RouteResult> HandleDownloadAsync(HttpListenerContext ctx,
        FileServerSnapshot snapshot, bool headOnly, CancellationToken ct)
    {
        var options = snapshot.Options;
        if (!options.AllowDownload)
        {
            await WriteErrorAsync(ctx, (int)HttpStatusCode.Forbidden, "文件下载已关闭。", ct)
                .ConfigureAwait(false);
            return new RouteResult(403, 0, "下载已关闭");
        }

        var relative = ctx.Request.QueryString["path"];
        var resolved = FileServerPathPolicy.TryResolve(snapshot.RootFull, relative, allowRoot: false);
        if (!resolved.Success || !File.Exists(resolved.FullPath) ||
            FileServerPathPolicy.HasReparsePoint(snapshot.RootFull, resolved.FullPath))
        {
            await WriteErrorAsync(ctx, (int)HttpStatusCode.NotFound, "文件不存在。", ct)
                .ConfigureAwait(false);
            return new RouteResult(404, 0, "文件不存在");
        }

        var file = new FileInfo(resolved.FullPath);
        if (!options.ShowHiddenFiles && FileServerPathPolicy.IsHiddenOrSystem(file))
        {
            await WriteErrorAsync(ctx, (int)HttpStatusCode.NotFound, "文件不存在。", ct)
                .ConfigureAwait(false);
            return new RouteResult(404, 0, "隐藏文件");
        }

        var response = ctx.Response;
        var lastWrite = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero);
        var etag = FileServerRange.BuildETag(file.Length, lastWrite);

        response.Headers["Accept-Ranges"] = "bytes";
        response.Headers["ETag"] = etag;
        response.Headers["Last-Modified"] = FileServerRange.FormatHttpDate(lastWrite);
        response.Headers["Cache-Control"] = "private, max-age=0, must-revalidate";

        var ifNoneMatch = ctx.Request.Headers["If-None-Match"];
        if (!string.IsNullOrWhiteSpace(ifNoneMatch) &&
            (ifNoneMatch.Trim() == "*" ||
             ifNoneMatch.Split(',').Any(value => value.Trim() == etag)))
        {
            response.StatusCode = (int)HttpStatusCode.NotModified;
            return new RouteResult(304, 0, string.Empty);
        }

        if (FileServerRange.TryParseHttpDate(ctx.Request.Headers["If-Modified-Since"], out var since) &&
            lastWrite <= since.AddSeconds(1))
        {
            response.StatusCode = (int)HttpStatusCode.NotModified;
            return new RouteResult(304, 0, string.Empty);
        }

        var range = FileServerRange.Parse(ctx.Request.Headers["Range"], file.Length);
        if (range.State == FileServerRangeState.Unsatisfiable)
        {
            response.StatusCode = (int)HttpStatusCode.RequestedRangeNotSatisfiable;
            response.Headers["Content-Range"] = $"bytes */{file.Length}";
            response.ContentLength64 = 0;
            return new RouteResult(416, 0, "Range 不合法");
        }

        var start = range.State == FileServerRangeState.Valid ? range.Start : 0;
        var end = range.State == FileServerRangeState.Valid ? range.End : file.Length - 1;
        var length = file.Length == 0 ? 0 : end - start + 1;

        response.StatusCode = range.State == FileServerRangeState.Valid
            ? (int)HttpStatusCode.PartialContent
            : (int)HttpStatusCode.OK;
        response.ContentType = FileServerRange.ContentTypeFor(resolved.FullPath);
        response.ContentLength64 = length;
        response.Headers["Content-Disposition"] =
            FileServerRange.BuildContentDisposition(Path.GetFileName(resolved.FullPath));
        if (range.State == FileServerRangeState.Valid)
            response.Headers["Content-Range"] = $"bytes {start}-{end}/{file.Length}";

        if (headOnly)
            return new RouteResult((int)response.StatusCode, 0, string.Empty);

        if (length == 0)
            return new RouteResult((int)response.StatusCode, 0, string.Empty);

        await using var input = new FileStream(resolved.FullPath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 128 * 1024, useAsync: true);
        input.Seek(start, SeekOrigin.Begin);

        var buffer = new byte[128 * 1024];
        var remaining = length;
        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            var read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)),
                ct).ConfigureAwait(false);
            if (read <= 0)
                break;
            await response.OutputStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            remaining -= read;
        }

        var written = length - remaining;
        Interlocked.Add(ref _bytesOut, written);
        return new RouteResult((int)response.StatusCode, written, string.Empty);
    }

    private async Task<RouteResult> HandleZipAsync(HttpListenerContext ctx,
        FileServerSnapshot snapshot, bool headOnly, CancellationToken ct)
    {
        var options = snapshot.Options;
        if (!options.AllowDownload || !options.AllowFolderZip)
        {
            await WriteErrorAsync(ctx, (int)HttpStatusCode.Forbidden, "文件夹 ZIP 下载已关闭。", ct)
                .ConfigureAwait(false);
            return new RouteResult(403, 0, "ZIP 已关闭");
        }

        var clientKey = ClientKey(ctx.Request);
        FileServerZipSelection? selection;
        var ticketId = ctx.Request.QueryString["ticket"];
        if (!string.IsNullOrWhiteSpace(ticketId))
        {
            var valid = headOnly
                ? _tickets.TryPeek(ticketId, clientKey, out var ticket)
                : _tickets.TryTake(ticketId, clientKey, out ticket);
            if (!valid)
            {
                await WriteErrorAsync(ctx, (int)HttpStatusCode.NotFound,
                    "下载票据不存在或已过期，请重新选择。", ct).ConfigureAwait(false);
                return new RouteResult(404, 0, "票据无效");
            }
            selection = BuildTicketSelection(snapshot.RootFull, ticket);
        }
        else
        {
            selection = BuildPathSelection(snapshot.RootFull, ctx.Request.QueryString["path"]);
        }

        if (selection is null)
        {
            await WriteErrorAsync(ctx, (int)HttpStatusCode.NotFound, "文件夹不存在。", ct)
                .ConfigureAwait(false);
            return new RouteResult(404, 0, "文件夹不存在");
        }

        var response = ctx.Response;
        response.ContentType = "application/zip";
        response.Headers["Content-Disposition"] =
            FileServerRange.BuildContentDisposition(selection.DownloadName);
        response.Headers["Cache-Control"] = "no-store";

        if (headOnly)
        {
            var metrics = FileServerZip.Measure(selection.Items, options.ShowHiddenFiles, ct);
            var warning = IsZipWarning(options, metrics);
            response.Headers["X-LitSSH-Zip-Entries"] =
                metrics.Files.ToString(CultureInfo.InvariantCulture);
            response.Headers["X-LitSSH-Zip-Bytes"] =
                metrics.Bytes.ToString(CultureInfo.InvariantCulture);
            response.Headers["X-LitSSH-Zip-Warning"] = warning ? "1" : "0";
            response.ContentLength64 = 0;
            return new RouteResult(200, 0, warning ? "ZIP 超过提示阈值" : string.Empty);
        }

        response.SendChunked = true;
        await using var counter = new CountingWriteStream(response.OutputStream, leaveOpen: true);
        await FileServerZip.WriteAsync(counter, selection.Items, options.ShowHiddenFiles, ct)
            .ConfigureAwait(false);
        Interlocked.Add(ref _bytesOut, counter.BytesWritten);
        return new RouteResult(200, counter.BytesWritten, string.Empty);
    }

    private async Task<RouteResult> HandleZipTicketAsync(HttpListenerContext ctx,
        FileServerSnapshot snapshot, CancellationToken ct)
    {
        if (!IsSameOrigin(ctx.Request))
        {
            await WriteErrorAsync(ctx, (int)HttpStatusCode.Forbidden, "跨站请求已被拒绝。", ct)
                .ConfigureAwait(false);
            return new RouteResult(403, 0, "ZIP 票据跨站请求");
        }

        var options = snapshot.Options;
        if (!options.AllowDownload || !options.AllowFolderZip)
        {
            await WriteErrorAsync(ctx, (int)HttpStatusCode.Forbidden, "文件夹 ZIP 下载已关闭。", ct)
                .ConfigureAwait(false);
            return new RouteResult(403, 0, "ZIP 已关闭");
        }

        var body = await ReadJsonAsync<ZipTicketRequest>(ctx.Request, 64 * 1024, ct)
            .ConfigureAwait(false);
        if (body?.Paths is not { Count: > 0 and <= 500 })
        {
            await WriteErrorAsync(ctx, (int)HttpStatusCode.BadRequest, "未选择要打包的文件。", ct)
                .ConfigureAwait(false);
            return new RouteResult(400, 0, "ZIP 选择为空");
        }

        var baseResolved = FileServerPathPolicy.TryResolve(snapshot.RootFull, body.Base);
        if (!baseResolved.Success || !Directory.Exists(baseResolved.FullPath) ||
            FileServerPathPolicy.HasReparsePoint(snapshot.RootFull, baseResolved.FullPath))
        {
            await WriteErrorAsync(ctx, (int)HttpStatusCode.BadRequest, "基准目录不存在。", ct)
                .ConfigureAwait(false);
            return new RouteResult(400, 0, "基准目录不存在");
        }

        var items = new List<FileServerZipItem>();
        var relatives = new List<string>();
        foreach (var item in body.Paths)
        {
            var resolved = FileServerPathPolicy.TryResolve(snapshot.RootFull, item, allowRoot: false);
            if (!resolved.Success ||
                !FileServerPathPolicy.IsUnderRoot(baseResolved.FullPath, resolved.FullPath) ||
                !(File.Exists(resolved.FullPath) || Directory.Exists(resolved.FullPath)) ||
                FileServerPathPolicy.HasReparsePoint(snapshot.RootFull, resolved.FullPath))
            {
                await WriteErrorAsync(ctx, (int)HttpStatusCode.BadRequest,
                    "选择中包含无效路径。", ct).ConfigureAwait(false);
                return new RouteResult(400, 0, "ZIP 选择无效");
            }

            var entryName = Path.GetRelativePath(baseResolved.FullPath, resolved.FullPath)
                .Replace('\\', '/');
            if (entryName is "." or ".." || entryName.StartsWith("../", StringComparison.Ordinal))
                continue;
            var isDirectory = Directory.Exists(resolved.FullPath);
            items.Add(new FileServerZipItem(resolved.FullPath, entryName, isDirectory));
            relatives.Add(resolved.RelativePath);
        }

        if (items.Count == 0)
        {
            await WriteErrorAsync(ctx, (int)HttpStatusCode.BadRequest, "未选择要打包的文件。", ct)
                .ConfigureAwait(false);
            return new RouteResult(400, 0, "ZIP 选择为空");
        }

        var ticket = _tickets.Create(ClientKey(ctx.Request), baseResolved.RelativePath,
            relatives, TimeSpan.FromMinutes(5));
        var metrics = FileServerZip.Measure(items, options.ShowHiddenFiles, ct);
        var downloadName = BuildZipName(snapshot.RootFull, baseResolved.RelativePath);

        await WriteJsonAsync(ctx, 200, new
        {
            ticket = ticket.Id,
            downloadName,
            entries = metrics.Files,
            bytes = metrics.Bytes,
            warning = IsZipWarning(options, metrics)
        }, ct).ConfigureAwait(false);
        return new RouteResult(200, 0, "生成 ZIP 票据");
    }

    private async Task<RouteResult> HandleUploadAsync(HttpListenerContext ctx,
        FileServerSnapshot snapshot, CancellationToken ct)
    {
        if (!IsSameOrigin(ctx.Request))
        {
            await WriteErrorAsync(ctx, (int)HttpStatusCode.Forbidden, "跨站请求已被拒绝。", ct)
                .ConfigureAwait(false);
            return new RouteResult(403, 0, "上传跨站请求");
        }

        var options = snapshot.Options;
        if (!options.AllowUpload)
        {
            await WriteErrorAsync(ctx, (int)HttpStatusCode.Forbidden, "上传已关闭。", ct)
                .ConfigureAwait(false);
            return new RouteResult(403, 0, "上传已关闭");
        }

        if (options.UploadRequiresPassword)
        {
            if (!TryAuthenticate(ctx.Request, out var session))
            {
                await WriteErrorAsync(ctx, (int)HttpStatusCode.Unauthorized, "请先登录。", ct)
                    .ConfigureAwait(false);
                return new RouteResult(401, 0, "上传未登录");
            }

            var csrf = ctx.Request.Headers[CsrfHeaderName];
            if (!FixedTimeEquals(csrf, session.CsrfToken))
            {
                await WriteErrorAsync(ctx, (int)HttpStatusCode.Forbidden, "CSRF 校验失败。", ct)
                    .ConfigureAwait(false);
                return new RouteResult(403, 0, "CSRF 失败");
            }
        }

        var relative = ctx.Request.QueryString["path"];
        var resolved = FileServerPathPolicy.TryResolve(snapshot.RootFull, relative, allowRoot: false);
        if (!resolved.Success || Directory.Exists(resolved.FullPath) ||
            FileServerPathPolicy.HasReparsePoint(snapshot.RootFull, resolved.FullPath))
        {
            await WriteErrorAsync(ctx, (int)HttpStatusCode.BadRequest, "上传路径不合法。", ct)
                .ConfigureAwait(false);
            return new RouteResult(400, 0, "上传路径不合法");
        }

        var contentLength = ctx.Request.ContentLength64;
        if (contentLength <= 0)
        {
            await WriteErrorAsync(ctx, (int)HttpStatusCode.LengthRequired,
                "上传请求缺少 Content-Length。", ct).ConfigureAwait(false);
            return new RouteResult(411, 0, "缺少 Content-Length");
        }
        if (contentLength > options.MaxUploadBytes)
        {
            await WriteErrorAsync(ctx, (int)HttpStatusCode.RequestEntityTooLarge,
                "文件超过单文件上传上限。", ct).ConfigureAwait(false);
            return new RouteResult(413, 0, "文件过大");
        }

        var uploading = Interlocked.Increment(ref _activeUploads);
        if (uploading > options.MaxConcurrentUploads)
        {
            Interlocked.Decrement(ref _activeUploads);
            await WriteErrorAsync(ctx, (int)HttpStatusCode.TooManyRequests,
                "同时上传的文件过多，请稍后重试。", ct).ConfigureAwait(false);
            return new RouteResult(429, 0, "上传并发超限");
        }

        var tempPath = string.Empty;
        try
        {
            var parent = Path.GetDirectoryName(resolved.FullPath);
            if (string.IsNullOrEmpty(parent))
            {
                await WriteErrorAsync(ctx, (int)HttpStatusCode.BadRequest, "上传路径不合法。", ct)
                    .ConfigureAwait(false);
                return new RouteResult(400, 0, "上传路径不合法");
            }

            Directory.CreateDirectory(parent);

            try
            {
                var drive = new DriveInfo(Path.GetPathRoot(resolved.FullPath)!);
                if (drive.IsReady && drive.AvailableFreeSpace < contentLength + 64L * 1024 * 1024)
                {
                    await WriteErrorAsync(ctx, (int)HttpStatusCode.InsufficientStorage,
                        "目标磁盘空间不足。", ct).ConfigureAwait(false);
                    return new RouteResult(507, 0, "磁盘空间不足");
                }
            }
            catch
            {
                // 读取磁盘信息失败不阻断上传
            }

            var overwrite = ParseBool(ctx.Request.QueryString["overwrite"]) && options.AllowOverwrite;
            var finalPath = resolved.FullPath;
            var renamed = false;
            if (File.Exists(finalPath) || Directory.Exists(finalPath))
            {
                if (overwrite)
                {
                    if (Directory.Exists(finalPath))
                    {
                        await WriteErrorAsync(ctx, (int)HttpStatusCode.Conflict,
                            "同名目录已存在，无法覆盖。", ct).ConfigureAwait(false);
                        return new RouteResult(409, 0, "同名目录");
                    }
                }
                else
                {
                    finalPath = NextAvailableName(finalPath);
                    renamed = true;
                }
            }

            var tempDirectory = Path.Combine(snapshot.RootFull, FileServerZip.TempDirectoryName);
            Directory.CreateDirectory(tempDirectory);
            tempPath = Path.Combine(tempDirectory, Guid.NewGuid().ToString("N") + ".part");

            long written = 0;
            var buffer = new byte[128 * 1024];
            await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, 128 * 1024, useAsync: true))
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var read = await ctx.Request.InputStream.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (read <= 0)
                        break;
                    written += read;
                    if (written > options.MaxUploadBytes)
                    {
                        await WriteErrorAsync(ctx, (int)HttpStatusCode.RequestEntityTooLarge,
                            "文件超过单文件上传上限。", ct).ConfigureAwait(false);
                        return new RouteResult(413, 0, "文件过大");
                    }
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
                await output.FlushAsync(ct).ConfigureAwait(false);
            }

            if (written == 0)
            {
                await WriteErrorAsync(ctx, (int)HttpStatusCode.BadRequest, "上传内容为空。", ct)
                    .ConfigureAwait(false);
                return new RouteResult(400, 0, "空文件");
            }

            try
            {
                File.Move(tempPath, finalPath, overwrite);
            }
            catch (IOException) when (!overwrite)
            {
                finalPath = NextAvailableName(resolved.FullPath);
                renamed = true;
                File.Move(tempPath, finalPath, false);
            }

            tempPath = string.Empty;
            Interlocked.Add(ref _bytesIn, written);
            Interlocked.Increment(ref _uploads);

            var finalRelative = Path.GetRelativePath(snapshot.RootFull, finalPath).Replace('\\', '/');
            await WriteJsonAsync(ctx, 200, new
            {
                ok = true,
                path = finalRelative,
                name = Path.GetFileName(finalPath),
                size = written,
                renamed
            }, ct).ConfigureAwait(false);
            return new RouteResult(200, written,
                "上传 " + finalRelative + (renamed ? "（已重命名）" : string.Empty));
        }
        finally
        {
            if (!string.IsNullOrEmpty(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* ignore */ }
            }
            Interlocked.Decrement(ref _activeUploads);
        }
    }

    private async Task<RouteResult> ServeAssetAsync(HttpListenerContext ctx, byte[] bytes,
        string contentType, CancellationToken ct)
    {
        var response = ctx.Response;
        response.StatusCode = (int)HttpStatusCode.OK;
        response.ContentType = contentType;
        response.ContentLength64 = bytes.Length;
        response.Headers["Cache-Control"] = "no-cache";
        await response.OutputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
        return new RouteResult(200, bytes.Length, string.Empty);
    }

    private async Task WriteJsonAsync(HttpListenerContext ctx, int status, object payload,
        CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        var response = ctx.Response;
        response.StatusCode = status;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        response.Headers["Cache-Control"] = "no-store";
        await response.OutputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    private async Task WriteErrorAsync(HttpListenerContext ctx, int status, string message,
        CancellationToken ct)
    {
        try
        {
            await WriteJsonAsync(ctx, status, new { error = message }, ct).ConfigureAwait(false);
        }
        catch
        {
            try { ctx.Response.Abort(); } catch { /* ignore */ }
        }
    }

    private bool TryAuthenticate(HttpListenerRequest request, out FileServerSession session)
    {
        var token = GetCookie(request, CookieName);
        return _sessions.TryGet(token, ClientKey(request), out session);
    }

    private bool IsClientEndpointAllowed(HttpListenerRequest request, IPAddress? client,
        FileServerOptions options)
    {
        if (client is null)
            return false;
        client = ProxyPolicy.NormalizeAddress(client);

        if (IsLoopbackBind(options.BindAddress))
            return IPAddress.IsLoopback(client);

        if (!FileServerClientPolicy.IsAllowed(client, options))
            return false;

        if (!IsWildcardBind(options.BindAddress))
        {
            var local = request.LocalEndPoint?.Address;
            if (local is null)
                return false;
            local = ProxyPolicy.NormalizeAddress(local);
            if (!IPAddress.TryParse(options.BindAddress, out var expected))
                return false;
            if (!local.Equals(ProxyPolicy.NormalizeAddress(expected)))
                return false;
        }

        return true;
    }

    private FileServerZipSelection? BuildPathSelection(string rootFull, string? relative)
    {
        var resolved = FileServerPathPolicy.TryResolve(rootFull, relative);
        if (!resolved.Success || !Directory.Exists(resolved.FullPath) ||
            FileServerPathPolicy.HasReparsePoint(rootFull, resolved.FullPath))
            return null;

        var name = string.IsNullOrEmpty(resolved.RelativePath)
            ? Path.GetFileName(rootFull)
            : Path.GetFileName(resolved.FullPath);
        if (string.IsNullOrWhiteSpace(name))
            name = "files";
        return new FileServerZipSelection(
            new[] { new FileServerZipItem(resolved.FullPath, name, true) },
            name + ".zip");
    }

    private FileServerZipSelection? BuildTicketSelection(string rootFull, FileServerZipTicket ticket)
    {
        var baseResolved = FileServerPathPolicy.TryResolve(rootFull, ticket.BaseRelativePath);
        if (!baseResolved.Success || !Directory.Exists(baseResolved.FullPath) ||
            FileServerPathPolicy.HasReparsePoint(rootFull, baseResolved.FullPath))
            return null;

        var items = new List<FileServerZipItem>();
        foreach (var relative in ticket.ItemRelativePaths)
        {
            var resolved = FileServerPathPolicy.TryResolve(rootFull, relative, allowRoot: false);
            if (!resolved.Success ||
                !FileServerPathPolicy.IsUnderRoot(baseResolved.FullPath, resolved.FullPath) ||
                FileServerPathPolicy.HasReparsePoint(rootFull, resolved.FullPath))
                continue;
            if (!File.Exists(resolved.FullPath) && !Directory.Exists(resolved.FullPath))
                continue;

            var entryName = Path.GetRelativePath(baseResolved.FullPath, resolved.FullPath)
                .Replace('\\', '/');
            if (entryName is "." or ".." || entryName.StartsWith("../", StringComparison.Ordinal))
                continue;
            items.Add(new FileServerZipItem(resolved.FullPath, entryName,
                Directory.Exists(resolved.FullPath)));
        }

        if (items.Count == 0)
            return null;

        return new FileServerZipSelection(items,
            BuildZipName(rootFull, ticket.BaseRelativePath));
    }

    private static string BuildZipName(string rootFull, string baseRelative)
    {
        var name = string.IsNullOrEmpty(baseRelative)
            ? Path.GetFileName(Path.TrimEndingDirectorySeparator(rootFull))
            : Path.GetFileName(baseRelative);
        if (string.IsNullOrWhiteSpace(name))
            name = "files";
        return name + ".zip";
    }

    private static bool IsZipWarning(FileServerOptions options, FileServerZipMetrics metrics) =>
        (options.ZipWarnEntries > 0 && metrics.Files > options.ZipWarnEntries) ||
        (options.ZipWarnBytes > 0 && metrics.Bytes > options.ZipWarnBytes);

    private static string NextAvailableName(string fullPath)
    {
        var directory = Path.GetDirectoryName(fullPath) ?? string.Empty;
        var name = Path.GetFileNameWithoutExtension(fullPath);
        var extension = Path.GetExtension(fullPath);
        if (string.IsNullOrEmpty(name))
        {
            name = Path.GetFileName(fullPath);
            extension = string.Empty;
        }

        for (var index = 1; index < 10_000; index++)
        {
            var candidate = Path.Combine(directory, $"{name} ({index}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
                return candidate;
        }

        return Path.Combine(directory, $"{name} ({Guid.NewGuid():N}){extension}");
    }

    private void PrepareTempDirectory(string rootFull)
    {
        try
        {
            var temp = Path.Combine(rootFull, FileServerZip.TempDirectoryName);
            if (Directory.Exists(temp))
                Directory.Delete(temp, recursive: true);
            Directory.CreateDirectory(temp);
        }
        catch
        {
            // 临时目录清理失败不阻断启动；上传时会再次创建
        }
    }

    private void AddSystemLog(string message) =>
        _log.Add(new FileServerLogEntry(DateTimeOffset.Now, "-", "SYSTEM", "-", 0, 0, 0, message));

    private static void ApplySecurityHeaders(HttpListenerResponse response)
    {
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["X-Frame-Options"] = "DENY";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["Content-Security-Policy"] =
            "default-src 'self'; img-src 'self' data:; style-src 'self'; script-src 'self'; " +
            "connect-src 'self'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";
    }

    private static bool IsSameOrigin(HttpListenerRequest request)
    {
        var origin = request.Headers["Origin"];
        if (string.IsNullOrWhiteSpace(origin))
            return true;
        var host = request.Headers["Host"];
        if (string.IsNullOrWhiteSpace(host))
            return false;
        return string.Equals(origin, "http://" + host, StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetCookie(HttpListenerRequest request, string name)
    {
        var header = request.Headers["Cookie"];
        if (string.IsNullOrWhiteSpace(header))
            return null;

        foreach (var part in header.Split(';'))
        {
            var separator = part.IndexOf('=');
            if (separator <= 0)
                continue;
            if (string.Equals(part[..separator].Trim(), name, StringComparison.OrdinalIgnoreCase))
                return part[(separator + 1)..].Trim();
        }

        return null;
    }

    private static bool FixedTimeEquals(string? left, string right)
    {
        if (string.IsNullOrEmpty(left))
            return false;
        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);
        return leftBytes.Length == rightBytes.Length &&
               System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    private static bool ParseBool(string? value) =>
        value is "1" or "true" or "yes";

    private static string ClientKey(HttpListenerRequest request)
    {
        var address = request.RemoteEndPoint?.Address;
        return address is null ? "-" : ProxyPolicy.NormalizeAddress(address).ToString();
    }

    private static long SafeLength(FileInfo file)
    {
        try { return file.Length; }
        catch { return 0; }
    }

    private static string ParentOf(string relative)
    {
        if (string.IsNullOrEmpty(relative))
            return string.Empty;
        var index = relative.LastIndexOf('/');
        return index <= 0 ? string.Empty : relative[..index];
    }

    private static string Truncate(string value, int length) =>
        value.Length <= length ? value : value[..length];

    private static string FormatRetry(TimeSpan value)
    {
        if (value.TotalMinutes >= 1)
            return $"{Math.Ceiling(value.TotalMinutes):0} 分钟";
        return $"{Math.Ceiling(Math.Max(1, value.TotalSeconds)):0} 秒";
    }

    private static bool IsLoopbackBind(string bindAddress) =>
        bindAddress.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
        bindAddress.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        bindAddress.Equals("::1", StringComparison.OrdinalIgnoreCase);

    private static bool IsWildcardBind(string bindAddress) =>
        string.IsNullOrWhiteSpace(bindAddress) ||
        bindAddress is "*" or "0.0.0.0" or "::" or "[::]";

    private static string BuildPrefix(FileServerOptions options) =>
        IsLoopbackBind(options.BindAddress)
            ? $"http://127.0.0.1:{options.Port}/"
            : $"http://+:{options.Port}/";

    private static string BuildAdvertisedEndpoint(FileServerOptions options)
    {
        var host = options.BindAddress;
        if (IsLoopbackBind(host))
            host = "127.0.0.1";
        else if (IsWildcardBind(host))
            host = FindLanAddress()?.ToString() ?? "127.0.0.1";
        return host.Contains(':') && !host.StartsWith('[')
            ? $"http://[{host}]:{options.Port}/"
            : $"http://{host}:{options.Port}/";
    }

    private static IPAddress? FindLanAddress()
    {
        try
        {
            foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (network.OperationalStatus != OperationalStatus.Up ||
                    network.NetworkInterfaceType is NetworkInterfaceType.Loopback
                        or NetworkInterfaceType.Tunnel)
                    continue;

                foreach (var unicast in network.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(unicast.Address) &&
                        FileServerClientPolicy.IsLocalNetwork(unicast.Address))
                        return unicast.Address;
                }
            }
        }
        catch
        {
            // 枚举网卡失败时回退到回环
        }

        return null;
    }

    private static string BuildStartError(string prefix, HttpListenerException ex)
    {
        if (ex.ErrorCode == 5)
            return $"HTTP.sys 拒绝监听 {prefix}（权限不足）。请先在安全页点击「授权 URL ACL」，" +
                   $"或手动执行：netsh http add urlacl url={prefix} user=\"%USERDOMAIN%\\%USERNAME%\"";
        if (ex.ErrorCode == 32)
            return $"端口已被占用，无法监听 {prefix}。请更换端口或停止占用该端口的程序。";
        return $"文件服务器监听失败（{prefix}）：{ex.Message}";
    }

    private static byte[] LoadAsset(string name)
    {
        var assembly = typeof(FileServerHost).Assembly;
        var resourceName = "LitSSHmcp.Core.FileServer." + name;
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException("缺少内嵌资源：" + resourceName);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private sealed record FileServerSnapshot(FileServerOptions Options, string RootFull);

    private sealed record FileServerZipSelection(IReadOnlyList<FileServerZipItem> Items,
        string DownloadName);

    private sealed record RouteResult(int Status, long Bytes, string? Note);

    private sealed record DirectoryListEntry(
        string Name,
        string Path,
        bool Directory,
        long Size,
        DateTime Modified);

    private sealed class LoginRequest
    {
        public string? Password { get; set; }
    }

    private sealed class ZipTicketRequest
    {
        public string? Base { get; set; }
        public List<string>? Paths { get; set; }
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpListenerRequest request, int maxBytes,
        CancellationToken ct) where T : class
    {
        try
        {
            if (request.ContentLength64 > maxBytes)
                return null;

            using var memory = new MemoryStream();
            var buffer = new byte[4096];
            while (true)
            {
                var read = await request.InputStream.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read <= 0)
                    break;
                if (memory.Length + read > maxBytes)
                    return null;
                memory.Write(buffer, 0, read);
            }

            if (memory.Length == 0)
                return null;
            return JsonSerializer.Deserialize<T>(memory.ToArray(), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private sealed class CountingWriteStream : Stream
    {
        private readonly Stream _inner;
        private readonly bool _leaveOpen;
        private long _bytesWritten;

        public CountingWriteStream(Stream inner, bool leaveOpen)
        {
            _inner = inner;
            _leaveOpen = leaveOpen;
        }

        public long BytesWritten => Interlocked.Read(ref _bytesWritten);

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => Interlocked.Read(ref _bytesWritten);
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            _inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) =>
            throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            _inner.Write(buffer, offset, count);
            Interlocked.Add(ref _bytesWritten, count);
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count,
            CancellationToken cancellationToken)
        {
            await _inner.WriteAsync(buffer.AsMemory(offset, count), cancellationToken)
                .ConfigureAwait(false);
            Interlocked.Add(ref _bytesWritten, count);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            Interlocked.Add(ref _bytesWritten, buffer.Length);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_leaveOpen)
                _inner.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (!_leaveOpen)
                await _inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
