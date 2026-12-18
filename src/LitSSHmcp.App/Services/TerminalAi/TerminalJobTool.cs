using System.Text.Json;
using LitSSHmcp.Agent;
using LitSSHmcp.App.ViewModels;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Security;
using LitSSHmcp.Core.Services.SSH;
using LitSSHmcp.Core.Services.Storage;
using Microsoft.Extensions.AI;

namespace LitSSHmcp.App.Services.TerminalAi;

/// <summary>当前终端服务器上的后台长任务：start/status/log/cancel/list。</summary>
public sealed class TerminalJobTool : IAgentTool
{
    public const string ToolName = "terminal_job";

    private readonly TerminalSessionViewModel _terminal;
    private readonly TerminalCommandRunner _runner;
    private readonly ICommandFilterService _filter;
    private readonly IAuditLogService _audit;
    private readonly TerminalAiApprovalHandler _approval;
    private readonly Func<bool> _autoApprove;
    private readonly TerminalJobStore _store;
    private readonly AITool _schema;

    public TerminalJobTool(
        TerminalSessionViewModel terminal,
        TerminalCommandRunner runner,
        ICommandFilterService filter,
        IAuditLogService audit,
        TerminalAiApprovalHandler approval,
        Func<bool> autoApprove,
        TerminalJobStore store)
    {
        _terminal = terminal;
        _runner = runner;
        _filter = filter;
        _audit = audit;
        _approval = approval;
        _autoApprove = autoApprove;
        _store = store;
        _schema = AIFunctionFactory.Create(
            (string action, string? command = null, string? jobId = null, int tailLines = 200) =>
                (action, command, jobId, tailLines),
            ToolName,
            Description);
    }

    public string Name => ToolName;
    public bool Destructive => false;
    public bool ReadOnly => false;
    public string? ToolGroup => "command";
    public bool IsLocal => true;
    public AITool Tool => _schema;

    private const string Description =
        "当前 SSH 服务器终端上的后台长任务。action=start 启动后台命令并返回 jobId（不阻塞 AI）；" +
        "action=status 返回 RUNNING/BUSY/COMPLETED/FAILED/UNKNOWN、exitCode 和最近日志；BUSY 表示终端被用户命令占用，稍后重试即可；任务结束时日志包含 LITSSH_JOB_DONE:<exitCode>。" +
        "action=log 读取日志；action=cancel 取消；action=list 列出任务。" +
        "用于构建/下载/长脚本等会自行结束的长时间任务；不要用于 vim/top/tail -f 等交互式命令。命令必须单行，且不在命令内使用 sudo/su。" +
        "【常驻服务不适用】启动 web/数据库/守护进程等长期运行、不会自行退出的服务时不要用本工具等待退出码：应让命令以 setsid/nohup 后台化并立即返回，再用端口/HTTP 探测验证服务是否起来；" +
        "对这类服务不要执行 cancel，否则会连同服务进程一起结束。" +
        "【迟迟不结束】若 status 长时间 RUNNING：先用 log 看日志——日志持续增长说明仍在推进（可能只是慢，继续观察）；完全无新输出则可能卡住，应停止等待并向用户说明，不要无限轮询。" +
        "harness 会在进度与日志连续无变化、或轮询次数达到上限时自动提前返回并提示，此时依据上述原则判断下一步。";

    public async Task<object?> InvokeAsync(IDictionary<string, object?>? arguments, CancellationToken ct)
    {
        var action = Arg(arguments, "action")?.Trim().ToLowerInvariant() ?? string.Empty;
        return action switch
        {
            "start" => await StartAsync(arguments, ct),
            "status" => await StatusAsync(arguments, ct),
            "log" => await LogAsync(arguments, ct),
            "cancel" => await CancelAsync(arguments, ct),
            "list" => await ListAsync(ct),
            _ => Error("action 必须是 start/status/log/cancel/list。")
        };
    }

    private async Task<object?> StartAsync(IDictionary<string, object?>? arguments, CancellationToken ct)
    {
        var command = Arg(arguments, "command")?.Trim();
        if (string.IsNullOrWhiteSpace(command))
            return Error("action=start 时缺少 command。");
        if (command.Contains('\n') || command.Contains('\r'))
            return Error("terminal_job 只接受单行命令；多行脚本请写成单行或上传为脚本文件后执行。");
        if (MentionsSudo(command))
            return Error("后台任务命令中不要包含 sudo/su；需要提权的短命令请使用 terminal_sudo。");

        var filter = _filter.CheckCommand(command);
        if (filter == CommandFilterResult.Blocked)
        {
            await AuditAsync("start", command, CommandStatus.Blocked, "blocked", null);
            return Error("命令被安全策略判定为危险，已拒绝。");
        }
        if (!_autoApprove() || filter != CommandFilterResult.Allowed)
        {
            var approval = await _approval(command, false, _terminal.Model.CurrentDirectory ?? string.Empty, filter, ct);
            if (!approval.Approved)
            {
                await AuditAsync("start", command, CommandStatus.Rejected, "manual-rejected", null);
                return Error("用户拒绝了后台任务。");
            }
        }

        var jobId = "j-" + Guid.NewGuid().ToString("N")[..8];
        var start = BuildStartScript(jobId, command, _terminal.Server);

        var result = await _runner.RunAsync(_terminal, start, sudo: false, TimeSpan.FromSeconds(20), ct);
        await AuditAsync("start", command, result.Success ? CommandStatus.Executed : CommandStatus.Failed,
            result.Success ? "started" : "failed", result.ExitCode);
        if (!result.Output.Contains("JOB_STARTED:", StringComparison.Ordinal))
            return Error("后台任务启动失败：" + Truncate(Safe(result.Output + result.Error), 2000));

        // 本地句柄索引：跨模型切换/新对话/终端重开仍能找回 jobId；命令先脱敏再落盘。
        _store.UpsertStart(jobId, Safe(command));

        var pid = ReadStartedPid(result.Output);
        if (string.IsNullOrWhiteSpace(pid))
            return Error("后台任务已启动，但未读取到有效 PID；请用 terminal_job(action=log) 检查任务输出。");
        return JsonSerializer.Serialize(new
        {
            ok = true,
            jobId,
            pid,
            logPath = $"~/.litssh-ai/jobs/{jobId}.log",
            exitPath = $"~/.litssh-ai/jobs/{jobId}.exit",
            command,
            message = "后台任务已启动。使用 terminal_job(action=status|log|cancel, jobId=...) 查看或取消；完成后日志会写入 LITSSH_JOB_DONE:<exitCode>。"
        });
    }

    /// <summary>
    /// 构造后台启动脚本：命令本体按原文执行，但 .cmd 元数据留痕写入脱敏版本，
    /// 目录/元数据设 700/600，并执行 7 天 TTL 清理。提取为静态方法便于契约测试。
    /// </summary>
    internal static string BuildStartScript(string jobId, string command, SshServerConfig? server)
    {
        var escaped = Quote(command);
        var pidFile = $"~/.litssh-ai/jobs/{jobId}.pid";
        var cmdFile = $"~/.litssh-ai/jobs/{jobId}.cmd";
        // setsid 默认可能 fork，$! 记录的是 setsid 而不是真正的后台 shell。
        // 让内层 shell 在 exec 前写入自己的 PID，status/cancel 才能命中真实任务进程组。
        var logFile = $"~/.litssh-ai/jobs/{jobId}.log";
        var exitFile = $"~/.litssh-ai/jobs/{jobId}.exit";
        // 包装层负责写退出码和 DONE 标记；status 不再只靠 PID 猜测任务结果。
        var jobScript = $"echo $$ > {pidFile}; /bin/sh -c {escaped}; " +
                        $"__litssh_job_ec=$?; echo \"$__litssh_job_ec\" > {exitFile}; " +
                        $"echo \"LITSSH_JOB_DONE:$__litssh_job_ec\" >> {logFile}; exit \"$__litssh_job_ec\"";
        var redacted = Quote(TerminalCommandSafety.Redact(command, server) ?? string.Empty);
        return "mkdir -p ~/.litssh-ai/jobs; chmod 700 ~/.litssh-ai/jobs; " +
               "find ~/.litssh-ai/jobs -type f -mtime +7 -delete; " +
               $"nohup setsid /bin/sh -c {Quote(jobScript)} > {logFile} 2>&1 & " +
               $"for i in 1 2 3 4 5 6 7 8 9 10; do [ -s {pidFile} ] && break; sleep 0.1; done; " +
               $"printf '%s\\n' {redacted} > {cmdFile}; chmod 600 {cmdFile}; " +
               $"echo JOB_STARTED:{jobId}:$(cat {pidFile}):{logFile}";
    }

    private async Task<object?> StatusAsync(IDictionary<string, object?>? arguments, CancellationToken ct)
    {
        var jobId = RequireJobId(arguments);
        if (jobId is null)
            return Error("缺少 jobId。");
        var script = BuildStatusScript(jobId);
        var (success, _, output, error, busy, viaSsh) =
            await RunQueryAsync(script, 15, ct);
        // 独立 SSH 连接不占 PTY；回退 PTY 且用户手动命令占用时返回 BUSY（非终态）让 harness 继续退避轮询。
        var state = busy ? "BUSY" : ReadState(output);
        if (!busy && state is "COMPLETED" or "FAILED" or "UNKNOWN")
            _store.UpdateState(jobId, state);
        return JsonSerializer.Serialize(new
        {
            ok = success && !busy,
            jobId,
            state,
            exitCode = ReadExitCode(output),
            completed = state == "COMPLETED",
            failed = state == "FAILED",
            busy,
            via = viaSsh ? "ssh" : "pty",
            output = Truncate(Safe(output), 12000),
            error = Safe(error)
        });
    }

    /// <summary>status 查询脚本：每次读取顺带做 7 天 TTL 清理，避免只在 start 时清理导致元数据长期堆积。</summary>
    internal static string BuildStatusScript(string jobId) =>
        $"j={Quote(jobId)}; " +
        "find ~/.litssh-ai/jobs -type f -mtime +7 -delete 2>/dev/null; " +
        "pid=$(cat ~/.litssh-ai/jobs/$j.pid 2>/dev/null); " +
        "exitCode=$(cat ~/.litssh-ai/jobs/$j.exit 2>/dev/null); " +
        "if [ -n \"$exitCode\" ]; then " +
        "  if [ \"$exitCode\" = \"0\" ]; then echo STATUS:COMPLETED; else echo STATUS:FAILED; fi; " +
        "elif [ -n \"$pid\" ] && kill -0 \"$pid\" 2>/dev/null; then echo STATUS:RUNNING; " +
        "else echo STATUS:UNKNOWN; fi; " +
        "echo EXIT:${exitCode:-unknown}; " +
        "ps -p \"$pid\" -o pid=,stat=,etime=,cmd= 2>/dev/null; " +
        "echo ---LOG---; tail -n 40 ~/.litssh-ai/jobs/$j.log 2>/dev/null";

    private async Task<object?> LogAsync(IDictionary<string, object?>? arguments, CancellationToken ct)
    {
        var jobId = RequireJobId(arguments);
        if (jobId is null)
            return Error("缺少 jobId。");
        var lines = Math.Clamp(ParseInt(Arg(arguments, "tailLines"), 200), 1, 2000);
        var (success, _, output, error, busy, viaSsh) = await RunQueryAsync(
            $"tail -n {lines} ~/.litssh-ai/jobs/{jobId}.log 2>/dev/null", 15, ct);
        return JsonSerializer.Serialize(new
        {
            ok = success && !busy,
            jobId,
            busy,
            via = viaSsh ? "ssh" : "pty",
            output = Truncate(Safe(output), 30000),
            error = Safe(error)
        });
    }

    private async Task<object?> CancelAsync(IDictionary<string, object?>? arguments, CancellationToken ct)
    {
        var jobId = RequireJobId(arguments);
        if (jobId is null)
            return Error("缺少 jobId。");
        var script = $"j={Quote(jobId)}; pid=$(cat ~/.litssh-ai/jobs/$j.pid 2>/dev/null); " +
                     "if [ -n \"$pid\" ]; then kill -TERM -\"$pid\" 2>/dev/null || kill -TERM \"$pid\" 2>/dev/null; " +
                     "sleep 1; kill -KILL -\"$pid\" 2>/dev/null || true; " +
                     "if [ ! -s ~/.litssh-ai/jobs/$j.exit ]; then echo 143 > ~/.litssh-ai/jobs/$j.exit; " +
                     "echo LITSSH_JOB_DONE:143 >> ~/.litssh-ai/jobs/$j.log; fi; echo CANCELLED:$pid; " +
                     "else echo NOT_RUNNING; fi";
        var result = await _runner.RunAsync(_terminal, script, sudo: false, TimeSpan.FromSeconds(15), ct);
        await AuditAsync("cancel", jobId, result.Success ? CommandStatus.Executed : CommandStatus.Failed,
            "cancel", result.ExitCode);
        if (result.Success)
            _store.UpdateState(jobId, "CANCELLED");
        return JsonSerializer.Serialize(new
        {
            ok = result.Success,
            jobId,
            output = Truncate(Safe(result.Output), 2000),
            error = Safe(result.Error)
        });
    }

    private async Task<object?> ListAsync(CancellationToken ct)
    {
        var (success, _, output, error, busy, viaSsh) = await RunQueryAsync(
            "ls -1t ~/.litssh-ai/jobs/*.pid 2>/dev/null | head -20 | sed 's#.*/##; s#\\.pid$##'", 15, ct);
        return JsonSerializer.Serialize(new
        {
            ok = success && !busy,
            via = viaSsh ? "ssh" : "pty",
            // 本地索引给出 jobId/上次状态/命令摘要；远端 .pid 列表在 output 中，二者合并即完整视图。
            knownJobs = _store.ListRecent().Select(r => new
            {
                jobId = r.JobId,
                lastState = r.LastState,
                command = r.Command,
                startedAt = r.StartedAtUtc.ToString("O")
            }).ToList(),
            output = Truncate(Safe(output), 4000),
            error = Safe(error)
        });
    }

    private async Task AuditAsync(string action, string command, CommandStatus status, string decision, int? exitCode)
    {
        try
        {
            await _audit.LogCommandAsync(new CommandAuditLog
            {
                ServerId = _terminal.Server.Id,
                ServerName = _terminal.Server.Name,
                Command = action + ": " + command,
                Result = decision,
                Status = status,
                Category = AuditCategory.Exec,
                Decision = decision,
                ExitCode = exitCode,
                Timestamp = DateTime.UtcNow,
                Tool = "terminal_ai_job"
            });
        }
        catch
        {
            // ignore
        }
    }

    private static string? RequireJobId(IDictionary<string, object?>? arguments)
    {
        var value = Arg(arguments, "jobId")?.Trim();
        if (string.IsNullOrWhiteSpace(value) || value.Any(c => !char.IsLetterOrDigit(c) && c is not ('-' or '_')))
            return null;
        return value;
    }

    private static string? Arg(IDictionary<string, object?>? args, string name)
        => args is not null && args.TryGetValue(name, out var value) ? value?.ToString() : null;

    private static int ParseInt(string? value, int fallback)
        => int.TryParse(value, out var parsed) ? parsed : fallback;

    /// <summary>
    /// 只读查询（status/log/list）走独立 SSH 连接：不占用用户可见 PTY、不受 AI 命令互斥与全屏程序影响。
    /// 独立连接不可用时回退 PTY，并保留 Busy 语义（非终态，harness 继续退避轮询）。
    /// </summary>
    private async Task<(bool Success, int ExitCode, string Output, string Error, bool Busy, bool ViaSsh)>
        RunQueryAsync(string script, int timeoutSeconds, CancellationToken ct)
    {
        try
        {
            var result = await _terminal.SshService.ExecuteCommandAsync(
                _terminal.Server, script, ct, timeoutSeconds);
            return (result.Success, result.ExitCode, result.Output, result.Error, false, true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var fallback = await _runner.RunAsync(_terminal, script, false,
                TimeSpan.FromSeconds(timeoutSeconds), ct);
            return (fallback.Success, fallback.ExitCode, fallback.Output,
                fallback.Error ?? string.Empty, fallback.Busy, false);
        }
    }

    private static bool MentionsSudo(string command) => TerminalCommandSafety.MentionsSudo(command);

    private string Safe(string? text) => TerminalCommandSafety.Redact(text, _terminal.Server);

    internal static string ReadState(string output)
    {
        if (output.Contains("STATUS:COMPLETED", StringComparison.Ordinal))
            return "COMPLETED";
        if (output.Contains("STATUS:FAILED", StringComparison.Ordinal))
            return "FAILED";
        if (output.Contains("STATUS:RUNNING", StringComparison.Ordinal))
            return "RUNNING";
        return "UNKNOWN";
    }

    internal static int? ReadExitCode(string output)
    {
        var line = output.Split('\n').FirstOrDefault(l =>
            l.Contains("EXIT:", StringComparison.Ordinal));
        if (line is null)
            return null;
        var value = line[(line.IndexOf("EXIT:", StringComparison.Ordinal) + 5)..].Trim();
        var digits = new string(value.TakeWhile(c => char.IsDigit(c) || c == '-').ToArray());
        return int.TryParse(digits, out var code) ? code : null;
    }

    private static string ReadStartedPid(string output)
    {
        var marker = output.Split('\n').FirstOrDefault(l => l.Contains("JOB_STARTED:", StringComparison.Ordinal));
        if (marker is null)
            return string.Empty;
        var parts = marker.Trim().Split(':');
        return parts.Length >= 3 ? parts[^2] : string.Empty;
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static string Error(string message) => JsonSerializer.Serialize(new { ok = false, error = message });

    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= max)
            return text ?? string.Empty;
        return text[..max] + "\n…[输出已截断]";
    }
}
