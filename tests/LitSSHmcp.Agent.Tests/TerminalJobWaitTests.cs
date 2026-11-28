using LitSSHmcp.Agent;
using LitSSHmcp.Core.Models;
using Microsoft.Extensions.AI;
using Xunit;

namespace LitSSHmcp.Agent.Tests;

/// <summary>terminal_job 接入 harness 等待链路：退避轮询、BUSY 非终态、UNKNOWN 提示、停止联动取消。</summary>
public class TerminalJobWaitTests
{
    [Fact]
    public async Task Terminal_job_start_waits_through_busy_and_returns_log_at_terminal_state()
    {
        var call = new FunctionCallContent("c1", "terminal_job",
            new Dictionary<string, object?> { ["action"] = "start", ["command"] = "make build" });
        var client = new FakeChatClient(
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, new AIContent[] { call }) }),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "构建完成") }));

        var statusCalls = 0;
        var logCalls = 0;
        var tool = new TerminalJobStub(action => action switch
        {
            "start" => """{"ok":true,"jobId":"j-1","pid":"4242"}""",
            "status" => ++statusCalls == 1
                ? """{"ok":true,"jobId":"j-1","state":"BUSY"}"""
                : """{"ok":true,"jobId":"j-1","state":"COMPLETED","exitCode":0}""",
            "log" => ++logCalls == 1
                ? """{"ok":true,"jobId":"j-1","output":"BUILD-OK"}"""
                : "{}",
            _ => "{}"
        });

        var session = CreateSession(client, tool);
        await session.SendAsync("开始构建", null);

        var toolMessage = Assert.Single(session.Messages, m => m.Role == ChatRole.Tool);
        var result = Assert.IsType<FunctionResultContent>(Assert.Single(toolMessage.Contents));
        var text = result.Result?.ToString() ?? string.Empty;
        Assert.Contains("BUILD-OK", text);
        Assert.Equal(2, statusCalls);   // BUSY 不是终态，继续轮询
        Assert.Equal(1, logCalls);      // 终态只取一次日志
    }

    [Fact]
    public async Task Terminal_job_unknown_state_warns_not_to_rerun_side_effects()
    {
        var call = new FunctionCallContent("c1", "terminal_job",
            new Dictionary<string, object?> { ["action"] = "start", ["command"] = "deploy.sh" });
        var client = new FakeChatClient(
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, new AIContent[] { call }) }),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "结束") }));

        var tool = new TerminalJobStub(action => action switch
        {
            "start" => """{"ok":true,"jobId":"j-2","pid":"1"}""",
            "status" => """{"ok":true,"jobId":"j-2","state":"UNKNOWN","exitCode":"unknown"}""",
            "log" => """{"ok":true,"jobId":"j-2","output":"进程已消失，无退出码"}""",
            _ => "{}"
        });

        var session = CreateSession(client, tool);
        await session.SendAsync("部署", null);

        var toolMessage = Assert.Single(session.Messages, m => m.Role == ChatRole.Tool);
        var result = Assert.IsType<FunctionResultContent>(Assert.Single(toolMessage.Contents));
        var text = result.Result?.ToString() ?? string.Empty;
        Assert.Contains("结果未知", text);
        Assert.Contains("不要重跑有副作用的命令", text);
        Assert.Contains("进程已消失", text);
    }

    [Fact]
    public async Task Terminal_job_manual_status_is_not_turned_into_a_wait_loop()
    {
        var call = new FunctionCallContent("c1", "terminal_job",
            new Dictionary<string, object?> { ["action"] = "status", ["jobId"] = "j-9" });
        var client = new FakeChatClient(
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, new AIContent[] { call }) }),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "仍在运行") }));

        var statusCalls = 0;
        var logCalls = 0;
        var tool = new TerminalJobStub(action => action switch
        {
            "status" => Interlocked.Increment(ref statusCalls) == 1
                ? """{"ok":true,"jobId":"j-9","state":"RUNNING"}"""
                : """{"ok":true,"jobId":"j-9","state":"COMPLETED"}""",
            "log" => Interlocked.Increment(ref logCalls) == 1
                ? """{"ok":true,"jobId":"j-9","output":"UNEXPECTED-LOG"}"""
                : "{}",
            _ => "{}"
        });

        var session = CreateSession(client, tool);
        await session.SendAsync("查一下状态", null);

        Assert.Equal(1, statusCalls);   // 模型主动查一次就是一次，不再被 harness 接管
        Assert.Equal(0, logCalls);
    }

    [Fact]
    public async Task Terminal_job_stop_cancels_background_job()
    {
        var call = new FunctionCallContent("c1", "terminal_job",
            new Dictionary<string, object?> { ["action"] = "start", ["command"] = "long-install.sh" });
        var client = new FakeChatClient(
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, new AIContent[] { call }) }));

        var cancelled = false;
        var tool = new TerminalJobStub(action =>
        {
            if (action == "cancel")
            {
                cancelled = true;
                return """{"ok":true,"output":"CANCELLED:1"}""";
            }
            return action switch
            {
                "start" => """{"ok":true,"jobId":"j-3","pid":"1"}""",
                "status" => """{"ok":true,"jobId":"j-3","state":"RUNNING"}""",
                _ => "{}"
            };
        });

        var session = CreateSession(client, tool);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => session.SendAsync("安装", null, cts.Token));

        Assert.True(cancelled, "用户停止时应联动 terminal_job(action=cancel)");
    }

    private static AgentSession CreateSession(FakeChatClient client, TerminalJobStub tool)
        => new(client, new AgentProviderConfig { Model = "m", ApiKey = "k" }, new[] { tool }, "sys",
            new AgentConfig
            {
                MaxToolIterations = 5,
                ContextLimit = 50000,
                JobWaitTimeoutSeconds = 10,
                JobPollMinSeconds = 1,
                JobPollMaxSeconds = 1
            });

    private sealed class TerminalJobStub(Func<string?, object?> invoke) : IAgentTool
    {
        public string Name => "terminal_job";
        public AITool Tool { get; } = AIFunctionFactory.Create(() => "", "terminal_job");
        public bool Destructive => false;
        public bool ReadOnly => false;
        public string? ToolGroup => "command";
        public bool IsLocal => true;
        public IDictionary<string, object?>? LastArgs { get; private set; }

        public Task<object?> InvokeAsync(IDictionary<string, object?>? arguments, CancellationToken ct)
        {
            LastArgs = arguments;
            return Task.FromResult(invoke(arguments?["action"]?.ToString()));
        }
    }

    private sealed class FakeChatClient(params ChatResponse[] responses) : IChatClient
    {
        private readonly Queue<ChatResponse> _queue = new(responses);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_queue.Count > 0
                ? _queue.Dequeue()
                : new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") }));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = _queue.Count > 0
                ? _queue.Dequeue()
                : new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") });
            foreach (var message in response.Messages)
            {
                await Task.Yield();
                yield return new ChatResponseUpdate(message.Role, message.Contents)
                {
                    FinishReason = response.FinishReason
                };
            }
        }

        public object? GetService(Type serviceType, object? key = null) => null;

        public void Dispose() { }
    }
}
