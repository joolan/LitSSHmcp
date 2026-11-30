using LitSSHmcp.Agent;
using LitSSHmcp.Core.Models;
using Microsoft.Extensions.AI;
using Xunit;

namespace LitSSHmcp.Agent.Tests;

public class AgentSessionTests
{
    [Fact]
    public async Task Tool_call_loop_invokes_tool_and_returns_final_text()
    {
        // 第 1 个响应：模型请求调用 echo 工具；第 2 个响应：最终文本。
        var call = new FunctionCallContent("c1", "echo", new Dictionary<string, object?> { ["x"] = "y" });
        var assistantWithCall = new ChatMessage(ChatRole.Assistant, new AIContent[] { call });
        var final = new ChatMessage(ChatRole.Assistant, "done");

        var client = new FakeChatClient(
            new ChatResponse(new List<ChatMessage> { assistantWithCall }),
            new ChatResponse(new List<ChatMessage> { final }));

        var tool = new FakeTool("echo", "pong");
        var provider = new AgentProviderConfig { Model = "m", ApiKey = "k", Temperature = 0.2 };
        var config = new AgentConfig { MaxToolIterations = 5, ContextLimit = 50 };
        var session = new AgentSession(client, provider, new[] { tool }, "sys", config);

        var events = new List<AgentEvent>();
        await session.SendAsync("hi", new SyncProgress(events.Add));

        // 工具被调用且收到了参数
        Assert.NotNull(tool.LastArgs);
        Assert.Equal("y", tool.LastArgs!["x"]);

        // 上下文里应包含工具结果消息
        var toolMessage = Assert.Single(session.Messages, m => m.Role == ChatRole.Tool);
        var result = Assert.IsType<FunctionResultContent>(Assert.Single(toolMessage.Contents));
        Assert.Equal("pong", result.Result);

        // 事件序列
        Assert.Contains(events, e => e.Kind == AgentEventKind.ToolCall && e.ToolName == "echo");
        Assert.Contains(events, e => e.Kind == AgentEventKind.ToolResult && e.Text == "pong");
        Assert.Contains(events, e => e.Kind == AgentEventKind.AssistantText && e.Text == "done");
        var done = Assert.Single(events, e => e.Kind == AgentEventKind.Done);
        Assert.NotNull(done.InputTokens);   // Done 事件携带会话累计 token，供事后成本核对
        Assert.NotNull(done.OutputTokens);
    }

    [Fact]
    public async Task Tool_calls_record_actual_asset_ids_for_memory_attribution()
    {
        var call = new FunctionCallContent("c1", "ssh_execute_command",
            new Dictionary<string, object?>
            {
                ["serverId"] = "web01",
                ["command"] = "nginx -T"
            });
        var client = new FakeChatClient(
            new ChatResponse(new List<ChatMessage>
            {
                new(ChatRole.Assistant, new AIContent[] { call })
            }),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") }));

        var tool = new FakeTool("ssh_execute_command", "ok");
        var config = new AgentConfig { MaxToolIterations = 5, ContextLimit = 50 };
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new[] { tool }, "SYS", config,
            assetGraph: "- ssh:abc123 | web01 | 10.0.0.1:22");

        await session.SendAsync("hi", null);

        Assert.Equal(new[] { "ssh:abc123" }, session.LastTurnAssetIds);
        // 非目标参数（command）不应被误判为资产。
        Assert.DoesNotContain(session.LastTurnAssetIds, id => id.Contains("nginx", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Job_start_terminal_state_is_returned_without_polling()
    {
        var call = new FunctionCallContent("c1", "job_start",
            new Dictionary<string, object?> { ["operation"] = "topology_discover" });
        var client = new FakeChatClient(
            new ChatResponse(new List<ChatMessage>
            {
                new(ChatRole.Assistant, new AIContent[] { call })
            }),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") }));

        var statusCalls = 0;
        var tools = new IAgentTool[]
        {
            new FakeTool("job_start",
                """{"success":true,"jobId":"job_1","state":"succeeded","result":{"ok":true}}"""),
            new FakeTool("job_status", "{}", readOnly: true, invoke: _ =>
            {
                statusCalls++;
                return Task.FromResult<object?>("{}");
            }),
            new FakeTool("job_result", "{}", readOnly: true)
        };
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            tools, "sys", new AgentConfig { MaxToolIterations = 5, ContextLimit = 50 });

        await session.SendAsync("hi", new SyncProgress(_ => { }));

        Assert.Equal(0, statusCalls);
        var toolMessage = Assert.Single(session.Messages, m => m.Role == ChatRole.Tool);
        var result = Assert.IsType<FunctionResultContent>(Assert.Single(toolMessage.Contents));
        Assert.Contains("job_1", result.Result?.ToString());
    }

    [Fact]
    public async Task Job_start_wait_timeout_returns_partial_and_job_id()
    {
        var call = new FunctionCallContent("c1", "job_start",
            new Dictionary<string, object?> { ["operation"] = "topology_discover" });
        var client = new FakeChatClient(
            new ChatResponse(new List<ChatMessage>
            {
                new(ChatRole.Assistant, new AIContent[] { call })
            }),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") }));

        var tools = new IAgentTool[]
        {
            new FakeTool("job_start", """{"success":true,"jobId":"job_1","state":"running"}"""),
            new FakeTool("job_status", """{"state":"running","progressDone":1,"progressTotal":3}""", readOnly: true),
            new FakeTool("job_result", "{}", readOnly: true)
        };
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            tools, "sys", new AgentConfig
            {
                MaxToolIterations = 5,
                ContextLimit = 50,
                JobWaitTimeoutSeconds = 1,
                JobPollMinSeconds = 1,
                JobPollMaxSeconds = 1
            });

        await session.SendAsync("hi", new SyncProgress(_ => { }));

        var toolMessage = Assert.Single(session.Messages, m => m.Role == ChatRole.Tool);
        var result = Assert.IsType<FunctionResultContent>(Assert.Single(toolMessage.Contents));
        var text = result.Result?.ToString() ?? string.Empty;
        Assert.Contains("job 等待超时", text);
        Assert.Contains("job_1", text);
    }

    [Fact]
    public async Task Job_start_poll_exception_returns_partial_with_job_id()
    {
        var call = new FunctionCallContent("c1", "job_start",
            new Dictionary<string, object?> { ["operation"] = "topology_discover" });
        var client = new FakeChatClient(
            new ChatResponse(new List<ChatMessage>
            {
                new(ChatRole.Assistant, new AIContent[] { call })
            }),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") }));

        var statusCalls = 0;
        var tools = new IAgentTool[]
        {
            new FakeTool("job_start", """{"success":true,"jobId":"job_1","state":"running"}"""),
            new FakeTool("job_status", "{}", readOnly: true, invoke: _ =>
            {
                statusCalls++;
                return Task.FromException<object?>(new InvalidOperationException("MCP 连接中断"));
            }),
            new FakeTool("job_result", "{}", readOnly: true)
        };
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            tools, "sys", new AgentConfig
            {
                MaxToolIterations = 5,
                ContextLimit = 50,
                JobWaitTimeoutSeconds = 30,
                JobPollMinSeconds = 1,
                JobPollMaxSeconds = 1
            });

        await session.SendAsync("hi", new SyncProgress(_ => { }));

        Assert.Equal(3, statusCalls); // 连续 3 次失败才放弃
        var toolMessage = Assert.Single(session.Messages, m => m.Role == ChatRole.Tool);
        var result = Assert.IsType<FunctionResultContent>(Assert.Single(toolMessage.Contents));
        var text = result.Result?.ToString() ?? string.Empty;
        Assert.Contains("轮询中断", text);
        Assert.Contains("job_1", text);
        Assert.Contains("job_status", text);
    }

    [Fact]
    public async Task Job_start_wait_cancel_calls_job_cancel()
    {
        var call = new FunctionCallContent("c1", "job_start",
            new Dictionary<string, object?> { ["operation"] = "topology_discover" });
        var client = new FakeChatClient(
            new ChatResponse(new List<ChatMessage>
            {
                new(ChatRole.Assistant, new AIContent[] { call })
            }),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") }));

        var statusStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelCalled = false;
        var tools = new IAgentTool[]
        {
            new FakeTool("job_start", """{"success":true,"jobId":"job_1","state":"running"}"""),
            new FakeTool("job_status", """{"state":"running"}""", readOnly: true, invoke: _ =>
            {
                statusStarted.TrySetResult();
                return Task.FromResult<object?>("""{"state":"running"}""");
            }),
            new FakeTool("job_result", "{}", readOnly: true),
            new FakeTool("job_cancel", "{}", readOnly: false, invoke: _ =>
            {
                cancelCalled = true;
                return Task.FromResult<object?>("{}");
            })
        };
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            tools, "sys", new AgentConfig
            {
                MaxToolIterations = 5,
                ContextLimit = 50,
                JobPollMinSeconds = 1,
                JobPollMaxSeconds = 1
            });
        using var cts = new CancellationTokenSource();

        var send = session.SendAsync("hi", new SyncProgress(_ => { }), cts.Token);
        await statusStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
        Assert.True(cancelCalled);
    }

    [Fact]
    public async Task Job_status_queries_have_independent_budget()
    {
        static ChatResponse Call(int i) => new(new List<ChatMessage>
        {
            new(ChatRole.Assistant, new AIContent[]
            {
                new FunctionCallContent($"j{i}", "job_status",
                    new Dictionary<string, object?> { ["jobId"] = "job_1" })
            })
        });

        var responses = Enumerable.Range(0, 61).Select(Call).ToArray();
        var client = new FakeChatClient(responses);
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new IAgentTool[] { new FakeTool("job_status", "{\"state\":\"running\"}", readOnly: true) },
            "sys", new AgentConfig { MaxToolIterations = 1 });

        var events = new List<AgentEvent>();
        await session.SendAsync("hi", new SyncProgress(events.Add));

        Assert.Contains(events, e => e.Kind == AgentEventKind.Error &&
                                     e.Text!.Contains("任务状态查询达到 60 次"));
        Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.Error &&
                                           e.Text!.Contains("工具调用超过 1 次"));
    }

    [Fact]
    public async Task Ops_record_delegates_diagnosis_and_memory_actions()
    {
        var diagnosis = new FakeTool("ops_diagnosis_write", "diagnosis-ok");
        var memory = new FakeTool("ops_memory_write", "memory-ok", isLocal: true);
        var record = OpsRecordTools.Create(diagnosis, memory);

        var diagResult = await record.InvokeAsync(new Dictionary<string, object?>
        {
            ["action"] = "diagnosis", ["title"] = "db down"
        }, CancellationToken.None);
        Assert.Equal("diagnosis-ok", diagResult?.ToString());
        Assert.Equal("diagnose", diagnosis.LastArgs!["mode"]);

        var memResult = await record.InvokeAsync(new Dictionary<string, object?>
        {
            ["action"] = "memory_save", ["kind"] = "task", ["key"] = "k", ["content"] = "c"
        }, CancellationToken.None);
        Assert.Equal("memory-ok", memResult?.ToString());
        Assert.Equal("save", memory.LastArgs!["action"]);
    }

    [Fact]
    public async Task Job_start_operation_policy_blocks_unknown_operation()
    {
        var session = new AgentSession(new FakeChatClient(), new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new IAgentTool[] { new FakeTool("job_start", "ok") }, "sys", new AgentConfig());

        var result = await session.InvokeToolAsync("job_start",
            new Dictionary<string, object?> { ["operation"] = "not_registered" }, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("未登记安全策略", result.Result);
        Assert.True(JobOperationPolicies.IsAllowed("fleet_inventory", AgentToolProfile.Diagnose, readOnly: false));
        Assert.False(JobOperationPolicies.IsAllowed("not_registered", AgentToolProfile.Auto, readOnly: false));
    }

    [Fact]
    public void Ops_profile_keeps_core_ops_tools_and_hides_admin_surfaces()
    {
        Assert.True(ToolProfileFilter.AllowsLocal("fleet_change", AgentToolProfile.Ops));
        Assert.True(ToolProfileFilter.AllowsLocal("ops_record", AgentToolProfile.Ops));
        Assert.True(ToolProfileFilter.AllowsLocal("skill", AgentToolProfile.Ops));
        Assert.False(ToolProfileFilter.AllowsLocal("ai_task_list", AgentToolProfile.Ops));
        Assert.False(ToolProfileFilter.AllowsLocal("ops_incident_write", AgentToolProfile.Ops));
        Assert.True(ToolProfileFilter.AllowsRemote(new FakeTool("topology_discover", "ok"), AgentToolProfile.Ops));
    }

    [Fact]
    public void Job_start_is_allowed_as_safe_profile_probe()
    {
        Assert.True(ToolProfileFilter.IsSafeLocalCacheProbe("job_start"));
        Assert.True(ToolProfileFilter.IsProfileReadOnly(
            new FakeTool("job_start", "ok")));
    }

    [Fact]
    public async Task Model_hidden_tools_remain_host_callable_but_not_counted_in_model_tool_set()
    {
        var tools = new IAgentTool[]
        {
            new FakeTool("visible", "ok"),
            new FakeTool("fleet_targets", "ok", isLocal: true)
        };
        var session = new AgentSession(new FakeChatClient(), new AgentProviderConfig { Model = "m", ApiKey = "k" },
            tools, "sys", new AgentConfig(),
            modelHiddenTools: new HashSet<string>(StringComparer.Ordinal) { "fleet_targets" });

        Assert.Equal(1, session.ToolCount);
        Assert.Equal("ok", await session.InvokeHostToolAsync("fleet_targets", null));
    }

    [Fact]
    public async Task Tool_limit_can_be_extended_by_host_confirmation()
    {
        static ChatResponse Call(string id) => new(new List<ChatMessage>
        {
            new(ChatRole.Assistant, new AIContent[]
            {
                new FunctionCallContent(id, "echo", new Dictionary<string, object?>())
            })
        });

        var client = new FakeChatClient(
            Call("c1"), Call("c2"), Call("c3"),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") }));
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new IAgentTool[] { new FakeTool("echo", "ok") }, "sys",
            new AgentConfig { MaxToolIterations = 2 });

        var confirmations = 0;
        session.SetToolLimitContinuation((used, limit, _) =>
        {
            confirmations++;
            Assert.Equal(2, used);
            Assert.Equal(2, limit);
            return Task.FromResult(true);
        });

        var events = new List<AgentEvent>();
        await session.SendAsync("hi", new SyncProgress(events.Add));

        Assert.Equal(1, confirmations);
        Assert.Equal(3, session.Messages.Count(m => m.Role == ChatRole.Tool));
        Assert.Contains(events, e => e.Kind == AgentEventKind.Warning && e.Text!.Contains("重新从 0 累计"));
        Assert.Contains(events, e => e.Kind == AgentEventKind.Done);
        Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.Error);
    }

    [Fact]
    public async Task Local_only_tool_rounds_do_not_consume_tool_limit()
    {
        static ChatResponse Call(string id, string name) => new(new List<ChatMessage>
        {
            new(ChatRole.Assistant, new AIContent[]
            {
                new FunctionCallContent(id, name, new Dictionary<string, object?>())
            })
        });

        var client = new FakeChatClient(
            Call("c1", "ops_doc_read"), Call("c2", "ops_doc_write"),
            Call("c3", "ssh_execute_command"),
            Call("c4", "ops_doc_read"),
            Call("c5", "ssh_execute_command"),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") }));
        var tools = new IAgentTool[]
        {
            new FakeTool("ops_doc_read", "ok", readOnly: true, isLocal: true),
            new FakeTool("ops_doc_write", "ok", isLocal: true),
            new FakeTool("ssh_execute_command", "ok")
        };
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            tools, "sys", new AgentConfig { MaxToolIterations = 2 });

        var confirmations = 0;
        session.SetToolLimitContinuation((used, limit, _) =>
        {
            confirmations++;
            Assert.Equal(2, used);
            Assert.Equal(2, limit);
            return Task.FromResult(true);
        });

        var events = new List<AgentEvent>();
        await session.SendAsync("hi", new SyncProgress(events.Add));

        // 3 个远程工具轮次中，只有 2 个计入上限；2 个本地工具轮次被排除。
        Assert.Equal(1, confirmations);
        Assert.Equal(5, session.Messages.Count(m => m.Role == ChatRole.Tool));
        Assert.Contains(events, e => e.Kind == AgentEventKind.Warning && e.Text!.Contains("本地工具不计入"));
        Assert.Contains(events, e => e.Kind == AgentEventKind.Done);
    }

    [Fact]
    public async Task Local_spill_loop_is_stopped_instead_of_running_forever()
    {
        static ChatResponse Call(string id, int i) => new(new List<ChatMessage>
        {
            new(ChatRole.Assistant, new AIContent[]
            {
                new FunctionCallContent(id, "spill", new Dictionary<string, object?>
                {
                    ["action"] = "grep",
                    ["handle"] = "snapshot.txt",
                    ["pattern"] = "section" + i
                })
            })
        });

        // 实际循环里 pattern 一直在变，但 handle/action 不变；必须按“同一 spill 目标”熔断。
        var responses = Enumerable.Range(1, 30).Select(i => Call($"c{i}", i)).ToArray();
        var client = new FakeChatClient(responses);
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new IAgentTool[] { new FakeTool("spill", "ok", readOnly: true, isLocal: true) }, "sys",
            new AgentConfig { MaxToolIterations = 100, ContextLimit = 0, ContextTokenLimit = 0, AutoSummarize = false });

        var events = new List<AgentEvent>();
        await session.SendAsync("hi", new SyncProgress(events.Add));

        Assert.Contains(events, e => e.Kind == AgentEventKind.Warning && e.Text!.Contains("连续相同调用 10 轮"));
        Assert.Contains(events, e => e.Kind == AgentEventKind.Error && e.Text!.Contains("同一 spill 目标 24 轮"));
        Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.Done);
        Assert.Equal(23, session.Messages.Count(m => m.Role == ChatRole.Tool));
    }

    [Fact]
    public async Task Interleaved_identical_tool_calls_are_stopped_across_rounds()
    {
        static ChatResponse SpillCall(string id) => new(new List<ChatMessage>
        {
            new(ChatRole.Assistant, new AIContent[]
            {
                new FunctionCallContent(id, "spill", new Dictionary<string, object?>
                {
                    ["action"] = "read",
                    ["handle"] = "same.txt",
                    ["offset"] = 0,
                    ["limit"] = 50
                })
            })
        });

        static ChatResponse EchoCall(string id, int i) => new(new List<ChatMessage>
        {
            new(ChatRole.Assistant, new AIContent[]
            {
                new FunctionCallContent(id, "echo", new Dictionary<string, object?> { ["n"] = i })
            })
        });

        // 远程工具交替出现会让“连续相同调用”计数器清零；跨轮累计必须仍能熔断。
        var responses = new List<ChatResponse>();
        for (var i = 1; i <= 20; i++)
        {
            responses.Add(SpillCall($"s{i}"));
            responses.Add(EchoCall($"e{i}", i));
        }

        var client = new FakeChatClient(responses.ToArray());
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new IAgentTool[]
            {
                new FakeTool("spill", "ok", readOnly: true, isLocal: true),
                new FakeTool("echo", "ok")
            }, "sys",
            new AgentConfig { MaxToolIterations = 1000, ContextLimit = 0, ContextTokenLimit = 0, AutoSummarize = false });

        var events = new List<AgentEvent>();
        await session.SendAsync("hi", new SyncProgress(events.Add));

        Assert.Contains(events, e => e.Kind == AgentEventKind.Error &&
                                     e.Text!.Contains("同一工具+入参重复调用达到 16 次"));
        Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.Done);
    }

    [Fact]
    public async Task Local_tool_budget_stops_unbounded_spill_reads()
    {
        static ChatResponse Call(string id, int i) => new(new List<ChatMessage>
        {
            new(ChatRole.Assistant, new AIContent[]
            {
                new FunctionCallContent(id, "spill", new Dictionary<string, object?>
                {
                    ["action"] = "read",
                    ["handle"] = "h" + i,
                    ["offset"] = 0,
                    ["limit"] = 20
                })
            })
        });

        var responses = Enumerable.Range(1, 90).Select(i => Call($"c{i}", i)).ToArray();
        var client = new FakeChatClient(responses);
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new IAgentTool[] { new FakeTool("spill", "ok", readOnly: true, isLocal: true) }, "sys",
            new AgentConfig { MaxToolIterations = 1000, ContextLimit = 0, ContextTokenLimit = 0, AutoSummarize = false });

        var events = new List<AgentEvent>();
        await session.SendAsync("hi", new SyncProgress(events.Add));

        Assert.Contains(events, e => e.Kind == AgentEventKind.Error &&
                                     e.Text!.Contains("本轮本地工具调用达到 80 次"));
        Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.Done);
    }

    [Fact]
    public async Task Different_local_tool_inputs_do_not_trigger_local_loop_guard()
    {
        static ChatResponse Call(string id, int i) => new(new List<ChatMessage>
        {
            new(ChatRole.Assistant, new AIContent[]
            {
                new FunctionCallContent(id, "ops_doc_read", new Dictionary<string, object?>
                {
                    ["path"] = "doc" + i + ".md"
                })
            })
        });

        var responses = Enumerable.Range(1, 12)
            .Select(i => Call($"c{i}", i))
            .Append(new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") }))
            .ToArray();
        var client = new FakeChatClient(responses);
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new IAgentTool[] { new FakeTool("ops_doc_read", "ok", readOnly: true, isLocal: true) }, "sys",
            new AgentConfig { MaxToolIterations = 2, ContextLimit = 0, ContextTokenLimit = 0, AutoSummarize = false });

        var events = new List<AgentEvent>();
        await session.SendAsync("hi", new SyncProgress(events.Add));

        Assert.Contains(events, e => e.Kind == AgentEventKind.Done);
        Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.Error);
        Assert.Equal(12, session.Messages.Count(m => m.Role == ChatRole.Tool));
    }

    [Fact]
    public async Task Transient_readonly_tool_failure_is_retried_once()
    {
        static ChatResponse Call(string id) => new(new List<ChatMessage>
        {
            new(ChatRole.Assistant, new AIContent[]
            {
                new FunctionCallContent(id, "read_probe", new Dictionary<string, object?>())
            })
        });

        var count = 0;
        var tool = new FakeTool("read_probe", "ok", readOnly: true, invoke: _ =>
        {
            count++;
            if (count == 1)
                throw new TimeoutException("timed out");
            return Task.FromResult<object?>("ok");
        });
        var client = new FakeChatClient(Call("c1"),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") }));
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new IAgentTool[] { tool }, "sys",
            new AgentConfig { MaxToolIterations = 5, ContextLimit = 0, ContextTokenLimit = 0, AutoSummarize = false });

        var events = new List<AgentEvent>();
        await session.SendAsync("hi", new SyncProgress(events.Add));

        Assert.Equal(2, count);
        Assert.Contains(events, e => e.Kind == AgentEventKind.Warning && e.Text!.Contains("自动重试"));
        Assert.Contains(events, e => e.Kind == AgentEventKind.Done);
    }

    [Fact]
    public async Task Slow_tool_emits_progress_heartbeat()
    {
        static ChatResponse Call(string id) => new(new List<ChatMessage>
        {
            new(ChatRole.Assistant, new AIContent[]
            {
                new FunctionCallContent(id, "slow_probe", new Dictionary<string, object?>())
            })
        });

        var tool = new FakeTool("slow_probe", "ok", readOnly: true, delayMs: 1800);
        var client = new FakeChatClient(Call("c1"),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") }));
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new IAgentTool[] { tool }, "sys",
            new AgentConfig { MaxToolIterations = 5, ContextLimit = 0, ContextTokenLimit = 0, AutoSummarize = false });

        var events = new List<AgentEvent>();
        await session.SendAsync("hi", new SyncProgress(events.Add));

        Assert.Contains(events, e => e.Kind == AgentEventKind.ToolProgress &&
                                     e.Text!.Contains("已运行") && e.CallId == "c1");
    }

    [Fact]
    public async Task Write_tool_failure_is_not_retried()
    {
        static ChatResponse Call(string id) => new(new List<ChatMessage>
        {
            new(ChatRole.Assistant, new AIContent[]
            {
                new FunctionCallContent(id, "write_probe", new Dictionary<string, object?>())
            })
        });

        var count = 0;
        var tool = new FakeTool("write_probe", "ok", invoke: _ =>
        {
            count++;
            throw new TimeoutException("timed out");
        });
        var client = new FakeChatClient(Call("c1"),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") }));
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new IAgentTool[] { tool }, "sys",
            new AgentConfig { MaxToolIterations = 5, ContextLimit = 0, ContextTokenLimit = 0, AutoSummarize = false });

        await session.SendAsync("hi", null);

        Assert.Equal(1, count);
    }

    [Fact]
    public async Task Complex_readonly_request_is_auto_delegated_to_subagent()
    {
        var subagentCalls = 0;
        var subagent = new FakeTool("run_subagent", "sub-summary", readOnly: true, isLocal: true,
            invoke: _ =>
            {
                subagentCalls++;
                return Task.FromResult<object?>("sub-summary");
            });
        var client = new FakeChatClient(new ChatResponse(new List<ChatMessage>
        {
            new(ChatRole.Assistant, "done")
        }));
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new IAgentTool[] { subagent }, "sys",
            new AgentConfig
            {
                MaxToolIterations = 5, ContextLimit = 0, ContextTokenLimit = 0, AutoSummarize = false,
                EnableSubAgent = true, AutoSubAgentRouting = true
            });

        var events = new List<AgentEvent>();
        await session.SendAsync("全面巡检所有服务器并对比日志", new SyncProgress(events.Add));

        Assert.Equal(1, subagentCalls);
        Assert.Contains(events, e => e.Kind == AgentEventKind.ToolCall && e.ToolName == "run_subagent");
    }

    [Fact]
    public void Auto_delegate_skips_change_profile_and_simple_prompt()
    {
        var config = new AgentConfig { EnableSubAgent = true, AutoSubAgentRouting = true };
        Assert.False(AgentSession.ShouldAutoDelegate("hi", config));
        Assert.True(AgentSession.ShouldAutoDelegate("全面巡检所有服务器并对比日志", config));
        Assert.False(AgentSession.ShouldAutoDelegate("全面巡检所有服务器并对比日志",
            new AgentConfig { EnableSubAgent = true, AutoSubAgentRouting = true, Profile = AgentToolProfile.Change }));
    }

    [Fact]
    public async Task Tool_limit_can_be_stopped_by_host_confirmation()
    {
        static ChatResponse Call(string id) => new(new List<ChatMessage>
        {
            new(ChatRole.Assistant, new AIContent[]
            {
                new FunctionCallContent(id, "echo", new Dictionary<string, object?>())
            })
        });

        var client = new FakeChatClient(Call("c1"), Call("c2"),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") }));
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new IAgentTool[] { new FakeTool("echo", "ok") }, "sys",
            new AgentConfig { MaxToolIterations = 2 });

        session.SetToolLimitContinuation((_, _, _) => Task.FromResult(false));

        var events = new List<AgentEvent>();
        await session.SendAsync("hi", new SyncProgress(events.Add));

        Assert.Equal(2, session.Messages.Count(m => m.Role == ChatRole.Tool));
        Assert.Contains(events, e => e.Kind == AgentEventKind.Incomplete && e.Text!.Contains("用户选择停止"));
        Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.Done);
    }

    [Fact]
    public async Task Truncated_response_is_not_reported_as_done()
    {
        var response = new ChatResponse(new List<ChatMessage>
        {
            new(ChatRole.Assistant, "partial answer")
        })
        {
            FinishReason = ChatFinishReason.Length
        };
        var client = new FakeChatClient(response);
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            Array.Empty<IAgentTool>(), "sys", new AgentConfig());

        var events = new List<AgentEvent>();
        await session.SendAsync("hi", new SyncProgress(events.Add));

        Assert.Contains(events, e => e.Kind == AgentEventKind.Incomplete && e.Text!.Contains("截断"));
        Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.Done);
    }

    [Fact]
    public async Task Empty_response_is_incomplete_instead_of_done()
    {
        var client = new FakeChatClient(new ChatResponse(Array.Empty<ChatMessage>()));
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            Array.Empty<IAgentTool>(), "sys", new AgentConfig());

        var events = new List<AgentEvent>();
        await session.SendAsync("hi", new SyncProgress(events.Add));

        Assert.Contains(events, e => e.Kind == AgentEventKind.Incomplete && e.Text!.Contains("空响应"));
        Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.Done);
    }

    [Fact]
    public async Task Incomplete_plan_is_nudged_then_marked_incomplete()
    {
        IReadOnlyList<PlanItem> plan = Array.Empty<PlanItem>();
        var planTool = PlanTools.Create(items => plan = items);
        var updatePlan = new FunctionCallContent("p1", "update_plan",
            new Dictionary<string, object?> { ["steps"] = "- [ ] 第一步" });
        var client = new FakeChatClient(
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, new AIContent[] { updatePlan }) }),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "接下来执行第一步") }),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "接下来执行第一步") }),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "接下来执行第一步") }));

        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new IAgentTool[] { planTool }, "sys", new AgentConfig());
        session.SetPlanProvider(() => plan);

        var events = new List<AgentEvent>();
        await session.SendAsync("执行任务", new SyncProgress(events.Add));

        Assert.Equal(2, events.Count(e => e.Kind == AgentEventKind.Warning && e.Text!.Contains("自动追问")));
        Assert.Contains(events, e => e.Kind == AgentEventKind.Incomplete && e.Text!.Contains("计划仍有"));
        Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.Done);
        Assert.Equal(4, client.Requests.Count);
        Assert.Contains(client.Requests[2], m => m.Role == ChatRole.User && m.Text!.Contains("计划尚未完成"));
    }

    [Fact]
    public async Task Nudged_model_can_complete_plan_and_end_normally()
    {
        IReadOnlyList<PlanItem> plan = Array.Empty<PlanItem>();
        var planTool = PlanTools.Create(items => plan = items);
        FakeChatClient client = null!;
        var startPlan = new FunctionCallContent("p1", "update_plan",
            new Dictionary<string, object?> { ["steps"] = "- [ ] 第一步" });
        var finishPlan = new FunctionCallContent("p2", "update_plan",
            new Dictionary<string, object?> { ["steps"] = "- [x] 第一步" });
        client = new FakeChatClient(
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, new AIContent[] { startPlan }) }),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "接下来执行第一步") }),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, new AIContent[] { finishPlan }) }),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "任务完成") }));

        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new IAgentTool[] { planTool }, "sys", new AgentConfig());
        session.SetPlanProvider(() => plan);

        var events = new List<AgentEvent>();
        await session.SendAsync("执行任务", new SyncProgress(events.Add));

        Assert.Contains(events, e => e.Kind == AgentEventKind.Warning && e.Text!.Contains("自动追问"));
        Assert.Contains(events, e => e.Kind == AgentEventKind.Done);
        Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.Incomplete);
        Assert.Contains(client.Requests[2], m => m.Role == ChatRole.User && m.Text!.Contains("计划尚未完成"));
    }

    [Fact]
    public async Task Content_filter_is_blocked_instead_of_done()
    {
        var response = new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "blocked") })
        {
            FinishReason = ChatFinishReason.ContentFilter
        };
        var client = new FakeChatClient(response);
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            Array.Empty<IAgentTool>(), "sys", new AgentConfig());

        var events = new List<AgentEvent>();
        await session.SendAsync("hi", new SyncProgress(events.Add));

        Assert.Contains(events, e => e.Kind == AgentEventKind.Error && e.Text!.Contains("内容过滤"));
        Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.Done);
    }

    [Fact]
    public async Task Turn_budget_wall_clock_stops_loop_with_error()
    {
        // 单轮墙钟预算：工具耗时(1.2s)超过预算(1s)后，第 2 轮模型调用前停止本轮并报 Error。
        var call = new FunctionCallContent("c1", "slow", new Dictionary<string, object?>());
        var assistantWithCall = new ChatMessage(ChatRole.Assistant, new AIContent[] { call });
        var client = new FakeChatClient(new ChatResponse(new List<ChatMessage> { assistantWithCall }));
        var tool = new FakeTool("slow", "ok", delayMs: 1200);
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new[] { tool }, "sys", new AgentConfig { Budget = new AgentBudgetConfig { MaxTurnSeconds = 1 } });

        var events = new List<AgentEvent>();
        await session.SendAsync("hi", new SyncProgress(events.Add));

        Assert.NotNull(tool.LastArgs);                                          // 首轮工具照常执行
        Assert.Contains(events, e => e.Kind == AgentEventKind.Error && e.Text!.Contains("预算超限"));
        Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.Done);      // 未正常结束
    }

    [Fact]
    public async Task Denied_tool_is_blocked_without_invoking()
    {
        var call = new FunctionCallContent("c1", "echo", new Dictionary<string, object?> { ["x"] = "y" });
        var assistantWithCall = new ChatMessage(ChatRole.Assistant, new AIContent[] { call });
        var final = new ChatMessage(ChatRole.Assistant, "done");
        var client = new FakeChatClient(
            new ChatResponse(new List<ChatMessage> { assistantWithCall }),
            new ChatResponse(new List<ChatMessage> { final }));

        var tool = new FakeTool("echo", "pong");
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new[] { tool }, "sys", new AgentConfig());
        session.SetToolPolicy(new Dictionary<string, AgentToolPolicy> { ["echo"] = AgentToolPolicy.Deny });

        var events = new List<AgentEvent>();
        await session.SendAsync("hi", new SyncProgress(events.Add));

        Assert.Null(tool.LastArgs);   // 拒绝策略 → 工具未被真正调用
        Assert.Contains(events, e => e.Kind == AgentEventKind.ToolResult && !e.ToolSuccess && e.Text!.Contains("禁用"));
    }

    [Fact]
    public async Task Plan_mode_blocks_write_tool_and_prepends_notice()
    {
        var call = new FunctionCallContent("c1", "ssh_execute_command", new Dictionary<string, object?>());
        var assistantWithCall = new ChatMessage(ChatRole.Assistant, new AIContent[] { call });
        var final = new ChatMessage(ChatRole.Assistant, "planned");
        var client = new FakeChatClient(
            new ChatResponse(new List<ChatMessage> { assistantWithCall }),
            new ChatResponse(new List<ChatMessage> { final }));

        var writeTool = new FakeTool("ssh_execute_command", "ran");   // 默认 readOnly=false
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new[] { writeTool }, "sys", new AgentConfig());
        session.SetPlanMode(true);

        var events = new List<AgentEvent>();
        await session.SendAsync("重启nginx", new SyncProgress(events.Add));

        Assert.Null(writeTool.LastArgs);   // 计划模式拦截写工具
        Assert.Contains(events, e => e.Kind == AgentEventKind.ToolResult && !e.ToolSuccess && e.Text!.Contains("计划模式"));
        var userMsg = session.Messages.First(m => m.Role == ChatRole.User);
        Assert.Contains("【计划模式】", userMsg.Text);   // 每轮提示附在用户消息尾部
    }

    [Fact]
    public async Task Plan_mode_allows_readonly_tool()
    {
        var call = new FunctionCallContent("c1", "ssh_list_servers", new Dictionary<string, object?>());
        var assistantWithCall = new ChatMessage(ChatRole.Assistant, new AIContent[] { call });
        var final = new ChatMessage(ChatRole.Assistant, "done");
        var client = new FakeChatClient(
            new ChatResponse(new List<ChatMessage> { assistantWithCall }),
            new ChatResponse(new List<ChatMessage> { final }));

        var readTool = new FakeTool("ssh_list_servers", "ok", readOnly: true);
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new[] { readTool }, "sys", new AgentConfig());
        session.SetPlanMode(true);

        await session.SendAsync("看看有哪些服务器", new SyncProgress(_ => { }));

        Assert.NotNull(readTool.LastArgs);   // 只读工具在计划模式下仍可调用
    }

    [Fact]
    public async Task Plan_mode_allows_safe_probe_tool()
    {
        var call = new FunctionCallContent("c1", "ssh_snapshot_refresh", new Dictionary<string, object?>());
        var assistantWithCall = new ChatMessage(ChatRole.Assistant, new AIContent[] { call });
        var final = new ChatMessage(ChatRole.Assistant, "refreshed");
        var client = new FakeChatClient(
            new ChatResponse(new List<ChatMessage> { assistantWithCall }),
            new ChatResponse(new List<ChatMessage> { final }));

        // 非只读但只做探测（写本地快照）的工具在计划模式下应放行
        var probe = new FakeTool("ssh_snapshot_refresh", "ok");
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new[] { probe }, "sys", new AgentConfig());
        session.SetPlanMode(true);

        await session.SendAsync("刷新快照", null);

        Assert.NotNull(probe.LastArgs);
    }

    [Fact]
    public async Task Unknown_tool_reports_error_result()
    {
        var call = new FunctionCallContent("c1", "nope", new Dictionary<string, object?>());
        var assistantWithCall = new ChatMessage(ChatRole.Assistant, new AIContent[] { call });
        var final = new ChatMessage(ChatRole.Assistant, "ok");
        var client = new FakeChatClient(
            new ChatResponse(new List<ChatMessage> { assistantWithCall }),
            new ChatResponse(new List<ChatMessage> { final }));

        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            Array.Empty<IAgentTool>(), "sys", new AgentConfig());

        var events = new List<AgentEvent>();
        await session.SendAsync("hi", new SyncProgress(events.Add));

        Assert.Contains(events, e => e.Kind == AgentEventKind.ToolResult && !e.ToolSuccess);
    }

    [Fact]
    public async Task InvokeTool_retries_without_model()
    {
        var tool = new FakeTool("echo", "pong");
        var session = new AgentSession(new FakeChatClient(),
            new AgentProviderConfig { Model = "m", ApiKey = "k" }, new[] { tool }, "sys", new AgentConfig());

        var (ok, result, _) = await session.InvokeToolAsync("echo", new Dictionary<string, object?> { ["x"] = "y" }, default);

        Assert.True(ok);
        Assert.Equal("pong", result);
        Assert.Equal("y", tool.LastArgs!["x"]);
    }

    [Fact]
    public void ReplaceHistory_keeps_system_prompt()
    {
        var session = new AgentSession(new FakeChatClient(),
            new AgentProviderConfig { Model = "m", ApiKey = "k" }, Array.Empty<IAgentTool>(), "SYS", new AgentConfig());

        session.ReplaceHistory(new[]
        {
            new ChatMessage(ChatRole.User, "u"),
            new ChatMessage(ChatRole.Assistant, "a")
        });

        Assert.Equal(3, session.Messages.Count);
        Assert.Equal("SYS", session.Messages[0].Text);
        Assert.True(session.EstimatedTokens >= 0);
    }

    [Fact]
    public async Task Drops_whole_oldest_turns_and_keeps_tool_pairing()
    {
        var call = new FunctionCallContent("c1", "echo", new Dictionary<string, object?>());
        var history = new List<ChatMessage>
        {
            new(ChatRole.User, "u1"),
            new(ChatRole.Assistant, new AIContent[] { call }),
            new(ChatRole.Tool, new AIContent[] { new FunctionResultContent("c1", "r1") }),
            new(ChatRole.Assistant, "a1"),
            new(ChatRole.User, "u2"),
            new(ChatRole.Assistant, "a2"),
            new(ChatRole.User, "u3"),
            new(ChatRole.Assistant, "a3"),
        };

        var client = new FakeChatClient(new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "final") }));
        var config = new AgentConfig { ContextLimit = 3, ContextTokenLimit = 0, AutoSummarize = false };
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            Array.Empty<IAgentTool>(), "SYS", config, history);

        await session.SendAsync("hi", null);

        Assert.Equal("SYS", session.Messages[0].Text);
        Assert.DoesNotContain(session.Messages, m => m.Text == "a1");   // 最旧的整轮被裁掉
        Assert.DoesNotContain(session.Messages, m => m.Text == "a2");
        Assert.Contains(session.Messages, m => m.Text == "a3");         // 最近轮保留

        // 配对不变量：任何 Tool 消息前方必须有匹配 CallId 的 assistant function-call
        for (var i = 0; i < session.Messages.Count; i++)
        {
            if (session.Messages[i].Role != ChatRole.Tool)
                continue;
            var callId = Assert.IsType<FunctionResultContent>(session.Messages[i].Contents[0]).CallId;
            var paired = session.Messages.Take(i)
                .SelectMany(m => m.Contents.OfType<FunctionCallContent>())
                .Any(c => c.CallId == callId);
            Assert.True(paired, $"Tool 消息 {callId} 缺少配对的 assistant 调用");
        }
    }

    [Fact]
    public async Task Tool_budget_nudge_is_appended_after_tool_results_and_keeps_pairing()
    {
        // 回归：本地工具纠偏提示曾在 tool_calls 与 tool 结果之间插入 User 消息，
        // provider 会报 "Messages with role 'tool' must be a response to a preceding message with 'tool_calls'"。
        var responses = new List<ChatResponse>();
        for (var i = 0; i < 40; i++)
        {
            var call = new FunctionCallContent($"c{i}", "local_echo",
                new Dictionary<string, object?> { ["i"] = i });
            responses.Add(new ChatResponse(new List<ChatMessage>
            {
                new(ChatRole.Assistant, new AIContent[] { call })
            }));
        }
        responses.Add(new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") }));

        var client = new FakeChatClient(responses.ToArray());
        var tool = new FakeTool("local_echo", "ok", readOnly: true, isLocal: true);
        var config = new AgentConfig
        {
            MaxToolIterations = 5,
            ContextLimit = 200,
            ContextTokenLimit = 0,
            AutoSummarize = false
        };
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new[] { tool }, "SYS", config);

        await session.SendAsync("hi", null);

        var request = client.Requests[^1];
        AssertToolPairing(request);
        Assert.Contains(request, m => m.Role == ChatRole.User && m.Text.Contains("本轮工具调用"));
    }

    [Fact]
    public async Task Terminal_large_output_is_summarized_and_spilled()
    {
        var dir = Path.Combine(Path.GetTempPath(), "litssh-terminal-spill-" + Guid.NewGuid().ToString("N"));
        try
        {
            var spill = new SpillStore(dir, retentionDays: 0);
            var output = "FIRST-LINE\n" + new string('x', 20_000) + "\nLAST-ERROR";
            var json = System.Text.Json.JsonSerializer.Serialize(new
            {
                ok = true,
                command = "ss -lntup",
                exitCode = 0,
                output
            });
            var call = new FunctionCallContent("c1", "terminal_exec", new Dictionary<string, object?>());
            var client = new FakeChatClient(
                new ChatResponse(new List<ChatMessage>
                {
                    new(ChatRole.Assistant, new AIContent[] { call })
                }),
                new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") }));
            var config = new AgentConfig
            {
                MaxToolIterations = 5,
                ContextLimit = 50,
                ContextTokenLimit = 0,
                AutoSummarize = false,
                ToolResultMaxChars = 4000
            };
            var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
                new[] { new FakeTool("terminal_exec", json, isLocal: true) }, "SYS", config, spill: spill);

            await session.SendAsync("hi", null);

            var toolMessage = Assert.Single(session.Messages, m => m.Role == ChatRole.Tool);
            var text = Assert.IsType<FunctionResultContent>(toolMessage.Contents[0]).Result?.ToString();
            Assert.NotNull(text);
            Assert.Contains("spill://", text);
            Assert.Contains("command=ss -lntup", text);
            Assert.Contains("FIRST-LINE", text);
            Assert.Contains("LAST-ERROR", text);
            Assert.Contains("中间省略", text);
            Assert.True(text.Length < 16_000, $"终端结果应走 12k 预览 + 句柄，实际 {text.Length}");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
        }
    }

    private static void AssertToolPairing(IReadOnlyList<ChatMessage> messages)
    {
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i].Role != ChatRole.Tool)
                continue;
            var groupStart = i;
            while (groupStart > 0 && messages[groupStart - 1].Role == ChatRole.Tool)
                groupStart--;
            Assert.True(groupStart > 0, $"Tool 消息 {i} 前没有 assistant 消息");
            var preceding = messages[groupStart - 1];
            Assert.Equal(ChatRole.Assistant, preceding.Role);
            var callIds = preceding.Contents.OfType<FunctionCallContent>()
                .Select(c => c.CallId)
                .ToHashSet(StringComparer.Ordinal);
            var resultId = messages[i].Contents.OfType<FunctionResultContent>().First().CallId;
            Assert.True(callIds.Contains(resultId), $"Tool 消息 {resultId} 缺少配对的 assistant 调用");
        }
    }

    [Fact]
    public async Task Summarizes_dropped_turns_when_enabled()
    {
        var history = new List<ChatMessage>
        {
            new(ChatRole.User, "u1"),
            new(ChatRole.Assistant, "a1"),
            new(ChatRole.User, "u2"),
            new(ChatRole.Assistant, "a2"),
            new(ChatRole.User, "u3"),
            new(ChatRole.Assistant, "a3"),
        };

        var client = new FakeChatClient(
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "SUMMARY") }),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "final") }));
        var config = new AgentConfig { ContextLimit = 3, ContextTokenLimit = 0, AutoSummarize = true };
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            Array.Empty<IAgentTool>(), "SYS", config, history);

        await session.SendAsync("hi", null);

        Assert.DoesNotContain(session.Messages, m => m.Text == "a1");
        Assert.Contains(session.Messages, m => m.Role == ChatRole.System && m.Text!.Contains("SUMMARY"));
        Assert.Contains(session.Messages, m => m.Text == "a3");
    }

    [Fact]
    public async Task Summary_usage_is_counted_in_session_totals()
    {
        var history = new List<ChatMessage>
        {
            new(ChatRole.User, "u1"),
            new(ChatRole.Assistant, "a1"),
            new(ChatRole.User, "u2"),
            new(ChatRole.Assistant, "a2"),
            new(ChatRole.User, "u3"),
            new(ChatRole.Assistant, "a3"),
        };

        var client = new SequencedUsageChatClient(
            ("SUMMARY", new UsageDetails { InputTokenCount = 50, OutputTokenCount = 5 }),
            ("final", new UsageDetails { InputTokenCount = 100, OutputTokenCount = 10 }));
        var config = new AgentConfig { ContextLimit = 3, ContextTokenLimit = 0, AutoSummarize = true };
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            Array.Empty<IAgentTool>(), "SYS", config, history);

        await session.SendAsync("hi", null);

        // 摘要（非主循环）与主请求的 usage 都应计入会话总量/成本
        Assert.Equal(150L, session.SessionInputTokens);
        Assert.Equal(15L, session.SessionOutputTokens);
        Assert.Equal(2, session.SessionRequestCount);
    }

    [Fact]
    public async Task Truncates_large_tool_result_in_context_but_not_ui()
    {
        var call = new FunctionCallContent("c1", "echo", new Dictionary<string, object?>());
        var client = new FakeChatClient(
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, new AIContent[] { call }) }),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") }));

        var big = new string('x', 10000);
        var tool = new FakeTool("echo", big);
        var config = new AgentConfig { ContextLimit = 0, ContextTokenLimit = 0, AutoSummarize = false, ToolResultMaxChars = 100 };
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new[] { tool }, "sys", config);

        var events = new List<AgentEvent>();
        await session.SendAsync("hi", new SyncProgress(events.Add));

        var toolMessage = Assert.Single(session.Messages, m => m.Role == ChatRole.Tool);
        var contextText = Assert.IsType<FunctionResultContent>(Assert.Single(toolMessage.Contents)).Result!.ToString()!;
        Assert.True(contextText.Length < big.Length);
        Assert.Contains("文本摘要", contextText);
        Assert.Contains("预算压缩", contextText);
        // P1-5：fallback 与 ToolResultOmitted 使用同一套恢复指引。
        Assert.Contains("不要重复执行有副作用的命令", contextText);
        Assert.Contains("spill(action=\"list\")", contextText);

        var ev = Assert.Single(events, e => e.Kind == AgentEventKind.ToolResult);
        Assert.Equal(big, ev.Text);   // 界面仍拿到完整结果
    }

    [Fact]
    public async Task Mid_loop_compacts_old_tool_results_to_placeholder()
    {
        static ChatResponse Call(string id) => new(new List<ChatMessage>
        {
            new(ChatRole.Assistant, new AIContent[] { new FunctionCallContent(id, "echo", new Dictionary<string, object?>()) })
        });

        var client = new FakeChatClient(
            Call("c1"), Call("c2"), Call("c3"),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") }));

        var big = new string('x', 5000);
        var tool = new FakeTool("echo", big);
        var config = new AgentConfig
        {
            ContextLimit = 0, ContextTokenLimit = 100, ContextTrimRatio = 1.0,
            AutoSummarize = false, ToolResultMaxChars = 0
        };
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new[] { tool }, "sys", config);

        await session.SendAsync("hi", null);

        var texts = session.Messages.Where(m => m.Role == ChatRole.Tool)
            .Select(m => ((FunctionResultContent)m.Contents[0]).Result!.ToString()!).ToList();
        Assert.Equal(3, texts.Count);
        // P1-5：不可恢复时不再引导重放昂贵命令，统一指向界面轨迹 + spill 列表。
        Assert.Contains(texts, t => t.Contains("较早的工具结果已省略以节省上下文") &&
                                    t.Contains("不要重复执行有副作用的命令") &&
                                    t.Contains("spill(action=\"list\")"));
        Assert.DoesNotContain(texts, t => t.Contains("请重新调用该工具"));
        Assert.Equal(2, texts.Count(t => t == big));   // 最近两个保持完整
    }

    [Fact]
    public async Task Sends_multimodal_user_message_with_image()
    {
        var client = new CapturingChatClient();
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            Array.Empty<IAgentTool>(), "sys", new AgentConfig());

        var contents = new AIContent[]
        {
            new TextContent("看下这张图"),
            new DataContent(new byte[] { 1, 2, 3 }, "image/png")
        };
        await session.SendAsync(contents, null);

        // 工作记忆/检索上下文同为 User 角色（注入面收敛），这里须锁定带附件的真实用户消息
        var userMessage = Assert.Single(client.LastMessages!,
            m => m.Role == ChatRole.User && m.Contents.Any(c => c is DataContent));
        Assert.Equal(2, userMessage.Contents.Count);
        Assert.Contains(userMessage.Contents, c => c is DataContent);
        Assert.Contains(userMessage.Contents, c => c is TextContent { Text: "看下这张图" });
    }

    [Fact]
    public void RepairOrphanToolCalls_fills_missing_result_from_history()
    {
        var call = new FunctionCallContent("c1", "echo", new Dictionary<string, object?>());
        var history = new List<ChatMessage>
        {
            new(ChatRole.User, "u1"),
            new(ChatRole.Assistant, new AIContent[] { call }),   // 孤儿：没有 tool 结果
            new(ChatRole.User, "u2"),
            new(ChatRole.Assistant, "a2"),
        };

        var session = new AgentSession(new FakeChatClient(),
            new AgentProviderConfig { Model = "m", ApiKey = "k" }, Array.Empty<IAgentTool>(), "SYS",
            new AgentConfig(), history);

        var tool = Assert.Single(session.Messages, m => m.Role == ChatRole.Tool);
        Assert.Equal("c1", Assert.IsType<FunctionResultContent>(Assert.Single(tool.Contents)).CallId);
        // 合成结果紧随 assistant(call) 之后
        Assert.IsType<FunctionCallContent>(Assert.Single(session.Messages[2].Contents));
        Assert.Equal(ChatRole.Tool, session.Messages[3].Role);
    }

    [Fact]
    public async Task RepairOrphanToolCalls_fills_missing_result_before_send()
    {
        var session = new AgentSession(new FakeChatClient(new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") })),
            new AgentProviderConfig { Model = "m", ApiKey = "k" }, Array.Empty<IAgentTool>(), "SYS", new AgentConfig());

        // 直接注入孤儿（模拟外部损坏/编辑后残留），发送前应被修复
        var call = new FunctionCallContent("cX", "echo", new Dictionary<string, object?>());
        session.Messages.Add(new ChatMessage(ChatRole.Assistant, new AIContent[] { call }));

        await session.SendAsync("hi", null);

        var tool = Assert.Single(session.Messages,
            m => m.Role == ChatRole.Tool && ((FunctionResultContent)m.Contents[0]).CallId == "cX");
        Assert.NotNull(tool);
    }

    [Fact]
    public async Task Records_cached_input_tokens_from_usage()
    {
        var usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 10, CachedInputTokenCount = 80 };
        var session = new AgentSession(new UsageEmittingChatClient(usage),
            new AgentProviderConfig { Model = "m", ApiKey = "k" }, Array.Empty<IAgentTool>(), "sys", new AgentConfig());

        await session.SendAsync("hi", null);

        Assert.Equal(80L, session.LastRequestCachedInputTokens!.Value);
        Assert.Equal(80L, session.SessionCachedInputTokens);
        Assert.Equal(100L, session.SessionInputTokens);
    }

    [Fact]
    public void AddChildUsage_accumulates_into_parent_session_totals()
    {
        var session = new AgentSession(new CapturingChatClient(),
            new AgentProviderConfig { Model = "m", ApiKey = "k" }, Array.Empty<IAgentTool>(), "sys", new AgentConfig());

        session.AddChildUsage(120, 30);
        session.AddChildUsage(5, 0);

        Assert.Equal(125L, session.SessionInputTokens);
        Assert.Equal(30L, session.SessionOutputTokens);
    }

    [Fact]
    public async Task Usage_delta_callback_receives_each_response_usage()
    {
        var usage = new UsageDetails { InputTokenCount = 120, OutputTokenCount = 30 };
        long input = 0, output = 0;
        var session = new AgentSession(new UsageEmittingChatClient(usage),
            new AgentProviderConfig { Model = "m", ApiKey = "k" }, Array.Empty<IAgentTool>(), "sys", new AgentConfig(),
            onUsageDelta: (i, o) => { input += i; output += o; });

        await session.SendAsync("hi", null);

        Assert.Equal(120L, input);
        Assert.Equal(30L, output);
    }

    [Fact]
    public async Task Budget_check_stops_session_after_usage_exceeds_limit()
    {
        var usage = new UsageDetails { InputTokenCount = 1_000_000, OutputTokenCount = 0 };
        var checks = 0;
        var session = new AgentSession(new UsageEmittingChatClient(usage),
            new AgentProviderConfig { Model = "m", ApiKey = "k" }, Array.Empty<IAgentTool>(), "sys", new AgentConfig(),
            budgetCheck: (_, _) => { checks++; return false; });

        await session.SendAsync("hi", null);

        Assert.Equal(1, checks);
        Assert.Equal(1_000_000L, session.SessionInputTokens);
    }

    [Fact]
    public async Task Executes_readonly_calls_in_parallel_keeping_call_order()
    {
        var callA = new FunctionCallContent("c1", "read_a", new Dictionary<string, object?>());
        var callB = new FunctionCallContent("c2", "read_b", new Dictionary<string, object?>());
        var client = new FakeChatClient(
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, new AIContent[] { callA, callB }) }),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") }));

        // 两个工具都必须等到"对方也已开始"才返回：并行执行时立即满足；串行执行时第一个会超时 → 返回 NOT-PARALLEL。
        using var bothStarted = new CountdownEvent(2);
        async Task<object?> Probe(string result, CancellationToken ct)
        {
            bothStarted.Signal();
            if (!bothStarted.Wait(TimeSpan.FromSeconds(3)))
                return "NOT-PARALLEL";
            await Task.Delay(20, ct);
            return result;
        }

        var toolA = new FakeTool("read_a", "A", readOnly: true, invoke: ct => Probe("A", ct));
        var toolB = new FakeTool("read_b", "B", readOnly: true, invoke: ct => Probe("B", ct));
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new IAgentTool[] { toolA, toolB }, "sys", new AgentConfig { ContextLimit = 0, ContextTokenLimit = 0 });

        var events = new List<AgentEvent>();
        await session.SendAsync("hi", new SyncProgress(events.Add));

        Assert.DoesNotContain(events, e => e.Text == "NOT-PARALLEL");

        // ToolCall 与 ToolResult 均按原始调用顺序推送（结果精确回填）
        var kinds = events.Where(e => e.Kind is AgentEventKind.ToolCall or AgentEventKind.ToolResult)
            .Select(e => $"{e.Kind}:{e.ToolName}").ToList();
        Assert.Equal(new[] { "ToolCall:read_a", "ToolCall:read_b", "ToolResult:read_a", "ToolResult:read_b" }, kinds);

        var toolMessages = session.Messages.Where(m => m.Role == ChatRole.Tool).ToList();
        Assert.Equal(2, toolMessages.Count);
        Assert.Equal("c1", Assert.IsType<FunctionResultContent>(toolMessages[0].Contents[0]).CallId);
        Assert.Equal("c2", Assert.IsType<FunctionResultContent>(toolMessages[1].Contents[0]).CallId);
        Assert.Contains("A", toolMessages.Select(m => ((FunctionResultContent)m.Contents[0]).Result?.ToString()));
        Assert.Contains("B", toolMessages.Select(m => ((FunctionResultContent)m.Contents[0]).Result?.ToString()));
    }

    [Fact]
    public async Task Consecutive_tool_failures_trip_the_breaker()
    {
        static ChatResponse Call(string id) => new(new List<ChatMessage>
        {
            new(ChatRole.Assistant, new AIContent[] { new FunctionCallContent(id, "nope", new Dictionary<string, object?>()) })
        });

        var client = new FakeChatClient(
            Call("c1"), Call("c2"), Call("c3"), Call("c4"), Call("c5"),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") }));
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            Array.Empty<IAgentTool>(), "sys", new AgentConfig { MaxToolIterations = 20 });

        var events = new List<AgentEvent>();
        await session.SendAsync("hi", new SyncProgress(events.Add));

        Assert.Contains(events, e => e.Kind == AgentEventKind.Error);
        Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.Done);
        Assert.Equal(4, session.Messages.Count(m => m.Role == ChatRole.Tool));   // 连续 4 次失败即熔断
    }

    [Fact]
    public async Task Log_tool_result_keeps_tail_of_oversized_output()
    {
        var call = new FunctionCallContent("c1", "docker_query", new Dictionary<string, object?>());
        var client = new FakeChatClient(
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, new AIContent[] { call }) }),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") }));

        var content = "START-MARKER" + new string('x', 400) + "LATEST-LINE";
        var tool = new FakeTool("docker_query", content);
        var config = new AgentConfig { ContextLimit = 0, ContextTokenLimit = 0, ToolResultMaxChars = 100 };
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new[] { tool }, "sys", config);

        await session.SendAsync("hi", null);

        var toolMessage = Assert.Single(session.Messages, m => m.Role == ChatRole.Tool);
        var text = Assert.IsType<FunctionResultContent>(Assert.Single(toolMessage.Contents)).Result!.ToString()!;
        Assert.Contains("LATEST-LINE", text);          // 保留最新日志（尾部）
        Assert.DoesNotContain("START-MARKER", text);   // 头部被截断
    }

    [Fact]
    public void Context_breakdown_splits_roles_summary_and_tools()
    {
        var tool = new FakeTool("echo", "r");
        var session = new AgentSession(new FakeChatClient(), new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new IAgentTool[] { tool }, "SYS", new AgentConfig());
        session.Messages.Add(new ChatMessage(ChatRole.User, "你好"));
        session.Messages.Add(new ChatMessage(ChatRole.Assistant, "abcdefgh"));
        session.Messages.Add(new ChatMessage(ChatRole.Tool, new AIContent[] { new FunctionResultContent("c1", "result") }));
        session.RestoreSummary("较早对话摘要");

        var breakdown = session.GetContextBreakdown();

        Assert.True(breakdown.SystemPrompt > 0);
        Assert.True(breakdown.ToolDefinitions > 0);
        Assert.True(breakdown.User > 0);
        Assert.True(breakdown.Assistant > 0);
        Assert.True(breakdown.ToolResults > 0);
        Assert.True(breakdown.Summary > 0);
        Assert.Equal(breakdown.MessagesTotal + breakdown.ToolDefinitions, breakdown.RequestTotal);
        // 摘要单列，不混入系统提示
        Assert.Equal(TokenEstimator.Estimate(new ChatMessage(ChatRole.System, "SYS")), breakdown.SystemPrompt);
    }

    [Fact]
    public async Task SendAsync_notifies_round_boundary_once_per_user_message()
    {
        var final = new ChatMessage(ChatRole.Assistant, "done");
        var client = new FakeChatClient(new ChatResponse(new List<ChatMessage> { final }));

        var notifier = new FakeTool("mcp_approval_round", "ok");
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            Array.Empty<IAgentTool>(), "sys", new AgentConfig(), roundNotifier: notifier);

        await session.SendAsync("第一条", new SyncProgress(_ => { }));
        var firstRound = notifier.LastArgs?["roundId"]?.ToString();
        Assert.False(string.IsNullOrEmpty(firstRound));

        await session.SendAsync("第二条", new SyncProgress(_ => { }));
        var secondRound = notifier.LastArgs?["roundId"]?.ToString();
        Assert.False(string.IsNullOrEmpty(secondRound));
        Assert.NotEqual(firstRound, secondRound);   // 每条用户消息 = 新轮次
    }

    [Fact]
    public async Task SendAsync_survives_round_notifier_failure()
    {
        var client = new FakeChatClient(new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") }));
        var notifier = new FakeTool("mcp_approval_round", "ok",
            invoke: _ => throw new InvalidOperationException("boom"));
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            Array.Empty<IAgentTool>(), "sys", new AgentConfig(), roundNotifier: notifier);

        var events = new List<AgentEvent>();
        await session.SendAsync("hi", new SyncProgress(events.Add));

        // 轮次信号失败不影响对话（降级 = 多弹审批，不误放行）
        Assert.Contains(events, e => e.Kind == AgentEventKind.Done);
    }

    [Fact]
    public async Task Retrieval_context_is_injected_for_request_and_removed_after_turn()
    {
        var client = new CapturingChatClient();
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            Array.Empty<IAgentTool>(), "sys", new AgentConfig(),
            recall: (_, _, _) => Task.FromResult<string?>("记忆内容: 先 df 定位分区"));
        var events = new List<AgentEvent>();

        await session.SendAsync("磁盘满", new SyncProgress(events.Add));

        Assert.NotNull(client.LastMessages);
        // 动态上下文以 User 角色注入（不能以 System 最高权限注入，收敛提示注入面）
        Assert.Contains(client.LastMessages!,
            m => m.Role == ChatRole.User && (m.Text ?? string.Empty).Contains("记忆内容"));
        Assert.DoesNotContain(session.Messages,
            m => m.Role == ChatRole.User && (m.Text ?? string.Empty).Contains("记忆内容"));
        Assert.Contains(events, e => e.Kind == AgentEventKind.MemoryRecall);
    }

    [Fact]
    public async Task Retrieval_context_does_not_accumulate_across_turns()
    {
        var client = new CapturingChatClient();
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            Array.Empty<IAgentTool>(), "sys", new AgentConfig(),
            recall: (_, _, _) => Task.FromResult<string?>("记忆内容: 先 df 定位分区"));

        await session.SendAsync("第一轮", new SyncProgress(_ => { }));
        await session.SendAsync("第二轮", new SyncProgress(_ => { }));

        Assert.Equal(0, session.Messages.Count(m =>
            m.Role == ChatRole.System && (m.Text ?? string.Empty).Contains("记忆内容")));
        Assert.Equal(2, session.Messages.Count(m => m.Role == ChatRole.User));
    }

    [Fact]
    public async Task Retrieval_failures_emit_warning_and_turn_still_completes()
    {
        var client = new FakeChatClient(new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "done") }));
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            Array.Empty<IAgentTool>(), "sys", new AgentConfig(),
            recall: (_, _, _) => Task.FromException<string?>(new InvalidOperationException("embedding down")),
            graphContext: (_, _) => Task.FromException<AssetGraphContextResult?>(
                new InvalidOperationException("graph down")));
        var events = new List<AgentEvent>();

        // 显式资产 ID 让图谱门控放行，从而覆盖“图谱失败只告警、不阻断本轮”
        await session.SendAsync("check ssh:s1", new SyncProgress(events.Add));

        Assert.Contains(events, e => e.Kind == AgentEventKind.Warning && e.Text!.Contains("记忆召回失败"));
        Assert.Contains(events, e => e.Kind == AgentEventKind.Warning && e.Text!.Contains("资产图谱检索失败"));
        Assert.Contains(events, e => e.Kind == AgentEventKind.Done);
    }

    private sealed class SequencedUsageChatClient : IChatClient
    {
        private readonly Queue<(string Text, UsageDetails Usage)> _responses;

        public SequencedUsageChatClient(params (string Text, UsageDetails Usage)[] responses) =>
            _responses = new Queue<(string, UsageDetails)>(responses);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var (text, usage) = _responses.Count > 0
                ? _responses.Dequeue()
                : ("ok", new UsageDetails());
            return Task.FromResult(new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, text) })
            {
                Usage = usage
            });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var (text, usage) = _responses.Count > 0
                ? _responses.Dequeue()
                : ("ok", new UsageDetails());
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant,
                new AIContent[] { new TextContent(text), new UsageContent(usage) });
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class UsageEmittingChatClient : IChatClient
    {
        private readonly UsageDetails _usage;
        public UsageEmittingChatClient(UsageDetails usage) => _usage = usage;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "ok") }));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, new AIContent[] { new TextContent("ok") });
            yield return new ChatResponseUpdate(ChatRole.Assistant, new AIContent[] { new UsageContent(_usage) });
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class CapturingChatClient : IChatClient
    {
        public IEnumerable<ChatMessage>? LastMessages { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "ok") }));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastMessages = messages.ToList();
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, new AIContent[] { new TextContent("ok") });
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class SyncProgress : IProgress<AgentEvent>
    {
        private readonly Action<AgentEvent> _sink;
        public SyncProgress(Action<AgentEvent> sink) => _sink = sink;
        public void Report(AgentEvent value) => _sink(value);
    }

    private sealed class FakeTool : IAgentTool
    {
        private readonly object? _result;
        private readonly bool _readOnly;
        private readonly int _delayMs;
        private readonly bool _isLocal;
        private readonly Func<CancellationToken, Task<object?>>? _invoke;

        public FakeTool(string name, object? result, bool readOnly = false, int delayMs = 0,
            Func<CancellationToken, Task<object?>>? invoke = null, bool isLocal = false)
        {
            Name = name;
            _result = result;
            _readOnly = readOnly;
            _delayMs = delayMs;
            _isLocal = isLocal;
            _invoke = invoke;
            Tool = AIFunctionFactory.Create(() => _result, name);
        }

        public string Name { get; }
        public AITool Tool { get; }
        public bool Destructive => false;
        public bool ReadOnly => _readOnly;
        public string? ToolGroup => null;
        public bool IsLocal => _isLocal;
        public IDictionary<string, object?>? LastArgs { get; private set; }

        public async Task<object?> InvokeAsync(IDictionary<string, object?>? arguments, CancellationToken ct)
        {
            LastArgs = arguments;
            if (_invoke is not null)
                return await _invoke(ct);
            if (_delayMs > 0)
                await Task.Delay(_delayMs, ct);
            return _result;
        }
    }

    private sealed class FakeChatClient : IChatClient
    {
        private readonly Queue<ChatResponse> _responses;

        public FakeChatClient(params ChatResponse[] responses) => _responses = new Queue<ChatResponse>(responses);

        public List<IReadOnlyList<ChatMessage>> Requests { get; } = new();

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(_responses.Count > 0
                ? _responses.Dequeue()
                : new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "ok") }));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToList());
            var response = _responses.Count > 0
                ? _responses.Dequeue()
                : new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "ok") });

            foreach (var message in response.Messages)
            {
                await Task.Yield();
                yield return new ChatResponseUpdate(message.Role, message.Contents)
                {
                    FinishReason = response.FinishReason
                };
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task Budget_exceeded_keeps_streamed_assistant_text_in_history()
    {
        // 预算检查时文本增量已流给用户：回答必须留在历史里，否则用户追问“你刚才说什么”时模型失忆。
        var client = new FakeChatClient(
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "最终结论已生成") }));
        var config = new AgentConfig { MaxToolIterations = 5, ContextLimit = 50 };
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            Array.Empty<IAgentTool>(), "sys", config, budgetCheck: (_, _) => false);

        var events = new List<AgentEvent>();
        await session.SendAsync("hi", new SyncProgress(events.Add));

        var error = Assert.Single(events, e => e.Kind == AgentEventKind.Error && e.Text!.Contains("预算"));
        Assert.Equal(AgentErrorKind.Budget, error.ErrorKind);
        Assert.NotNull(error.InputTokens);
        Assert.NotNull(error.OutputTokens);
        var assistant = Assert.Single(session.Messages, m => m.Role == ChatRole.Assistant);
        Assert.Contains("最终结论已生成", assistant.Text);
    }

    [Fact]
    public async Task Content_filter_error_carries_stable_error_kind()
    {
        var client = new FakeChatClient(new ChatResponse(new List<ChatMessage>
        {
            new(ChatRole.Assistant, "被拦截")
        })
        { FinishReason = ChatFinishReason.ContentFilter });
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            Array.Empty<IAgentTool>(), "sys", new AgentConfig { MaxToolIterations = 5, ContextLimit = 50 });

        var events = new List<AgentEvent>();
        await session.SendAsync("hi", new SyncProgress(events.Add));

        var error = Assert.Single(events, e => e.Kind == AgentEventKind.Error);
        Assert.Equal(AgentErrorKind.ContentFilter, error.ErrorKind);
        Assert.NotNull(error.InputTokens);
    }

    [Fact]
    public async Task Malformed_tool_call_ids_are_normalized_and_results_paired()
    {
        // 弱模型/流式解析异常的真实形态：重复 id（c1 两次）+ 空 id。下一轮请求前必须规范化，
        // 否则服务端会因孤儿/重复 tool_call id 整单拒绝。
        var dup1 = new FunctionCallContent("c1", "echo", new Dictionary<string, object?> { ["x"] = "1" });
        var dup2 = new FunctionCallContent("c1", "echo", new Dictionary<string, object?> { ["x"] = "2" });
        var empty = new FunctionCallContent("", "echo", new Dictionary<string, object?> { ["x"] = "3" });
        var client = new FakeChatClient(new ChatResponse(new List<ChatMessage>
        {
            new(ChatRole.Assistant, new AIContent[] { dup1, dup2, empty })
        }));

        var tool = new FakeTool("echo", "pong");
        var config = new AgentConfig { MaxToolIterations = 5, ContextLimit = 50 };
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new[] { tool }, "sys", config);

        await session.SendAsync("hi", new SyncProgress(_ => { }));

        var callIds = session.Messages.SelectMany(m => m.Contents.OfType<FunctionCallContent>())
            .Select(c => c.CallId).ToList();
        Assert.True(callIds.All(id => !string.IsNullOrEmpty(id)), "空 id 应被合成为可配对的 id");
        Assert.Equal(callIds.Count, callIds.Distinct().Count());

        // 每个 call id 恰好一个结果：重复 id 的多余结果跟随重命名，空 id 由占位补齐
        var resultIds = session.Messages.SelectMany(m => m.Contents.OfType<FunctionResultContent>())
            .Select(r => r.CallId).ToList();
        Assert.Equal(callIds.OrderBy(x => x), resultIds.OrderBy(x => x));
    }

    [Fact]
    public async Task Parallel_tool_cancel_keeps_completed_results()
    {
        // 并行只读取证中一路被取消：已成功完成的工具结果必须回填真实结果，而不是全部变成“已被取消”。
        var okCall = new FunctionCallContent("ok1", "fast_read", new Dictionary<string, object?>());
        var hangCall = new FunctionCallContent("hx1", "hang_read", new Dictionary<string, object?>());
        var client = new FakeChatClient(new ChatResponse(new List<ChatMessage>
        {
            new(ChatRole.Assistant, new AIContent[] { okCall, hangCall })
        }));

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var okTool = new FakeTool("fast_read", "pong", readOnly: true);
        var hangTool = new FakeTool("hang_read", null, readOnly: true, invoke: async ct =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        });
        var config = new AgentConfig { MaxToolIterations = 5, ContextLimit = 50 };
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            new IAgentTool[] { okTool, hangTool }, "sys", config);

        using var cts = new CancellationTokenSource();
        var send = session.SendAsync("hi", new SyncProgress(_ => { }), cts.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);

        var results = session.Messages.SelectMany(m => m.Contents.OfType<FunctionResultContent>()).ToList();
        var okResult = results.Single(r => r.CallId == "ok1");
        Assert.Contains("pong", okResult.Result?.ToString());
        var hangResult = results.Single(r => r.CallId == "hx1");
        Assert.Contains("已被取消", hangResult.Result?.ToString());
    }

    /// <summary>阻塞在模型调用上的客户端：用于确定性地制造“turn 进行中”窗口。</summary>
    private sealed class BlockingChatClient : IChatClient
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            _entered.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            return new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "ok") });
        }

        public Task Entered => _entered.Task;
        public void Release() => _release.TrySetResult();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            // 主循环走流式通道：在这里阻塞，制造“turn 进行中”窗口
            _entered.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, new AIContent[] { new TextContent("ok") });
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task SendAsync_rejects_concurrent_turn_and_recovers_after_finish()
    {
        // §4.2 重入保护：同一会话 turn 进行中再次 SendAsync 直接拒绝（历史是裸 List，不能并发写）
        var client = new BlockingChatClient();
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            Array.Empty<IAgentTool>(), "sys", new AgentConfig());

        var first = session.SendAsync("a", null);
        // 诊断：第一轮必须到达模型调用（否则失败并带出真实异常），避免无声挂死
        var winner = await Task.WhenAny(client.Entered, Task.Delay(TimeSpan.FromSeconds(10)));
        if (winner != client.Entered)
            Assert.Fail(first.IsFaulted
                ? "第一轮在到达模型调用前抛出: " + first.Exception!.GetBaseException()
                : "第一轮 10 秒内未到达模型调用（疑似卡在前置步骤）");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => session.SendAsync("b", null));
        Assert.Contains("并发", ex.Message);

        client.Release();
        await first.WaitAsync(TimeSpan.FromSeconds(10));   // 第一轮正常收尾，重入闸复位

        // 收尾后可再次发送（闸复位）
        var second = session.SendAsync("c", null);
        await second.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, session.Messages.Count(m => m.Role == ChatRole.User));   // 被拒的 "b" 未入历史
    }

    [Fact]
    public async Task Worklog_records_successful_mutating_tool_turn()
    {
        var dir = Path.Combine(Path.GetTempPath(), "litssh-worklog-session-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = WorkLogStore.TryCreate(
                new AgentWorkLogConfig { Enabled = true, Dir = dir }, dir, null, scopeByOwner: false)!;
            var call = new FunctionCallContent("c1", "ssh_execute_command",
                new Dictionary<string, object?> { ["serverId"] = "web01", ["command"] = "uptime" });
            var client = new FakeChatClient(
                new ChatResponse(new List<ChatMessage>
                {
                    new(ChatRole.Assistant, new AIContent[] { call })
                }),
                new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "完成") }));

            var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
                new[] { new FakeTool("ssh_execute_command", "ok") }, "sys", new AgentConfig(),
                workLog: store);

            await session.SendAsync("执行 uptime", null);

            var path = store.GetDailyPath(DateTime.Now);
            Assert.True(File.Exists(path));
            var text = await File.ReadAllTextAsync(path);
            Assert.Contains("ssh_execute_command", text);
            Assert.Contains("ssh:web01", text);
            Assert.Contains("uptime", text);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
        }
    }
    [Fact]
    public async Task Steering_provider_injects_user_message_at_next_checkpoint()
    {
        var client = new FakeChatClient(
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "first") }),
            new ChatResponse(new List<ChatMessage> { new(ChatRole.Assistant, "after steer") }));
        var session = new AgentSession(client, new AgentProviderConfig { Model = "m", ApiKey = "k" },
            Array.Empty<IAgentTool>(), "sys", new AgentConfig());

        var calls = 0;
        session.SetSteeringProvider(_ => Task.FromResult<IReadOnlyList<string>?>(
            calls++ == 1 ? new[] { "补充：只看只读信息" } : null));

        var events = new List<AgentEvent>();
        await session.SendAsync("hi", new SyncProgress(events.Add));

        Assert.Equal(2, client.Requests.Count);
        Assert.Contains(client.Requests[1], m =>
            m.Role == ChatRole.User &&
            m.Contents.OfType<TextContent>().Any(t => t.Text.Contains("补充：只看只读信息")));
        Assert.Contains(events, e => e.Kind == AgentEventKind.UserSteering &&
                                    e.Text!.Contains("补充：只看只读信息"));
    }
}
