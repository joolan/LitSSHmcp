using LitSSHmcp.Core.Services.Datasource;
using Xunit;

namespace LitSSHmcp.Tests;

public class SqlServerVersionTests
{
    [Theory]
    [InlineData("10.0.1600.22", 10)]   // SQL Server 2008
    [InlineData("10.50.6000.34", 10)]  // SQL Server 2008 R2
    [InlineData("11.0.7001.0", 11)]    // SQL Server 2012
    [InlineData("16.0.1000.6", 16)]    // SQL Server 2022
    public void Parses_product_major_version(string productVersion, int expected)
    {
        Assert.True(SqlServerDriver.TryParseMajorVersion(productVersion, out var major));
        Assert.Equal(expected, major);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("unknown")]
    public void Rejects_invalid_product_version(string? productVersion)
    {
        Assert.False(SqlServerDriver.TryParseMajorVersion(productVersion, out _));
    }
}
