using System.Diagnostics;
using System.Text;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Security;
using LitSSHmcp.Core.Services.Storage;
using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace LitSSHmcp.Core.Services.SSH;

public class SshService : ISshService
{
    private readonly string _logDir;
    private readonly object _logLock = new();
    private DateTime _lastLogCleanupDate = DateTime.MinValue;
    private readonly ISshKnownHostsStore? _knownHosts;
    private readonly ISecurityOptionsProvider? _securityOptions;
    private readonly ITargetLimiter? _targetLimiter;
    private readonly ISshConnectionPool? _pool;

    public SshService()
    {
        _logDir = ConfigPaths.LogsDir;
        if (!Directory.Exists(_logDir))
            Directory.CreateDirectory(_logDir);
    }

    public SshService(ISshKnownHostsStore knownHosts, ISecurityOptionsProvider securityOptions, ITargetLimiter targetLimiter, ISshConnectionPool? pool = null)
        : this()
    {
        _knownHosts = knownHosts;
        _securityOptions = securityOptions;
        _targetLimiter = targetLimiter;
        _pool = pool;
    }

    /// <summary>获取一条（可能复用的）SSH 连接。启用连接池时命令执行完不断开、放回池；否则新建并在释放时断开。
    /// 池满员时有界等待（AcquireTimeoutSeconds），取消令牌可及时中断等待。</summary>
    private SshConnection OpenConnection(SshServerConfig server, CancellationToken ct = default)
    {
        var options = _securityOptions?.ConnectionPool;
        if (_pool is not null && options is { Enabled: true })
        {
            var lease = _pool.Rent(server, ct);
            return new SshConnection(lease.Client, lease.Dispose, lease.Invalidate);
        }

        var client = CreateSshClient(server);
        client.Connect();
        void Close()
        {
            try { client.Disconnect(); } catch { /* ignore */ }
            client.Dispose();
        }
        return new SshConnection(client, Close, Close);
    }

    private sealed class SshConnection : IDisposable
    {
        private readonly Action _release;
        private readonly Action _invalidate;
        private int _disposed;
        public SshConnection(SshClient client, Action release, Action invalidate)
        {
            Client = client;
            _release = release;
            _invalidate = invalidate;
        }

        public SshClient Client { get; }

        /// <summary>标记命令通道失效，池化连接将被丢弃而不是归还复用。</summary>
        public void Invalidate()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _invalidate();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                _release();
        }
    }

    /// <summary>获取一条（可能复用的）SFTP 连接；启用连接池时传输完不断开、放回池。池满员时有界等待，取消令牌可及时中断等待。</summary>
    private SftpConnection OpenSftpConnection(SshServerConfig server, CancellationToken ct = default)
    {
        var options = _securityOptions?.ConnectionPool;
        if (_pool is not null && options is { Enabled: true })
        {
            var lease = _pool.RentSftp(server, ct);
            return new SftpConnection(lease.Client, lease.Dispose);
        }

        var client = CreateSftpClient(server);
        client.Connect();
        return new SftpConnection(client, () =>
        {
            try { client.Disconnect(); } catch { /* ignore */ }
            client.Dispose();
        });
    }

    private sealed class SftpConnection : IDisposable
    {
        private readonly Action _release;
        public SftpConnection(SftpClient client, Action release)
        {
            Client = client;
            _release = release;
        }

        public SftpClient Client { get; }
        public void Dispose()
        {
            try { _release(); } catch { /* ignore */ }
        }
    }

    private void Log(string message, string level = "INFO")
    {
        try
        {
            var safeMessage = SecretRedactor.Redact(message);
            var logFile = Path.Combine(_logDir, $"ssh_{DateTime.Now:yyyyMMdd}.log");
            var timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
            var logEntry = $"[{timestamp}] [{level}] {safeMessage}{Environment.NewLine}";

            lock (_logLock)
            {
                CleanupOldLogs();
                File.AppendAllText(logFile, logEntry, Encoding.UTF8);
            }
        }
        catch { }
    }

    /// <summary>SSH 日志保留 7 天，避免无限增长并减少敏感信息长期留存。</summary>
    private void CleanupOldLogs()
    {
        if (_lastLogCleanupDate.Date == DateTime.Today)
            return;

        _lastLogCleanupDate = DateTime.Today;
        try
        {
            var cutoff = DateTime.Now.AddDays(-7);
            foreach (var file in Directory.EnumerateFiles(_logDir, "ssh_*.log"))
            {
                try
                {
                    if (File.GetLastWriteTime(file) < cutoff)
                        File.Delete(file);
                }
                catch { /* 单个日志删除失败忽略 */ }
            }
        }
        catch { /* 日志目录不可用时忽略 */ }
    }

    public async Task<bool> TestConnectionAsync(SshServerConfig server, CancellationToken ct = default)
        => (await ProbeConnectionAsync(server, ct)).Success;

    public async Task<ConnectionProbeResult> ProbeConnectionAsync(SshServerConfig server, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        return await Task.Run(() =>
        {
            try
            {
                Log($"Testing connection to {server.Host}:{server.Port} as {server.Username}");
                using var client = CreateSshClient(server);
                // 与交互式终端保持一致（SSH.NET 默认 30 秒）：首次连接可能因 DNS / KEX /
                // 主机密钥协商 / VPN 冷启动超过 10 秒，过短会让"测试连接"误报失败。
                client.ConnectionInfo.Timeout = TimeSpan.FromSeconds(30);
                client.Connect();
                Log($"Connection to {server.Host}:{server.Port} successful");
                client.Disconnect();
                return new ConnectionProbeResult { Success = true, Duration = sw.Elapsed };
            }
            catch (Exception ex)
            {
                Log($"Connection to {server.Host}:{server.Port} failed: {ex.Message}", "ERROR");
                return new ConnectionProbeResult
                {
                    Success = false,
                    ErrorKind = ClassifySshException(ex),
                    Error = ex.Message,
                    Duration = sw.Elapsed
                };
            }
        }, ct);
    }

    /// <summary>
    /// 把底层异常归类成模型可处置的失败类型。
    /// 只回 bool 会让"密码错 / 超时 / 主机密钥被换"三者不可分——
    /// 其中主机密钥变化可能是中间人攻击，必须能单独暴露。
    /// </summary>
    public static string ClassifySshException(Exception? ex)
    {
        for (var depth = 0; ex != null && depth < 5; depth++, ex = ex.InnerException)
        {
            switch (ex)
            {
                case Renci.SshNet.Common.SshAuthenticationException:
                    return "auth";
                case Renci.SshNet.Common.SshOperationTimeoutException:
                    return "timeout";
                case System.Net.Sockets.SocketException:
                    return "network";
                case OperationCanceledException:
                    return "timeout";
            }

            var msg = ex.Message ?? string.Empty;
            if (ContainsAny(msg, "host key", "fingerprint", "key exchange"))
                return "host_key";
            if (ContainsAny(msg, "authentication failed", "permission denied", "username/password"))
                return "auth";
            if (ContainsAny(msg, "channel request failed", "session channel open failed",
                    "channel open failed", "failed to open channel", "could not open channel"))
                return "channel";
            if (ContainsAny(msg, "timed out", "timeout"))
                return "timeout";
            if (ContainsAny(msg, "no route", "refused", "unreachable", "name or service", "not known", "network is"))
                return "network";
        }

        return "unknown";
    }

    private static bool ContainsAny(string haystack, params string[] needles) =>
        needles.Any(n => haystack.Contains(n, StringComparison.OrdinalIgnoreCase));

    public async Task<CommandResult> ExecuteCommandAsync(SshServerConfig server, string command, CancellationToken ct = default, int timeoutSeconds = 60)
    {
        return await Task.Run(() =>
        {
            if (!TryAcquireTarget($"ssh:{server.Id}", out var lease, out var limitReason))
                return RateLimitedCommand(limitReason);

            var sw = Stopwatch.StartNew();
            try
            {
                Log($"Executing command on {server.Host}:{server.Port}: {RedactSecrets(command, server)}");
                return ExecuteCommandWithRetry(server, command, timeoutSeconds, sw, ct);
            }
            catch (Exception ex)
            {
                sw.Stop();
                Log($"Command execution failed: {ex.Message}", "ERROR");
                return RedactResult(new CommandResult
                {
                    Success = false,
                    Error = ex.Message,
                    ErrorKind = ct.IsCancellationRequested ? "cancelled" : ClassifySshException(ex),
                    ExitCode = -1,
                    Duration = sw.Elapsed
                }, server);
            }
            finally
            {
                lease?.Dispose();
            }
        }, ct);
    }

    private CommandResult ExecuteCommandWithRetry(SshServerConfig server, string command, int timeoutSeconds, Stopwatch sw,
        CancellationToken ct)
    {
        using var conn = OpenConnection(server, ct);
        try
        {
            return ExecuteCommandOnClient(conn.Client, server, command, timeoutSeconds, sw, ct);
        }
        catch (Exception ex) when (IsSafeChannelFailure(ex))
        {
            // 旧池化连接可能在 TCP 仍 IsConnected 时已无法打开 session/command channel。
            // 只对“打开通道失败”做一次安全重试；命令可能已执行的网络中断不在此列。
            conn.Invalidate();
            Log($"Command channel failed; evicted connection and retrying once: {ex.Message}", "WARN");
            using var retry = OpenConnection(server, ct);
            try
            {
                return ExecuteCommandOnClient(retry.Client, server, command, timeoutSeconds, sw, ct);
            }
            catch
            {
                retry.Invalidate();
                throw;
            }
        }
        catch
        {
            conn.Invalidate();
            throw;
        }
    }

    private CommandResult ExecuteCommandOnClient(SshClient client, SshServerConfig server, string command,
        int timeoutSeconds, Stopwatch sw, CancellationToken ct)
    {
        using var cmd = client.CreateCommand(command);
        cmd.CommandTimeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 3600));
        cmd.ExecuteAsync(ct).GetAwaiter().GetResult();
        var result = cmd.Result ?? string.Empty;
        sw.Stop();

        Log($"Command executed, exit code: {cmd.ExitStatus}, duration: {sw.ElapsedMilliseconds}ms");
        if (!string.IsNullOrEmpty(result))
            Log($"Command output: {RedactSecrets(result.Substring(0, Math.Min(result.Length, 500)), server)}");

        return RedactResult(new CommandResult
        {
            Success = cmd.ExitStatus == 0,
            Output = result,
            Error = cmd.Error,
            ExitCode = cmd.ExitStatus ?? -1,
            Duration = sw.Elapsed
        }, server);
    }

    private static bool IsSafeChannelFailure(Exception? ex)
    {
        for (var depth = 0; ex is not null && depth < 5; depth++, ex = ex.InnerException)
        {
            var message = ex.Message ?? string.Empty;
            if (ContainsAny(message, "channel request failed", "session channel open failed",
                    "channel open failed", "failed to open channel", "could not open channel"))
                return true;
        }
        return false;
    }

    public async Task<CommandResult> ExecuteWithSudoAsync(SshServerConfig server, string command, CancellationToken ct = default, int timeoutSeconds = 60)
    {
        var effectiveTimeout = Math.Clamp(timeoutSeconds, 1, 3600);
        return await Task.Run(() =>
        {
            if (!TryAcquireTarget($"ssh:{server.Id}", out var lease, out var limitReason))
                return RateLimitedCommand(limitReason);

            var sw = Stopwatch.StartNew();
            SshConnection? connection = null;
            try
            {
                Log($"Executing sudo command on {server.Host}:{server.Port}");

                // 去掉 AI 可能在命令里自带的 `sudo` 前缀：否则在"已是 root/目标用户"的直连路径下会执行
                // 一个无 tty 的 `sudo ...`，sudo 会直接报 "a password is required"，而我们的提权密码注入
                // 只走 sudo/su 的交互式通道，管不到 AI 自带的那层 sudo。
                var effectiveCommand = StripSudoPrefix(command);

                connection = OpenConnection(server, ct);
                var client = connection.Client;

                CommandResult Execute() => server.SudoType switch
                {
                    SudoType.None => ExecuteCommandDirect(client, effectiveCommand, sw, effectiveTimeout),
                    SudoType.CurrentUser => ExecuteWithCurrentUserSudo(client, server, effectiveCommand, sw, effectiveTimeout),
                    SudoType.RootUser => server.Username == "root"
                        ? ExecuteCommandDirect(client, effectiveCommand, sw, effectiveTimeout)
                        : ExecuteWithSuUser(client, server, "root", effectiveCommand, sw, effectiveTimeout),
                    SudoType.CustomUser => string.IsNullOrEmpty(server.SudoUsername) || server.Username == server.SudoUsername
                        ? ExecuteCommandDirect(client, effectiveCommand, sw, effectiveTimeout)
                        : ExecuteWithSuUser(client, server, server.SudoUsername, effectiveCommand, sw, effectiveTimeout),
                    SudoType.Auto => ExecuteAutoSudo(client, server, effectiveCommand, sw, effectiveTimeout),
                    _ => ExecuteCommandDirect(client, effectiveCommand, sw, effectiveTimeout)
                };

                // 最终结果统一脱敏（即使内层已脱敏，这里再兜底，确保任何路径/异常都不外泄密码）
                var result = Execute();
                result.Escalation ??= server.SudoType switch
                {
                    SudoType.CurrentUser => "sudo",
                    SudoType.RootUser or SudoType.CustomUser => "su",
                    _ => "direct"
                };
                return RedactResult(result, server);
            }
            catch (Exception ex)
            {
                sw.Stop();
                connection?.Invalidate();
                Log($"Sudo command execution failed: {ex.Message}", "ERROR");
                return RedactResult(new CommandResult
                {
                    Success = false,
                    Error = ex.Message,
                    ExitCode = -1,
                    Duration = sw.Elapsed
                }, server);
            }
            finally
            {
                connection?.Dispose();
                lease?.Dispose();
            }
        }, ct);
    }

    private CommandResult ExecuteCommandDirect(SshClient client, string command, Stopwatch sw, int timeoutSeconds = 60)
    {
        using var cmd = client.CreateCommand(command);
        cmd.CommandTimeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 3600));
        var result = cmd.Execute();
        sw.Stop();

        Log($"Command executed, exit code: {cmd.ExitStatus}, duration: {sw.ElapsedMilliseconds}ms");

        return new CommandResult
        {
            Success = cmd.ExitStatus == 0,
            Output = result,
            Error = cmd.Error,
            ExitCode = cmd.ExitStatus ?? -1,
            Duration = sw.Elapsed,
            Escalation = "direct"
        };
    }

    private CommandResult ExecuteWithCurrentUserSudo(SshClient client, SshServerConfig server, string command, Stopwatch sw, int timeoutSeconds = SudoShellTimeoutSeconds)
    {
        var password = server.SudoPassword ?? server.Password ?? string.Empty;
        // sudo -S 从 stdin 读取密码（不依赖 tty）；/bin/sh -c 兼容各发行版(不依赖 bash)；-p '' 关闭提示语。
        var sudoCmd = $"sudo -S -p '' /bin/sh -c '{command.Replace("'", "'\\''")}'";

        var result = ExecuteWithStdinPassword(client, sudoCmd, password, sw, timeoutSeconds);

        // 部分发行版(RHEL/CentOS 的 Defaults requiretty 等)要求 sudo 必须有 tty，exec 通道无 tty 会被拒；
        // 此时回退到交互式 shell(pty) 重新执行（不兜底下发密码，避免误写到已运行命令的 stdin）。
        if (!result.Success && RequiresTty(result))
            result = ExecuteWithPasswordViaShell(client, sudoCmd, password, sw, fallbackSendPassword: false, timeoutSeconds: timeoutSeconds);

        result.Escalation = "sudo";
        return result;
    }

    /// <summary>判断失败是否因"需要 tty"（requiretty / 无终端）。</summary>
    public static bool RequiresTty(CommandResult result)
    {
        var text = ((result.Error ?? string.Empty) + "\n" + (result.Output ?? string.Empty)).ToLowerInvariant();
        return text.Contains("must have a tty")
            || text.Contains("you must have a tty")
            || text.Contains("a tty is required")
            || text.Contains("a terminal is required")
            || text.Contains("no tty present")
            || text.Contains("is not a terminal");
    }

    /// <summary>
    /// 通过 exec 通道执行命令，并把提权密码写入其 stdin（sudo -S 从 stdin 读密码）。
    /// 这是 SSH.NET 官方推荐的 sudo -S 用法，不依赖交互式 shell，也不会有密码回显。
    /// </summary>
    private CommandResult ExecuteWithStdinPassword(SshClient client, string command, string password, Stopwatch sw, int timeoutSeconds = SudoShellTimeoutSeconds)
    {
        using var cmd = client.CreateCommand(command);
        cmd.CommandTimeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 3600));
        try
        {
            // 先启动执行，再获取 stdin（SSH.NET 2026 要求：输入流只能在执行期间使用）
            var async = cmd.BeginExecute();
            Stream? stdin = null;
            try
            {
                stdin = cmd.CreateInputStream();
                // 即使密码为空也写一行，避免 sudo 一直等 stdin 造成挂起
                var bytes = Encoding.UTF8.GetBytes((password ?? string.Empty) + "\n");
                stdin.Write(bytes, 0, bytes.Length);
                stdin.Flush();
            }
            catch (Exception ex)
            {
                Log($"写入 sudo 密码失败: {ex.Message}", "ERROR");
            }

            var stdout = new StringBuilder();
            using (var reader = new StreamReader(cmd.OutputStream, Encoding.UTF8))
            {
                var buffer = new char[4096];
                int read;
                while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
                    stdout.Append(buffer, 0, read);
            }

            cmd.EndExecute(async);
            stdin?.Dispose();
            sw.Stop();

            var output = Redact(stdout.ToString(), password);
            var error = Redact(cmd.Error ?? string.Empty, password);
            var exit = cmd.ExitStatus ?? -1;
            return new CommandResult
            {
                Success = exit == 0,
                Output = output,
                Error = exit == 0 ? string.Empty : DescribeSudoFailure(error + "\n" + output),
                ErrorKind = cmd.ExitStatus is null ? "timeout" : null,
                ExitCode = exit,
                Duration = sw.Elapsed
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            Log($"sudo (stdin) execution failed: {ex.Message}", "ERROR");
            return new CommandResult { Success = false, Error = ex.Message, ExitCode = -1, Duration = sw.Elapsed };
        }
    }

    private CommandResult ExecuteWithSuUser(SshClient client, SshServerConfig server, string targetUser, string command, Stopwatch sw, int timeoutSeconds = SudoShellTimeoutSeconds)
    {
        var password = server.SudoPassword ?? string.Empty;
        var escapedCmd = command.Replace("'", "'\\''");
        var shellCmd = $"su - {targetUser} -c '{escapedCmd}'";
        var result = ExecuteWithPasswordViaShell(client, shellCmd, password, sw, timeoutSeconds: timeoutSeconds);
        result.Escalation = "su";
        return result;
    }

    /// <summary>
    /// 自动提权：先试"当前用户 sudo"(用配置的提权密码)，失败(未授权/密码不通过)再回退 <c>su - root</c>。
    /// 适配"登录账号不在 sudoers、但可以 su 到 root"或反之的环境，无需用户事先判断。
    /// </summary>
    private CommandResult ExecuteAutoSudo(SshClient client, SshServerConfig server, string command, Stopwatch sw, int timeoutSeconds = SudoShellTimeoutSeconds)
    {
        if (server.Username == "root")
            return ExecuteCommandDirect(client, command, sw, timeoutSeconds);

        var viaSudo = ExecuteWithCurrentUserSudo(client, server, command, sw, timeoutSeconds);
        if (viaSudo.Success)
        {
            viaSudo.Escalation = "auto:sudo";
            return viaSudo;
        }

        var viaSu = ExecuteWithSuUser(client, server, "root", command, sw, timeoutSeconds);
        if (viaSu.Success)
        {
            viaSu.Escalation = "auto:su";
            return viaSu;
        }

        var sudoErr = string.IsNullOrWhiteSpace(viaSudo.Error) ? "(无)" : viaSudo.Error.Trim();
        var suErr = string.IsNullOrWhiteSpace(viaSu.Error) ? "(无)" : viaSu.Error.Trim();
        return new CommandResult
        {
            Success = false,
            Output = viaSu.Output.Length >= viaSudo.Output.Length ? viaSu.Output : viaSudo.Output,
            Escalation = "auto:failed",
            Error = $"自动提权失败。sudo: {sudoErr}；su: {suErr}",
            ErrorKind = viaSudo.ErrorKind ?? viaSu.ErrorKind,
            ExitCode = viaSu.ExitCode,
            Duration = sw.Elapsed
        };
    }

    // sudo/su 交互式提权的整体等待上限（秒）。提权命令可能较慢（装包/重启服务），必须给足时间；
    // 旧实现把"未取到退出码(-1)"也当作成功，导致失败被吞掉，这里改为明确超时。
    private const int SudoShellTimeoutSeconds = 120;

    private CommandResult ExecuteWithPasswordViaShell(SshClient client, string command, string password, Stopwatch sw, bool fallbackSendPassword = true, int timeoutSeconds = SudoShellTimeoutSeconds)
    {
        try
        {
            using var shell = client.CreateShellStream("xterm", 80, 24, 800, 600, 4096);
            
            var output = new StringBuilder();
            var passwordSent = false;
            var startTime = DateTime.UtcNow;
            var lastOutputTime = DateTime.UtcNow;

            // 关键：必须由外层 shell 回传退出码标记。此前从未写入过标记，
            // 导致 exitCode 恒为 -1 且被判定为成功 —— sudo 命令无论成败都报成功。
            shell.WriteLine(command + "; echo LITSSH_EXIT:$?");
            Thread.Sleep(300);

            var effectiveShellTimeout = Math.Clamp(timeoutSeconds, 1, 3600);
            while ((DateTime.UtcNow - startTime).TotalSeconds < effectiveShellTimeout)
            {
                if (shell.DataAvailable)
                {
                    var before = output.Length;
                    output.Append(shell.Read());
                    if (output.Length > before)
                        lastOutputTime = DateTime.UtcNow;

                    if (TryParseExitMarker(output.ToString(), out _))
                        break;

                    if (!passwordSent && LooksLikePasswordPrompt(output.ToString()))
                    {
                        shell.Write(password + "\n");
                        passwordSent = true;
                        Thread.Sleep(200);
                    }
                }

                var elapsed = (DateTime.UtcNow - startTime).TotalSeconds;
                var idle = (DateTime.UtcNow - lastOutputTime).TotalSeconds;

                // 兜底 1：等待 3 秒仍没识别到密码提示（提示被吞/本地化/自定义）且配置了密码 → 主动下发一次，
                // 避免 su/sudo 一直等密码把整个调用拖到超时。
                if (!passwordSent && !string.IsNullOrEmpty(password) && elapsed > 3 && fallbackSendPassword)
                {
                    shell.Write(password + "\n");
                    passwordSent = true;
                    Thread.Sleep(200);
                }
                // 兜底 2：没配置提权密码，无法交互式提权 → 5 秒后不再空等
                else if (!passwordSent && string.IsNullOrEmpty(password) && elapsed > 5)
                {
                    break;
                }
                // 已喂过密码且 30 秒无新输出：远端大概率已结束(标记丢失)或卡住，按超时退出
                else if (passwordSent && idle > 30)
                {
                    break;
                }

                Thread.Sleep(50);
            }

            var fullOutput = output.ToString();
            // 返回给 AI 的输出必须脱敏：即使远端回显了密码，也绝不外泄
            var safeOutput = Redact(fullOutput, password);
            var exitCode = TryParseExitMarker(fullOutput, out var parsedCode) ? parsedCode : -1;

            sw.Stop();
            Log($"Sudo command executed via shell, exit code: {exitCode}, duration: {sw.ElapsedMilliseconds}ms");

            var timedOut = exitCode < 0;
            string? error = null;
            string? errorKind = null;
            if (timedOut)
            {
                errorKind = "timeout";
                error = string.IsNullOrEmpty(password)
                    ? "未配置提权密码(su/sudo 需要密码), 无法提权; 请在服务器配置里填写提权密码(SudoPassword)。"
                    : $"sudo/su 执行超时或未取得退出码({effectiveShellTimeout}秒内未回传 LITSSH_EXIT); " +
                      "若因 requiretty/提示未识别导致, 请检查该服务器的提权方式, 或改用 ssh_execute_command。";
            }
            else if (exitCode != 0)
            {
                error = DescribeSudoFailure(safeOutput);
            }

            return new CommandResult
            {
                Success = exitCode == 0,
                Output = StripExitMarker(safeOutput),
                Error = error ?? string.Empty,
                ErrorKind = errorKind,
                ExitCode = exitCode,
                Duration = sw.Elapsed
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            Log($"Shell execution failed: {ex.Message}", "ERROR");
            return new CommandResult
            {
                Success = false,
                Error = ex.Message,
                ExitCode = -1,
                Duration = sw.Elapsed
            };
        }
    }

    /// <summary>
    /// 识别 sudo / su 的密码提示。此前只匹配 "[sudo]"/"password for"，导致 `su` 的 "Password:"
    /// 提示不被识别、密码从未发送，最终 30 秒超时（旧实现又把超时当成功，掩盖了这个 bug）。
    /// </summary>
    public static bool LooksLikePasswordPrompt(string text)
    {
        var t = text.ToLowerInvariant();
        return t.Contains("[sudo]")
            || t.Contains("password for")
            || t.Contains("password:")
            || t.Contains("密码")
            || t.Contains("passwort")          // 德语
            || t.Contains("mot de passe")      // 法语
            || t.Contains("contraseña")        // 西语
            || t.Contains("kennwort");         // 德语(密码的另一种写法)
    }

    /// <summary>去掉 AI 命令里自带的 `sudo` 前缀（`sudo cmd` 形式），避免与外层提权叠加、以及无 tty 时报错。</summary>
    public static string StripSudoPrefix(string command)
    {
        var t = command.TrimStart();
        if (t == "sudo")
            return string.Empty;

        if (t.StartsWith("sudo ", StringComparison.Ordinal))
        {
            var rest = t[5..].TrimStart();
            // 仅剥离"sudo 后直接是命令"的情形；若后随 sudo 选项（以 '-' 开头）则保留，避免误删 -u/-S 等
            if (rest.Length > 0 && !rest.StartsWith('-'))
                return rest;
        }

        return command;
    }

    private static string Redact(string text, string? password) =>
        string.IsNullOrEmpty(password) ? text : text.Replace(password, "******");

    /// <summary>对一段文本脱敏：替换该服务器所有非空口令/密钥（SSH 密码、密钥口令、提权密码）。</summary>
    private static string RedactSecrets(string? text, SshServerConfig server)
    {
        if (string.IsNullOrEmpty(text))
            return text ?? string.Empty;

        var result = text;
        foreach (var secret in new[] { server.Password, server.KeyFilePassphrase, server.SudoPassword })
            if (!string.IsNullOrEmpty(secret))
                result = result.Replace(secret, "******");
        return result;
    }

    /// <summary>对返回结果做最终脱敏（Output/Error），保证任何路径（含异常）都不把密码带给调用方/AI 客户端。</summary>
    private static CommandResult RedactResult(CommandResult result, SshServerConfig server)
    {
        result.Output = RedactSecrets(result.Output, server);
        result.Error = RedactSecrets(result.Error, server);
        return result;
    }

    private const string ExitMarkerPrefix = "LITSSH_EXIT:";

    /// <summary>
    /// 解析退出码标记。必须"行首 + 紧跟数字"，以排除交互式 shell**回显命令行**里
    /// 出现的字面量 <c>LITSSH_EXIT:$?</c>（否则 shell 一收到回显就误判为已结束）。
    /// </summary>
    public static bool TryParseExitMarker(string output, out int code)
    {
        code = -1;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith(ExitMarkerPrefix, StringComparison.Ordinal))
                continue;

            var rest = line[ExitMarkerPrefix.Length..].Trim();
            if (rest.Length == 0 || !char.IsDigit(rest[0]))
                continue;

            var digits = new string(rest.TakeWhile(char.IsDigit).ToArray());
            if (int.TryParse(digits, out code))
                return true;
        }

        return false;
    }

    private static string DescribeSudoFailure(string output)
    {
        if (output.Contains("a password is required", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("a terminal is required", StringComparison.OrdinalIgnoreCase))
            return "提权失败：sudo/su 未获得密码（请检查该服务器的 SudoType / SudoPassword 配置是否完整）。";

        var last = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
        return string.IsNullOrEmpty(last) ? "提权命令执行失败。" : last;
    }

    public async Task<FileTransferResult> UploadFileAsync(SshServerConfig server, string localPath, string remotePath, IProgress<FileTransferProgress>? progress = null, CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            if (!TryAcquireTarget($"ssh:{server.Id}", out var lease, out var limitReason))
                return RateLimitedFile(limitReason);

            var sw = Stopwatch.StartNew();
            try
            {
                var fileInfo = new FileInfo(localPath);
                if (!fileInfo.Exists)
                {
                    Log($"Upload failed: local file not found: {localPath}", "ERROR");
                    return new FileTransferResult { Success = false, Message = $"File not found: {localPath}" };
                }

                var totalBytes = fileInfo.Length;
                Log($"Uploading {localPath} ({totalBytes} bytes) to {server.Host}:{remotePath}");

                try
                {
                    using var conn = OpenSftpConnection(server, ct);
                    var sftp = conn.Client;
                    Log("SFTP connection established");

                    var dir = Path.GetDirectoryName(remotePath)?.Replace('\\', '/');
                    if (!string.IsNullOrEmpty(dir))
                    {
                        try { sftp.CreateDirectory(dir); } catch { }
                    }

                    using var fileStream = File.OpenRead(localPath);
                    long uploaded = 0;

                    sftp.UploadFile(fileStream, remotePath, (uploadedBytes) =>
                    {
                        // SSH.NET 回调参数是“累计已上传字节数”，不是本次增量；直接覆盖避免二次累加。
                        uploaded = (long)uploadedBytes;
                        progress?.Report(new FileTransferProgress
                        {
                            BytesTransferred = uploaded,
                            TotalBytes = totalBytes
                        });
                    });

                    sw.Stop();
                    Log($"Upload completed via SFTP, duration: {sw.ElapsedMilliseconds}ms");
                    return new FileTransferResult
                    {
                        Success = true,
                        Message = "Upload completed (SFTP)",
                        BytesTransferred = totalBytes,
                        Duration = sw.Elapsed
                    };
                }
                catch (Exception sftpEx)
                {
                    Log($"SFTP upload failed: {sftpEx.Message}, trying SSH exec fallback", "WARN");
                    return UploadViaSshExec(server, localPath, remotePath, totalBytes, sw);
                }
            }
            catch (Exception ex)
            {
                sw.Stop();
                Log($"Upload failed: {ex.Message}", "ERROR");
                return new FileTransferResult
                {
                    Success = false,
                    Message = $"Upload failed: {ex.Message}",
                    Duration = sw.Elapsed
                };
            }
            finally
            {
                lease?.Dispose();
            }
        }, ct);
    }

    public async Task<FileTransferResult> DownloadFileAsync(SshServerConfig server, string remotePath, string localPath, IProgress<FileTransferProgress>? progress = null, CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            if (!TryAcquireTarget($"ssh:{server.Id}", out var lease, out var limitReason))
                return RateLimitedFile(limitReason);

            var sw = Stopwatch.StartNew();
            var tempPath = localPath + ".tmp";

            try
            {
                var dir = Path.GetDirectoryName(localPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                Log($"Downloading {server.Host}:{remotePath} to {localPath}");

                try
                {
                    using var conn = OpenSftpConnection(server, ct);
                    var sftp = conn.Client;
                    Log("SFTP connection established");

                    if (!sftp.Exists(remotePath))
                    {
                        Log($"Remote file not found: {remotePath}", "ERROR");
                        return new FileTransferResult { Success = false, Message = $"Remote file not found: {remotePath}" };
                    }

                    var fileInfo = sftp.GetAttributes(remotePath);
                    var totalBytes = (long)fileInfo.Size;
                    Log($"Remote file size: {totalBytes} bytes");

                    using (var fileStream = File.Create(tempPath))
                    {
                        long downloaded = 0;

                        sftp.DownloadFile(remotePath, fileStream, (downloadedBytes) =>
                        {
                            // 同上：SSH.NET 回调是累计已下载字节数，直接覆盖。
                            downloaded = (long)downloadedBytes;
                            progress?.Report(new FileTransferProgress
                            {
                                BytesTransferred = downloaded,
                                TotalBytes = totalBytes
                            });
                        });
                    }

                    if (File.Exists(localPath))
                        File.Delete(localPath);
                    File.Move(tempPath, localPath);

                    sw.Stop();
                    Log($"Download completed via SFTP, duration: {sw.ElapsedMilliseconds}ms");
                    return new FileTransferResult
                    {
                        Success = true,
                        Message = "Download completed (SFTP)",
                        BytesTransferred = totalBytes,
                        Duration = sw.Elapsed
                    };
                }
                catch (Exception sftpEx)
                {
                    Log($"SFTP download failed: {sftpEx.Message}, trying SSH exec fallback", "WARN");
                    if (File.Exists(tempPath))
                    {
                        try { File.Delete(tempPath); } catch { }
                    }

                    return DownloadViaSshExec(server, remotePath, localPath, sw);
                }
            }
            catch (Exception ex)
            {
                sw.Stop();
                Log($"Download failed: {ex.Message}", "ERROR");
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
                return new FileTransferResult
                {
                    Success = false,
                    Message = $"Download failed: {ex.Message}",
                    Duration = sw.Elapsed
                };
            }
            finally
            {
                lease?.Dispose();
            }
        }, ct);
    }

    private FileTransferResult UploadViaSshExec(SshServerConfig server, string localPath, string remotePath, long totalBytes, Stopwatch sw)
    {
        try
        {
            using var conn = OpenConnection(server);
            var client = conn.Client;

            var dir = Path.GetDirectoryName(remotePath)?.Replace('\\', '/');
            if (!string.IsNullOrEmpty(dir))
            {
                using var mkdirCmd = client.CreateCommand($"mkdir -p '{dir}'");
                mkdirCmd.Execute();
            }

            var fileContent = File.ReadAllText(localPath);
            var escapedPath = remotePath.Replace("'", "'\\''");

            using var cmd = client.CreateCommand($"cat > '{escapedPath}' << 'LITSSH_EOF'\n{fileContent}\nLITSSH_EOF");
            cmd.CommandTimeout = TimeSpan.FromSeconds(60);
            var result = cmd.Execute();

            sw.Stop();

            if (cmd.ExitStatus == 0)
            {
                Log($"Upload completed via SSH exec fallback, duration: {sw.ElapsedMilliseconds}ms");
                return new FileTransferResult
                {
                    Success = true,
                    Message = "Upload completed (SSH exec fallback)",
                    BytesTransferred = totalBytes,
                    Duration = sw.Elapsed
                };
            }
            else
            {
                Log($"SSH exec upload failed: {cmd.Error}", "ERROR");
                return new FileTransferResult
                {
                    Success = false,
                    Message = $"Upload failed via SSH exec: {cmd.Error}",
                    Duration = sw.Elapsed
                };
            }
        }
        catch (Exception ex)
        {
            sw.Stop();
            Log($"SSH exec upload failed: {ex.Message}", "ERROR");
            return new FileTransferResult
            {
                Success = false,
                Message = $"Upload failed (both SFTP and SSH exec): {ex.Message}",
                Duration = sw.Elapsed
            };
        }
    }

    private FileTransferResult DownloadViaSshExec(SshServerConfig server, string remotePath, string localPath, Stopwatch sw)
    {
        try
        {
            using var conn = OpenConnection(server);
            var client = conn.Client;

            var escapedPath = remotePath.Replace("'", "'\\''");

            using var cmd = client.CreateCommand($"cat '{escapedPath}'");
            cmd.CommandTimeout = TimeSpan.FromSeconds(60);
            var content = cmd.Execute();

            sw.Stop();

            if (cmd.ExitStatus == 0)
            {
                var dir = Path.GetDirectoryName(localPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                File.WriteAllText(localPath, content);

                Log($"Download completed via SSH exec fallback, duration: {sw.ElapsedMilliseconds}ms");
                return new FileTransferResult
                {
                    Success = true,
                    Message = "Download completed (SSH exec fallback)",
                    BytesTransferred = content.Length,
                    Duration = sw.Elapsed
                };
            }
            else
            {
                Log($"SSH exec download failed: {cmd.Error}", "ERROR");
                return new FileTransferResult
                {
                    Success = false,
                    Message = $"Download failed via SSH exec: {cmd.Error}",
                    Duration = sw.Elapsed
                };
            }
        }
        catch (Exception ex)
        {
            sw.Stop();
            Log($"SSH exec download failed: {ex.Message}", "ERROR");
            return new FileTransferResult
            {
                Success = false,
                Message = $"Download failed (both SFTP and SSH exec): {ex.Message}",
                Duration = sw.Elapsed
            };
        }
    }

    /// <summary>单次列目录最多返回的条目数，避免 /proc、node_modules 之类的目录打爆上下文。</summary>
    private const int MaxListEntries = 500;

    public async Task<RemoteFileListResult> ListRemoteFilesAsync(SshServerConfig server, string remotePath, CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            Exception? sftpFailure = null;
            try
            {
                Log($"Listing files in {server.Host}:{remotePath}");
                using var conn = OpenSftpConnection(server, ct);
                var sftp = conn.Client;

                var files = sftp.ListDirectory(remotePath);
                Log($"Listed {files.Count()} files via SFTP");
                var mapped = files
                    .Where(f => f.Name != "." && f.Name != "..")
                    .Select(f => new RemoteFileInfo
                    {
                        Name = f.Name,
                        FullName = f.FullName,
                        Size = (long)f.Length,
                        LastModified = f.LastWriteTimeUtc,
                        IsDirectory = f.IsDirectory,
                        IsSymbolicLink = f.IsSymbolicLink,
                        Permissions = FormatPermissions(f)
                    })
                    .ToArray();

                EnrichOwners(server, remotePath, mapped);

                return new RemoteFileListResult
                {
                    Success = true,
                    Files = mapped.Take(MaxListEntries).ToArray(),
                    Truncated = mapped.Length > MaxListEntries
                };
            }
            catch (Exception ex)
            {
                sftpFailure = ex;
                Log($"SFTP list failed: {ex.Message}, trying SSH exec fallback", "WARN");
            }

            try
            {
                using var conn = OpenConnection(server, ct);
                var client = conn.Client;

                var escapedPath = remotePath.Replace("'", "'\\''");
                using var cmd = client.CreateCommand($"ls -la '{escapedPath}'");
                cmd.CommandTimeout = TimeSpan.FromSeconds(30);
                var result = cmd.Execute();

                if (cmd.ExitStatus != 0)
                {
                    var detail = string.IsNullOrWhiteSpace(cmd.Error) ? "ls 返回非零退出码" : cmd.Error;
                    return new RemoteFileListResult { Success = false, ErrorKind = "list_failed", Error = detail };
                }

                Log($"Listed files via SSH exec fallback");
                var entries = result.Split('\n')
                    .Where(line => !string.IsNullOrWhiteSpace(line) && !line.StartsWith("total"))
                    .Select(line =>
                    {
                        var parts = line.Split(new[] { ' ' }, 9, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 9)
                        {
                            var name = parts[8];
                            var isDir = parts[0].StartsWith("d");
                            var isLink = parts[0].StartsWith("l");
                            long.TryParse(parts[4], out var size);

                            return new RemoteFileInfo
                            {
                                Name = name,
                                FullName = remotePath.TrimEnd('/') + "/" + name,
                                Size = size,
                                IsDirectory = isDir,
                                IsSymbolicLink = isLink,
                                Permissions = parts[0],
                                Owner = parts.Length >= 4 ? parts[2] + "/" + parts[3] : string.Empty
                            };
                        }
                        return null;
                    })
                    .Where(f => f != null && f.Name != "." && f.Name != "..")
                    .Cast<RemoteFileInfo>()
                    .ToArray();

                return new RemoteFileListResult
                {
                    Success = true,
                    Files = entries.Take(MaxListEntries).ToArray(),
                    Truncated = entries.Length > MaxListEntries
                };
            }
            catch (Exception ex)
            {
                Log($"SSH exec list failed: {ex.Message}", "ERROR");
                // 关键：绝不返回空数组冒充"空目录"。列目录失败必须让调用方看到。
                return new RemoteFileListResult
                {
                    Success = false,
                    ErrorKind = ClassifySshException(ex),
                    Error = string.IsNullOrWhiteSpace(ex.Message)
                        ? (sftpFailure?.Message ?? "列目录失败")
                        : ex.Message
                };
            }
        }, ct);
    }

    /// <summary>
    /// 纯 SFTP 列目录：整个流程只有 SFTP 协议调用，绝不执行 shell 命令。
    /// 无 shell 权限账号的 exec 请求可能挂起到超时，一旦占用连接池（默认每服务器 1 条）
    /// 就会连锁堵死后续 SFTP 调用；这里主动避开 exec 路径。
    /// 属主改由 SFTP attributes 的 UserId/GroupId 显示为 uid:gid（不调用 ls -la）。
    /// </summary>
    public async Task<RemoteFileListResult> ListRemoteFilesSftpOnlyAsync(SshServerConfig server, string remotePath, CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            try
            {
                Log($"Listing files via SFTP-only in {server.Host}:{remotePath}");
                using var conn = OpenSftpConnection(server, ct);
                var files = conn.Client.ListDirectory(remotePath);
                var mapped = files
                    .Where(f => f.Name != "." && f.Name != "..")
                    .Select(f => new RemoteFileInfo
                    {
                        Name = f.Name,
                        FullName = f.FullName,
                        Size = (long)f.Length,
                        LastModified = f.LastWriteTimeUtc,
                        IsDirectory = f.IsDirectory,
                        IsSymbolicLink = f.IsSymbolicLink,
                        Permissions = FormatPermissions(f),
                        Owner = FormatSftpOwner(f)
                    })
                    .ToArray();

                Log($"Listed {mapped.Length} files via SFTP-only");
                return new RemoteFileListResult
                {
                    Success = true,
                    Files = mapped.Take(MaxListEntries).ToArray(),
                    Truncated = mapped.Length > MaxListEntries
                };
            }
            catch (Exception ex)
            {
                Log($"SFTP-only list failed: {ex.Message}", "ERROR");
                // 不回退 shell：明确告知失败原因，并提示账号无 shell 权限时的处置方向。
                return new RemoteFileListResult
                {
                    Success = false,
                    ErrorKind = ClassifySshException(ex),
                    Error = $"{ex.Message}（纯 SFTP 模式，未执行 shell 命令；若账号无 shell 权限请确认 SFTP 子系统已启用）"
                };
            }
        }, ct);
    }

    /// <summary>
    /// 通过 SFTP 解析 home：ListDirectory(".") 会返回服务端解析后的绝对路径条目，
    /// 取其中 name=="." / ".." 项的 FullName 推导 home，全程不执行 shell 命令。
    /// </summary>
    public async Task<string?> ResolveHomeViaSftpAsync(SshServerConfig server, CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            try
            {
                using var conn = OpenSftpConnection(server, ct);
                // SSH.NET 的 ListDirectory 是惰性枚举，每次枚举都会重发请求；一次性物化。
                var entries = conn.Client.ListDirectory(".").ToArray();
                var current = entries.FirstOrDefault(f => f.Name == ".");
                if (current is not null && !string.IsNullOrWhiteSpace(current.FullName))
                {
                    var full = current.FullName.TrimEnd('/');
                    if (full.StartsWith('/'))
                        return full;
                }
                // 退一步：用任一普通文件的绝对路径取父目录（home 下确有文件时）。
                var sample = entries.FirstOrDefault(f => f.Name != "." && f.Name != "..");
                if (sample is not null && sample.FullName.StartsWith('/'))
                {
                    var idx = sample.FullName.LastIndexOf('/');
                    if (idx > 0)
                        return sample.FullName[..idx];
                }
                return null;
            }
            catch (Exception ex)
            {
                Log($"Resolve home via SFTP failed: {ex.Message}", "WARN");
                return null;
            }
        }, ct);
    }

    /// <summary>SFTP 属性里的 uid/gid 转成可读标记；无用户名解析时保留数字形式。</summary>
    private static string FormatSftpOwner(Renci.SshNet.Sftp.ISftpFile file)
    {
        try
        {
            var a = file.Attributes;
            return $"{a.UserId}:{a.GroupId}";
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>远程路径是否存在。</summary>
    public async Task<bool> RemoteFileExistsAsync(SshServerConfig server, string remotePath, CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            try
            {
                using var conn = OpenSftpConnection(server, ct);
                return conn.Client.Exists(remotePath);
            }
            catch
            {
                return false;
            }
        }, ct);
    }

    /// <summary>清洗后的文件名若与本地已有文件重名，追加 (1)(2)… 避免静默覆盖。</summary>
    internal static string MakeUniquePath(string path)
    {
        if (!File.Exists(path))
            return path;

        var dir = Path.GetDirectoryName(path) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 1; ; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate))
                return candidate;
        }
    }

    public async Task<BatchTransferResult> DownloadBatchAsync(SshServerConfig server, IReadOnlyList<string> remotePaths,
        string localDirectory, bool recursive, int maxFiles, long maxTotalBytes, Func<string, bool>? overwriteResolver = null, CancellationToken ct = default,
        IProgress<BatchTransferFileProgress>? progress = null)
    {
        return await Task.Run(() =>
        {
            if (!TryAcquireTarget($"ssh:{server.Id}", out var limitLease, out var limitReason))
                return new BatchTransferResult { Success = false, Error = limitReason, ErrorKind = "rate_limited" };

            var result = new BatchTransferResult();
            var sw = Stopwatch.StartNew();
            try
            {
                using var conn = OpenSftpConnection(server, ct);
                var sftp = conn.Client;

                var cap = Math.Clamp(maxFiles, 1, 5000);
                var items = new List<(string Remote, string Relative)>();
                foreach (var path in remotePaths)
                {
                    if (ct.IsCancellationRequested || items.Count >= cap)
                        break;
                    TryCollect(sftp, path, recursive, 0, cap, items, ParentRemote(path));
                }

                if (items.Count == 0)
                    return new BatchTransferResult { Success = false, Error = "未找到可下载的文件(路径不存在/为空/均为软链接)", ErrorKind = "no_files" };

                if (items.Count > cap)
                {
                    result.Truncated = true;
                    items = items.Take(cap).ToList();
                }

                var localRoot = Path.GetFullPath(localDirectory);
                Directory.CreateDirectory(localRoot);

                foreach (var (remote, relative) in items)
                {
                    if (ct.IsCancellationRequested)
                        break;

                    var localPath = RemotePathGuard.ResolveLocalUnder(localRoot, relative);
                    var wasSanitized = false;
                    if (localPath is null)
                    {
                        // 远端文件名含 Windows 非法字符（如时间戳里的冒号）：清洗后重试。
                        // 只做名称转换，仍交给 ResolveLocalUnder 做越界/守卫判定。
                        var clean = RemotePathGuard.SanitizeRelativePath(relative);
                        if (clean is not null)
                        {
                            localPath = RemotePathGuard.ResolveLocalUnder(localRoot, clean);
                            wasSanitized = localPath is not null && !string.Equals(clean, relative, StringComparison.Ordinal);
                        }
                    }
                    if (localPath is null)
                    {
                        result.Files.Add(new BatchFileResult
                        {
                            RemotePath = remote,
                            LocalPath = string.Empty,
                            Success = false,
                            Error = "远端路径不安全或本地路径越界"
                        });
                        ReportBatchProgress(progress, result.Files.Count, items.Count, remote, string.Empty, false, "远端路径不安全或本地路径越界", 0, result.TotalBytes);
                        continue;
                    }

                    // 清洗过的文件名可能与既有下载重名，追加 (1)(2) 避免静默覆盖。
                    if (wasSanitized)
                        localPath = MakeUniquePath(localPath);

                    try
                    {
                        var dir = Path.GetDirectoryName(localPath);
                        if (!string.IsNullOrEmpty(dir))
                            Directory.CreateDirectory(dir);

                        if (overwriteResolver is not null && File.Exists(localPath) && !overwriteResolver(localPath))
                        {
                            result.Files.Add(new BatchFileResult { RemotePath = remote, LocalPath = localPath, Success = false, Error = "已跳过(同名)" });
                            ReportBatchProgress(progress, result.Files.Count, items.Count, remote, localPath, false, "已跳过(同名)", 0, result.TotalBytes);
                            continue;
                        }

                        if (maxTotalBytes > 0 && result.TotalBytes >= maxTotalBytes)
                        {
                            result.Truncated = true;
                            result.Files.Add(new BatchFileResult { RemotePath = remote, LocalPath = localPath, Success = false, Error = "达到批量下载总量上限" });
                            ReportBatchProgress(progress, result.Files.Count, items.Count, remote, localPath, false, "达到批量下载总量上限", 0, result.TotalBytes);
                            continue;
                        }

                        using (var fs = File.Create(localPath))
                            sftp.DownloadFile(remote, fs);

                        var len = new FileInfo(localPath).Length;
                        result.TotalBytes += len;
                        result.Files.Add(new BatchFileResult { RemotePath = remote, LocalPath = localPath, Success = true, Bytes = len });
                        ReportBatchProgress(progress, result.Files.Count, items.Count, remote, localPath, true, null, len, result.TotalBytes);
                    }
                    catch (Exception ex)
                    {
                        result.Files.Add(new BatchFileResult { RemotePath = remote, LocalPath = localPath, Success = false, Error = ex.Message });
                        ReportBatchProgress(progress, result.Files.Count, items.Count, remote, localPath, false, ex.Message, 0, result.TotalBytes);
                    }
                }

                result.Total = result.Files.Count;
                result.Succeeded = result.Files.Count(f => f.Success);
                result.Failed = result.Total - result.Succeeded;
                result.Success = result.Succeeded > 0;
                if (!result.Success && result.Error is null)
                    result.Error = "全部文件下载失败";
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.Error = ex.Message;
                result.ErrorKind = ClassifySshException(ex);
            }
            finally
            {
                sw.Stop();
                result.Duration = sw.Elapsed;
                limitLease?.Dispose();
            }
            return result;
        }, ct);
    }

    /// <summary>上报批量传输逐文件进度；对端断开等上报失败不影响传输主流程。</summary>
    private static void ReportBatchProgress(IProgress<BatchTransferFileProgress>? progress, int completed, int total,
        string path, string remotePath, bool success, string? error, long bytes, long cumulativeBytes)
    {
        if (progress is null)
            return;
        try
        {
            progress.Report(new BatchTransferFileProgress(completed, total, path, remotePath, success, error, bytes, cumulativeBytes));
        }
        catch
        {
            // 进度通知失败（对端已断开）不影响批量传输结果
        }
    }

    /// <summary>把路径展开为待下载文件列表（目录按 recursive 递归；跳过软链接防环；限制深度与数量）。
    /// 关键：相对路径始终相对**顶层下载根目录**计算，递归子目录不会丢层级。</summary>
    public async Task<BatchTransferResult> UploadBatchAsync(SshServerConfig server, IReadOnlyList<string> localPaths,
        string remoteDirectory, bool recursive, int maxFiles, long maxFileBytes, long maxTotalBytes, Func<string, bool>? overwriteResolver = null, CancellationToken ct = default,
        IProgress<BatchTransferFileProgress>? progress = null)
    {
        return await Task.Run(() =>
        {
            if (!TryAcquireTarget($"ssh:{server.Id}", out var limitLease, out var limitReason))
                return new BatchTransferResult { Success = false, Error = limitReason, ErrorKind = "rate_limited" };

            var result = new BatchTransferResult();
            var sw = Stopwatch.StartNew();
            try
            {
                using var conn = OpenSftpConnection(server, ct);
                var sftp = conn.Client;

                var cap = Math.Clamp(maxFiles, 1, 5000);
                var items = new List<(string Local, string Relative)>();
                foreach (var path in localPaths)
                {
                    if (ct.IsCancellationRequested || items.Count >= cap)
                        break;
                    TryCollectLocal(path, recursive, cap, items);
                }

                if (items.Count == 0)
                    return new BatchTransferResult { Success = false, Error = "未找到可上传的文件(本地路径不存在/为空)", ErrorKind = "no_files" };

                if (items.Count > cap)
                {
                    result.Truncated = true;
                    items = items.Take(cap).ToList();
                }

                var remoteRoot = remoteDirectory.Replace('\\', '/').TrimEnd('/');

                foreach (var (local, relative) in items)
                {
                    if (ct.IsCancellationRequested)
                        break;

                    var remote = $"{remoteRoot}/{relative}";
                    try
                    {
                        if (overwriteResolver is not null)
                        {
                            var exists = false;
                            try { exists = sftp.Exists(remote); } catch { /* ignore */ }
                            if (exists && !overwriteResolver(remote))
                            {
                                result.Files.Add(new BatchFileResult { RemotePath = remote, LocalPath = local, Success = false, Error = "已跳过(同名)" });
                                ReportBatchProgress(progress, result.Files.Count, items.Count, local, remote, false, "已跳过(同名)", 0, result.TotalBytes);
                                continue;
                            }
                        }

                        var info = new FileInfo(local);
                        if (maxFileBytes > 0 && info.Length > maxFileBytes)                        {
                            result.Files.Add(new BatchFileResult { RemotePath = remote, LocalPath = local, Success = false, Error = "超过单文件大小上限" });
                            ReportBatchProgress(progress, result.Files.Count, items.Count, local, remote, false, "超过单文件大小上限", 0, result.TotalBytes);
                            continue;
                        }
                        if (maxTotalBytes > 0 && result.TotalBytes + info.Length > maxTotalBytes)
                        {
                            result.Truncated = true;
                            result.Files.Add(new BatchFileResult { RemotePath = remote, LocalPath = local, Success = false, Error = "达到批量上传总量上限" });
                            ReportBatchProgress(progress, result.Files.Count, items.Count, local, remote, false, "达到批量上传总量上限", 0, result.TotalBytes);
                            continue;
                        }

                        var remoteDir = Path.GetDirectoryName(remote)?.Replace('\\', '/');
                        if (!string.IsNullOrEmpty(remoteDir))
                            EnsureRemoteDirectory(sftp, remoteDir);

                        using (var fs = File.OpenRead(local))
                            sftp.UploadFile(fs, remote);

                        result.TotalBytes += info.Length;
                        result.Files.Add(new BatchFileResult { RemotePath = remote, LocalPath = local, Success = true, Bytes = info.Length });
                        ReportBatchProgress(progress, result.Files.Count, items.Count, local, remote, true, null, info.Length, result.TotalBytes);
                    }
                    catch (Exception ex)
                    {
                        result.Files.Add(new BatchFileResult { RemotePath = remote, LocalPath = local, Success = false, Error = ex.Message });
                        ReportBatchProgress(progress, result.Files.Count, items.Count, local, remote, false, ex.Message, 0, result.TotalBytes);
                    }
                }

                result.Total = result.Files.Count;
                result.Succeeded = result.Files.Count(f => f.Success);
                result.Failed = result.Total - result.Succeeded;
                result.Success = result.Succeeded > 0;
                if (!result.Success && result.Error is null)
                    result.Error = "全部文件上传失败";
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.Error = ex.Message;
                result.ErrorKind = ClassifySshException(ex);
            }
            finally
            {
                sw.Stop();
                result.Duration = sw.Elapsed;
                limitLease?.Dispose();
            }
            return result;
        }, ct);
    }

    /// <summary>把本地路径展开为待上传文件列表（目录按 recursive 递归；相对路径保留子目录层级）。</summary>
    private static void TryCollectLocal(string path, bool recursive, int cap, List<(string Local, string Relative)> items)
    {
        if (items.Count >= cap)
            return;

        if (File.Exists(path))
        {
            items.Add((path, Path.GetFileName(path)));
            return;
        }

        if (!Directory.Exists(path))
            return;

        // 以“所选路径的父目录”为基准，保留所选文件夹本身的层级
        var full = Path.GetFullPath(path);
        var rootBase = Directory.GetParent(full)?.FullName ?? full;
        foreach (var file in Directory.EnumerateFiles(path, "*", recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly))
        {
            if (items.Count >= cap)
                return;
            var rel = Path.GetRelativePath(rootBase, file).Replace('\\', '/');
            items.Add((file, rel));
        }
    }

    /// <summary>逐级创建远程目录（SFTP CreateDirectory 不创建中间层级）。</summary>
    private static void EnsureRemoteDirectory(SftpClient sftp, string dir)
    {
        var normalized = dir.Replace('\\', '/').TrimEnd('/');
        if (normalized.Length == 0 || normalized == "/")
            return;

        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = string.Empty;
        foreach (var part in parts)
        {
            current += "/" + part;
            try
            {
                if (!sftp.Exists(current))
                    sftp.CreateDirectory(current);
            }
            catch
            {
                // 已存在/并发创建：忽略
            }
        }
    }

    private static void TryCollect(SftpClient sftp, string path, bool recursive, int depth, int cap,
        List<(string Remote, string Relative)> items, string? rootBase = null)
    {
        if (items.Count >= cap || depth > 16)
            return;

        SftpFileAttributes attrs;
        try { attrs = sftp.GetAttributes(path); }
        catch { return; }

        if (!attrs.IsDirectory)
        {
            items.Add((path, Relativize(rootBase, path, Path.GetFileName(path.TrimEnd('/')))));
            return;
        }

        // 以“所选路径的父目录”为相对基准，保留所选文件夹本身的层级
        rootBase ??= ParentRemote(path);

        List<ISftpFile> entries;
        try { entries = sftp.ListDirectory(path).ToList(); }
        catch { return; }

        foreach (var entry in entries)
        {
            if (items.Count >= cap)
                return;
            if (entry.Name is "." or ".." || entry.IsSymbolicLink)
                continue;

            if (entry.IsDirectory)
            {
                if (recursive)
                    TryCollect(sftp, entry.FullName, true, depth + 1, cap, items, rootBase);
            }
            else
            {
                items.Add((entry.FullName, Relativize(rootBase, entry.FullName, entry.Name)));
            }
        }
    }

    /// <summary>把远程文件路径转为相对下载根目录的路径（保留子目录层级）；不在根目录下时退回文件名。</summary>
    public static string Relativize(string? rootBase, string fullPath, string fallbackName)
    {
        if (string.IsNullOrEmpty(rootBase))
            return fallbackName;
        var prefix = rootBase.EndsWith('/') ? rootBase : rootBase + "/";
        return fullPath.StartsWith(prefix, StringComparison.Ordinal) ? fullPath[prefix.Length..] : fallbackName;
    }

    /// <summary>远程路径的父目录（用于保留所选文件夹本身的层级）。</summary>
    private static string ParentRemote(string path)
    {
        var trimmed = path.TrimEnd('/');
        var idx = trimmed.LastIndexOf('/');
        if (idx < 0)
            return string.Empty;
        return idx == 0 ? "/" : trimmed[..idx];
    }

    private bool TryAcquireTarget(string key, out IDisposable? lease, out string? reason)
    {
        lease = null;
        reason = null;
        if (_targetLimiter == null)
            return true;

        return _targetLimiter.TryAcquire(key, out lease, out reason);
    }

    private static CommandResult RateLimitedCommand(string? reason) => new()
    {
        Success = false,
        Error = $"操作被限流({reason})。该目标调用过于频繁或并发过高，请稍后退避重试(建议等待5秒)。",
        ErrorKind = "rate_limited",
        ExitCode = -1
    };

    private static FileTransferResult RateLimitedFile(string? reason) => new()
    {
        Success = false,
        Message = $"操作被限流({reason})。该目标调用过于频繁或并发过高，请稍后退避重试(建议等待5秒)。"
    };

    /// <summary>去掉远端回传的退出码标记行，避免污染给模型的输出。</summary>
    public static string StripExitMarker(string output)
    {
        var lines = output.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var t = lines[i].Trim();
            if (!t.StartsWith(ExitMarkerPrefix, StringComparison.Ordinal))
                continue;

            var rest = t[ExitMarkerPrefix.Length..].Trim();
            if (rest.Length > 0 && char.IsDigit(rest[0]))
                return string.Join('\n', lines.Take(i));
        }

        return output;
    }

    private SshClient CreateSshClient(SshServerConfig server) => SshClientFactory.Create(server, _knownHosts, _securityOptions?.SshHostKey.Mode ?? SshHostKeyMode.Tofu);

    /// <summary>SFTP 列表不含属主名；用一次 `ls -la` 补齐属主/属组（按文件名合并）。</summary>
    private void EnrichOwners(SshServerConfig server, string remotePath, RemoteFileInfo[] files)
    {
        if (files.Length == 0 || files.All(f => !string.IsNullOrEmpty(f.Owner)))
            return;
        try
        {
            using var conn = OpenConnection(server);
            var escaped = remotePath.Replace("'", "'\\''");
            using var cmd = conn.Client.CreateCommand($"ls -la -- '{escaped}'");
            cmd.CommandTimeout = TimeSpan.FromSeconds(20);
            var output = cmd.Execute();
            if (cmd.ExitStatus != 0)
                return;

            var map = new Dictionary<string, (string Mode, string Owner)>(StringComparer.Ordinal);
            foreach (var line in output.Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(line) || line.StartsWith("total"))
                    continue;
                var parts = line.Split(new[] { ' ' }, 9, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 9)
                    continue;
                map[parts[8]] = (parts[0], parts[2] + "/" + parts[3]);
            }

            foreach (var f in files)
            {
                if (!map.TryGetValue(f.Name, out var info))
                    continue;
                if (string.IsNullOrEmpty(f.Owner))
                    f.Owner = info.Owner;
                if (string.IsNullOrEmpty(f.Permissions))
                    f.Permissions = info.Mode;
            }
        }
        catch
        {
            // 补齐失败不影响列表（属主留空）
        }
    }

    /// <summary>由 SFTP 文件属性生成 rwx 权限串（如 -rw-r--r-- / drwxr-xr-x）。</summary>
    private static string FormatPermissions(Renci.SshNet.Sftp.ISftpFile file)
    {
        try
        {
            var a = file.Attributes;
            var b = new System.Text.StringBuilder(10);
            b.Append(file.IsDirectory ? 'd' : file.IsSymbolicLink ? 'l' : '-');
            b.Append(a.OwnerCanRead ? 'r' : '-');
            b.Append(a.OwnerCanWrite ? 'w' : '-');
            b.Append(a.OwnerCanExecute ? 'x' : '-');
            b.Append(a.GroupCanRead ? 'r' : '-');
            b.Append(a.GroupCanWrite ? 'w' : '-');
            b.Append(a.GroupCanExecute ? 'x' : '-');
            b.Append(a.OthersCanRead ? 'r' : '-');
            b.Append(a.OthersCanWrite ? 'w' : '-');
            b.Append(a.OthersCanExecute ? 'x' : '-');
            return b.ToString();
        }
        catch
        {
            return string.Empty;
        }
    }

    private SftpClient CreateSftpClient(SshServerConfig server) =>
        SshClientFactory.CreateSftp(server, _knownHosts, _securityOptions?.SshHostKey.Mode ?? SshHostKeyMode.Tofu);

    /// <summary>打开一条交互式 shell（PTY）会话（独占一条连接，不走连接池）。</summary>
    public async Task<SshShellSession> OpenShellAsync(SshServerConfig server, string terminalType, uint columns, uint rows, CancellationToken ct = default)
    {
        var client = CreateSshClient(server);
        try
        {
            // 交互式 PTY 必须开 keepalive：否则 NAT/防火墙静默回收空闲连接后，
            // 读循环会一直阻塞、UI 仍显示“已连接”，键盘输入被写进死连接。
            client.KeepAliveInterval = TimeSpan.FromSeconds(15);
            await Task.Run(() => client.Connect(), ct).ConfigureAwait(false);
            var shell = client.CreateShellStream(
                string.IsNullOrWhiteSpace(terminalType) ? "xterm-256color" : terminalType,
                Math.Max(1u, columns),
                Math.Max(1u, rows),
                0,
                0,
                8192);
            Log($"Opened shell on {server.Host}:{server.Port}");
            return new SshShellSession(client, shell);
        }
        catch
        {
            try { client.Dispose(); } catch { /* ignore */ }
            throw;
        }
    }

    /// <summary>执行命令并实时回调 stdout / stderr 行（用于解析进度）。stdinText 非空时写入命令 stdin 后关闭。</summary>
    public async Task<CommandResult> ExecuteStreamingAsync(SshServerConfig server, string command,
        Action<string>? onStdout = null, Action<string>? onStderr = null,
        string? stdinText = null, CancellationToken ct = default, int timeoutSeconds = 120)
    {
        return await Task.Run(async () =>
        {
            if (!TryAcquireTarget($"ssh:{server.Id}", out var lease, out var limitReason))
                return RateLimitedCommand(limitReason);

            var sw = Stopwatch.StartNew();
            try
            {
                Log($"Executing streaming command on {server.Host}:{server.Port}");
                using var conn = OpenConnection(server, ct);
                using var cmd = conn.Client.CreateCommand(command);
                cmd.CommandTimeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 86400));

                var stdout = new StringBuilder();
                var stderr = new StringBuilder();

                var execTask = cmd.ExecuteAsync(ct);

                // 关键：stdin 必须在命令刚启动后立即写入，不能等输出泵初始化完。
                // 否则 sqlite3 / rsync 等读 stdin 的命令可能先看到 EOF 直接退出，
                // 表现为「命令成功但没有任何输出」（远程 SQLite 会把空结果误当成 0 行）。
                string? stdinError = null;
                if (stdinText is not null)
                {
                    try
                    {
                        using var input = cmd.CreateInputStream();
                        var bytes = Encoding.UTF8.GetBytes(stdinText);
                        await input.WriteAsync(bytes, ct).ConfigureAwait(false);
                        await input.FlushAsync(ct).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        stdinError = ex.Message;
                        Log($"写入命令 stdin 失败: {ex.Message}", "ERROR");
                    }
                }

                var outTask = Task.Run(() => PumpStream(cmd.OutputStream, stdout, onStdout));
                var errTask = Task.Run(() => PumpStream(cmd.ExtendedOutputStream, stderr, onStderr));

                try { await execTask.ConfigureAwait(false); }
                catch { /* 退出码/错误在下方汇总 */ }

                try { await Task.WhenAll(outTask, errTask).ConfigureAwait(false); }
                catch { /* 流在命令结束时被释放，忽略 */ }

                sw.Stop();
                var ok = cmd.ExitStatus == 0 && stdinError is null;
                var res = new CommandResult
                {
                    Success = ok,
                    Output = stdout.ToString(),
                    Error = stderr.ToString(),
                    ExitCode = cmd.ExitStatus ?? -1,
                    Duration = sw.Elapsed
                };
                if (stdinError is not null)
                    res.Error = "写入命令输入失败: " + stdinError;
                else if (!ok && cmd.ExitStatus is null && res.Error.Length == 0)
                    res.Error = "命令未返回退出码（连接中断或超时）";
                return RedactResult(res, server);
            }
            catch (Exception ex)
            {
                sw.Stop();
                Log($"Streaming command failed: {ex.Message}", "ERROR");
                return RedactResult(new CommandResult
                {
                    Success = false,
                    Error = ex.Message,
                    ErrorKind = ClassifySshException(ex),
                    ExitCode = -1,
                    Duration = sw.Elapsed
                }, server);
            }
            finally
            {
                lease?.Dispose();
            }
        }, ct);
    }

    /// <summary>逐字符读取流并按 \r / \n 切行回调（rsync 进度用 \r 刷新）。命令结束时流被释放，异常忽略。</summary>
    private static void PumpStream(Stream stream, StringBuilder sink, Action<string>? onLine)
    {
        try
        {
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var buffer = new char[8192];
            var line = new StringBuilder();
            int n;
            while ((n = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                for (var i = 0; i < n; i++)
                {
                    var c = buffer[i];
                    if (c == '\n' || c == '\r')
                    {
                        if (line.Length > 0)
                        {
                            var text = line.ToString();
                            sink.AppendLine(text);
                            onLine?.Invoke(text);
                            line.Clear();
                        }
                    }
                    else
                    {
                        line.Append(c);
                    }
                }
            }

            if (line.Length > 0)
            {
                var text = line.ToString();
                sink.AppendLine(text);
                onLine?.Invoke(text);
            }
        }
        catch
        {
            // 命令结束时流会被释放，忽略
        }
    }

    /// <summary>跨机复制：源机直接推送 → 目标机（数据走服务器间通道）。失败且允许时回退内存中转。</summary>
    public async Task<RemoteCopyResult> CopyRemoteToRemoteAsync(RemoteCopyRequest request,
        IProgress<FileTransferProgress>? progress = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var result = new RemoteCopyResult { ItemsTotal = request.SourcePaths.Count };

        if (request.SourcePaths.Count == 0)
        {
            result.Error = "未选择要复制的源路径";
            result.ErrorKind = "bad_request";
            result.Duration = sw.Elapsed;
            return result;
        }

        try
        {
            if (string.IsNullOrWhiteSpace(request.Target.Username))
            {
                result.Error = "目标服务器未配置登录用户名";
                result.ErrorKind = "bad_request";
                return result;
            }

            // 1) 源机能力 + 免密探测
            var probe = await ExecuteCommandAsync(request.Source,
                RemoteCopyCommandBuilder.BuildProbeCommand(request.TargetHost, request.TargetPort, request.Target.Username,
                    ServerConfigCache.JumpEndpoint(request.Target.ProxyJumpServerId)), ct, 30);
            var probeOut = probe.Output ?? string.Empty;
            var hasRsync = probeOut.Contains("LITSSH_HAS_RSYNC", StringComparison.Ordinal);
            var hasTar = probeOut.Contains("LITSSH_HAS_TAR", StringComparison.Ordinal);
            var hasSshpass = probeOut.Contains("LITSSH_HAS_SSHPASS", StringComparison.Ordinal);
            var hasPv = probeOut.Contains("LITSSH_HAS_PV", StringComparison.Ordinal);
            var keyOk = probeOut.Contains("LITSSH_KEY_OK", StringComparison.Ordinal);
            var acceptNewHostKey = probeOut.Contains(RemoteCopyCommandBuilder.HostKeyAcceptNewMarker, StringComparison.Ordinal);
            if (!acceptNewHostKey)
                result.Warning = "源机 OpenSSH 不支持 accept-new，已改用严格主机密钥校验；目标须已记录在源机 known_hosts，否则直连会失败。";

            // 2) 总大小（供进度；失败不影响）
            try
            {
                var size = await ExecuteCommandAsync(request.Source,
                    RemoteCopyCommandBuilder.BuildMeasureSizeCommand(request.SourcePaths), ct, 60);
                if (size.Success && long.TryParse(size.Output.Trim(), out var bytes) && bytes > 0)
                    result.TotalBytes = bytes;
            }
            catch { /* 忽略 */ }

            if (request.Transport == RemoteCopyTransport.Relay)
                return await RelayCopyAsync(request, result, progress, ct, sw);

            // 3) 认证决策
            bool usePassword;
            switch (request.AuthMode)
            {
                case RemoteCopyAuthMode.KeyOnly:
                    if (!keyOk)
                        return OfferRelayOrFail(result, request, "源服务器未能免密连接目标（已选择仅密钥）。请在源机配置到目标的免密后重试。", "auth");
                    usePassword = false;
                    break;
                case RemoteCopyAuthMode.Password:
                    if (string.IsNullOrEmpty(request.Target.Password))
                        return OfferRelayOrFail(result, request, "目标服务器未配置密码，无法使用密码直连。", "auth");
                    if (!hasSshpass)
                    {
                        result.NeedsSshpassInstall = true;
                        return OfferRelayOrFail(result, request, "源服务器未安装 sshpass，无法使用密码直连。请在源机安装 sshpass 或配置到目标的免密。", "dependency");
                    }
                    usePassword = true;
                    break;
                default:
                    if (keyOk)
                    {
                        usePassword = false;
                    }
                    else if (hasSshpass && !string.IsNullOrEmpty(request.Target.Password))
                    {
                        usePassword = true;
                    }
                    else
                    {
                        var hasPassword = !string.IsNullOrEmpty(request.Target.Password);
                        if (hasPassword && !hasSshpass)
                            result.NeedsSshpassInstall = true;
                        return OfferRelayOrFail(result, request,
                            hasPassword
                                ? "源服务器未安装 sshpass，无法使用密码直连。"
                                : "源服务器既未能免密连接目标，也未配置目标密码。",
                            hasPassword ? "dependency" : "auth");
                    }
                    break;
            }

            // 4) 目标端能力（rsync/tar 需两端都存在；从本机连接目标的 Host 探测）
            var targetHasRsync = false;
            var targetHasTar = false;
            var targetTarSkip = false;
            try
            {
                var targetProbe = await ExecuteCommandAsync(request.Target,
                    RemoteCopyCommandBuilder.BuildTargetProbeCommand(), ct, 30);
                if (targetProbe.Success)
                {
                    targetHasRsync = targetProbe.Output.Contains("LITSSH_T_RSYNC", StringComparison.Ordinal);
                    targetHasTar = targetProbe.Output.Contains("LITSSH_T_TAR", StringComparison.Ordinal);
                    targetTarSkip = targetProbe.Output.Contains("LITSSH_T_TAR_SKIP", StringComparison.Ordinal);
                }
            }
            catch { /* 探测失败按"无"处理，走 tar / 中转 */ }

            var bothRsync = hasRsync && targetHasRsync;
            var bothTar = hasTar && targetHasTar;

            // 5) 选择传输引擎（rsync 优先，退化 tar|ssh）
            var useRsync = request.Transport switch
            {
                RemoteCopyTransport.Rsync => bothRsync,
                RemoteCopyTransport.Tar => false,
                _ => bothRsync
            };
            if (request.Transport == RemoteCopyTransport.Rsync && !bothRsync)
                result.Warning = "rsync 未在源机或目标机可用，改为 tar|ssh。";
            if (!useRsync && !bothTar)
            {
                result.Warning = "源机或目标机缺少 rsync / tar。";
                return OfferRelayOrFail(result, request, "源机或目标机缺少 rsync / tar，无法直连传输。", "dependency");
            }

            // tar 跳过同名：目标 tar 需支持 --skip-old-files；不支持则在不覆盖模式下退回内存中转
            var tarSkipOldFiles = false;
            if (!request.Overwrite && !useRsync)
            {
                if (targetTarSkip)
                {
                    tarSkipOldFiles = true;
                }
                else
                {
                    result.Warning = "目标 tar 不支持 --skip-old-files，改用内存中转以跳过同名文件。";
                    return await RelayCopyAsync(request, result, progress, ct, sw);
                }
            }

            // 「不覆盖同名」：先在目标端统计已存在的同名文件数，用于提示"跳过 N 个"
            if (!request.Overwrite)
            {
                try
                {
                    var listRes = await ExecuteCommandAsync(request.Source,
                        RemoteCopyCommandBuilder.BuildDestFileListCommand(request.SourcePaths, request.TargetDirectory), ct, 120);
                    if (listRes.Success && !string.IsNullOrWhiteSpace(listRes.Output))
                    {
                        var countRes = await ExecuteStreamingAsync(request.Target,
                            RemoteCopyCommandBuilder.BuildCountExistingCommand(), null, null, listRes.Output, ct, 120);
                        var m = System.Text.RegularExpressions.Regex.Match(countRes.Output ?? string.Empty, @"LITSSH_SKIPPED:(\d+)");
                        if (m.Success && int.TryParse(m.Groups[1].Value, out var skipped))
                            result.ItemsSkipped = skipped;
                    }
                }
                catch { /* 统计失败不影响传输 */ }
            }

            // 5) 构建并执行（密码经 stdin 传给 sshpass 临时文件，不进 argv）
            var command = RemoteCopyCommandBuilder.BuildDirectCommand(request, usePassword, useRsync, hasPv, result.TotalBytes, tarSkipOldFiles,
                ServerConfigCache.JumpEndpoint(request.Target.ProxyJumpServerId), acceptNewHostKey);
            var lastPct = -1;
            var gate = new object();
            void Report(int pct)
            {
                lock (gate)
                {
                    if (pct <= lastPct) return;
                    lastPct = pct;
                }
                progress?.Report(new FileTransferProgress { BytesTransferred = pct, TotalBytes = 100 });
            }

            var exec = await ExecuteStreamingAsync(request.Source, command,
                line => { if (useRsync) { var p = RemoteCopyCommandBuilder.ParseRsyncPercent(line); if (p is int v) Report(v); } },
                line => { var p = RemoteCopyCommandBuilder.ParsePvPercent(line); if (p is int v) Report(v); },
                usePassword ? request.Target.Password : null,
                ct, request.TimeoutSeconds);

            result.Strategy = useRsync ? "rsync" : "tar";
            result.Log = exec.Output ?? string.Empty;

            if (exec.Success)
            {
                result.Success = true;
                result.ItemsSucceeded = request.SourcePaths.Count;
                result.BytesTransferred = result.TotalBytes;
                return result;
            }

            var execError = string.IsNullOrWhiteSpace(exec.Error)
                ? $"直连传输失败（退出码 {exec.ExitCode}）"
                : exec.Error.Trim();
            return OfferRelayOrFail(result, request, execError, "transfer");
        }
        catch (Exception ex)
        {
            result.Error = ex.Message;
            result.ErrorKind = ClassifySshException(ex);
            return result;
        }
        finally
        {
            sw.Stop();
            result.Duration = sw.Elapsed;
        }
    }

    /// <summary>直连失败：记录错误；若允许内存中转，则标记 NeedsRelayConfirmation 交由调用方（界面）询问用户，Core 不自动中转。</summary>
    private static RemoteCopyResult OfferRelayOrFail(RemoteCopyResult result, RemoteCopyRequest request, string error, string kind)
    {
        if (!string.IsNullOrEmpty(result.Warning))
            result.Warning = result.Warning + "；" + error;
        result.Error = error;
        result.ErrorKind = kind;
        if (request.AllowRelayFallback)
            result.NeedsRelayConfirmation = true;
        return result;
    }

    /// <summary>经本机内存中转：SFTP 读源 → 直接写目标（不落磁盘）。</summary>
    private async Task<RemoteCopyResult> RelayCopyAsync(RemoteCopyRequest request, RemoteCopyResult result,
        IProgress<FileTransferProgress>? progress, CancellationToken ct, Stopwatch sw)
    {
        result.Strategy = "relay";
        result.Error = null;
        result.ErrorKind = "unknown";
        if (string.IsNullOrEmpty(result.Warning))
            result.Warning = "经本机内存中转（不落盘；非服务器间直连，速度受本机链路限制）";

        var endpoint = WithEndpoint(request.Target, request.TargetHost, request.TargetPort);
        long transferred = 0;
        var skippedHolder = new long[1];

        try
        {
            await Task.Run(() =>
            {
                using var srcConn = OpenSftpConnection(request.Source, ct);
                using var dstConn = OpenSftpConnection(endpoint, ct);
                EnsureRemoteDirectory(dstConn.Client, request.TargetDirectory);

                foreach (var path in request.SourcePaths)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        transferred += RelayCopyOne(srcConn.Client, dstConn.Client, path, request.TargetDirectory,
                            request.Overwrite, transferred, result.TotalBytes, progress, ct, skippedHolder);
                        result.ItemsSucceeded++;
                    }
                    catch (Exception ex)
                    {
                        result.ItemsFailed++;
                        result.Error = ex.Message;
                    }
                }
            }, ct).ConfigureAwait(false);

            result.BytesTransferred = transferred;
            result.ItemsSkipped = (int)Math.Min(int.MaxValue, skippedHolder[0]);
            result.Success = result.ItemsFailed == 0;
            if (!result.Success && string.IsNullOrEmpty(result.Error))
                result.Error = "部分项复制失败";
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Error = ex.Message;
            result.ErrorKind = ClassifySshException(ex);
        }
        finally
        {
            sw.Stop();
            result.Duration = sw.Elapsed;
        }

        return result;
    }

    private static long RelayCopyOne(SftpClient src, SftpClient dst, string srcPath, string dstDir,
        bool overwrite, long baseBytes, long total, IProgress<FileTransferProgress>? progress, CancellationToken ct, long[] skipped)
    {
        var name = RemoteCopyCommandBuilder.BaseNameOf(srcPath);
        var targetPath = JoinRemote(dstDir, name);
        var attr = src.GetAttributes(srcPath);

        if (attr.IsDirectory)
        {
            EnsureRemoteDirectory(dst, targetPath);
            long sum = 0;
            foreach (var entry in src.ListDirectory(srcPath))
            {
                if (entry.Name is "." or "..") continue;
                if (entry.IsSymbolicLink) continue;
                sum += RelayCopyOne(src, dst, entry.FullName, targetPath, overwrite, baseBytes + sum, total, progress, ct, skipped);
            }
            return sum;
        }

        if (!overwrite && dst.Exists(targetPath))
        {
            skipped[0]++;
            return 0;
        }

        long copied = 0;
        using var rs = src.OpenRead(srcPath);
        using var ws = dst.OpenWrite(targetPath);
        var buffer = new byte[128 * 1024];
        int n;
        while ((n = rs.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            ws.Write(buffer, 0, n);
            copied += n;
            if (progress is not null && total > 0)
                progress.Report(new FileTransferProgress { BytesTransferred = baseBytes + copied, TotalBytes = total });
        }
        return copied;
    }

    private static string JoinRemote(string dir, string name)
    {
        if (string.IsNullOrEmpty(dir)) return name;
        return dir.EndsWith('/') ? dir + name : dir + "/" + name;
    }

    private static SshServerConfig WithEndpoint(SshServerConfig s, string host, int port) => new()
    {
        Id = s.Id,
        Name = s.Name,
        Host = host,
        Port = port,
        Username = s.Username,
        AuthType = s.AuthType,
        Password = s.Password,
        KeyFilePath = s.KeyFilePath,
        KeyFilePassphrase = s.KeyFilePassphrase,
        SudoType = s.SudoType,
        SudoUsername = s.SudoUsername,
        SudoPassword = s.SudoPassword,
        Disabled = s.Disabled
    };
}