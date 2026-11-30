using LitSSHmcp.Core.Services.Datasource;
using Xunit;

namespace LitSSHmcp.Tests;

/// <summary>对象定义（视图 / 存储过程）相关纯逻辑：标识符转义与 SQL 片段。</summary>
public class SchemaObjectDefinitionTests
{
    [Fact]
    public void MySql_definition_sql_escapes_schema_and_name()
    {
        Assert.Equal("SHOW CREATE PROCEDURE `db``1`.`p``2`",
            MySqlDriver.BuildDefinitionSql(DbObjectDefinitionKind.Procedure, "db`1", "p`2"));
        Assert.Equal("SHOW CREATE VIEW `db`.`v`",
            MySqlDriver.BuildDefinitionSql(DbObjectDefinitionKind.View, "db", "v"));
    }
}
