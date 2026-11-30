using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Security;
using LitSSHmcp.Core.Services.SSH;
using LitSSHmcp.Core.Services.Storage;

namespace LitSSHmcp.Core.Services.Datasource;

/// <summary>
/// 远程 SQLite 执行器（第一期只读）：通过 SSH 在目标机执行 <c>sqlite3</c>，
/// SQL 走 stdin，使用 URI <c>file:...?mode=ro</c> + <c>PRAGMA query_only=ON</c> 双重只读，
/// 并额外拦截 SQLite CLI 点命令、ATTACH/readfile/writefile/load_extension/VACUUM 等危险面。
/// 不下载整库，避免 WAL 快照与大文件传输的一致性问题。
/// </summary>
public interface IRemoteSqliteExecutor
{
    Task<DatasourceTestResult> TestAsync(DataSourceConfig ds, CancellationToken ct = default);
    Task<DatasourceQueryResult> QueryAsync(DataSourceConfig ds, string sql, int maxRows, CancellationToken ct = default);

    /// <summary>执行应用内部生成的元数据 SQL（仍走远程只读命令，但跳过用户 SQL 敏感词过滤）。</summary>
    Task<DatasourceQueryResult> QueryTrustedAsync(DataSourceConfig ds, string sql, int maxRows, CancellationToken ct = default);

    Task<DatasourceDiagnosticsResult> DiagnoseAsync(DataSourceConfig ds, CancellationToken ct = default);
}

public sealed class RemoteSqliteExecutor : IRemoteSqliteExecutor
{
    private static readonly Version MinJsonVersion = new(3, 33, 0);
    private static readonly Regex ForbiddenRemoteSql = new(
        @"\b(attach|detach|vacuum|load_extension|readfile|writefile)\b" +
        @"|\bpragma\s+(writable_schema|journal_mode|wal_checkpoint|locking_mode|temp_store_directory|ignore_check_constraints|trusted_schema|query_only)\b" +
        @"|\bpragma\s+[\w]+\s*=",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly IConfigService _configService;
    private readonly ISshService _ssh;
    private readonly ISqlFilterService _sqlFilter;

    public RemoteSqliteExecutor(IConfigService configService, ISshService ssh, ISqlFilterService sqlFilter)
    {
        _configService = configService;
        _ssh = ssh;
        _sqlFilter = sqlFilter;
    }

    public async Task<DatasourceTestResult> TestAsync(DataSourceConfig ds, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var pathError = ValidateRemotePath(ds.RemotePath);
            if (pathError is not null)
                return FailTest(pathError, sw.Elapsed.TotalMilliseconds);
            var exeError = ValidateSqlite3Path(ds.RemoteSqlite3Path);
            if (exeError is not null)
                return FailTest(exeError, sw.Elapsed.TotalMilliseconds);

            var (server, serverError) = await ResolveServerAsync(ds, ct);
            if (server is null)
                return FailTest(serverError!, sw.Elapsed.TotalMilliseconds);

            var sqlite3 = ResolveSqlite3Command(ds.RemoteSqlite3Path);
            var versionResult = await _ssh.ExecuteCommandAsync(server, $"{sqlite3} --version", ct, 15);
            if (!versionResult.Success)
                return FailTest($"远程服务器无法执行 sqlite3（{ShortError(versionResult.Error)}）。" +
                                "请检查路径或留空使用 PATH 中的 sqlite3。", sw.Elapsed.TotalMilliseconds);
            if (!TryParseVersion(versionResult.Output, out var version))
                return FailTest("无法解析远程 sqlite3 版本。", sw.Elapsed.TotalMilliseconds);
            if (version < MinJsonVersion)
                return FailTest($"远程 sqlite3 版本过低（{version}），需要 3.33 及以上（-json 输出）。", sw.Elapsed.TotalMilliseconds);

            var query = await QueryWithServerAsync(ds, server,
                "SELECT sqlite_version() AS version, " +
                "(SELECT count(*) FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%') AS tableCount",
                1, ct, trusted: true);
            if (!query.Success)
                return FailTest(query.Error ?? "远程 SQLite 只读查询失败。", sw.Elapsed.TotalMilliseconds);
            if (query.Rows.Count == 0)
                return FailTest("远程 sqlite3 没有返回查询结果（stdin 通道可能未送达）；请检查 SSH 命令通道。",
                    sw.Elapsed.TotalMilliseconds);

            var tableCount = query.Rows[0].TryGetValue("tableCount", out var count)
                ? ToLong(count)
                : 0;
            sw.Stop();
            return new DatasourceTestResult
            {
                Success = true,
                Message = $"远程只读，{tableCount} 张表",
                Version = $"SQLite {version}",
                DurationMs = sw.Elapsed.TotalMilliseconds,
                AccessMode = "ssh",
                ViaTunnelServer = server.Name
            };
        }
        catch (Exception ex)
        {
            return FailTest(ex.Message, sw.Elapsed.TotalMilliseconds);
        }
    }

    public async Task<DatasourceQueryResult> QueryAsync(DataSourceConfig ds, string sql, int maxRows, CancellationToken ct = default)
    {
        var pathError = ValidateRemotePath(ds.RemotePath);
        if (pathError is not null)
            return FailQuery(pathError);
        var exeError = ValidateSqlite3Path(ds.RemoteSqlite3Path);
        if (exeError is not null)
            return FailQuery(exeError);

        var (server, serverError) = await ResolveServerAsync(ds, ct);
        if (server is null)
            return FailQuery(serverError!);

        return await QueryWithServerAsync(ds, server, sql, maxRows, ct, trusted: false);
    }

    public async Task<DatasourceQueryResult> QueryTrustedAsync(
        DataSourceConfig ds, string sql, int maxRows, CancellationToken ct = default)
    {
        var pathError = ValidateRemotePath(ds.RemotePath);
        if (pathError is not null)
            return FailQuery(pathError);
        var exeError = ValidateSqlite3Path(ds.RemoteSqlite3Path);
        if (exeError is not null)
            return FailQuery(exeError);

        var (server, serverError) = await ResolveServerAsync(ds, ct);
        if (server is null)
            return FailQuery(serverError!);

        return await QueryWithServerAsync(ds, server, sql, maxRows, ct, trusted: true);
    }

    public async Task<DatasourceDiagnosticsResult> DiagnoseAsync(DataSourceConfig ds, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var pathError = ValidateRemotePath(ds.RemotePath);
            if (pathError is not null)
                return new DatasourceDiagnosticsResult { Success = false, Error = pathError, DurationMs = sw.Elapsed.TotalMilliseconds };

            var (server, serverError) = await ResolveServerAsync(ds, ct);
            if (server is null)
                return new DatasourceDiagnosticsResult { Success = false, Error = serverError, DurationMs = sw.Elapsed.TotalMilliseconds };

            var version = await QueryScalarWithServerAsync(ds, server, "SELECT sqlite_version()", ct);
            var tableCount = await QueryScalarWithServerAsync(ds, server,
                "SELECT count(*) FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'", ct);
            var pageCount = await QueryScalarWithServerAsync(ds, server, "PRAGMA page_count", ct);
            var pageSize = await QueryScalarWithServerAsync(ds, server, "PRAGMA page_size", ct);
            var journalMode = await QueryScalarWithServerAsync(ds, server, "PRAGMA journal_mode", ct);

            sw.Stop();
            var fileSize = ToLong(pageCount) * ToLong(pageSize);
            return new DatasourceDiagnosticsResult
            {
                Success = true,
                Summary = $"SQLite {version}，{tableCount} 张表，文件约 {fileSize} 字节（远程只读）",
                Data = new Dictionary<string, object?>
                {
                    ["version"] = version,
                    ["tableCount"] = ToLong(tableCount),
                    ["fileSizeBytes"] = fileSize,
                    ["journalMode"] = journalMode,
                    ["lastWriteUtc"] = null,
                    ["remoteServer"] = server.Name,
                    ["accessMode"] = "ssh"
                },
                DurationMs = sw.Elapsed.TotalMilliseconds
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new DatasourceDiagnosticsResult { Success = false, Error = ex.Message, DurationMs = sw.Elapsed.TotalMilliseconds };
        }
    }

    private async Task<DatasourceQueryResult> QueryWithServerAsync(
        DataSourceConfig ds, SshServerConfig server, string sql, int maxRows, CancellationToken ct, bool trusted)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            if (!trusted)
            {
                var guard = ValidateReadOnlySql(sql, _sqlFilter);
                if (guard is not null)
                    return FailQuery(guard);
            }

            var timeoutSeconds = Math.Clamp(ds.TimeoutSeconds is > 0 ? ds.TimeoutSeconds.Value : 30, 5, 600);

            // 远程 SQLite 固定使用「SQL 作为参数」模式：
            // 与用户手工执行 sqlite3 的方式一致，不依赖 SSH stdin/管道；
            // 每次查询只发起一条 SSH 命令，避免多通道重试把目标限流打满。
            var command = BuildReadOnlyCommandWithSqlArgument(
                ds.RemotePath!, ds.RemoteSqlite3Path, sql.Trim());
            var run = await _ssh.ExecuteCommandAsync(server, command, ct, timeoutSeconds + 5);
            if (!run.Success)
                return FailQuery(MapError(run), sw.Elapsed.TotalMilliseconds);

            var (columns, rows, truncated) = ParseJsonResult(run.Output, Math.Clamp(maxRows, 1, 10000));
            sw.Stop();
            return new DatasourceQueryResult
            {
                Success = true,
                Columns = columns,
                Rows = rows,
                RowCount = rows.Count,
                Truncated = truncated,
                DurationMs = sw.Elapsed.TotalMilliseconds
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return FailQuery(ex.Message, sw.Elapsed.TotalMilliseconds);
        }
    }

    private async Task<object?> QueryScalarWithServerAsync(
        DataSourceConfig ds, SshServerConfig server, string sql, CancellationToken ct)
    {
        var result = await QueryWithServerAsync(ds, server, sql, 1, ct, trusted: true);
        if (!result.Success || result.Rows.Count == 0 || result.Rows[0].Count == 0)
            throw new InvalidOperationException(result.Error ?? "远程 SQLite 查询没有返回结果。");
        return result.Rows[0].Values.FirstOrDefault();
    }

    private async Task<(SshServerConfig? Server, string? Error)> ResolveServerAsync(
        DataSourceConfig ds, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ds.RemoteServerId))
            return (null, "远程 SQLite 未选择 SSH 服务器。");

        var config = await _configService.LoadConfigAsync();
        var server = config.Servers.FirstOrDefault(s =>
            string.Equals(s.Id, ds.RemoteServerId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(s.Name, ds.RemoteServerId, StringComparison.OrdinalIgnoreCase));
        if (server is null)
            return (null, $"远程 SQLite 的 SSH 服务器不存在：{ds.RemoteServerId}");
        if (server.Disabled)
            return (null, $"远程 SQLite 的 SSH 服务器已禁用：{server.Name}");
        return (server, null);
    }

    /// <summary>校验远程 SQLite 路径：必须是绝对 POSIX 路径、扩展名合法、无换行/NUL/上跳段。</summary>
    public static string? ValidateRemotePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "远程 SQLite 文件路径不能为空。";
        var value = path.Trim();
        if (!value.StartsWith('/'))
            return "远程 SQLite 文件路径必须是绝对路径（以 / 开头）。";
        if (value.Contains('\0') || value.Contains('\r') || value.Contains('\n'))
            return "远程 SQLite 文件路径包含非法字符。";
        if (value.Split('/').Any(segment => segment == ".."))
            return "远程 SQLite 文件路径不允许包含 ..。";
        var ext = Path.GetExtension(value);
        if (SqliteConnectionProvider.AllowedExtensions.All(e => !string.Equals(e, ext, StringComparison.OrdinalIgnoreCase)))
            return $"远程 SQLite 文件扩展名必须是 {string.Join(" / ", SqliteConnectionProvider.AllowedExtensions)}，当前为 '{ext}'。";
        return null;
    }

    /// <summary>
    /// 远程只读 SQL 的第二道防线：除通用 SQL 只读规则外，禁止 SQLite CLI 点命令、
    /// ATTACH/DETACH、readfile/writefile、load_extension、VACUUM 与写类 PRAGMA。
    /// </summary>
    public static string? ValidateReadOnlySql(string sql, ISqlFilterService? filter = null)
    {
        if (string.IsNullOrWhiteSpace(sql))
            return "SQL 不能为空。";
        if (sql.Contains('\0'))
            return "SQL 包含非法字符。";

        var normalized = sql.Replace("\r\n", "\n").Replace('\r', '\n');
        if (normalized.Split('\n').Any(line => line.TrimStart().StartsWith('.')))
            return "远程 SQLite 只读模式不允许执行 sqlite3 点命令。";

        if (filter is not null && filter.CheckReadOnly(sql) != SqlFilterResult.Allowed)
            return "该语句不是只读 SQL（或多语句/命中禁止规则），远程 SQLite 仅支持单条只读查询。";

        if (ForbiddenRemoteSql.IsMatch(normalized))
            return "远程 SQLite 只读模式不允许 ATTACH/DETACH、readfile/writefile、load_extension、VACUUM 或写类 PRAGMA。";
        return null;
    }

    /// <summary>校验可选的远程 sqlite3 可执行文件路径；空值表示使用 PATH 中的 sqlite3。</summary>
    public static string? ValidateSqlite3Path(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        var value = path.Trim();
        if (!value.StartsWith('/'))
            return "sqlite3 路径必须是绝对路径（以 / 开头）；留空则使用 PATH 中的 sqlite3。";
        if (value.Contains('\0') || value.Contains('\r') || value.Contains('\n'))
            return "sqlite3 路径包含非法字符。";
        if (value.Split('/').Any(segment => segment == ".."))
            return "sqlite3 路径不允许包含 ..。";
        return null;
    }

    /// <summary>返回可直接拼入 shell 命令的 sqlite3 调用；空值回退到 PATH 中的 sqlite3。</summary>
    public static string ResolveSqlite3Command(string? configuredPath)
        => string.IsNullOrWhiteSpace(configuredPath)
            ? "sqlite3"
            : ShellQuote(configuredPath.Trim());

    /// <summary>
    /// 构造远程只读查询命令：SQL 作为 sqlite3 参数执行（与手工命令一致），
    /// 只使用 `-json` + 只读 URI + SQL；前置 `PRAGMA query_only=ON` 作为额外只读保护。
    /// </summary>
    public static string BuildReadOnlyCommandWithSqlArgument(
        string remotePath, string? sqlite3Path, string sql)
    {
        var uri = "file:" +
                  remotePath.Replace("%", "%25").Replace("?", "%3F").Replace("#", "%23") +
                  "?mode=ro";
        var payload = "PRAGMA query_only=ON;\n" + sql;
        return ResolveSqlite3Command(sqlite3Path) + " -json " +
               ShellQuote(uri) + " " + ShellQuote(payload);
    }

    public static (string[] Columns, List<Dictionary<string, object?>> Rows, bool Truncated) ParseJsonResult(
        string? output, int maxRows)
    {
        var columns = new List<string>();
        var rows = new List<Dictionary<string, object?>>();
        if (string.IsNullOrWhiteSpace(output))
            return (Array.Empty<string>(), rows, false);

        using var document = JsonDocument.Parse(output);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("远程 sqlite3 返回的不是 JSON 数组。");

        var truncated = false;
        foreach (var element in document.RootElement.EnumerateArray())
        {
            if (rows.Count >= maxRows)
            {
                truncated = true;
                break;
            }
            if (element.ValueKind != JsonValueKind.Object)
                continue;

            var row = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!columns.Contains(property.Name))
                    columns.Add(property.Name);
                row[property.Name] = ToValue(property.Value);
            }
            rows.Add(row);
        }

        // 不同行出现不同键时补齐 null，避免结果网格列错位。
        foreach (var row in rows)
        {
            foreach (var column in columns)
                row.TryAdd(column, null);
        }

        return (columns.ToArray(), rows, truncated);
    }

    public static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0);
        var token = text?.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (token is null || !Version.TryParse(token, out var parsed) || parsed is null)
            return false;
        version = parsed;
        return true;
    }

    internal static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    internal static long ToLong(object? value)
    {
        if (value is null) return 0;
        try { return Convert.ToInt64(value, CultureInfo.InvariantCulture); }
        catch { return 0; }
    }

    private static object? ToValue(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => element.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when element.TryGetInt64(out var l) => l,
        JsonValueKind.Number when element.TryGetDecimal(out var d) => d,
        JsonValueKind.Number => element.GetDouble(),
        _ => element.GetRawText()
    };

    private static string MapError(CommandResult run)
    {
        var text = (run.Error ?? string.Empty).Trim();
        var output = (run.Output ?? string.Empty).Trim();
        var all = string.IsNullOrWhiteSpace(text) ? output : text;
        if (all.Contains("sqlite3: not found", StringComparison.OrdinalIgnoreCase) ||
            all.Contains("command not found", StringComparison.OrdinalIgnoreCase))
            return "远程服务器未安装 sqlite3，请先安装 SQLite CLI。";
        if (all.Contains("unknown option: -json", StringComparison.OrdinalIgnoreCase) ||
            all.Contains("unrecognized option", StringComparison.OrdinalIgnoreCase))
            return "远程 sqlite3 版本过低，需要支持 -json 的 3.33 及以上版本。";
        if (all.Contains("unable to open database file", StringComparison.OrdinalIgnoreCase))
            return "无法打开远程 SQLite 文件：请检查路径、SSH 账号读权限及 WAL/SHM 权限。";
        if (all.Contains("attempt to write a readonly database", StringComparison.OrdinalIgnoreCase))
            return "远程 SQLite 只读模式拒绝了写操作。";
        if (all.Contains("database is locked", StringComparison.OrdinalIgnoreCase))
            return "远程 SQLite 数据库被占用（database is locked），请稍后重试或避开写入高峰。";
        return string.IsNullOrWhiteSpace(all) ? "远程 SQLite 查询失败。" : ShortError(all);
    }

    private static string ShortError(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "未知错误";
        var single = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return single.Length <= 500 ? single : single[..500] + "…";
    }

    private static DatasourceTestResult FailTest(string error, double durationMs) => new()
    {
        Success = false,
        Error = error,
        DurationMs = durationMs,
        AccessMode = "ssh"
    };

    private static DatasourceQueryResult FailQuery(string error, double durationMs = 0) => new()
    {
        Success = false,
        Error = error,
        DurationMs = durationMs
    };
}
