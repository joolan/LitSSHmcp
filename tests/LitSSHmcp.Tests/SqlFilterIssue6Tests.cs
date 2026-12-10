using LitSSHmcp.Core.Services.Security;
using Xunit;

namespace LitSSHmcp.Tests;

/// <summary>
/// GitHub issue #6：注释形式绕过 SQL 过滤、LOAD_FILE 未匹配。
/// 这些 payload 全部来自 issue 原文，保持原样作为回归基线。
/// </summary>
public class SqlFilterIssue6Tests
{
    private static SqlFilterService Create() => new(new FakeSecurityOptions());

    // ---------- 块注释 / 行注释：必须归一化后再匹配 ----------

    [Theory]
    [InlineData("REPLACE/**/INTO t (c) SELECT c FROM t WHERE 1=0")]
    [InlineData("SET/**/PASSWORD FOR 'missing'@'localhost' = 'x'")]
    [InlineData("DELETE/**/FROM t LIMIT 0")]
    [InlineData("DROP/**/TABLE db.missing")]
    [InlineData("GRANT/**/SELECT ON db.* TO 'x'@'localhost'")]
    [InlineData("UPDATE/**/db.t SET c=c LIMIT 0")]
    [InlineData("DROP -- x\nTABLE db.missing")]
    public void Comments_between_keywords_do_not_bypass_blocked_rules(string sql)
    {
        Assert.Equal(SqlFilterResult.Blocked, Create().CheckWrite(sql));
    }

    [Theory]
    [InlineData("REPLACE # c\nINTO t (c) SELECT c FROM t WHERE 1=0")]
    [InlineData("SET # c\nPASSWORD FOR 'missing'@'localhost' = 'x'")]
    [InlineData("DELETE # c\nFROM t LIMIT 0")]
    public void Hash_line_comments_do_not_bypass_blocked_rules(string sql)
    {
        Assert.Equal(SqlFilterResult.Blocked, Create().CheckWrite(sql));
    }

    // ---------- MySQL / MariaDB 版本注释：body 必须参与匹配 ----------

    [Theory]
    [InlineData("/*!50000 DROP TABLE db.missing*/")]
    [InlineData("/*!80000 REPLACE INTO t (c) SELECT c FROM t WHERE 1=0*/")]
    [InlineData("/*M!100000 DROP TABLE db.missing*/")]
    [InlineData("/*!50000 SET PASSWORD FOR 'x'@'localhost' = 'p'*/")]
    public void Version_comment_body_is_checked_as_executable_sql(string sql)
    {
        Assert.Equal(SqlFilterResult.Blocked, Create().CheckWrite(sql));
    }

    [Fact]
    public void Version_comment_with_readonly_body_is_still_readonly()
    {
        Assert.Equal(SqlFilterResult.Allowed, Create().CheckReadOnly("/*!80000 SELECT 1*/"));
    }

    // ---------- LOAD_FILE：下划线 / 空格 / 注释三种写法 ----------

    [Theory]
    [InlineData("SELECT LOAD_FILE('/etc/hostname')")]
    [InlineData("SELECT LOAD_FILE ( '/etc/hostname' )")]
    [InlineData("SELECT load file('/etc/hostname')")]
    [InlineData("SELECT load/**/file('/etc/hostname')")]
    public void Load_file_is_blocked_in_readonly_channel(string sql)
    {
        Assert.Equal(SqlFilterResult.Blocked, Create().CheckReadOnly(sql));
    }

    // ---------- 不得误报 ----------

    [Theory]
    [InlineData("SELECT replace(name, 'a', 'b') FROM t")]
    [InlineData("SELECT * FROM #temp")]
    [InlineData("SELECT 'DROP TABLE users' AS demo")]
    public void Legitimate_sql_is_not_false_positive(string sql)
    {
        Assert.Equal(SqlFilterResult.Allowed, Create().CheckReadOnly(sql));
    }

    [Fact]
    public void Multi_statement_still_blocked()
    {
        Assert.Equal(SqlFilterResult.Blocked, Create().CheckWrite("SELECT 1; DROP TABLE db.missing"));
    }
}
