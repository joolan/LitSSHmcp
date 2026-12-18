namespace LitSSHmcp.Core.Models;

/// <summary>审计哈希链校验结果。</summary>
public sealed class AuditVerifyResult
{
    /// <summary>整条链是否完整且未被篡改。</summary>
    public bool Ok { get; set; }

    /// <summary>已校验的链记录数。</summary>
    public long Checked { get; set; }

    /// <summary>首个异常所在的链序号（校验失败时有值）。</summary>
    public long? FirstBadSeq { get; set; }

    /// <summary>
    /// 校验通过但使用无密钥 SHA-256 签名的历史记录数（强度降级）。
    /// 这些记录内容未被改动，但仍可被掌握 audit.db 的人无密钥改写。
    /// </summary>
    public long WeakUnkeyed { get; set; }

    /// <summary>缺少签名密钥（audit.db.key）导致无法校验 HMAC 记录；不能据此判定被篡改。</summary>
    public bool MissingKey { get; set; }

    /// <summary>
    /// 由旧版客户端（旧版 MCP / CLI / App，App 与 MCP 版本不一致）按旧 payload 字段集写入的记录数：
    /// 这些记录按历史字段集复算哈希一致，说明内容未被篡改，只是签名格式落后于当前版本。
    /// </summary>
    public long LegacyFormatRows { get; set; }

    /// <summary>第一条旧格式记录的链序号（有值时提示从何处开始由旧客户端写入）。</summary>
    public long? LegacyFormatFirstSeq { get; set; }

    /// <summary>最后一条旧格式记录的链序号：与 FirstSeq 一起用于判断旧客户端是否已停止写入。</summary>
    public long? LegacyFormatLastSeq { get; set; }

    /// <summary>结果说明（通过/失败原因）。</summary>
    public string Message { get; set; } = string.Empty;
}
