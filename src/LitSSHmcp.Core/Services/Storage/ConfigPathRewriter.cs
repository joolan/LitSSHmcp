using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace LitSSHmcp.Core.Services.Storage;

/// <summary>仅切换指针（Relink）模式对目标 config.json 的归一化结果。</summary>
public sealed record ConfigRelinkResult(IReadOnlyList<string> RewrittenFields, Dictionary<string, string> ClearedFields);

/// <summary>
/// 迁移 staging 内的绝对路径改写：<c>config.json</c> 的 5 个目录字段与 <c>agent.db</c> 的
/// <c>agent_sessions.WorkspaceDir</c>。只改写落在旧前缀下的值，未命中的配置保持原样。
/// </summary>
public static class ConfigPathRewriter
{
    private static readonly (string[] Path, string FieldName)[] ConfigFields =
    {
        (new[] { "agent", "skillsDir" }, "agent.skillsDir"),
        (new[] { "agent", "workspaceDir" }, "agent.workspaceDir"),
        (new[] { "agent", "spillDir" }, "agent.spillDir"),
        (new[] { "agent", "workLog", "dir" }, "agent.workLog.dir"),
        (new[] { "web", "jobsRoot" }, "web.jobsRoot")
    };

    /// <summary>5 个旧目录覆盖字段（统一收编后置空，跟随新默认布局）。</summary>
    public static IReadOnlyList<string> OverrideFieldNames { get; } =
        ConfigFields.Select(item => item.FieldName).ToArray();

    /// <summary>读取 config.json 中 5 个目录覆盖字段的原始值（仅返回非空字段）；文件不存在返回空；无效 JSON 抛 <see cref="InvalidDataException"/>。</summary>
    public static Dictionary<string, string> ReadOverrideValues(string configPath)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(configPath))
            return values;
        var root = ParseConfigRoot(configPath);
        foreach (var (path, fieldName) in ConfigFields)
        {
            if (!TryGetString(root, path, out var value, out _))
                continue;
            if (!string.IsNullOrWhiteSpace(value))
                values[fieldName] = value;
        }
        return values;
    }

    /// <summary>把 5 个目录覆盖字段中非空的值置空（归一化跟随新默认布局）；返回被清空的字段 → 旧值。无效 JSON 抛 <see cref="InvalidDataException"/>。</summary>
    public static Dictionary<string, string> ClearOverrideFields(string configPath)
    {
        var cleared = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(configPath))
            return cleared;
        var root = ParseConfigRoot(configPath);
        foreach (var (path, fieldName) in ConfigFields)
        {
            if (!TryGetString(root, path, out var value, out var setter))
                continue;
            if (string.IsNullOrWhiteSpace(value))
                continue;
            cleared[fieldName] = value;
            setter(string.Empty);
        }
        if (cleared.Count > 0)
            WriteAtomic(configPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return cleared;
    }

    /// <summary>设置单个目录覆盖字段（用于升级失败时把 workspaceDir 显式指回旧工作区，保持旧行为可用）。</summary>
    public static bool SetOverrideField(string configPath, string fieldName, string value)
    {
        if (!File.Exists(configPath))
            return false;
        var entry = ConfigFields.FirstOrDefault(item =>
            string.Equals(item.FieldName, fieldName, StringComparison.OrdinalIgnoreCase));
        if (entry.Path is null)
            return false;
        var root = ParseConfigRoot(configPath);
        SetStringField(root, entry.Path, value ?? string.Empty);
        WriteAtomic(configPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return true;
    }

    private static JsonObject ParseConfigRoot(string configPath)
    {
        var json = File.ReadAllText(configPath);
        try
        {
            return JsonNode.Parse(json) as JsonObject
                   ?? throw new InvalidDataException("根节点不是 JSON 对象");
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"config.json 格式无效：{configPath}（{ex.Message}）", ex);
        }
    }

    private static void SetStringField(JsonObject root, string[] path, string value)
    {
        var current = root;
        for (var i = 0; i < path.Length - 1; i++)
        {
            var key = FindKey(current, path[i]);
            if (key is null || current[key] is not JsonObject child)
            {
                key = path[i];
                child = new JsonObject();
                current[key] = child;
            }
            current = child;
        }
        var lastKey = FindKey(current, path[^1]) ?? path[^1];
        current[lastKey] = value;
    }

    public static IReadOnlyList<string> RewriteConfigFile(string configPath, PathPrefixMap map)
    {
        var rewritten = new List<string>();
        if (map.IsEmpty || !File.Exists(configPath))
            return rewritten;

        JsonObject root;
        try
        {
            root = ParseConfigRoot(configPath);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException($"迁移改写 config.json 失败：{configPath}（{ex.Message}）", ex);
        }

        foreach (var (path, fieldName) in ConfigFields)
        {
            if (!TryGetString(root, path, out var value, out var setter))
                continue;
            if (!map.TryMap(value, out var mapped) || string.Equals(mapped, value, StringComparison.Ordinal))
                continue;
            setter(mapped);
            rewritten.Add(fieldName);
        }

        if (rewritten.Count == 0)
            return rewritten;

        var output = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        WriteAtomic(configPath, output);
        return rewritten;
    }

    /// <summary>
    /// 仅切换指针模式：归一化目标目录内 config.json 的 5 个目录覆盖字段——
    /// 落在旧数据目录下的值按 oldDataDir → newDataDir 重写；仍位于 newDataDir 内的保留；
    /// 指向目标目录之外（旧机器/已不存在的外部路径）与相对路径一律置空，跟随目标目录默认布局。
    /// 不存在的 config.json 返回空结果；无效 JSON 抛 <see cref="InvalidDataException"/>。
    /// </summary>
    public static ConfigRelinkResult NormalizeConfigForRelink(string configPath, string oldDataDir, string newDataDir)
    {
        var rewritten = new List<string>();
        var cleared = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(configPath))
            return new ConfigRelinkResult(rewritten, cleared);

        var root = ParseConfigRoot(configPath);
        var map = PathPrefixMap.Create(new[] { (oldDataDir, newDataDir) });
        var changed = false;
        foreach (var (path, fieldName) in ConfigFields)
        {
            if (!TryGetString(root, path, out var value, out var setter))
                continue;
            if (string.IsNullOrWhiteSpace(value))
                continue;

            var candidate = value.Trim();
            var wasMapped = map.TryMap(candidate, out var mapped) &&
                            !string.Equals(mapped, candidate, StringComparison.Ordinal);
            if (wasMapped)
                candidate = mapped;

            if (!Path.IsPathFullyQualified(candidate) || !DataRootPathPolicy.IsSameOrUnder(candidate, newDataDir))
            {
                cleared[fieldName] = value;
                setter(string.Empty);
                changed = true;
                continue;
            }

            if (wasMapped)
            {
                setter(candidate);
                rewritten.Add(fieldName);
                changed = true;
            }
        }

        if (changed)
            WriteAtomic(configPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return new ConfigRelinkResult(rewritten, cleared);
    }

    /// <summary>
    /// 仅切换指针模式：重写目标目录 agent.db 中 <c>agent_sessions.WorkspaceDir</c> 的绝对路径——
    /// 旧数据目录前缀按 oldDataDir → newDataDir 重写；来自其他机器/用户目录的路径若含 <c>\workspace\jobs\</c>
    /// 结构则重定位到 <c>&lt;newDataDir&gt;\workspace\jobs\...</c>；已在目标目录下的保持不变。
    /// </summary>
    public static async Task<int> RewriteAgentDbForRelinkAsync(string dbPath, string oldDataDir, string newDataDir,
        CancellationToken ct = default)
    {
        if (!File.Exists(dbPath))
            return 0;

        var map = PathPrefixMap.Create(new[] { (oldDataDir, newDataDir) });
        var newRoot = Path.GetFullPath(newDataDir);
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        };

        await using var connection = new SqliteConnection(builder.ToString());
        await connection.OpenAsync(ct);

        if (!await TableHasColumnAsync(connection, "agent_sessions", "WorkspaceDir", ct))
            return 0;

        var updates = new List<(long RowId, string Mapped)>();
        await using (var select = connection.CreateCommand())
        {
            select.CommandText = "SELECT rowid, WorkspaceDir FROM agent_sessions WHERE WorkspaceDir IS NOT NULL AND WorkspaceDir <> '';";
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (reader.IsDBNull(1))
                    continue;
                var current = reader.GetString(1);
                var mapped = ResolveRelinkDbPath(current, map, newRoot);
                if (mapped is not null && !string.Equals(mapped, current, StringComparison.Ordinal))
                    updates.Add((reader.GetInt64(0), mapped));
            }
        }

        if (updates.Count == 0)
            return 0;

        await using var transaction = await connection.BeginTransactionAsync(ct);
        foreach (var (rowId, mapped) in updates)
        {
            await using var update = connection.CreateCommand();
            update.Transaction = (SqliteTransaction)transaction;
            update.CommandText = "UPDATE agent_sessions SET WorkspaceDir = @dir WHERE rowid = @id;";
            update.Parameters.AddWithValue("@dir", mapped);
            update.Parameters.AddWithValue("@id", rowId);
            await update.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return updates.Count;
    }

    private static string? ResolveRelinkDbPath(string value, PathPrefixMap map, string newRoot)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0 || !Path.IsPathFullyQualified(trimmed))
            return null;
        if (DataRootPathPolicy.IsSameOrUnder(trimmed, newRoot))
            return null;
        if (map.TryMap(trimmed, out var mapped) && !string.Equals(mapped, trimmed, StringComparison.Ordinal))
            return mapped;

        var normalized = trimmed.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        var marker = Path.DirectorySeparatorChar + Path.Combine("workspace", "jobs") + Path.DirectorySeparatorChar;
        var index = normalized.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
            return null;
        var tail = normalized[(index + marker.Length)..];
        return tail.Length == 0
            ? Path.Combine(newRoot, "workspace", "jobs")
            : Path.Combine(newRoot, "workspace", "jobs", tail);
    }

    public static async Task<int> RewriteAgentDbAsync(string dbPath, PathPrefixMap map,
        CancellationToken ct = default)
    {
        if (map.IsEmpty || !File.Exists(dbPath))
            return 0;

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        };

        await using var connection = new SqliteConnection(builder.ToString());
        await connection.OpenAsync(ct);

        if (!await TableHasColumnAsync(connection, "agent_sessions", "WorkspaceDir", ct))
            return 0;

        var updates = new List<(long RowId, string Mapped)>();
        await using (var select = connection.CreateCommand())
        {
            select.CommandText = "SELECT rowid, WorkspaceDir FROM agent_sessions WHERE WorkspaceDir IS NOT NULL AND WorkspaceDir <> '';";
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (reader.IsDBNull(1))
                    continue;
                var current = reader.GetString(1);
                if (map.TryMap(current, out var mapped) &&
                    !string.Equals(mapped, current, StringComparison.Ordinal))
                    updates.Add((reader.GetInt64(0), mapped));
            }
        }

        if (updates.Count == 0)
            return 0;

        await using var transaction = await connection.BeginTransactionAsync(ct);
        foreach (var (rowId, mapped) in updates)
        {
            await using var update = connection.CreateCommand();
            update.Transaction = (SqliteTransaction)transaction;
            update.CommandText = "UPDATE agent_sessions SET WorkspaceDir = @dir WHERE rowid = @id;";
            update.Parameters.AddWithValue("@dir", mapped);
            update.Parameters.AddWithValue("@id", rowId);
            await update.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return updates.Count;
    }

    private static async Task<bool> TableHasColumnAsync(SqliteConnection connection, string table, string column,
        CancellationToken ct)
    {
        await using (var exists = connection.CreateCommand())
        {
            exists.CommandText = "SELECT COUNT(1) FROM sqlite_master WHERE type='table' AND name=@name;";
            exists.Parameters.AddWithValue("@name", table);
            var count = Convert.ToInt64(await exists.ExecuteScalarAsync(ct) ?? 0L);
            if (count == 0)
                return false;
        }

        await using var info = connection.CreateCommand();
        info.CommandText = $"PRAGMA table_info({table});";
        await using var reader = await info.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool TryGetString(JsonObject root, string[] path, out string value, out Action<string> setter)
    {
        value = string.Empty;
        setter = static _ => { };
        JsonObject current = root;
        for (var i = 0; i < path.Length - 1; i++)
        {
            var child = FindChild(current, path[i]);
            if (child is not JsonObject childObject)
                return false;
            current = childObject;
        }

        var key = FindKey(current, path[^1]);
        if (key is null || current[key] is not JsonValue node || !node.TryGetValue<string>(out var text))
            return false;
        value = text;
        setter = mapped => current[key] = mapped;
        return true;
    }

    private static JsonNode? FindChild(JsonObject parent, string name)
    {
        var key = FindKey(parent, name);
        return key is null ? null : parent[key];
    }

    private static string? FindKey(JsonObject parent, string name)
    {
        foreach (var pair in parent)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
                return pair.Key;
        }
        return null;
    }

    private static void WriteAtomic(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, content);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* ignore */ }
            throw;
        }
    }
}
