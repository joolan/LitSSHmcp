using System.Globalization;
using System.Text;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Security;
using LitSSHmcp.Core.Services.Storage;

namespace LitSSHmcp.Agent;

/// <summary>
/// 终端 AI 助手的「变更补充说明」：模型只提交结构化字段（摘要/理由/回滚/关联资产），
/// 写入路径、服务器与终端归属由宿主绑定，模型无法传 path 或改归档位置。
/// 命令流水由宿主经 <see cref="WorkLogStore"/> 自动记录，本工具不重复流水（C+B 的 B 层）。
/// </summary>
public sealed class OpsChangeNoteStore
{
    public const string DirName = "ops-changes";

    private const int MaxSummaryChars = 200;
    private const int MaxFieldChars = 600;
    private const int MaxAssetChars = 200;

    private readonly string _root;
    private readonly Func<string, string>? _textRedactor;

    public OpsChangeNoteStore(string sharedRoot, Func<string, string>? textRedactor = null)
    {
        _root = Path.Combine(Path.GetFullPath(sharedRoot), DirName);
        _textRedactor = textRedactor;
    }

    public string RootDir => _root;

    public string GetDailyPath(DateTime localTime) => Path.Combine(
        _root, localTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".md");

    /// <summary>
    /// 追加一条变更说明；成功返回文件路径，字段无效或写入失败返回 null（不影响终端主流程）。
    /// </summary>
    public async Task<string?> AppendAsync(string serverId, string serverName, string terminalKey,
        string? summary, string? reason, string? rollback, string? asset, CancellationToken ct = default)
    {
        try
        {
            var one = OneLine(summary);
            if (one.Length == 0)
                return null;

            var now = DateTime.Now;
            var sb = new StringBuilder();
            sb.AppendLine($"## {now:HH:mm} · {OneLine(serverName, 80)} (serverId={OneLine(serverId, 80)}) · 终端 {OneLine(terminalKey, 80)}");
            sb.AppendLine($"- 变更摘要: {Clip(one, MaxSummaryChars)}");
            AppendField(sb, "决策理由", reason, MaxFieldChars);
            AppendField(sb, "回滚方案", rollback, MaxFieldChars);
            AppendField(sb, "关联资产", asset, MaxAssetChars);
            sb.AppendLine($"- 归档窗口: {now:HH:mm}（对应 worklogs/{now:yyyy}/{now:yyyy-MM-dd}.md 同分钟条目）");
            sb.AppendLine();

            var entry = SecretRedactor.Redact(sb.ToString());
            if (_textRedactor is not null)
                entry = _textRedactor(entry) ?? entry;

            var path = GetDailyPath(now);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var lockPath = Path.Combine(Path.GetTempPath(), "LitSSH", "ops-change.lock");
            using var _ = await CrossProcessFileLock.AcquireAsync(lockPath, TimeSpan.FromSeconds(5), ct);
            var header = $"# {now:yyyy-MM-dd} 变更说明{Environment.NewLine}{Environment.NewLine}";
            if (!File.Exists(path) || new FileInfo(path).Length == 0)
                await File.WriteAllTextAsync(path, header + entry, new UTF8Encoding(false), ct);
            else
                await File.AppendAllTextAsync(path, entry, new UTF8Encoding(false), ct);

            try
            {
                await LocalAudit.LogAsync("ops_change_note",
                    $"OPS_CHANGE_NOTE: {serverId}/{terminalKey}", CommandStatus.Executed,
                    result: $"{Encoding.UTF8.GetByteCount(entry)} 字节", filePath: path);
            }
            catch
            {
                // 审计失败不阻断归档
            }
            return path;
        }
        catch
        {
            return null;
        }
    }

    private static void AppendField(StringBuilder sb, string label, string? value, int max)
    {
        var one = OneLine(value);
        if (one.Length > 0)
            sb.AppendLine($"- {label}: {Clip(one, max)}");
    }

    private static string OneLine(string? text, int? max = null)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        var flattened = text.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\n', ' ').Replace('\r', ' ').Trim();
        return max is { } limit && flattened.Length > limit ? flattened[..limit] + "…" : flattened;
    }

    private static string Clip(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}

/// <summary>ops_change_note 工具工厂：宿主绑定服务器/终端归属，模型只填结构化字段。</summary>
public static class OpsChangeNoteTool
{
    public const string ToolName = "ops_change_note";

    private const string Schema =
        "{\"type\":\"object\",\"properties\":{" +
        "\"summary\":{\"type\":\"string\",\"description\":\"本次变更的一句话摘要（必填，≤200字）\"}," +
        "\"reason\":{\"type\":\"string\",\"description\":\"为什么做这次变更：问题现象/决策依据（≤600字）\"}," +
        "\"rollback\":{\"type\":\"string\",\"description\":\"出问题时的回滚步骤，须能独立执行（≤600字）\"}," +
        "\"asset\":{\"type\":\"string\",\"description\":\"关联资产：服务名/端口/路径等（≤200字）\"}" +
        "},\"required\":[\"summary\"]}";

    private const string Description =
        "把本次终端变更的补充说明写入本地运维文档（命令流水已由宿主自动归档，不要重复罗列命令）。" +
        "仅在能说清决策理由、回滚方案或影响资产时调用：summary 必填，其余可选；一轮最多一次。" +
        "不接受路径参数，文档位置由宿主固定。";

    /// <summary>创建本地工具；经 LocalAgentTool 适配，IsLocal=true，不计入终端最大工具轮数。</summary>
    public static IAgentTool Create(OpsChangeNoteStore store, string serverId, string serverName, string terminalKey)
    {
        var function = new LocalFunction(ToolName, Description, Schema,
            async (args, ct) =>
            {
                var summary = ArgumentReader.ReadString(args, "summary");
                if (string.IsNullOrWhiteSpace(summary))
                    return "错误: summary 为必填，请写一句本次变更摘要";

                var path = await store.AppendAsync(serverId, serverName, terminalKey,
                    summary,
                    ArgumentReader.ReadString(args, "reason"),
                    ArgumentReader.ReadString(args, "rollback"),
                    ArgumentReader.ReadString(args, "asset"),
                    ct);

                return path is null
                    ? "错误: 变更说明写入失败（不影响已执行的终端操作，请继续完成任务）"
                    : $"已归档变更说明到 {Path.GetFileName(path)}（按服务器与终端分节）。命令流水已由宿主自动记录，无需重复。";
            });
        return new LocalAgentTool(function, readOnly: false);
    }
}
