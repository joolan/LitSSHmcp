using LitSSHmcp.Core.Services.Sql;
using Xunit;

namespace LitSSHmcp.Tests;

public class SqlPlanParserTests
{
    [Fact]
    public void Parses_postgres_json_plan_tree()
    {
        const string json =
            "[{\"Plan\":{\"Node Type\":\"Seq Scan\",\"Relation Name\":\"users\",\"Total Cost\":35.5," +
            "\"Plan Rows\":1000,\"Plans\":[{\"Node Type\":\"Sort\",\"Total Cost\":40.0,\"Plan Rows\":1000}]}}]";

        var nodes = SqlPlanParser.ParsePostgresJson(json);

        Assert.Single(nodes);
        Assert.Contains("Seq Scan", nodes[0].Name);
        Assert.Contains("users", nodes[0].Name);
        Assert.Contains("cost=35.5", nodes[0].Detail);
        Assert.Contains("rows=1000", nodes[0].Detail);
        Assert.Single(nodes[0].Children);
        Assert.Contains("Sort", nodes[0].Children[0].Name);
    }

    [Fact]
    public void Invalid_or_empty_returns_empty()
    {
        Assert.Empty(SqlPlanParser.ParsePostgresJson("not json"));
        Assert.Empty(SqlPlanParser.ParsePostgresJson(""));
        Assert.Empty(SqlPlanParser.ParsePostgresJson(null));
    }

    [Fact]
    public void Parses_sqlserver_showplan_xml_tree()
    {
        const string xml = """
            <ShowplanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan">
              <BatchSequence><Batch><Statements><StmtSimple><QueryPlan>
                <RelOp PhysicalOp="Clustered Index Scan" LogicalOp="Clustered Index Scan">
                  <RunTimeInformation><RunTimeCountersPerThread
                      EstimateRows="100" EstimatedTotalSubtreeCost="0.0032" /></RunTimeInformation>
                  <RelOpList><RelOp PhysicalOp="Filter" LogicalOp="Filter" /></RelOpList>
                </RelOp>
              </QueryPlan></StmtSimple></Statements></Batch></BatchSequence>
            </ShowplanXML>
            """;

        var nodes = SqlPlanParser.ParseSqlServerXml(xml);

        var root = Assert.Single(nodes);
        Assert.Contains("Clustered Index Scan", root.Name);
        Assert.Contains("rows=100", root.Detail);
        Assert.Contains("cost=0.0032", root.Detail);
        var child = Assert.Single(root.Children);
        Assert.Contains("Filter", child.Name);
    }

    [Fact]
    public void Sqlserver_plan_without_runtime_counters_is_tolerated()
    {
        const string xml = """
            <ShowplanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan">
              <QueryPlan><RelOp PhysicalOp="Table Scan" LogicalOp="Table Scan" /></QueryPlan>
            </ShowplanXML>
            """;
        var node = Assert.Single(SqlPlanParser.ParseSqlServerXml(xml));
        Assert.Contains("Table Scan", node.Name);
        Assert.Empty(node.Children);
    }

    [Fact]
    public void Invalid_sqlserver_xml_returns_empty()
    {
        Assert.Empty(SqlPlanParser.ParseSqlServerXml("not xml"));
        Assert.Empty(SqlPlanParser.ParseSqlServerXml(null));
    }
}
