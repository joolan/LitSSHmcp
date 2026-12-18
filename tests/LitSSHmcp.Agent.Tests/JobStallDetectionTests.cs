using System.Text.Json;
using LitSSHmcp.Agent;
using LitSSHmcp.Core.Models;
using Microsoft.Extensions.AI;
using Xunit;

namespace LitSSHmcp.Agent.Tests;

/// <summary>
/// job 等待停滞检测：进度/日志连续无变化或轮询达耐心上限时提前返回 partial+jobId（不自动取消），
/// 日志仍在增长（含 etime 抖动）不误判为停滞。覆盖 MCP job_start 与 terminal_job 两条链路。
/// </summary>
public class JobStallDetectionTests
{
    // ---------- MCP job_start：进度/事件指纹停滞 ----------

    [Fact]
    public async Task Mcp_job_progress_stall_returns_partial_without_cancel()
    {
        var call = new FunctionCallContent("c1", "job_start",
            new Dictionary<string, object?> { ["operation"] = "ssh_snapshot_refresh" });
        var client = TwoTurnClient(call);

        var cancelCalls = 0;
        var tools = new IAgentTool[]
        {
            new StubTool("job_start", """{"success":true,"jobId":"j-stall","state":"running"}"""),
            // 进度与事件 Seq 都固定 → 指纹不变
            new StubTool("job_status", """{"state":"running","progressDone":2,"progressTotal":10,"recentEvents":[{"seq":7,"kind":"progress"}]}""", readOnly: true),
            new StubTool("job_result", "{}", readOnly: true),
            new StubTool("job_cancel", "{}", invoke: _ => { cancelCalls++; return Task.FromResult<object?>(new { ok = true }); })
        };
        var session = CreateSession(client, tools, stallPolls: 3, patientPolls: 0);

        await session.SendAsync("刷新快照", null);

        var text = ToolResultText(session);
        Assert.Contains("进展停滞", text);
        Assert.Contains("j-stall", text);
        Assert.Contains("未取消", text);
        Assert.Contains("job_status", text);      // 带续查提示
        Assert.Equal(0, cancelCalls);             // 提前返回不自动取消
    }

    [Fact]
    public async Task Mcp_job_advancing_events_reset_stall_counter()
    {
        var call = new FunctionCallContent("c1", "job_start",
            new Dictionary<string, object?> { ["operation"] = "topology_discover" });
        var client = TwoTurnClient(call);

        var seq = 0;
        var statusCalls = 0;
        var tools = new IAgentTool[]
        {
            new StubTool("job_start", """{"success":true,"jobId":"j-adv","state":"running"}"""),
            new StubTool("job_status", "{}", readOnly: true, invoke: _ =>
            {
                statusCalls++;
                // 每次事件 Seq 递增 → 指纹持续变化 → 不触发停滞；第 4 次进入终态
                if (statusCalls >= 4)
                    return Task.FromResult<object?>(new { state = "succeeded", progressDone = 4, progressTotal = 4 });
                var s = Interlocked.Increment(ref seq);
                return Task.FromResult<object?>(new
                {
                    state = "running", progressDone = 2, progressTotal = 10,
                    recentEvents = new[] { new { seq = s, kind = "progress" } }
                });
            }),
            new StubTool("job_result", """{"success":true,"state":"succeeded","result":{"ok":true}}""", readOnly: true)
        };
        var session = CreateSession(client, tools, stallPolls: 2, patientPolls: 0);

        await session.SendAsync("发现拓扑", null);

        var text = ToolResultText(session);
        Assert.DoesNotContain("进展停滞", text);
        Assert.Contains("ok", text);              // 取到终态结果
    }

    [Fact]
    public async Task Mcp_job_patient_limit_returns_partial_even_when_progressing()
    {
        var call = new FunctionCallContent("c1", "job_start",
            new Dictionary<string, object?> { ["operation"] = "topology_discover" });
        var client = TwoTurnClient(call);

        var statusCalls = 0;
        var tools = new IAgentTool[]
        {
            new StubTool("job_start", """{"success":true,"jobId":"j-patient","state":"running"}"""),
            new StubTool("job_status", "{}", readOnly: true, invoke: _ =>
            {
                var n = Interlocked.Increment(ref statusCalls);
                // 进度一直在涨（指纹不停变），但永远不到终态 → 触发耐心上限
                return Task.FromResult<object?>(new { state = "running", progressDone = n });
            }),
            new StubTool("job_result", "{}", readOnly: true)
        };
        var session = CreateSession(client, tools, stallPolls: 0, patientPolls: 3);

        await session.SendAsync("下载", null);

        var text = ToolResultText(session);
        Assert.Contains("耐心上限", text);
        Assert.Contains("j-patient", text);
        Assert.Contains("未取消", text);
    }

    // ---------- terminal_job：日志指纹停滞，排除 etime ----------

    [Fact]
    public async Task Terminal_job_growing_log_does_not_trigger_stall()
    {
        var call = new FunctionCallContent("c1", "terminal_job",
            new Dictionary<string, object?> { ["action"] = "start", ["command"] = "bash dl.sh" });
        var client = TwoTurnClient(call);

        var statusCalls = 0;
        var tool = new StubTool("terminal_job", "{}", invoke: args =>
        {
            var action = args?["action"]?.ToString();
            if (action == "start")
                return Task.FromResult<object?>(new { ok = true, jobId = "t-grow", pid = "1" });
            if (action == "status")
            {
                statusCalls++;
                if (statusCalls >= 4)
                    return Task.FromResult<object?>( new { state = "COMPLETED", exitCode = 0 } );
                // ps 的 etime 每次都变，但 ---LOG--- 之后固定 → 指纹不变会被判停滞；
                // 这里让日志尾部也递增，模拟"日志在写"，应重置停滞计数。
                var output = $"STATUS:RUNNING\netime 00:00:0{statusCalls}\n---LOG---\nline {statusCalls}";
                return Task.FromResult<object?>( new { state = "RUNNING", output } );
            }
            return Task.FromResult<object?>( new { output = "BUILD-OK" } );
        });
        var session = CreateSession(client, new[] { tool }, stallPolls: 2, patientPolls: 0);

        await session.SendAsync("下载", null);

        var text = ToolResultText(session);
        Assert.DoesNotContain("进展停滞", text);
        Assert.Contains("BUILD-OK", text);
    }

    [Fact]
    public async Task Terminal_job_static_log_triggers_stall_with_resident_service_hint()
    {
        var call = new FunctionCallContent("c1", "terminal_job",
            new Dictionary<string, object?> { ["action"] = "start", ["command"] = "./gogs web" });
        var client = TwoTurnClient(call);

        var cancelCalls = 0;
        var tool = new StubTool("terminal_job", "{}", invoke: args =>
        {
            var action = args?["action"]?.ToString();
            if (action == "start")
                return Task.FromResult<object?>( new { ok = true, jobId = "t-resident", pid = "1" } );
            if (action == "cancel") { cancelCalls++; return Task.FromResult<object?>( new { ok = true } ); }
            if (action == "status")
            {
                // 只有 ps 的 etime 在变，---LOG--- 后无新内容 → 应判停滞（排除 etime 干扰）
                return Task.FromResult<object?>( new { state = "RUNNING", output = "STATUS:RUNNING\netime 00:01:11\n---LOG---\n" } );
            }
            return Task.FromResult<object?>( new { output = "" } );
        });
        var session = CreateSession(client, new[] { tool }, stallPolls: 2, patientPolls: 0);

        await session.SendAsync("启动 gogs", null);

        var text = ToolResultText(session);
        Assert.Contains("进展停滞", text);
        Assert.Contains("常驻服务", text);          // 带常驻服务指引
        Assert.Contains("不要对它执行 cancel", text);
        Assert.Equal(0, cancelCalls);
    }

    [Fact]
    public async Task Terminal_job_patient_limit_returns_partial()
    {
        var call = new FunctionCallContent("c1", "terminal_job",
            new Dictionary<string, object?> { ["action"] = "start", ["command"] = "bash loop.sh" });
        var client = TwoTurnClient(call);

        var statusCalls = 0;
        var tool = new StubTool("terminal_job", "{}", invoke: args =>
        {
            var action = args?["action"]?.ToString();
            if (action == "start")
                return Task.FromResult<object?>( new { ok = true, jobId = "t-patient", pid = "1" } );
            if (action == "status")
            {
                statusCalls++;
                var output = $"STATUS:RUNNING\n---LOG---\nline {statusCalls}";
                return Task.FromResult<object?>( new { state = "RUNNING", output } );
            }
            return Task.FromResult<object?>( new { output = "" } );
        });
        var session = CreateSession(client, new[] { tool }, stallPolls: 0, patientPolls: 3);

        await session.SendAsync("循环任务", null);

        var text = ToolResultText(session);
        Assert.Contains("耐心上限", text);
        Assert.Contains("t-patient", text);
    }

    // ---------- scaffold ----------

    private static AgentSession CreateSession(FakeChatClient client, IAgentTool[] tools,
        int stallPolls, int patientPolls)
        => new(client, new AgentProviderConfig { Model = "m", ApiKey = "k" }, tools, "sys",
            new AgentConfig
            {
                MaxToolIterations = 5,
                ContextLimit = 50000,
                JobWaitTimeoutSeconds = 60,
                JobPollMinSeconds = 1,
                JobPollMaxSeconds = 1,
                JobStallPolls = stallPolls,
                JobPatientPolls = patientPolls
            });

    private static FakeChatClient TwoTurnClient(FunctionCallContent call)
        => new(
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, new AIContent[] { call }) }),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") }));

    private static string ToolResultText(AgentSession session)
    {
        var toolMessage = Assert.Single(session.Messages, m => m.Role == ChatRole.Tool);
        var result = Assert.IsType<FunctionResultContent>(Assert.Single(toolMessage.Contents));
        return result.Result?.ToString() ?? string.Empty;
    }

    private sealed class StubTool : IAgentTool
    {
        private readonly object? _result;
        private readonly Func<IDictionary<string, object?>?, Task<object?>>? _invoke;
        public StubTool(string name, object? result, bool readOnly = false,
            Func<IDictionary<string, object?>?, Task<object?>>? invoke = null)
        {
            Name = name;
            _result = result;
            ReadOnly = readOnly;
            _invoke = invoke;
        }
        public string Name { get; }
        public AITool Tool { get; } = AIFunctionFactory.Create(() => "", "stub");
        public bool Destructive => false;
        public bool ReadOnly { get; }
        public string? ToolGroup => null;
        public bool IsLocal => false;
        public async Task<object?> InvokeAsync(IDictionary<string, object?>? arguments, CancellationToken ct)
        {
            var value = _invoke is not null ? await _invoke(arguments) : _result;
            // Normalizer 对非字符串对象走 ToString()（不是 JSON），指纹会解析失败；这里统一序列化。
            return value is string ? value : JsonSerializer.Serialize(value);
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
            var response = _queue.Count > 0 ? _queue.Dequeue()
                : new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") });
            foreach (var m in response.Messages)
            {
                await Task.Yield();
                yield return new ChatResponseUpdate(m.Role, m.Contents) { FinishReason = response.FinishReason };
            }
        }
        public object? GetService(Type serviceType, object? key = null) => null;
        public void Dispose() { }
    }
}
