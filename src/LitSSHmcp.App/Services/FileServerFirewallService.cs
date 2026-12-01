using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using LitSSHmcp.Core.Services.FileServer;

namespace LitSSHmcp.App.Services;

public sealed record FileServerSecurityResult(bool Success, string Message, string Commands);

public sealed record FileServerSecurityStatus(
    bool UrlAclRequired,
    bool UrlAclExists,
    bool FirewallExists,
    string UrlAclDetail,
    string FirewallDetail);

/// <summary>
/// HTTP 文件服务器的 Windows 权限准备：
/// 1) 通过 UAC 执行 netsh http add urlacl，让 HttpListener 能监听 http://+:端口/；
/// 2) 放行 private 配置文件的入站 TCP 端口。
/// 只监听 127.0.0.1 时两者都不需要。
/// </summary>
public sealed class FileServerFirewallService
{
    public static bool RequiresElevation(FileServerOptions options) =>
        !IsLoopbackBind(options.BindAddress);

    public string BuildUrlAclCommand(FileServerOptions options) =>
        $"netsh http add urlacl url={Prefix(options)} user=\"{CurrentUser()}\"";

    public string BuildRemoveUrlAclCommand(FileServerOptions options) =>
        $"netsh http delete urlacl url={Prefix(options)}";

    public string BuildAddCommands(FileServerOptions options)
    {
        var builder = new StringBuilder();
        if (RequiresElevation(options))
        {
            builder.AppendLine($"{BuildRemoveUrlAclCommand(options)} >nul 2>&1");
            builder.AppendLine(BuildUrlAclCommand(options));
            builder.AppendLine(AddFirewallCommand(options));
        }
        return builder.ToString().TrimEnd();
    }

    public string BuildRemoveCommands(FileServerOptions options)
    {
        if (!RequiresElevation(options))
            return string.Empty;

        var builder = new StringBuilder();
        builder.AppendLine(RemoveFirewallCommand(options));
        builder.AppendLine(BuildRemoveUrlAclCommand(options));
        return builder.ToString().TrimEnd();
    }

    /// <summary>只读检测：URL ACL 与防火墙规则名称都可通过 netsh 查询，无需管理员权限。</summary>
    public async Task<FileServerSecurityStatus> GetStatusAsync(FileServerOptions options,
        CancellationToken ct = default)
    {
        if (!RequiresElevation(options))
            return new FileServerSecurityStatus(false, false, false,
                "仅监听 127.0.0.1，不需要 URL ACL。",
                "仅本机访问，不需要防火墙规则。");

        var urlAcl = await CheckUrlAclAsync(options, ct).ConfigureAwait(false);
        var firewall = await CheckFirewallAsync(options, ct).ConfigureAwait(false);
        return new FileServerSecurityStatus(true, urlAcl.Exists, firewall.Exists,
            urlAcl.Detail, firewall.Detail);
    }

    public async Task<FileServerSecurityResult> AddAsync(FileServerOptions options,
        CancellationToken ct = default)
    {
        var commands = BuildAddCommands(options);
        if (string.IsNullOrWhiteSpace(commands))
            return new FileServerSecurityResult(true,
                "仅监听 127.0.0.1，不需要 URL ACL 或防火墙规则。", commands);
        return await RunElevatedAsync(commands, "已请求添加 URL ACL 与防火墙规则。", ct)
            .ConfigureAwait(false);
    }

    public async Task<FileServerSecurityResult> RemoveAsync(FileServerOptions options,
        CancellationToken ct = default)
    {
        var commands = BuildRemoveCommands(options);
        if (string.IsNullOrWhiteSpace(commands))
            return new FileServerSecurityResult(true, "没有需要删除的 URL ACL 或防火墙规则。", commands);
        return await RunElevatedAsync(commands, "已请求删除 URL ACL 与防火墙规则。", ct)
            .ConfigureAwait(false);
    }

    public static string Prefix(FileServerOptions options) =>
        IsLoopbackBind(options.BindAddress)
            ? $"http://127.0.0.1:{options.Port}/"
            : $"http://+:{options.Port}/";

    private static async Task<(bool Exists, string Detail)> CheckUrlAclAsync(
        FileServerOptions options, CancellationToken ct)
    {
        var prefix = Prefix(options);
        var (exitCode, output, error) = await RunNetshAsync(
            $"http show urlacl url={prefix}", ct).ConfigureAwait(false);
        var text = (output + Environment.NewLine + error).Trim();
        // 不解析本地化的“Reserved URL”标题，直接匹配前缀本身，兼容中文/英文系统。
        var exists = exitCode == 0 &&
                     text.Contains(prefix, StringComparison.OrdinalIgnoreCase);
        if (exists)
            return (true, "URL ACL 已授权");
        return (false, string.IsNullOrWhiteSpace(text) ? "URL ACL 未授权" : Truncate(text, 220));
    }

    private static async Task<(bool Exists, string Detail)> CheckFirewallAsync(
        FileServerOptions options, CancellationToken ct)
    {
        var (exitCode, output, error) = await RunNetshAsync(
            $"advfirewall firewall show rule name=\"{FirewallRuleName(options)}\"", ct)
            .ConfigureAwait(false);
        if (exitCode == 0 &&
            output.Contains(FirewallRuleName(options), StringComparison.OrdinalIgnoreCase))
            return (true, "防火墙规则已存在");
        var text = (error + Environment.NewLine + output).Trim();
        return (false, string.IsNullOrWhiteSpace(text) ? "防火墙规则不存在" : Truncate(text, 220));
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunNetshAsync(
        string arguments, CancellationToken ct)
    {
        try
        {
            var info = new ProcessStartInfo
            {
                FileName = "netsh",
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var process = NativeShell.Start(info);
            if (process is null)
                return (-1, string.Empty, "无法启动 netsh");

            var output = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
            var error = await process.StandardError.ReadToEndAsync().ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            return (process.ExitCode, output, error);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (-1, string.Empty, ex.Message);
        }
    }

    private static string AddFirewallCommand(FileServerOptions options) =>
        $"netsh advfirewall firewall delete rule name=\"{FirewallRuleName(options)}\" >nul 2>&1 & " +
        $"netsh advfirewall firewall add rule name=\"{FirewallRuleName(options)}\" " +
        $"dir=in action=allow protocol=TCP localport={options.Port} profile=private";

    private static string RemoveFirewallCommand(FileServerOptions options) =>
        $"netsh advfirewall firewall delete rule name=\"{FirewallRuleName(options)}\"";

    private static string FirewallRuleName(FileServerOptions options) =>
        $"LitSSH HTTP File Server (TCP {options.Port})";

    private static string CurrentUser() =>
        string.IsNullOrWhiteSpace(Environment.UserDomainName)
            ? Environment.UserName
            : $"{Environment.UserDomainName}\\{Environment.UserName}";

    private static bool IsLoopbackBind(string bindAddress) =>
        bindAddress.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
        bindAddress.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        bindAddress.Equals("::1", StringComparison.OrdinalIgnoreCase);

    private static string Truncate(string value, int length)
    {
        var oneLine = value.Replace("\r", " ").Replace("\n", " ").Trim();
        return oneLine.Length <= length ? oneLine : oneLine[..length] + "…";
    }

    private static async Task<FileServerSecurityResult> RunElevatedAsync(string commands,
        string successMessage, CancellationToken ct)
    {
        try
        {
            var info = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c " + commands.Replace("\r", string.Empty).Replace("\n", " & "),
                UseShellExecute = true,
                Verb = "runas",
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var process = NativeShell.Start(info);
            if (process is null)
                return new FileServerSecurityResult(false, "无法启动提权进程。", commands);

            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            return process.ExitCode == 0
                ? new FileServerSecurityResult(true, successMessage, commands)
                : new FileServerSecurityResult(false,
                    $"netsh 返回退出码 {process.ExitCode}，请检查命令或手动执行。", commands);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new FileServerSecurityResult(false, "用户取消了管理员授权。", commands);
        }
        catch (OperationCanceledException)
        {
            return new FileServerSecurityResult(false, "操作已取消。", commands);
        }
        catch (Exception ex)
        {
            return new FileServerSecurityResult(false, "添加 URL ACL / 防火墙规则失败：" + ex.Message,
                commands);
        }
    }
}
