using System.Text.RegularExpressions;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Security;

namespace LitSSHmcp.App.Services.TerminalAi;

/// <summary>终端 AI 工具的共用安全辅助：提权识别与回喂模型前的输出脱敏。</summary>
internal static class TerminalCommandSafety
{
    // 词边界 + 可选绝对路径：覆盖 sudo/su、/usr/bin/sudo、/bin/su、env/command/nohup/time sudo 等形态，
    // 同时不误判 persist、sudoers、my/sudo-bin 这类普通词。
    private static readonly Regex SudoToken = new(
        @"(?<![A-Za-z0-9_])(?:/(?:[\w.-]+/)*)?(?:sudo|su)(?![A-Za-z0-9_-])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>命令中是否出现提权调用（含绝对路径与 env/command 等包装）。</summary>
    public static bool MentionsSudo(string? command)
        => !string.IsNullOrEmpty(command) && SudoToken.IsMatch(command);

    /// <summary>
    /// 远程输出回喂模型前脱敏：通用密钥规则 + 该服务器已知凭据（密码/密钥口令/sudo 口令）。
    /// 与审计落库的 SecretRedactor 规则保持一致，避免 .env/env/cat 凭据原样发往模型端点。
    /// </summary>
    public static string Redact(string? text, SshServerConfig? server)
    {
        var redacted = SecretRedactor.Redact(text);
        if (server is null)
            return redacted;
        return SecretRedactor.RedactKnown(redacted,
            new[] { server.Password, server.KeyFilePassphrase, server.SudoPassword });
    }
}
