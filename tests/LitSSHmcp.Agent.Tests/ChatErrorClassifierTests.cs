using LitSSHmcp.Agent;
using Xunit;

namespace LitSSHmcp.Agent.Tests;

public class ChatErrorClassifierTests
{
    [Fact]
    public void Classify_maps_common_errors()
    {
        Assert.Equal(AgentErrorKind.Network, ChatErrorClassifier.Classify(new HttpRequestException("连接失败")));
        Assert.Equal(AgentErrorKind.Cancelled, ChatErrorClassifier.Classify(new OperationCanceledException()));
        Assert.Equal(AgentErrorKind.Unknown, ChatErrorClassifier.Classify(new InvalidOperationException("x")));
    }

    [Fact]
    public void IsTransient_only_for_retryable()
    {
        Assert.True(ChatErrorClassifier.IsTransient(new HttpRequestException()));
        Assert.False(ChatErrorClassifier.IsTransient(new OperationCanceledException()));
        Assert.False(ChatErrorClassifier.IsTransient(new InvalidOperationException()));
    }

    [Fact]
    public void Timeout_exception_classifies_as_timeout_and_transient()
    {
        // ResilientChatClient 把内部超时 CTS 的 OCE 包装为 TimeoutException：
        // 必须归类为 Timeout（可重试、提示正确），而不是与用户取消混淆。
        var ex = new TimeoutException("模型请求超时", new OperationCanceledException());
        Assert.Equal(AgentErrorKind.Timeout, ChatErrorClassifier.Classify(ex));
        Assert.True(ChatErrorClassifier.IsTransient(ex));
        Assert.Contains("超时", ChatErrorClassifier.Describe(ex));
    }

    [Theory]
    [InlineData("This model's maximum context length is 131072 tokens", true)]
    [InlineData("prompt is too long: 140000 tokens > 131072 maximum", true)]
    [InlineData("context window exceeded", true)]
    [InlineData("请求的上下文长度超出模型上限", true)]
    [InlineData("invalid model name", false)]
    [InlineData("tool_calls must be followed by tool messages", false)]
    public void Context_overflow_detection_is_actionable(string detail, bool expected)
    {
        Assert.Equal(expected, ChatErrorClassifier.IsContextOverflow(detail));
    }

    [Theory]
    [InlineData("concurrent request limit exceeded", true)]
    [InlineData("Too Many Requests", true)]
    [InlineData("rate limit reached for requests", true)]
    [InlineData("并发请求超过上限", true)]
    [InlineData("invalid tool_calls format", false)]
    public void Concurrency_gateway_400_is_retryable(string detail, bool expected)
    {
        Assert.Equal(expected, ChatErrorClassifier.IsConcurrencyLimit(detail));
    }
}
