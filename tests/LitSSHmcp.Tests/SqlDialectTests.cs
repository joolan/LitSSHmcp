using LitSSHmcp.Core.Services.Sql;
using Xunit;

namespace LitSSHmcp.Tests;

/// <summary>第 2 批：SQL Server 方言预备。核心约束是现有库输出逐字节不变。</summary>
public class SqlDialectTests
{
    // ---------- 标识符 ----------

    [Fact]
    public void Quote_identifier_keeps_existing_dialects()
    {
        Assert.Equal("`a``b`", SqlDialect.QuoteIdentifier("mysql", "a`b"));
        Assert.Equal("\"a\"\"b\"", SqlDialect.QuoteIdentifier("postgres", "a\"b"));
        Assert.Equal("\"a\"\"b\"", SqlDialect.QuoteIdentifier("sqlite", "a\"b"));
        Assert.Equal("\"name\"", SqlDialect.QuoteIdentifier(null, "name"));
    }

    [Fact]
    public void Quote_identifier_uses_brackets_for_sqlserver()
        => Assert.Equal("[a]]b]", SqlDialect.QuoteIdentifier("SQLSERVER", "a]b"));

    [Fact]
    public void Quote_object_keeps_existing_dialects()
    {
        Assert.Equal("`users`", SqlDialect.QuoteObject("mysql", "anything", "users"));
        Assert.Equal("\"users\"", SqlDialect.QuoteObject("sqlite", "public", "users"));
        Assert.Equal("\"public\".\"users\"", SqlDialect.QuoteObject("postgres", null, "users"));
        Assert.Equal("\"my schema\".\"users\"", SqlDialect.QuoteObject("postgres", "my schema", "users"));
    }

    [Fact]
    public void Quote_object_uses_bracketed_schema_for_sqlserver()
    {
        Assert.Equal("[dbo].[users]", SqlDialect.QuoteObject("sqlserver", null, "users"));
        Assert.Equal("[my]]schema].[orders]", SqlDialect.QuoteObject("sqlserver", "my]schema", "orders"));
    }

    // ---------- 占位符 ----------

    [Fact]
    public void Param_placeholders_keep_existing_dialects()
    {
        Assert.Equal("?, ?, ?", SqlDialect.ParamPlaceholders("mysql", 3));
        Assert.Equal("$1, $2, $3", SqlDialect.ParamPlaceholders("postgres", 3));
        Assert.Equal("?", SqlDialect.ParamPlaceholders("sqlite", 1));
    }

    [Fact]
    public void Param_placeholders_use_at_prefix_for_sqlserver()
        => Assert.Equal("@p1, @p2", SqlDialect.ParamPlaceholders("sqlserver", 2));

    // ---------- 分页 ----------

    [Fact]
    public void Paging_and_sample_keep_existing_dialects()
    {
        Assert.Equal("SELECT * FROM t LIMIT 20 OFFSET 40",
            SqlDialect.PagingSql("mysql", "SELECT * FROM t", 20, 40));
        Assert.Equal("SELECT * FROM t LIMIT 20 OFFSET 0",
            SqlDialect.PagingSql("postgres", "SELECT * FROM t", 20, 0));
        Assert.Equal("SELECT * FROM t WHERE x=1 LIMIT 100",
            SqlDialect.SampleSql("sqlite", "SELECT * FROM t WHERE x=1", 100));
    }

    [Fact]
    public void Sqlserver_paging_uses_top_for_first_page_and_offset_fetch_for_later_pages()
    {
        Assert.Equal("SELECT * FROM t ORDER BY (SELECT 1) OFFSET 40 ROWS FETCH NEXT 20 ROWS ONLY",
            SqlDialect.PagingSql("sqlserver", "SELECT * FROM t", 20, 40));
        Assert.Equal("SELECT TOP (20) * FROM t ORDER BY id DESC",
            SqlDialect.PagingSql("sqlserver", "SELECT * FROM t ORDER BY id DESC", 20, 0));
        Assert.Equal("SELECT TOP (100) * FROM t",
            SqlDialect.SampleSql("sqlserver", "SELECT * FROM t", 100));
        Assert.Equal("SELECT TOP (100) * FROM t WHERE x=1",
            SqlDialect.SampleSql("sqlserver", "SELECT * FROM t WHERE x=1", 100));
    }

    [Fact]
    public void Sqlserver_2008_paging_uses_top_without_offset_fetch()
    {
        Assert.Equal("SELECT TOP (20) * FROM t",
            SqlDialect.PagingSql("sqlserver", "SELECT * FROM t", 20, 0, supportsOffsetFetch: false));
        Assert.Equal("SELECT TOP (60) * FROM t",
            SqlDialect.PagingSql("sqlserver", "SELECT * FROM t", 20, 40, supportsOffsetFetch: false));
        Assert.Equal("SELECT TOP (60) * FROM t WHERE x=1",
            SqlDialect.PagingSql("sqlserver", "SELECT * FROM t WHERE x=1", 20, 40, supportsOffsetFetch: false));
    }

    // ---------- 字面量 ----------

    [Fact]
    public void Literal_keeps_existing_dialects()
    {
        Assert.Equal("NULL", SqlDialect.Literal("mysql", null));
        Assert.Equal("1", SqlDialect.Literal("mysql", true));
        Assert.Equal("'a''b'", SqlDialect.Literal("sqlite", "a'b"));
        Assert.Equal("E'a\\\\b'", SqlDialect.Literal("postgres", "a\\b"));
        Assert.Equal("X'4142'", SqlDialect.Literal("mysql", new byte[] { 0x41, 0x42 }));
        Assert.Equal("decode('4142','hex')", SqlDialect.Literal("postgres", new byte[] { 0x41, 0x42 }));
    }

    [Fact]
    public void Literal_uses_n_prefix_and_hex_for_sqlserver()
    {
        Assert.Equal("N'a''b'", SqlDialect.Literal("sqlserver", "a'b"));
        Assert.Equal("0x4142", SqlDialect.Literal("sqlserver", new byte[] { 0x41, 0x42 }));
        Assert.Equal("'2026-01-02 03:04:05'",
            SqlDialect.Literal("sqlserver", new DateTime(2026, 1, 2, 3, 4, 5)));
    }
}
