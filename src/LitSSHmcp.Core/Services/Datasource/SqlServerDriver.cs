using System.Collections.Concurrent;
using System.Data.SqlTypes;
using System.Diagnostics;
using LitSSHmcp.Core.Models;
using Microsoft.Data.SqlClient;

namespace LitSSHmcp.Core.Services.Datasource;

/// <summary>
/// SQL Server 驱动（本期仅 SQL 账号认证）：实现 SQL 查询/执行、sys.* catalog 对象浏览、
/// SHOWPLAN_XML 执行计划与 DMV 诊断。<see cref="ExplainAsync"/> 的 SET SHOWPLAN_XML 必须 finally 复位，
/// 否则同一会话后续查询只返回计划而不执行。
/// </summary>
public class SqlServerDriver : IDatasourceDriver, IDatabaseExplorer, ISchemaObjectExplorer, ISchemaObjectDefinitionProvider, ISqlServerVersionAware
{
    private readonly ISqlServerConnectionProvider _connectionProvider;
    private readonly ConcurrentDictionary<string, int> _majorVersions = new(StringComparer.Ordinal);

    public string Type => "sqlserver";

    public SqlServerDriver(ISqlServerConnectionProvider connectionProvider)
        => _connectionProvider = connectionProvider;

    internal const string ProductVersionSql =
        "SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ProductVersion'))";

    /// <summary>从 ProductVersion（如 10.0.1600.22）解析主版本号；失败返回 false。</summary>
    internal static bool TryParseMajorVersion(string? productVersion, out int major)
    {
        major = 0;
        if (string.IsNullOrWhiteSpace(productVersion))
            return false;
        var dot = productVersion.IndexOf('.');
        var head = dot >= 0 ? productVersion[..dot] : productVersion;
        return int.TryParse(head.Trim(), out major) && major > 0;
    }

    private static string VersionCacheKey(DataSourceConfig ds)
        => string.Join("|", ds.Id, ds.Host, ds.Port, ds.InstanceName, ds.Username);

    public async Task<int?> GetServerMajorVersionAsync(DataSourceConfig ds, CancellationToken ct = default)
    {
        var key = VersionCacheKey(ds);
        if (_majorVersions.TryGetValue(key, out var cached))
            return cached;

        try
        {
            using var session = await _connectionProvider.OpenAsync(ds, ct);
            await using var cmd = session.Connection.CreateCommand();
            cmd.CommandText = ProductVersionSql;
            var text = await cmd.ExecuteScalarAsync(ct) as string;
            if (TryParseMajorVersion(text, out var major))
            {
                _majorVersions[key] = major;
                return major;
            }
        }
        catch
        {
            // 版本探测失败不阻断查询：调用方按旧版兼容分页处理。
        }
        return null;
    }

    public async Task<DatasourceTestResult> TestAsync(DataSourceConfig ds, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var session = await _connectionProvider.OpenAsync(ds, ct);
            string? version = null;
            await using (var cmd = session.Connection.CreateCommand())
            {
                cmd.CommandText = "SELECT @@VERSION";
                version = (await cmd.ExecuteScalarAsync(ct)) as string;
            }
            sw.Stop();
            return new DatasourceTestResult
            {
                Success = true, Message = "连接成功", Version = version,
                DurationMs = sw.Elapsed.TotalMilliseconds,
                AccessMode = session.AccessMode, ViaTunnelServer = session.ViaTunnelServer
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new DatasourceTestResult
            {
                Success = false, Error = ex.Message, DurationMs = sw.Elapsed.TotalMilliseconds,
                AccessMode = ds.AccessMode.ToString()
            };
        }
    }

    public async Task<DatasourceQueryResult> QueryAsync(DataSourceConfig ds, string sql, int maxRows, CancellationToken ct = default)
    {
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
            return new DatasourceQueryResult { Success = false, Error = ex.Message, DurationMs = sw.Elapsed.TotalMilliseconds };
        }
    }

    public async Task<DatasourceExecuteResult> ExecuteAsync(DataSourceConfig ds, string sql, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var session = await _connectionProvider.OpenAsync(ds, ct);
            await using var cmd = session.Connection.CreateCommand();
            cmd.CommandText = sql;
            var affected = await cmd.ExecuteNonQueryAsync(ct);
            sw.Stop();
            return new DatasourceExecuteResult { Success = true, RowsAffected = affected, DurationMs = sw.Elapsed.TotalMilliseconds };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new DatasourceExecuteResult { Success = false, Error = ex.Message, DurationMs = sw.Elapsed.TotalMilliseconds };
        }
    }

    internal const string ShowPlanOn = "SET SHOWPLAN_XML ON";
    internal const string ShowPlanOff = "SET SHOWPLAN_XML OFF";

    /// <summary>生成 SHOWPLAN_XML 计划查询：原始 SQL 只作命令内容，不加前缀（T-SQL 无 EXPLAIN 关键字）。</summary>
    internal static string BuildExplainSql(string sql) => sql.Trim().TrimEnd(';');

    public async Task<DatasourceQueryResult> ExplainAsync(DataSourceConfig ds, string sql, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        SqlDataReader? reader = null;
        try
        {
            using var session = await _connectionProvider.OpenAsync(ds, ct);
            await using var cmd = session.Connection.CreateCommand();

            // SHOWPLAN_XML 是会话级开关：先开启，取计划，finally 必须关闭，避免污染后续查询。
            cmd.CommandText = ShowPlanOn;
            await cmd.ExecuteNonQueryAsync(ct);
            try
            {
                cmd.CommandText = BuildExplainSql(sql);
                reader = await cmd.ExecuteReaderAsync(ct);
                var columns = new[] { "QueryPlan" };
                var result = new DatasourceQueryResult { Columns = columns };
                while (await reader.ReadAsync(ct))
                {
                    var xml = reader.IsDBNull(0) ? null : Convert.ToString(reader.GetValue(0));
                    result.Rows.Add(new Dictionary<string, object?> { ["QueryPlan"] = xml });
                }
                await reader.DisposeAsync();
                reader = null;
                sw.Stop();
                result.Success = true;
                result.RowCount = result.Rows.Count;
                result.DurationMs = sw.Elapsed.TotalMilliseconds;
                return result;
            }
            finally
            {
                reader?.Dispose();
                try
                {
                    cmd.CommandText = ShowPlanOff;
                    await cmd.ExecuteNonQueryAsync(CancellationToken.None);
                }
                catch { /* 复位失败不覆盖主结果；会话关闭时开关自然失效 */ }
            }
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new DatasourceQueryResult { Success = false, Error = ex.Message, DurationMs = sw.Elapsed.TotalMilliseconds };
        }
    }

    internal const string DiagnoseVersionSql = "SELECT @@VERSION";
    internal const string DiagnoseConnectionsSql =
        "SELECT (SELECT COUNT(*) FROM sys.dm_exec_sessions) AS sessions, " +
        "(SELECT COUNT(*) FROM sys.dm_exec_requests) AS requests, " +
        "(SELECT COUNT(*) FROM sys.databases WHERE state_desc = 'ONLINE') AS onlineDatabases";
    internal const string DiagnoseSlowSql =
        "SELECT TOP 10 qs.total_elapsed_time / qs.execution_count AS avgElapsedMicros, " +
        "qs.execution_count, SUBSTRING(st.text, 1, 300) AS sqlText " +
        "FROM sys.dm_exec_query_stats qs CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) st " +
        "ORDER BY qs.total_elapsed_time DESC";

    public async Task<DatasourceDiagnosticsResult> DiagnoseAsync(DataSourceConfig ds, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var session = await _connectionProvider.OpenAsync(ds, ct);
            var data = new Dictionary<string, object?>();
            await using (var cmd = session.Connection.CreateCommand())
            {
                cmd.CommandText = DiagnoseVersionSql;
                data["version"] = (await cmd.ExecuteScalarAsync(ct)) as string;
            }
            await using (var cmd = session.Connection.CreateCommand())
            {
                cmd.CommandText = DiagnoseConnectionsSql;
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    data["sessions"] = ToLong(reader.GetValue(0));
                    data["requests"] = ToLong(reader.GetValue(1));
                    data["onlineDatabases"] = ToLong(reader.GetValue(2));
                }
            }
            var slow = new List<Dictionary<string, object?>>();
            try
            {
                await using var cmd = session.Connection.CreateCommand();
                cmd.CommandText = DiagnoseSlowSql;
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                    slow.Add(new Dictionary<string, object?>
                    {
                        ["avgElapsedMicros"] = ToLong(reader.GetValue(0)),
                        ["executionCount"] = ToLong(reader.GetValue(1)),
                        ["sqlText"] = reader.IsDBNull(2) ? null : Convert.ToString(reader.GetValue(2))
                    });
            }
            catch { /* 视图权限不足不影响基础诊断 */ }
            data["topSlowQueries"] = slow;

            sw.Stop();
            return new DatasourceDiagnosticsResult
            {
                Success = true,
                Summary = $"SQL Server 会话 {data["sessions"]}，请求 {data["requests"]}，在线库 {data["onlineDatabases"]}",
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

    // ---------- 数据库工作台：对象浏览（sys catalog） ----------

    internal const string ListDatabasesSql =
        "SELECT name FROM sys.databases WHERE state_desc = 'ONLINE' ORDER BY name";

    public async Task<IReadOnlyList<string>> ListDatabasesAsync(DataSourceConfig ds, CancellationToken ct = default)
    {
        using var session = await _connectionProvider.OpenAsync(ds, ct);
        await using var cmd = session.Connection.CreateCommand();
        cmd.CommandText = ListDatabasesSql;
        var list = new List<string>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                list.Add(reader.GetString(0));
        }

        // 顺手缓存服务器主版本：翻页时据此决定用 OFFSET/FETCH 还是 2008 兼容的 TOP。
        try
        {
            await using var versionCmd = session.Connection.CreateCommand();
            versionCmd.CommandText = ProductVersionSql;
            if (await versionCmd.ExecuteScalarAsync(ct) is string version &&
                TryParseMajorVersion(version, out var major))
                _majorVersions[VersionCacheKey(ds)] = major;
        }
        catch
        {
            // 版本读取失败不影响库列表；翻页时再探测。
        }
        return list;
    }

    internal const string ListTablesSql =
        "SELECT s.name AS [schema], t.name AS [name], " +
        "(SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = t.object_id AND p.index_id IN (0,1)) AS [rows], " +
        "ep.value AS [comment] FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id " +
        "LEFT JOIN sys.extended_properties ep ON ep.major_id = t.object_id AND ep.minor_id = 0 AND ep.name = 'MS_Description' " +
        "ORDER BY s.name, t.name";

    public async Task<IReadOnlyList<DbTableInfo>> ListTablesAsync(DataSourceConfig ds, string database, CancellationToken ct = default)
    {
        using var session = await _connectionProvider.OpenAsync(ds, ct);
        await using var cmd = session.Connection.CreateCommand();
        cmd.CommandText = ListTablesSql;
        var list = new List<DbTableInfo>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(new DbTableInfo
            {
                Schema = reader.GetString(0),
                Name = reader.GetString(1),
                Rows = reader.IsDBNull(2) ? null : ToLong(reader.GetValue(2)),
                Comment = reader.IsDBNull(3) ? null : Convert.ToString(reader.GetValue(3))
            });
        return list;
    }

    internal const string ListColumnsSql =
        "SELECT c.name AS [name], " +
        "ty.name + CASE WHEN c.max_length > 0 AND ty.name IN ('nvarchar','varchar','varbinary','nchar','char','binary') " +
        "THEN '(' + CAST(CASE WHEN ty.name IN ('nvarchar','nchar') THEN c.max_length / 2 ELSE c.max_length END AS varchar(20)) + ')' ELSE '' END AS [type], " +
        "c.is_nullable AS [nullable], " +
        "CASE WHEN pk.column_id IS NOT NULL THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END AS [pk], " +
        "dc.definition AS [default], ep.value AS [comment] " +
        "FROM sys.columns c JOIN sys.tables t ON t.object_id = c.object_id " +
        "JOIN sys.schemas s ON s.schema_id = t.schema_id JOIN sys.types ty ON ty.user_type_id = c.user_type_id " +
        "LEFT JOIN sys.default_constraints dc ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id " +
        "LEFT JOIN sys.extended_properties ep ON ep.major_id = c.object_id AND ep.minor_id = c.column_id AND ep.name = 'MS_Description' " +
        "LEFT JOIN (SELECT ic.object_id, ic.column_id FROM sys.index_columns ic " +
        "JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id WHERE i.is_primary_key = 1) pk " +
        "ON pk.object_id = c.object_id AND pk.column_id = c.column_id " +
        "WHERE s.name = @schema AND t.name = @table ORDER BY c.column_id";

    public async Task<IReadOnlyList<DbColumnInfo>> ListColumnsAsync(
        DataSourceConfig ds, string database, string table, string? schema = null, CancellationToken ct = default)
    {
        using var session = await _connectionProvider.OpenAsync(ds, ct);
        await using var cmd = session.Connection.CreateCommand();
        cmd.CommandText = ListColumnsSql;
        cmd.Parameters.AddWithValue("@schema", string.IsNullOrWhiteSpace(schema) ? "dbo" : schema);
        cmd.Parameters.AddWithValue("@table", table);
        var list = new List<DbColumnInfo>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(new DbColumnInfo
            {
                Name = reader.GetString(0),
                Type = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                Nullable = Convert.ToBoolean(reader.GetValue(2)),
                PrimaryKey = Convert.ToBoolean(reader.GetValue(3)),
                Default = reader.IsDBNull(4) ? null : Convert.ToString(reader.GetValue(4)),
                Comment = reader.IsDBNull(5) ? null : Convert.ToString(reader.GetValue(5))
            });
        return list;
    }

    internal static string ListObjectsSql(string catalogView) =>
        $"SELECT s.name AS [schema], o.name AS [name] FROM {catalogView} o " +
        "JOIN sys.schemas s ON s.schema_id = o.schema_id ORDER BY s.name, o.name";

    public Task<IReadOnlyList<DbObjectInfo>> ListViewsAsync(DataSourceConfig ds, string database, CancellationToken ct = default)
        => ListObjectsAsync(ds, "sys.views", ct);

    public Task<IReadOnlyList<DbObjectInfo>> ListProceduresAsync(DataSourceConfig ds, string database, CancellationToken ct = default)
        => ListObjectsAsync(ds, "sys.procedures", ct);

    private async Task<IReadOnlyList<DbObjectInfo>> ListObjectsAsync(DataSourceConfig ds, string view, CancellationToken ct)
    {
        using var session = await _connectionProvider.OpenAsync(ds, ct);
        await using var cmd = session.Connection.CreateCommand();
        cmd.CommandText = ListObjectsSql(view);
        var list = new List<DbObjectInfo>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(new DbObjectInfo { Schema = reader.GetString(0), Name = reader.GetString(1) });
        return list;
    }

    internal const string ViewDefinitionSql =
        "SELECT m.definition FROM sys.sql_modules m " +
        "JOIN sys.objects o ON o.object_id = m.object_id " +
        "JOIN sys.schemas s ON s.schema_id = o.schema_id " +
        "WHERE s.name = @schema AND o.name = @name AND o.type = 'V'";

    internal const string ProcedureDefinitionSql =
        "SELECT m.definition FROM sys.sql_modules m " +
        "JOIN sys.objects o ON o.object_id = m.object_id " +
        "JOIN sys.schemas s ON s.schema_id = o.schema_id " +
        "WHERE s.name = @schema AND o.name = @name AND o.type IN ('P','PC')";

    public async Task<string?> GetObjectDefinitionAsync(
        DataSourceConfig ds, string database, DbObjectDefinitionKind kind,
        string schema, string name, CancellationToken ct = default)
    {
        using var session = await _connectionProvider.OpenAsync(ds, ct);
        await using var cmd = session.Connection.CreateCommand();
        cmd.CommandText = kind == DbObjectDefinitionKind.View ? ViewDefinitionSql : ProcedureDefinitionSql;
        cmd.Parameters.AddWithValue("@schema", string.IsNullOrWhiteSpace(schema) ? "dbo" : schema);
        cmd.Parameters.AddWithValue("@name", name);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    internal const string ListIndexesSql =
        "SELECT i.name AS [name], i.is_unique, i.is_primary_key, " +
        "STUFF((SELECT ',' + c.name FROM sys.index_columns ic JOIN sys.columns c " +
        "ON c.object_id = ic.object_id AND c.column_id = ic.column_id " +
        "WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0 " +
        "ORDER BY ic.key_ordinal FOR XML PATH('')), 1, 1, '') AS [columns] " +
        "FROM sys.indexes i WHERE i.object_id = OBJECT_ID(@qualified) AND i.name IS NOT NULL ORDER BY i.name";

    /// <summary>用 schema.table 构造 OBJECT_ID 参数值（标识符转义 ] → ]]）。</summary>
    internal static string QualifiedName(string? schema, string table)
        => $"[{EscapeBracket(string.IsNullOrWhiteSpace(schema) ? "dbo" : schema)}].[{EscapeBracket(table)}]";

    public async Task<IReadOnlyList<DbIndexInfo>> ListIndexesAsync(
        DataSourceConfig ds, string database, string table, string? schema = null, CancellationToken ct = default)
    {
        using var session = await _connectionProvider.OpenAsync(ds, ct);
        await using var cmd = session.Connection.CreateCommand();
        cmd.CommandText = ListIndexesSql;
        cmd.Parameters.AddWithValue("@qualified", QualifiedName(schema, table));
        var list = new List<DbIndexInfo>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var cols = reader.IsDBNull(3) ? string.Empty : reader.GetString(3);
            list.Add(new DbIndexInfo
            {
                Name = reader.GetString(0),
                Unique = Convert.ToBoolean(reader.GetValue(1)),
                Primary = Convert.ToBoolean(reader.GetValue(2)),
                Columns = cols.Length == 0 ? Array.Empty<string>() : cols.Split(',')
            });
        }
        return list;
    }

    internal const string ListForeignKeysSql =
        "SELECT fk.name AS [name], ps.name AS [refSchema], rt.name AS [refTable], " +
        "STUFF((SELECT ',' + c.name FROM sys.foreign_key_columns fkc " +
        "JOIN sys.columns c ON c.object_id = fkc.parent_object_id AND c.column_id = fkc.parent_column_id " +
        "WHERE fkc.constraint_object_id = fk.object_id ORDER BY fkc.constraint_column_id FOR XML PATH('')), 1, 1, '') AS [columns], " +
        "STUFF((SELECT ',' + c.name FROM sys.foreign_key_columns fkc " +
        "JOIN sys.columns c ON c.object_id = fkc.referenced_object_id AND c.column_id = fkc.referenced_column_id " +
        "WHERE fkc.constraint_object_id = fk.object_id ORDER BY fkc.constraint_column_id FOR XML PATH('')), 1, 1, '') AS [refColumns] " +
        "FROM sys.foreign_keys fk " +
        "JOIN sys.tables pt ON pt.object_id = fk.parent_object_id JOIN sys.schemas psch ON psch.schema_id = pt.schema_id " +
        "JOIN sys.tables rt ON rt.object_id = fk.referenced_object_id JOIN sys.schemas ps ON ps.schema_id = rt.schema_id " +
        "WHERE psch.name = @schema AND pt.name = @table ORDER BY fk.name";

    public async Task<IReadOnlyList<DbForeignKeyInfo>> ListForeignKeysAsync(
        DataSourceConfig ds, string database, string table, string? schema = null, CancellationToken ct = default)
    {
        using var session = await _connectionProvider.OpenAsync(ds, ct);
        await using var cmd = session.Connection.CreateCommand();
        cmd.CommandText = ListForeignKeysSql;
        cmd.Parameters.AddWithValue("@schema", string.IsNullOrWhiteSpace(schema) ? "dbo" : schema);
        cmd.Parameters.AddWithValue("@table", table);
        var list = new List<DbForeignKeyInfo>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(new DbForeignKeyInfo
            {
                Name = reader.GetString(0),
                RefSchema = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                RefTable = reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                Columns = SplitCsv(reader, 3),
                RefColumns = SplitCsv(reader, 4)
            });
        return list;
    }

    private static string[] SplitCsv(SqlDataReader reader, int ordinal)
    {
        var value = reader.IsDBNull(ordinal) ? string.Empty : reader.GetString(ordinal);
        return value.Length == 0 ? Array.Empty<string>() : value.Split(',');
    }

    private static string EscapeBracket(string value) => value.Replace("]", "]]");

    private static long ToLong(object? value) => value switch
    {
        null => 0L, long l => l, int i => i, short s => s, byte b => b,
        ulong ul => (long)ul, uint ui => ui, decimal d => (long)d, double db => (long)db,
        _ => long.TryParse(value.ToString(), out var parsed) ? parsed : 0L
    };

    /// <summary>
    /// 值归一化：避免 System.Data.SqlTypes.* 与驱动私有类型进入 DTO 后 JSON 序列化失败。
    /// 覆盖 Guid / TimeSpan / DateTimeOffset / SqlDecimal 及所有 INullable。
    /// </summary>
    internal static object? NormalizeValue(object? value) => value switch
    {
        null or DBNull => null,
        byte[] bytes => Convert.ToBase64String(bytes),
        DateTime dt => dt.ToString("O"),
        DateTimeOffset dto => dto.ToString("O"),
        TimeSpan ts => ts.ToString("c"),
        Guid g => g.ToString(),
        SqlDecimal sd => sd.IsNull ? null : sd.ToString(),
        INullable nullable when nullable.IsNull => null,
        INullable nullable => nullable.ToString(),
        _ => value
    };

    private static Dictionary<string, object?> ReadRow(SqlDataReader reader, string[] columns)
    {
        var row = new Dictionary<string, object?>(columns.Length);
        for (var i = 0; i < columns.Length; i++)
            row[columns[i]] = NormalizeValue(reader.IsDBNull(i) ? null : reader.GetValue(i));
        return row;
    }
}
