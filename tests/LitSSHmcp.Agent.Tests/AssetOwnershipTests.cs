using LitSSHmcp.Agent;
using Xunit;

namespace LitSSHmcp.Agent.Tests;

/// <summary>
/// 严格资产归属：默认召回只要资产有交集，混合资产（ssh:…,ds:…）的服务器事件经验
/// 会被只请求 ds:xxx 的数据源 AI 召回。数据源 AI 开启严格模式后应在打分前剔除这类候选。
/// </summary>
public class AssetOwnershipTests
{
    private static readonly string[] DsOnly = { "ds:ds1" };

    [Fact]
    public void Exact_and_unattributed_assets_are_allowed()
    {
        Assert.True(AssetOwnership.IsStrictlyOwnedBy("ds:ds1", DsOnly));
        Assert.True(AssetOwnership.IsStrictlyOwnedBy("", DsOnly));
        Assert.True(AssetOwnership.IsStrictlyOwnedBy(null, DsOnly));
        Assert.True(AssetOwnership.IsStrictlyOwnedBy("ds:DS1", DsOnly));
    }

    [Fact]
    public void Mixed_assets_are_rejected()
    {
        Assert.False(AssetOwnership.IsStrictlyOwnedBy(
            "ssh:313b3e15f3df4c64a3ab4651c6db5241,ds:ds1", DsOnly));
        Assert.False(AssetOwnership.IsStrictlyOwnedBy("ds:ds1, ssh:abc", DsOnly));
        Assert.False(AssetOwnership.IsStrictlyOwnedBy("ds:ds1,ds:ds2", DsOnly));
    }

    [Fact]
    public void Other_assets_are_rejected_but_multiple_allowed_sets_work()
    {
        Assert.False(AssetOwnership.IsStrictlyOwnedBy("ssh:abc", DsOnly));
        Assert.True(AssetOwnership.IsStrictlyOwnedBy("ds:ds2", new[] { "ds:ds1", "ds:ds2" }));
        Assert.True(AssetOwnership.IsStrictlyOwnedBy("ds:ds2", Array.Empty<string>()));
    }
}
