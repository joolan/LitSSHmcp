using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using LitSSHmcp.Core.Models;
using Microsoft.Data.Sqlite;

namespace LitSSHmcp.Core.Services.Datasource;

/// <summary>
/// SQLite 文件驱动：本机文件走 Microsoft.Data.Sqlite；远程 SSH 文件（第一期只读）走
/// <see cref="IRemoteSqliteExecutor"/> 的 sqlite3 CLI。两种模式共用同一套对象浏览/定义接口。
/// </summary>
public class SqliteDriver : IDatasourceDriver, IDatabaseExplorer, ISchemaObjectExplorer, ISchemaObjectDefinitionProvider, IRemoteSqliteMetadataCache
{
    private static readonly TimeSpan RemoteMetadataTtl = TimeSpan.FromSeconds(30);

    private readonly ISqliteConnectionProvider _connectionProvider;
    private readonly IRemoteSqliteExecutor? _remote;
    private readonly ConcurrentDictionary<string, RemoteCacheEntry> _remoteMetadataCache = new(StringComparer.Ordinal);

    private sealed record RemoteCacheEntry(DateTime ExpiresUtc, object Value);

    public string Type => "sqlite";

    public SqliteDriver(ISqliteConnectionProvider connectionProvider, IRemoteSqliteExecutor? remoteExecutor = null)
    {
        _connectionProvider = connectionProvider;
        _remote = remoteExecutor;
    }

    private static bool IsRemote(DataSourceConfig ds) => ds.SqliteLocation == SqliteLocation.RemoteSsh;

    public async Task<DatasourceTestResult> TestAsync(DataSourceConfig ds, CancellationToken ct = default)
    {
        if (IsRemote(ds))
            return _remote is null
                ? new DatasourceTestResult { Success = false, Error = "远程 SQLite 执行器未配置。", AccessMode = "ssh" }
                : await _remote.TestAsync(ds, ct);

        var sw = Stopwatch.StartNew();
        try
        {
            var pathError = SqliteConnectionProvider.ValidateFilePath(ds.FilePath);
            if (pathError is not null)
                return new DatasourceTestResult
                {
                    Success = false, Error = pathError, DurationMs = sw.Elapsed.TotalMilliseconds,
                    AccessMode = "local"
                };

            using var session = await _connectionProvider.OpenAsync(ds, ct);
            string? version = null;
            await using (var cmd = session.Connection.CreateCommand())
            {
                cmd.CommandText = "SELECT sqlite_version()";
                version = await cmd.ExecuteScalarAsync(ct) as string;
            }
            sw.Stop();
            return new DatasourceTestResult
            {
                Success = true, Message = "连接成功", Version = $"SQLite {version}",
                DurationMs = sw.Elapsed.TotalMilliseconds, AccessMode = session.AccessMode
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new DatasourceTestResult
            {
                Success = false, Error = ex.Message, DurationMs = sw.Elapsed.TotalMilliseconds,
                AccessMode = "local"
            };
        }
    }

    public async Task<DatasourceQueryResult> QueryAsync(DataSourceConfig ds, string sql, int maxRows, CancellationToken ct = default)
    {
        if (IsRemote(ds))
            return _remote is null
                ? new DatasourceQueryResult { Success = false, Error = "远程 SQLite 执行器未配置。" }
                : await _remote.QueryAsync(ds, sql, maxRows, ct);

        var sw = Stopwatch.StartNew();
        try
        {
            using var session = await _connectionProvider.OpenAsync(ds, ct);
            await using var cmd = session.Connection.CreateCommand();
            cmd.CommandText = sql;

            var result = new DatasourceQueryResult();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
            result.Columns = columns;
            while (await reader.ReadAsync(ct))
            {
                if (result.Rows.Count >= maxRows) { result.Truncated = true; break; }
                result.Rows.Add(ReadRow(reader, columns));
            }
            sw.Stop();
            result.Success = true;
            result.RowCount = result.Rows.Count;
            result.DurationMs = sw.Elapsed.TotalMilliseconds;
            return result;
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new DatasourceQueryResult
            {
                Success = false, Error = ex.Message, DurationMs = sw.Elapsed.TotalMilliseconds
            };
        }
    }

    public async Task<DatasourceExecuteResult> ExecuteAsync(DataSourceConfig ds, string sql, CancellationToken ct = default)
    {
        if (IsRemote(ds))
            return new DatasourceExecuteResult
            {
                Success = false,
                Error = "远程 SQLite 第一期仅支持只读查询；写操作请使用服务器端工具或数据库工作台的本地文件模式。"
            };

        var sw = Stopwatch.StartNew();
        try
        {
            using var session = await _connectionProvider.OpenAsync(ds, ct);
            await using var cmd = session.Connection.CreateCommand();
            cmd.CommandText = sql;
            var affected = await cmd.ExecuteNonQueryAsync(ct);
            sw.Stop();
            return new DatasourceExecuteResult
            {
                Success = true, RowsAffected = affected, DurationMs = sw.Elapsed.TotalMilliseconds
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new DatasourceExecuteResult
            {
                Success = false, Error = ex.Message, DurationMs = sw.Elapsed.TotalMilliseconds
            };
        }
    }

    public async Task<DatasourceQueryResult> ExplainAsync(DataSourceConfig ds, string sql, CancellationToken ct = default)
    {
        var normalized = sql.Trim().TrimEnd(';');
        var keyword = SqlFilterConfig.GetFirstKeyword(normalized);
        if (keyword is "explain")
            return await QueryAsync(ds, normalized, 100, ct);
        return await QueryAsync(ds, $"EXPLAIN QUERY PLAN {normalized}", 100, ct);
    }

    public async Task<DatasourceDiagnosticsResult> DiagnoseAsync(DataSourceConfig ds, CancellationToken ct = default)
    {
        if (IsRemote(ds))
            return _remote is null
                ? new DatasourceDiagnosticsResult { Success = false, Error = "远程 SQLite 执行器未配置。" }
                : await _remote.DiagnoseAsync(ds, ct);

        var sw = Stopwatch.StartNew();
        try
        {
            var pathError = SqliteConnectionProvider.ValidateFilePath(ds.FilePath);
            if (pathError is not null)
                return new DatasourceDiagnosticsResult { Success = false, Error = pathError, DurationMs = sw.Elapsed.TotalMilliseconds };

            using var session = await _connectionProvider.OpenAsync(ds, ct);
            var data = new Dictionary<string, object?>();
            await using (var cmd = session.Connection.CreateCommand())
            {
                cmd.CommandText = "SELECT sqlite_version()";
                data["version"] = await cmd.ExecuteScalarAsync(ct) as string;
            }
            var file = new FileInfo(ds.FilePath!);
            data["fileSizeBytes"] = file.Exists ? file.Length : 0;
            data["lastWriteUtc"] = file.Exists ? file.LastWriteTimeUtc.ToString("O") : null;
            await using (var cmd = session.Connection.CreateCommand())
            {
                cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table'";
                data["tableCount"] = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
            }
            sw.Stop();
            return new DatasourceDiagnosticsResult
            {
                Success = true,
                Summary = $"SQLite {data["version"]}，{data["tableCount"]} 张表，文件 {data["fileSizeBytes"]} 字节",
                Data = data,
                DurationMs = sw.Elapsed.TotalMilliseconds
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new DatasourceDiagnosticsResult { Success = false, Error = ex.Message, DurationMs = sw.Elapsed.TotalMilliseconds };
        }
    }

    // ---------- 数据库工作台：对象浏览 ----------

    public Task<IReadOnlyList<string>> ListDatabasesAsync(DataSourceConfig ds, CancellationToken ct = default)
    {
        // 单文件数据库：语义退化为当前文件（main）。
        var name = IsRemote(ds) ? DatabaseName(ds.RemotePath) : DatabaseName(ds.FilePath);
        return Task.FromResult<IReadOnlyList<string>>(new[] { name });
    }

    public async Task<IReadOnlyList<DbTableInfo>> ListTablesAsync(DataSourceConfig ds, string database, CancellationToken ct = default)
    {
        if (IsRemote(ds))
        {
            var cacheKey = CacheKey(ds, "tables");
            if (TryGetCached<IReadOnlyList<DbTableInfo>>(cacheKey, out var cached))
                return cached;

            var rows = await QueryRowsAsync(ds, "SELECT name FROM sqlite_master WHERE type='table' " +
                                                "AND name NOT LIKE 'sqlite_%' ORDER BY name", ct);
            var remoteList = rows.Select(r => Text(r, "name"))
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => new DbTableInfo { Name = name! })
                .ToList();
            Cache(cacheKey, remoteList);
            return remoteList;
        }

        using var session = await _connectionProvider.OpenAsync(ds, ct);
        await using var cmd = session.Connection.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' " +
                          "AND name NOT LIKE 'sqlite_%' ORDER BY name";
        var list = new List<DbTableInfo>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(new DbTableInfo { Name = reader.GetString(0) });
        return list;
    }

    public async Task<IReadOnlyList<DbColumnInfo>> ListColumnsAsync(
        DataSourceConfig ds, string database, string table, string? schema = null, CancellationToken ct = default)
    {
        if (IsRemote(ds))
        {
            var cacheKey = CacheKey(ds, $"columns|{schema}|{table}");
            if (TryGetCached<IReadOnlyList<DbColumnInfo>>(cacheKey, out var cached))
                return cached;

            var rows = await QueryRowsAsync(ds, $"PRAGMA table_info(\"{EscapeIdentifier(table)}\")", ct);
            var remoteList = rows.Select(r => new DbColumnInfo
            {
                Name = Text(r, "name") ?? string.Empty,
                Type = Text(r, "type") ?? string.Empty,
                Nullable = Long(r, "notnull") == 0,
                PrimaryKey = Long(r, "pk") > 0,
                Default = Text(r, "dflt_value")
            }).Where(c => c.Name.Length > 0).ToList();
            Cache(cacheKey, remoteList);
            return remoteList;
        }

        using var session = await _connectionProvider.OpenAsync(ds, ct);
        await using var cmd = session.Connection.CreateCommand();
        // PRAGMA 不支持参数化表名，用双引号转义标识符（内部双引号翻倍）。
        cmd.CommandText = $"PRAGMA table_info(\"{EscapeIdentifier(table)}\")";
        var list = new List<DbColumnInfo>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            // cid, name, type, notnull, dflt_value, pk
            list.Add(new DbColumnInfo
            {
                Name = reader.GetString(1),
                Type = reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                Nullable = Convert.ToInt32(reader.GetValue(3)) == 0,
                PrimaryKey = Convert.ToInt32(reader.GetValue(5)) > 0,
                Default = reader.IsDBNull(4) ? null : Convert.ToString(reader.GetValue(4))
            });
        }
        return list;
    }

    public async Task<IReadOnlyList<DbObjectInfo>> ListViewsAsync(DataSourceConfig ds, string database, CancellationToken ct = default)
    {
        if (IsRemote(ds))
        {
            var cacheKey = CacheKey(ds, "views");
            if (TryGetCached<IReadOnlyList<DbObjectInfo>>(cacheKey, out var cached))
                return cached;

            var rows = await QueryRowsAsync(ds, "SELECT name FROM sqlite_master WHERE type='view' ORDER BY name", ct);
            var remoteList = rows.Select(r => Text(r, "name"))
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => new DbObjectInfo { Name = name! })
                .ToList();
            Cache(cacheKey, remoteList);
            return remoteList;
        }

        using var session = await _connectionProvider.OpenAsync(ds, ct);
        await using var cmd = session.Connection.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='view' ORDER BY name";
        var list = new List<DbObjectInfo>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(new DbObjectInfo { Name = reader.GetString(0) });
        return list;
    }

    public Task<IReadOnlyList<DbObjectInfo>> ListProceduresAsync(
        DataSourceConfig ds, string database, CancellationToken ct = default)
        // SQLite 无存储过程。
        => Task.FromResult<IReadOnlyList<DbObjectInfo>>(Array.Empty<DbObjectInfo>());

    public async Task<string?> GetObjectDefinitionAsync(
        DataSourceConfig ds, string database, DbObjectDefinitionKind kind,
        string schema, string name, CancellationToken ct = default)
    {
        if (kind != DbObjectDefinitionKind.View)
            return null;   // SQLite 无存储过程

        if (IsRemote(ds))
        {
            var cacheKey = CacheKey(ds, $"definition|{kind}|{schema}|{name}");
            if (TryGetCached<string?>(cacheKey, out var cached))
                return cached;

            var rows = await QueryRowsAsync(ds,
                "SELECT sql FROM sqlite_master WHERE type = 'view' AND name = " + SqlLiteral(name) + " LIMIT 1", ct);
            var definition = rows.Count == 0 ? null : Text(rows[0], "sql");
            Cache(cacheKey, definition);
            return definition;
        }

        using var session = await _connectionProvider.OpenAsync(ds, ct);
        await using var cmd = session.Connection.CreateCommand();
        cmd.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'view' AND name = @name LIMIT 1";
        cmd.Parameters.AddWithValue("@name", name);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    public async Task<IReadOnlyList<DbIndexInfo>> ListIndexesAsync(
        DataSourceConfig ds, string database, string table, string? schema = null, CancellationToken ct = default)
    {
        if (IsRemote(ds))
        {
            var cacheKey = CacheKey(ds, $"indexes|{schema}|{table}");
            if (TryGetCached<IReadOnlyList<DbIndexInfo>>(cacheKey, out var cached))
                return cached;

            var indexRows = await QueryRowsAsync(ds, $"PRAGMA index_list(\"{EscapeIdentifier(table)}\")", ct);
            var result = new List<DbIndexInfo>();
            foreach (var row in indexRows)
            {
                var name = Text(row, "name");
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                var columns = new List<string>();
                var columnRows = await QueryRowsAsync(ds, $"PRAGMA index_info(\"{EscapeIdentifier(name)}\")", ct);
                foreach (var column in columnRows)
                {
                    var columnName = Text(column, "name");
                    if (!string.IsNullOrWhiteSpace(columnName))
                        columns.Add(columnName!);
                }
                result.Add(new DbIndexInfo
                {
                    Name = name,
                    Unique = Bool(row, "unique"),
                    Primary = string.Equals(Text(row, "origin"), "pk", StringComparison.OrdinalIgnoreCase),
                    Columns = columns.ToArray()
                });
            }
            Cache(cacheKey, result);
            return result;
        }

        using var session = await _connectionProvider.OpenAsync(ds, ct);
        var indexes = new List<(string Name, bool Unique, bool Primary)>();
        await using (var cmd = session.Connection.CreateCommand())
        {
            cmd.CommandText = $"PRAGMA index_list(\"{EscapeIdentifier(table)}\")";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                // seq, name, unique, origin, partial
                var origin = reader.FieldCount > 3 && !reader.IsDBNull(3) ? reader.GetString(3) : string.Empty;
                indexes.Add((
                    reader.GetString(1),
                    Convert.ToInt32(reader.GetValue(2)) != 0,
                    string.Equals(origin, "pk", StringComparison.OrdinalIgnoreCase)));
            }
        }

        var resultList = new List<DbIndexInfo>();
        foreach (var idx in indexes)
        {
            var columns = new List<string>();
            await using (var cmd = session.Connection.CreateCommand())
            {
                cmd.CommandText = $"PRAGMA index_info(\"{EscapeIdentifier(idx.Name)}\")";
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                    if (!reader.IsDBNull(2)) columns.Add(reader.GetString(2)); // seqno, cid, name
            }
            resultList.Add(new DbIndexInfo
            {
                Name = idx.Name, Unique = idx.Unique, Primary = idx.Primary, Columns = columns.ToArray()
            });
        }
        return resultList;
    }

    public async Task<IReadOnlyList<DbForeignKeyInfo>> ListForeignKeysAsync(
        DataSourceConfig ds, string database, string table, string? schema = null, CancellationToken ct = default)
    {
        if (IsRemote(ds))
        {
            var cacheKey = CacheKey(ds, $"foreignkeys|{schema}|{table}");
            if (TryGetCached<IReadOnlyList<DbForeignKeyInfo>>(cacheKey, out var cached))
                return cached;

            var rows = await QueryRowsAsync(ds, $"PRAGMA foreign_key_list(\"{EscapeIdentifier(table)}\")", ct);
            var list = rows
                .Select(r => (
                    Id: Long(r, "id"),
                    Table: Text(r, "table") ?? string.Empty,
                    From: Text(r, "from"),
                    To: Text(r, "to")))
                .GroupBy(r => r.Id)
                .Select(g => new DbForeignKeyInfo
                {
                    Name = $"fk_{g.Key}",
                    Columns = g.Where(r => r.From is not null).Select(r => r.From!).ToArray(),
                    RefTable = g.First().Table,
                    RefColumns = g.Where(r => r.To is not null).Select(r => r.To!).ToArray()
                })
                .ToList();
            Cache(cacheKey, list);
            return list;
        }

        using var session = await _connectionProvider.OpenAsync(ds, ct);
        await using var cmd = session.Connection.CreateCommand();
        cmd.CommandText = $"PRAGMA foreign_key_list(\"{EscapeIdentifier(table)}\")";
        var fkRows = new List<(int Id, string Table, string? From, string? To)>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                // id, seq, table, from, to, on_update, on_delete, match
                fkRows.Add((
                    Convert.ToInt32(reader.GetValue(0)),
                    reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4)));
            }
        }
        return fkRows
            .GroupBy(r => r.Id)
            .Select(g => new DbForeignKeyInfo
            {
                Name = $"fk_{g.Key}",
                Columns = g.Where(r => r.From is not null).OrderBy(r => r.Id).Select(r => r.From!).ToArray(),
                RefTable = g.First().Table,
                RefColumns = g.Where(r => r.To is not null).OrderBy(r => r.Id).Select(r => r.To!).ToArray()
            })
            .ToList();
    }

    /// <summary>清空某数据源的远程元数据缓存；工作台「刷新对象」调用，普通选表复用 30 秒缓存。</summary>
    public void InvalidateMetadata(DataSourceConfig ds)
    {
        var prefix = CachePrefix(ds);
        foreach (var key in _remoteMetadataCache.Keys)
            if (key.StartsWith(prefix, StringComparison.Ordinal))
                _remoteMetadataCache.TryRemove(key, out _);
    }

    private static string CachePrefix(DataSourceConfig ds)
        => string.Join("|", ds.Id, ds.RemoteServerId, ds.RemotePath, ds.RemoteSqlite3Path) + "|";

    private static string CacheKey(DataSourceConfig ds, string kind) => CachePrefix(ds) + kind;

    private bool TryGetCached<T>(string key, out T value)
    {
        if (_remoteMetadataCache.TryGetValue(key, out var entry))
        {
            if (entry.ExpiresUtc > DateTime.UtcNow && entry.Value is T typed)
            {
                value = typed;
                return true;
            }
            _remoteMetadataCache.TryRemove(key, out _);
        }
        value = default!;
        return false;
    }

    private void Cache<T>(string key, T value)
        => _remoteMetadataCache[key] = new RemoteCacheEntry(DateTime.UtcNow + RemoteMetadataTtl, value!);

    private async Task<IReadOnlyList<Dictionary<string, object?>>> QueryRowsAsync(
        DataSourceConfig ds, string sql, CancellationToken ct)
    {
        if (_remote is null)
            throw new InvalidOperationException("远程 SQLite 执行器未配置。");
        var result = await _remote.QueryTrustedAsync(ds, sql, 2000, ct);
        if (!result.Success)
            throw new InvalidOperationException(result.Error ?? "远程 SQLite 查询失败。");
        return result.Rows;
    }

    private static string DatabaseName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "main";
        var normalized = path.Replace('\\', '/');
        var slash = normalized.LastIndexOf('/');
        var name = slash >= 0 ? normalized[(slash + 1)..] : normalized;
        var dot = name.LastIndexOf('.');
        return dot > 0 ? name[..dot] : name;
    }

    private static string? Text(IReadOnlyDictionary<string, object?> row, string key)
    {
        if (!row.TryGetValue(key, out var value) || value is null)
            return null;
        return Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    private static long Long(IReadOnlyDictionary<string, object?> row, string key)
    {
        if (!row.TryGetValue(key, out var value) || value is null)
            return 0;
        try { return Convert.ToInt64(value, CultureInfo.InvariantCulture); }
        catch { return 0; }
    }

    private static bool Bool(IReadOnlyDictionary<string, object?> row, string key)
    {
        if (!row.TryGetValue(key, out var value) || value is null)
            return false;
        if (value is bool b)
            return b;
        var text = Convert.ToString(value, CultureInfo.InvariantCulture);
        return text is "1" or "true" or "True" || string.Equals(text, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static string SqlLiteral(string value) => "'" + value.Replace("'", "''") + "'";

    private static string EscapeIdentifier(string value) => value.Replace("\"", "\"\"");

    private static Dictionary<string, object?> ReadRow(SqliteDataReader reader, string[] columns)
    {
        var row = new Dictionary<string, object?>(columns.Length);
        for (var i = 0; i < columns.Length; i++)
        {
            var value = reader.IsDBNull(i) ? null : reader.GetValue(i);
            row[columns[i]] = value switch
            {
                byte[] bytes => Convert.ToBase64String(bytes),
                DateTime dt => dt.ToString("O"),
                _ => value
            };
        }
        return row;
    }
}
