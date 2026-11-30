using LitSSHmcp.Core.Models;
using Microsoft.Data.Sqlite;

namespace LitSSHmcp.Core.Services.Datasource;

public interface ISqliteSession : IDisposable
{
    SqliteConnection Connection { get; }
    string AccessMode { get; }
}

public interface ISqliteConnectionProvider
{
    Task<ISqliteSession> OpenAsync(DataSourceConfig ds, CancellationToken ct = default);
}

/// <summary>
/// 打开本机 SQLite 文件：无 SSH 隧道/限流租约（本机文件、无网络目标），
/// 按「只读意图」选 <c>Mode=ReadOnly</c> / <c>Mode=ReadWrite</c> 作为引擎级兜底。
/// FilePath 指向运行 LitSSHmcp 进程的本机文件，不支持 SSH 远端文件。
/// </summary>
public class SqliteConnectionProvider : ISqliteConnectionProvider
{
    /// <summary>允许的数据文件扩展名（本机 SQLite 文件）。</summary>
    public static readonly string[] AllowedExtensions = { ".db", ".sqlite", ".sqlite3" };

    /// <summary>校验本机文件路径：非空、存在、扩展名白名单。返回 null 表示合法。</summary>
    public static string? ValidateFilePath(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return "SQLite 数据库文件路径不能为空。";
        var path = filePath.Trim();
        var ext = Path.GetExtension(path);
        if (AllowedExtensions.All(e => !string.Equals(e, ext, StringComparison.OrdinalIgnoreCase)))
            return $"SQLite 数据文件扩展名必须是 {string.Join(" / ", AllowedExtensions)}，当前为 '{ext}'。";
        if (!File.Exists(path))
            return $"SQLite 数据文件不存在：{path}（本期只支持运行本软件的本机文件）。";
        return null;
    }

    /// <summary>构建连接串：只读意图为真或数据源持久只读时以 ReadOnly 打开；否则 ReadWrite。</summary>
    public static SqliteConnectionStringBuilder BuildConnectionString(DataSourceConfig ds)
    {
        var readOnly = ds.ForceReadOnly || ds.ReadOnly;
        return new SqliteConnectionStringBuilder
        {
            DataSource = ds.FilePath ?? string.Empty,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
            DefaultTimeout = ds.TimeoutSeconds is > 0 ? ds.TimeoutSeconds.Value : 60,
            Pooling = ds.UsePooling
        };
    }

    public async Task<ISqliteSession> OpenAsync(DataSourceConfig ds, CancellationToken ct = default)
    {
        var error = ValidateFilePath(ds.FilePath);
        if (error is not null)
            throw new InvalidOperationException(error);

        var builder = BuildConnectionString(ds);
        var connection = new SqliteConnection(builder.ConnectionString);
        try
        {
            await connection.OpenAsync(ct);
            return new SqliteSession(connection);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private sealed class SqliteSession : ISqliteSession
    {
        public SqliteConnection Connection { get; }
        public string AccessMode => "local";

        public SqliteSession(SqliteConnection connection) => Connection = connection;

        public void Dispose()
        {
            try { Connection.Dispose(); } catch { /* ignore */ }
        }
    }
}
