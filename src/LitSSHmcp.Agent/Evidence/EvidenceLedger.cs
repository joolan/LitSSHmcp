using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace LitSSHmcp.Agent;

/// <summary>一次真实工具调用的证据记录。Verified=false 表示后置检查未满足，不得用于「已验证」结论。</summary>
public sealed class EvidenceRecord
{
    public required string Id { get; init; }
    public required string ToolName { get; init; }
    public string? CallId { get; init; }
    public bool Success { get; init; }
    public DateTime CreatedUtc { get; init; }
    public bool Verified { get; set; } = true;
}

/// <summary>
/// 会话级证据账本 + 写操作幂等去重（P0-4）。
/// 通过 AsyncLocal  ambient scope 让本地工具（诊断报告/脚本登记）能确认 ID 确实来自本会话的工具调用，
/// 而不是模型自述。账本只在会话运行期间存在，不落盘；审计链仍由 LocalAudit 负责。
/// </summary>
public sealed class EvidenceLedger
{
    private static readonly AsyncLocal<EvidenceLedger?> Ambient = new();

    /// <summary>当前会话运行期的账本；宿主直接调用工具且无会话上下文时为 null。</summary>
    public static EvidenceLedger? Current => Ambient.Value;

    private readonly ConcurrentDictionary<string, EvidenceRecord> _records = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _idempotency = new(StringComparer.Ordinal);
    private int _sequence;

    public IDisposable BeginScope()
    {
        var previous = Ambient.Value;
        Ambient.Value = this;
        return new Scope(previous);
    }

    private sealed class Scope : IDisposable
    {
        private readonly EvidenceLedger? _previous;
        public Scope(EvidenceLedger? previous) => _previous = previous;
        public void Dispose() => Ambient.Value = _previous;
    }

    /// <summary>为一次工具调用生成证据 ID；同一 callId 重复生成时返回原记录（幂等）。</summary>
    public EvidenceRecord Record(string toolName, string? callId, bool success)
    {
        if (!string.IsNullOrWhiteSpace(callId) &&
            _records.TryGetValue(CallKey(callId!), out var existing))
            return existing;

        var seq = Interlocked.Increment(ref _sequence);
        var record = new EvidenceRecord
        {
            Id = $"ev_{DateTime.UtcNow:yyyyMMddHHmmss}_{seq:D4}_{Guid.NewGuid().ToString("N")[..6]}",
            ToolName = toolName,
            CallId = callId,
            Success = success,
            CreatedUtc = DateTime.UtcNow
        };
        _records[record.Id] = record;
        if (!string.IsNullOrWhiteSpace(callId))
            _records[CallKey(callId!)] = record;
        return record;
    }

    public EvidenceRecord? Find(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;
        return _records.TryGetValue(id.Trim(), out var record) ? record : null;
    }

    public bool Contains(string id) => Find(id) is not null;

    /// <summary>本会话真实、成功且已验证的证据 ID（按时间序）。供报告自动绑定，避免模型自述。</summary>
    public IReadOnlyList<string> VerifiedIds() =>
        _records.Values
            .Where(r => r.Id.StartsWith("ev_", StringComparison.Ordinal) && r.Success && r.Verified)
            .OrderBy(r => r.CreatedUtc)
            .Select(r => r.Id)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>返回给定 ID 中不存在或标记为未验证的部分。</summary>
    public IReadOnlyList<string> InvalidIds(IEnumerable<string> ids)
    {
        var invalid = new List<string>();
        foreach (var id in ids)
        {
            if (string.IsNullOrWhiteSpace(id))
                continue;
            var record = Find(id);
            if (record is null || !record.Success || !record.Verified)
                invalid.Add(id);
        }
        return invalid;
    }

    /// <summary>后置检查未满足时把对应调用标记为未验证（其证据 ID 仍可引用，但不能证明成功）。</summary>
    public void MarkUnverified(string? callId)
    {
        if (string.IsNullOrWhiteSpace(callId))
            return;
        if (_records.TryGetValue(CallKey(callId!), out var record))
            record.Verified = false;
    }

    /// <summary>写操作的幂等指纹：工具名 + 幂等键 + 规范化参数。</summary>
    public static string ComputeKey(string toolName, string idempotencyKey, IDictionary<string, object?>? arguments)
    {
        var payload = toolName + "\n" + idempotencyKey + "\n" + CanonicalArguments(arguments);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash).ToLowerInvariant()[..20];
    }

    public bool TryGetIdempotent(string key, out string result) => _idempotency.TryGetValue(key, out result!);

    public void RecordIdempotent(string key, string result) => _idempotency[key] = result;

    private static string CallKey(string callId) => "call:" + callId;

    private static string CanonicalArguments(IDictionary<string, object?>? arguments)
    {
        if (arguments is null)
            return "{}";
        var sb = new StringBuilder();
        foreach (var pair in arguments.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            sb.Append(pair.Key).Append('=');
            sb.Append(pair.Value switch
            {
                System.Text.Json.JsonElement je => je.GetRawText(),
                string s => s,
                null => "null",
                _ => pair.Value.ToString() ?? "null"
            });
            sb.Append('\n');
        }
        return sb.ToString();
    }
}
