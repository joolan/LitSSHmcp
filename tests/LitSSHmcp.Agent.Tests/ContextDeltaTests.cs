using LitSSHmcp.Agent;
using Xunit;

namespace LitSSHmcp.Agent.Tests;

/// <summary>共享滚动上下文增量实现（终端 AI 与数据源 AI 共用）。</summary>
public class ContextDeltaTests
{
    [Fact]
    public void Compute_returns_only_new_lines_when_window_rolls()
    {
        const string first = "数据源：shop\n表数量：3\n- users\n- orders";
        Assert.Equal(first, ContextDelta.Compute(first, null));
        Assert.Equal("- logs", ContextDelta.Compute(first + "\n- logs", first));
        Assert.Equal(string.Empty, ContextDelta.Compute(first, first));
        // 头部被截掉（尾部字符预算 / 滚动窗口滑动）仍能识别重叠
        Assert.Equal("- logs", ContextDelta.Compute("表数量：3\n- users\n- orders\n- logs", first));
    }

    [Fact]
    public void Compute_falls_back_to_full_context_without_reliable_overlap()
    {
        Assert.Equal("x\ny", ContextDelta.Compute("x\ny", "a\nb"));
        Assert.Equal("a\nnew", ContextDelta.Compute("a\nnew", "z\na")); // 单行重合不算
        Assert.Equal(string.Empty, ContextDelta.Compute("b\nc", "a\nb\nc"));
        Assert.Equal(string.Empty, ContextDelta.Compute(string.Empty, "a\nb"));
        Assert.Equal("c\nd", ContextDelta.Compute("a\r\nb\r\nc\r\nd", "a\nb"));
    }

    [Fact]
    public void ShouldInject_skips_empty_or_identical_context()
    {
        Assert.True(ContextDelta.ShouldInject("tail", null));
        Assert.False(ContextDelta.ShouldInject("tail", "tail"));
        Assert.False(ContextDelta.ShouldInject(string.Empty, null));
        Assert.True(ContextDelta.ShouldInject("new tail", "tail"));
    }
}
