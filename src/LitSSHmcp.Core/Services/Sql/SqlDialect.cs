using System.Text;
using System.Text.RegularExpressions;

namespace LitSSHmcp.Core.Services.Sql;

/// <summary>
/// 数据源 SQL 方言的集中分流点（第 2 批：SQL Server 预备）。
/// 只做纯字符串生成、不碰连接/驱动，因此对现有 MySQL/PostgreSQL/SQLite 的行为保持逐字节一致；
/// SQL Server 的标识符/占位符/分页/字面量规则先行落地，等正式驱动接入时直接复用。
/// </summary>
public static class SqlDialect
{
    private static readonly Regex SelectHead = new(
        @"^\s*SELECT\s+(?:DISTINCT\s+)?", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool Is(string? type, string expected)
        => string.Equals(type, expected, StringComparison.OrdinalIgnoreCase);

    public static bool IsSqlServer(string? type) => Is(type, "sqlserver");

    /// <summary>引用单个标识符：MySQL 反引号 / SQL Server 方括号 / 其余双引号。</summary>
    public static string QuoteIdentifier(string? type, string ident)
    {
        if (Is(type, "mysql")) return "`" + ident.Replace("`", "``") + "`";
        if (IsSqlServer(type)) return "[" + ident.Replace("]", "]]") + "]";
        return "\"" + ident.Replace("\"", "\"\"") + "\"";
    }

    /// <summary>
    /// 引用表对象。SQLite 单文件无 schema 层级只引用表名；MySQL 沿用现有行为忽略 schema；
    /// PostgreSQL 默认 public；SQL Server 默认 dbo，均按 [schema].[name] 引用。
    /// </summary>
    public static string QuoteObject(string? type, string? schema, string name)
    {
        if (Is(type, "mysql")) return "`" + name.Replace("`", "``") + "`";
        if (Is(type, "sqlite")) return "\"" + name.Replace("\"", "\"\"") + "\"";
        if (IsSqlServer(type))
        {
            var s = string.IsNullOrEmpty(schema) ? "dbo" : schema;
            return "[" + s.Replace("]", "]]") + "].[" + name.Replace("]", "]]") + "]";
        }
        var pgSchema = string.IsNullOrEmpty(schema) ? "public" : schema;
        return "\"" + pgSchema.Replace("\"", "\"\"") + "\".\"" + name.Replace("\"", "\"\"") + "\"";
    }

    /// <summary>INSERT 占位符：PostgreSQL $n / SQL Server @pN / 其余 ?。</summary>
    public static string ParamPlaceholders(string? type, int count)
    {
        if (Is(type, "postgres")) return string.Join(", ", Enumerable.Range(1, count).Select(i => "$" + i));
        if (IsSqlServer(type)) return string.Join(", ", Enumerable.Range(1, count).Select(i => "@p" + i));
        return string.Join(", ", Enumerable.Range(0, count).Select(_ => "?"));
    }

    /// <summary>
    /// 工作台翻页：MySQL/PG/SQLite 保持原有 LIMIT/OFFSET 输出（offset=0 也带 OFFSET 0，逐字节一致）。
    /// SQL Server 第一页统一用 TOP（2005+ 均支持，避免 2008 上 OFFSET 语法错误）；
    /// 后续页在 2012(11.x)+ 用 OFFSET…FETCH，2008(10.x) 及更早用 TOP(offset+pageSize) 由调用方跳过前 offset 行。
    /// <paramref name="supportsOffsetFetch"/> 为 false 表示旧版 SQL Server，必须走兼容分页。
    /// </summary>
    public static string PagingSql(string? type, string baseSql, int pageSize, long offset, bool supportsOffsetFetch = true)
    {
        if (!IsSqlServer(type))
            return $"{baseSql} LIMIT {pageSize} OFFSET {offset}";

        // 第一页用 TOP：SQL Server 2005/2008 也能执行，且比 OFFSET 0 更直接。
        if (offset <= 0)
            return TopSql(baseSql, pageSize);

        return supportsOffsetFetch
            ? FetchSql(baseSql, pageSize, offset)
            : TopSql(baseSql, offset + pageSize);
    }

    /// <summary>写预览样本：现有库保持 LIMIT n；SQL Server 统一用 TOP n（兼容 2008 及更早版本）。</summary>
    public static string SampleSql(string? type, string baseSql, int count)
        => !IsSqlServer(type)
            ? $"{baseSql} LIMIT {count}"
            : TopSql(baseSql, count);

    /// <summary>在 SELECT / SELECT DISTINCT 之后插入 TOP (n)；基准 SQL 均为单条简单 SELECT。</summary>
    private static string TopSql(string baseSql, long count)
    {
        var match = SelectHead.Match(baseSql);
        return match.Success
            ? baseSql.Insert(match.Length, $"TOP ({count}) ")
            : $"SELECT TOP ({count}) * FROM ({baseSql}) AS [__litssh_page]";
    }

    private static string FetchSql(string baseSql, int pageSize, long offset)
    {
        var ordered = Regex.IsMatch(baseSql, @"\bORDER\s+BY\b", RegexOptions.IgnoreCase)
            ? baseSql
            : baseSql + " ORDER BY (SELECT 1)";
        return $"{ordered} OFFSET {offset} ROWS FETCH NEXT {pageSize} ROWS ONLY";
    }

    /// <summary>
    /// 生成 SQL 字面量（用于「复制为 UPDATE」等场景）。SQL Server 字符串加 N 前缀、二进制用 0x；
    /// MySQL 反斜杠转义；PostgreSQL 用 E'' 与 decode(...,'hex')；其余沿用 SQL 标准。
    /// </summary>
    public static string Literal(string? type, object? value)
    {
        if (value is null || value == DBNull.Value) return "NULL";
        return value switch
        {
            string s => Is(type, "mysql") ? MySqlStringLiteral(s)
                : Is(type, "postgres") ? PostgresStringLiteral(s)
                : IsSqlServer(type) ? "N'" + s.Replace("'", "''") + "'"
                : "'" + s.Replace("'", "''") + "'",
            byte[] bytes => Is(type, "postgres") ? "decode('" + Convert.ToHexString(bytes) + "','hex')"
                : IsSqlServer(type) ? "0x" + Convert.ToHexString(bytes)
                : "X'" + Convert.ToHexString(bytes) + "'",
            bool b => b ? "1" : "0",
            DateTime dt => "'" + dt.ToString("yyyy-MM-dd HH:mm:ss") + "'",
            _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "NULL"
        };
    }

    private static string MySqlStringLiteral(string value)
    {
        var sb = new StringBuilder("'");
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '\\': sb.Append("\\\\"); break;
                case '\'': sb.Append("''"); break;
                case '\0': sb.Append("\\0"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\u001a': sb.Append("\\Z"); break;
                default: sb.Append(ch); break;
            }
        }
        return sb.Append('\'').ToString();
    }

    private static string PostgresStringLiteral(string value) =>
        "E'" + value.Replace("\\", "\\\\").Replace("'", "''").Replace("\n", "\\n").Replace("\r", "\\r") + "'";
}
