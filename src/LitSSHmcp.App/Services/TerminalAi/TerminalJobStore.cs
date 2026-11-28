using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LitSSHmcp.Core.Services.Security;
using LitSSHmcp.Core.Services.Storage;

namespace LitSSHmcp.App.Services.TerminalAi;

/// <summary>单条终端后台任务的本地句柄摘要（命令已脱敏）。</summary>
public sealed class TerminalJobRecord
{
    public string JobId { get; set; } = string.Empty;
    public string Command { get; set; } = string.Empty;
    public DateTime StartedAtUtc { get; set; }
    public string LastState { get; set; } = "RUNNING";
    public DateTime LastSeenUtc { get; set; }
}

/// <summary>
/// 终端 AI 后台任务的本地句柄索引（L4）：跨「切换模型 / 新对话 / 关闭终端再打开」保留 jobId 与最近状态，
/// 远端权威状态仍以 terminal_job(status|list) 为准。文件按终端布局键哈希隔离，7 天 TTL、最多 20 条。
/// </summary>
public sealed class TerminalJobStore
{
    private const int MaxRecords = 20;
    private static readonly TimeSpan Ttl = TimeSpan.FromDays(7);
    private readonly string _path;
    private readonly object _gate = new();
    private List<TerminalJobRecord> _records = new();

    public TerminalJobStore(string layoutKey, string? rootDir = null)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(layoutKey)))[..16];
        _path = Path.Combine(rootDir ?? ConfigPaths.AppDataDir, "terminal-jobs", key + ".json");
        Load();
    }

    /// <summary>供测试/诊断使用的当前路径。</summary>
    public string StorePath => _path;

    public void UpsertStart(string jobId, string redactedCommand, DateTime? startedAtUtc = null)
    {
        if (string.IsNullOrWhiteSpace(jobId))
            return;
        var now = startedAtUtc ?? DateTime.UtcNow;
        lock (_gate)
        {
            _records.RemoveAll(r => string.Equals(r.JobId, jobId, StringComparison.Ordinal));
            _records.Add(new TerminalJobRecord
            {
                JobId = jobId,
                // 双重保险：调用方已脱敏也无害；即使传入原文也不会把 token/密码写进本地索引。
                Command = Compact(SecretRedactor.Redact(redactedCommand), 120),
                StartedAtUtc = now,
                LastState = "RUNNING",
                LastSeenUtc = now
            });
            TrimLocked(now);
            SaveLocked();
        }
    }

    public void UpdateState(string jobId, string state, DateTime? seenAtUtc = null)
    {
        if (string.IsNullOrWhiteSpace(jobId))
            return;
        var now = seenAtUtc ?? DateTime.UtcNow;
        lock (_gate)
        {
            var record = _records.FirstOrDefault(r => string.Equals(r.JobId, jobId, StringComparison.Ordinal));
            if (record is null)
                return;
            record.LastState = state;
            record.LastSeenUtc = now;
            TrimLocked(now);
            SaveLocked();
        }
    }

    public IReadOnlyList<TerminalJobRecord> ListRecent()
    {
        lock (_gate)
            return _records.OrderByDescending(r => r.StartedAtUtc).Select(r => new TerminalJobRecord
            {
                JobId = r.JobId,
                Command = r.Command,
                StartedAtUtc = r.StartedAtUtc,
                LastState = r.LastState,
                LastSeenUtc = r.LastSeenUtc
            }).ToList();
    }

    /// <summary>
    /// 作为 AgentSession 的 workingMemoryJson 注入：以 User 角色临时上下文呈现（非系统提示词），
    /// 让新对话/换模型后模型仍知道远端可能仍在跑的 jobId。
    /// </summary>
    public string BuildResumeFactsJson()
    {
        lock (_gate)
        {
            if (_records.Count == 0)
                return string.Empty;
            var facts = _records
                .OrderByDescending(r => r.StartedAtUtc)
                .Take(8)
                .Select(r => $"后台任务 jobId={r.JobId}，本地记录状态={r.LastState}（以 status 为准），" +
                             $"命令={Compact(r.Command, 80)}，启动于 {r.StartedAtUtc:yyyy-MM-dd HH:mm} UTC。")
                .ToList();
            facts.Add("继续上次的后台任务时先用 terminal_job(action=list) 找回 jobId 和真实状态，不要重新启动同一任务。");
            return JsonSerializer.Serialize(new { Facts = facts });
        }
    }

    private void TrimLocked(DateTime now)
    {
        _records.RemoveAll(r => now - r.LastSeenUtc > Ttl);
        if (_records.Count > MaxRecords)
            _records = _records.OrderByDescending(r => r.LastSeenUtc).Take(MaxRecords).ToList();
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path))
                return;
            var loaded = JsonSerializer.Deserialize<List<TerminalJobRecord>>(File.ReadAllText(_path));
            if (loaded is not null)
            {
                _records = loaded.Where(r => !string.IsNullOrWhiteSpace(r.JobId)).ToList();
                TrimLocked(DateTime.UtcNow);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // 句柄索引损坏不应阻断终端 AI；远端 job 文件仍是权威来源。
            _records = new List<TerminalJobRecord>();
        }
    }

    private void SaveLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_records));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 本地索引写失败只影响跨会话接续，不影响当前任务执行。
        }
    }

    private static string Compact(string? text, int max)
    {
        var value = (text ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return value.Length <= max ? value : value[..max] + "…";
    }
}
