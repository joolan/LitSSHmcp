using System.Text;
using System.Text.Json;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Storage;
using Microsoft.Extensions.AI;

namespace LitSSHmcp.Agent;

/// <summary>
/// 精确补丁工具：多处带上下文校验的原子替换、diff 预览与 dry_run。
/// 与 <c>ops_doc_write(patch)</c> 的区别：patch 只替换第一处且无预览；本工具要求显式声明期望匹配数、
/// 全部校验通过后才落盘，任一失败文件保持原状（P0-2 精确编辑原语）。
/// </summary>
public static class EditTools
{
    public const string ToolName = "ops_edit";

    private const int MaxEdits = 20;
    private const int MaxDiffLines = 60;
    private const int MaxSnippetChars = 200;

    public static IAgentTool Create(string workspaceDir, string? sharedDir, bool sharedWritable = true)
    {
        var root = Path.GetFullPath(workspaceDir);
        var shared = string.IsNullOrWhiteSpace(sharedDir) ? null : Path.GetFullPath(sharedDir);
        if (shared is not null &&
            string.Equals(shared.TrimEnd(Path.DirectorySeparatorChar), root.TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
            shared = null;

        var function = new LocalFunction(
            ToolName,
            "精确编辑工作区文档: 多处 find/replace, 每处须声明 expected(期望匹配数)并可选上下文校验; " +
            "全部校验通过后才原子写入, 任一失败不修改文件; dryRun=true 只返回 diff 预览。" +
            "路径规则同 ops_doc_write: shared/ 前缀指向共享工作区; 工作日志禁止编辑。",
            "{\"type\":\"object\",\"properties\":{" +
            "\"path\":{\"type\":\"string\",\"description\":\"相对工作区路径; shared/ 前缀表示共享工作区\"}," +
            "\"edits\":{\"type\":\"string\",\"description\":\"JSON 数组字符串: [{\\\"find\\\":\\\"原文\\\",\\\"replace\\\":\\\"新文\\\",\\\"expected\\\":1,\\\"occurrence\\\":0,\\\"contextBefore\\\":\\\"\\\",\\\"contextAfter\\\":\\\"\\\"}]。expected>0 时要求精确匹配数; occurrence=0 替换全部, >0 只替换第 N 处\"}," +
            "\"dryRun\":{\"type\":\"boolean\",\"description\":\"true=只预览 diff 不写入, 默认 false\"}" +
            "},\"required\":[\"path\",\"edits\"]}",
            async (args, ct) =>
            {
                var path = ArgumentReader.ReadString(args, "path");
                if (string.IsNullOrWhiteSpace(path))
                    return "错误: path 为必填";
                if (!TryParseEdits(args, out var edits, out var parseError))
                    return "错误: " + parseError;

                string full;
                bool isShared;
                try
                {
                    full = WorkspaceTools.ResolveTarget(root, shared, path, out isShared);
                }
                catch (InvalidOperationException ex)
                {
                    return $"错误: {ex.Message}";
                }
                try
                {
                    WorkspaceTools.EnsureSharedWriteAllowed(sharedWritable, isShared);
                }
                catch (InvalidOperationException ex)
                {
                    return $"错误: {ex.Message}";
                }
                var rel = WorkspaceTools.Rel(root, full, shared);
                if (WorkspaceTools.IsWorkLogPath(rel))
                    return "(工作日志目录由宿主维护, 禁止通过 ops_edit 编辑)";
                if (!File.Exists(full))
                    return $"(文件不存在) {rel}";

                var original = await File.ReadAllTextAsync(full, ct);
                if (original.Length > WorkspaceTools.MaxReadBytes)
                    return $"(文件过大 {original.Length} 字符, 超过上限 {WorkspaceTools.MaxReadBytes}, 未修改)";

                var updated = original;
                var applied = 0;
                foreach (var edit in edits)
                {
                    var positions = FindAll(updated, edit.Find);
                    if (positions.Count == 0)
                        return $"(未找到匹配文本, 未修改): {Snippet(edit.Find)}";
                    if (edit.Expected > 0 && positions.Count != edit.Expected)
                        return $"(匹配数 {positions.Count} ≠ expected {edit.Expected}, 未修改): {Snippet(edit.Find)}";
                    if (edit.Occurrence > positions.Count)
                        return $"(occurrence={edit.Occurrence} 超出匹配数 {positions.Count}, 未修改): {Snippet(edit.Find)}";
                    if (!ContextMatches(updated, positions, edit))
                        return $"(上下文校验失败, 未修改): {Snippet(edit.Find)}";

                    if (edit.Occurrence > 0)
                    {
                        var pos = positions[edit.Occurrence - 1];
                        updated = string.Concat(updated.AsSpan(0, pos), edit.Replace,
                            updated.AsSpan(pos + edit.Find.Length));
                        applied++;
                    }
                    else
                    {
                        var offset = 0;
                        foreach (var pos in positions)
                        {
                            var shifted = pos + offset;
                            updated = string.Concat(updated.AsSpan(0, shifted), edit.Replace,
                                updated.AsSpan(shifted + edit.Find.Length));
                            offset += edit.Replace.Length - edit.Find.Length;
                            applied++;
                        }
                    }
                }

                if (updated.Length > WorkspaceTools.MaxReadBytes)
                    return $"(结果内容过长 {updated.Length} 字符, 超过上限 {WorkspaceTools.MaxReadBytes}, 未修改)";

                var diff = BuildDiff(original, updated);
                if (ArgumentReader.ReadBool(args, "dryRun", false))
                    return $"[DRY RUN] {rel}: {applied} 处替换, 未写入\n{diff}";

                updated = WorkspaceTools.MaybeStampUnreviewed(root, shared, full, updated);
                var temp = full + ".litssh-edit-" + Guid.NewGuid().ToString("N")[..8];
                try
                {
                    await File.WriteAllTextAsync(temp, updated, new UTF8Encoding(false), ct);
                    File.Move(temp, full, overwrite: true);
                }
                finally
                {
                    if (File.Exists(temp))
                        File.Delete(temp);
                }

                var bytes = Encoding.UTF8.GetByteCount(updated);
                await LocalAudit.LogAsync(ToolName, $"EDIT: {rel}", CommandStatus.Executed,
                    result: $"{applied} 处, {bytes} 字节", filePath: full).ConfigureAwait(false);
                return $"已更新 {rel} ({applied} 处替换, {bytes} 字节)\n{diff}";
            });

        return new LocalAgentTool(function);
    }

    private sealed record EditSpec(string Find, string Replace, int Expected, int Occurrence,
        string? ContextBefore, string? ContextAfter);

    private static bool TryParseEdits(IDictionary<string, object?> args, out List<EditSpec> edits, out string error)
    {
        edits = new List<EditSpec>();
        error = string.Empty;
        if (!args.TryGetValue("edits", out var raw) || raw is null)
        {
            error = "edits 为必填";
            return false;
        }

        var json = raw switch
        {
            string s => s,
            JsonElement je => je.GetRawText(),
            _ => raw.ToString() ?? string.Empty
        };
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                error = "edits 须为 JSON 数组";
                return false;
            }
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object)
                {
                    error = "edits 每项须为对象";
                    return false;
                }
                var find = ReadProp(el, "find");
                if (string.IsNullOrEmpty(find))
                {
                    error = "每项 find 不能为空";
                    return false;
                }
                var replace = ReadProp(el, "replace") ?? string.Empty;
                var expected = ReadIntProp(el, "expected", 1);
                var occurrence = ReadIntProp(el, "occurrence", 0);
                edits.Add(new EditSpec(find, replace, expected, occurrence,
                    ReadProp(el, "contextBefore"), ReadProp(el, "contextAfter")));
            }
        }
        catch (JsonException ex)
        {
            error = "edits JSON 解析失败: " + ex.Message;
            return false;
        }
        if (edits.Count == 0)
        {
            error = "edits 至少 1 项";
            return false;
        }
        if (edits.Count > MaxEdits)
        {
            error = $"edits 最多 {MaxEdits} 项";
            return false;
        }
        return true;
    }

    private static string? ReadProp(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int ReadIntProp(JsonElement el, string name, int fallback) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)
            ? n
            : fallback;

    private static List<int> FindAll(string text, string find)
    {
        var positions = new List<int>();
        var from = 0;
        while (from <= text.Length - find.Length)
        {
            var index = text.IndexOf(find, from, StringComparison.Ordinal);
            if (index < 0)
                break;
            positions.Add(index);
            from = index + Math.Max(1, find.Length);
        }
        return positions;
    }

    private static bool ContextMatches(string text, List<int> positions, EditSpec edit)
    {
        if (string.IsNullOrEmpty(edit.ContextBefore) && string.IsNullOrEmpty(edit.ContextAfter))
            return true;
        foreach (var pos in positions)
        {
            if (!string.IsNullOrEmpty(edit.ContextBefore))
            {
                var start = pos - edit.ContextBefore.Length;
                if (start < 0 || !string.Equals(text.Substring(start, edit.ContextBefore.Length),
                        edit.ContextBefore, StringComparison.Ordinal))
                    return false;
            }
            if (!string.IsNullOrEmpty(edit.ContextAfter))
            {
                var start = pos + edit.Find.Length;
                if (start + edit.ContextAfter.Length > text.Length ||
                    !string.Equals(text.Substring(start, edit.ContextAfter.Length),
                        edit.ContextAfter, StringComparison.Ordinal))
                    return false;
            }
        }
        return true;
    }

    /// <summary>行级差异预览：展示首个差异前后的上下文，避免把整文件塞回模型上下文。</summary>
    private static string BuildDiff(string original, string updated)
    {
        var before = original.Split('\n');
        var after = updated.Split('\n');
        var first = 0;
        var limit = Math.Min(before.Length, after.Length);
        while (first < limit && string.Equals(before[first], after[first], StringComparison.Ordinal))
            first++;
        var start = Math.Max(0, first - 3);
        var sb = new StringBuilder();
        sb.AppendLine($"@@ -{start + 1},{Math.Min(6, before.Length - start)} +{start + 1},{Math.Min(6, after.Length - start)} @@");
        var lines = 0;
        for (var i = start; i < Math.Min(before.Length, after.Length) && lines < MaxDiffLines; i++, lines++)
        {
            var prefix = string.Equals(before[i], after[i], StringComparison.Ordinal) ? ' ' : '-';
            sb.Append(prefix).AppendLine(TrimLine(before[i]));
            if (prefix == '-')
                sb.Append('+').AppendLine(TrimLine(after[i]));
        }
        for (var i = Math.Min(before.Length, after.Length); i < after.Length && lines < MaxDiffLines; i++, lines++)
            sb.Append('+').AppendLine(TrimLine(after[i]));
        return sb.ToString().TrimEnd();
    }

    private static string TrimLine(string line)
    {
        line = line.TrimEnd('\r');
        return line.Length > MaxSnippetChars ? line[..MaxSnippetChars] + "…" : line;
    }

    private static string Snippet(string text) => TrimLine(text.Replace('\n', ' '));
}
