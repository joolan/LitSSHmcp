using LitSSHmcp.Agent.Scheduling;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Security;
using LitSSHmcp.Core.Services.Storage;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace LitSSHmcp.Agent;

/// <summary>一台 MCP 服务器的连接状态快照（供连接器列表展示：工具数 / 连接错误）。</summary>
public sealed record McpHostStatus(string ServerId, string Name, bool Builtin, bool Connected, int ToolCount, string? Error);

/// <summary>
/// 一次运行中的 AI 运维助手：持有 MCP 工具宿主 + 对话会话 + 可选的长期记忆。调用方负责在切换配置/关闭时 Dispose。
/// **MCP 宿主与工具装配只做一次**；切换会话/切换模型用 <see cref="ResetSession"/> 仅重建对话会话，不重连 MCP。
/// </summary>
public sealed class AgentRuntime : IAsyncDisposable
{
    /// <summary>本次运行持有的全部 MCP 宿主（内置 + 启用的外部，按连接顺序）。</summary>
    public IReadOnlyList<McpToolHost> Hosts { get; }
    public AgentSession Session { get; private set; }
    public AgentProviderConfig Provider { get; private set; }
    public AgentMemoryService? Memory { get; }
    public IFleetPlanStore FleetPlans { get; }
    public string FleetPlanOwnerKey { get; }
    public long? FleetPlanSessionId { get; }
    public int ToolCount => Session.ToolCount;

    /// <summary>运行中用户补充指令提供器；在模型调用/工具轮次之间消费。</summary>
    public Func<CancellationToken, Task<IReadOnlyList<string>?>>? SteeringProvider { get; set; }

    /// <summary>
    /// 本次运行装配的工作区主根（会话目录或共享工作区），由 <see cref="StartAsync"/> 赋值。
    /// 调用方（App）据此判断切换会话后是否需要重建运行时——工作区根在装配期烧进工具与提示词，运行中不可变。
    /// </summary>
    public string WorkspaceRoot { get; private set; } = string.Empty;

    /// <summary>启用但未能连接的外部 MCP（名称 + 原因）；为空=全部正常。</summary>
    public IReadOnlyList<string> McpWarnings { get; }

    /// <summary>长期记忆被禁用的原因（已启用但配置不全/初始化失败时非空；未启用时为 null）。</summary>
    public string? MemoryDisabledReason { get; }

    /// <summary>各 MCP 服务器的连接状态（内置 + 启用的外部，按配置顺序；停用的不列出）。</summary>
    public IReadOnlyList<McpHostStatus> McpHostStatuses { get; }

    /// <summary>本次会话实际暴露的 MCP 工具能力域（供 UI 技能选择器判定可用性）。</summary>
    public IReadOnlySet<string> AvailableGroups =>
        _baseTools.Select(t => t.ToolGroup).Where(g => g is not null).Select(g => g!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// UI/管理员专用本地工具：保留在宿主工具集中供侧栏调用，但不暴露给模型，降低工具选择和注意力成本。
    /// </summary>
    private static readonly IReadOnlySet<string> ModelHiddenLocalTools = LocalToolCatalog.HiddenFromModel;

    /// <summary>测试/一致性守门用：模型不可见的本地工具集合。</summary>
    internal static IReadOnlySet<string> ModelHiddenLocalToolNames => ModelHiddenLocalTools;

    private readonly AgentConfig _config;
    private string _prompt;
    private readonly Func<IEnumerable<string>?, AgentPromptContext?, string> _promptBuilder;
    private readonly string? _readOnlyNote;
    private readonly List<IAgentTool> _baseTools;
    private readonly List<IAgentTool> _subTools;
    private readonly IAgentTool? _roundNotifier;
    private readonly Action<IReadOnlyList<PlanItem>>? _onPlan;
    private readonly AgentSession.ToolLimitContinuation? _toolLimitContinuation;
    private readonly string? _initialWorkingMemoryJson;
    private readonly Func<string, IReadOnlyCollection<string>?, CancellationToken, Task<string?>>? _recall;
    private readonly Func<string, CancellationToken, Task<AssetGraphContextResult?>>? _graphContext;
    private readonly string? _assetGraph;
    private readonly SpillStore? _spill;
    private readonly WorkLogStore? _workLog;
    private List<string> _activeSkillIds = new();
    private AgentPromptContext? _activeAgent;
    private bool _planMode;
    private IReadOnlyDictionary<string, AgentToolPolicy>? _toolPolicy;
    private readonly McpHostLease? _builtinHostLease;

    private const string ReadOnlyNote =
        "\n\n【只读模式（全局配置）】仅可调用只读工具；禁止任何写操作（命令/SQL/文件写入/重启等）。"
        + "允许调用 ssh_snapshot_refresh / topology_discover 刷新本地快照与拓扑缓存（远端仅执行固定只读命令，不改远端系统）。"
        + "如用户要求写操作，说明当前处于只读模式并给出替代建议。";

    private AgentRuntime(
        IReadOnlyList<McpToolHost> hosts,
        IReadOnlyList<string> mcpWarnings,
        IReadOnlyList<McpHostStatus> mcpHostStatuses,
        AgentProviderConfig provider,
        AgentMemoryService? memory,
        IFleetPlanStore fleetPlans,
        string fleetPlanOwnerKey,
        long? fleetPlanSessionId,
        string? memoryDisabledReason,
        AgentConfig config,
        Func<IEnumerable<string>?, AgentPromptContext?, string> promptBuilder,
        AgentPromptContext? initialAgent,
        List<IAgentTool> baseTools,
        List<IAgentTool> subTools,
        IAgentTool? roundNotifier,
        Action<IReadOnlyList<PlanItem>>? onPlan,
        Func<string, IReadOnlyCollection<string>?, CancellationToken, Task<string?>>? recall,
        Func<string, CancellationToken, Task<AssetGraphContextResult?>>? graphContext,
        SpillStore? spill,
        WorkLogStore? workLog,
        IEnumerable<ChatMessage>? history,
        string? assetGraph = null,
        AgentSession.ToolLimitContinuation? toolLimitContinuation = null,
        string? workingMemoryJson = null,
        McpHostLease? builtinHostLease = null)
    {
        Hosts = hosts;
        _builtinHostLease = builtinHostLease;
        McpWarnings = mcpWarnings;
        McpHostStatuses = mcpHostStatuses;
        Provider = provider;
        Memory = memory;
        FleetPlans = fleetPlans;
        FleetPlanOwnerKey = fleetPlanOwnerKey;
        FleetPlanSessionId = fleetPlanSessionId;
        MemoryDisabledReason = memoryDisabledReason;
        _config = config;
        _readOnlyNote = config.ReadOnly ? ReadOnlyNote : null;
        _promptBuilder = promptBuilder;
        _activeAgent = initialAgent;
        _prompt = ApplyReadOnlyNote(promptBuilder(null, initialAgent));
        _baseTools = baseTools;
        _subTools = subTools;
        _roundNotifier = roundNotifier;
        _onPlan = onPlan;
        _toolLimitContinuation = toolLimitContinuation;
        _initialWorkingMemoryJson = workingMemoryJson;
        _recall = recall;
        _graphContext = graphContext;
        _assetGraph = assetGraph;
        _spill = spill;
        _workLog = workLog;
        Session = BuildSession(provider, history);
    }

    /// <summary>当前是否处于计划模式（计划模式下只暴露只读工具）。</summary>
    public bool PlanMode => _planMode;

    /// <summary>可配置审批策略的 MCP 工具目录（供「工具审批策略」窗口）。</summary>
    public IReadOnlyList<ToolPolicyItem> ToolCatalog =>
        _baseTools.Where(t => t.ToolGroup is not null)
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .Select(t => new ToolPolicyItem(t.Name, t.ToolGroup!, t.ReadOnly, t.Destructive))
            .ToList();

    /// <summary>设置工具级审批策略（会话级，Agent 层）并应用到当前会话。</summary>
    public void SetToolPolicy(IReadOnlyDictionary<string, AgentToolPolicy>? policy)
    {
        _toolPolicy = policy;
        Session.SetToolPolicy(policy);
    }

    private AgentHookPolicy? _hookPolicy;

    /// <summary>设置外置确定性 Hook 策略（对当前与后续重建的会话生效）。</summary>
    public void SetHooks(AgentHookPolicy? policy)
    {
        _hookPolicy = policy;
        Session.SetHooks(policy);
    }

    /// <summary>从外置文件加载 Hook 策略并应用；版本不兼容/JSON 非法时抛异常。</summary>
    public void SetHookFile(string path) => SetHooks(AgentHookPolicy.LoadFromFile(path));

    private string ApplyReadOnlyNote(string prompt) => _readOnlyNote is null ? prompt : prompt + _readOnlyNote;

    private string BuildPrompt() =>
        ApplyReadOnlyNote(_promptBuilder(_activeSkillIds.Count == 0 ? null : _activeSkillIds, _activeAgent));

    /// <summary>
    /// 切换激活技能：重算系统提示并就地替换当前会话的第一条 System 消息（不重连 MCP、不丢历史）。
    /// 应在会话空闲时调用。
    /// </summary>
    public void SetActiveSkills(IEnumerable<string>? activeSkillIds)
    {
        _activeSkillIds = activeSkillIds?.ToList() ?? new();
        _prompt = BuildPrompt();
        Session.SetSystemPrompt(_prompt);
    }

    /// <summary>
    /// 切换当前智能体（缓存友好）：智能体段位于系统提示词**最末尾**，切换只使尾部前缀缓存失效，
    /// 其前的稳定前缀（基础约定/技能/MCP 说明）保持命中。不改工具集、不重连 MCP、不丢历史。
    /// </summary>
    public void SetActiveAgent(AgentPromptContext? agent)
    {
        _activeAgent = agent;
        _prompt = BuildPrompt();
        Session.SetSystemPrompt(_prompt);
    }

    /// <summary>
    /// 切换计划模式（缓存友好）：**不改系统提示、不改工具集**，仅在会话上设一个运行期标志——
    /// 每轮把"计划模式"提示附在用户消息尾部，并在调用前拦截写工具。因此切换不会使 prompt 前缀缓存失效。
    /// </summary>
    public void SetPlanMode(bool planMode)
    {
        if (_planMode == planMode)
            return;
        _planMode = planMode;
        Session.SetPlanMode(planMode);
    }

    /// <summary>宿主机（桌面/Web 面板）直接调用当前会话工具；不写对话历史。</summary>
    public Task<object?> InvokeHostToolAsync(string toolName, IDictionary<string, object?>? arguments,
        CancellationToken ct = default) => Session.InvokeHostToolAsync(toolName, arguments, ct);

    /// <summary>
    /// 宿主侧栏/任务面板专用：绕过会话级工具 profile/分组裁剪，直接调用内置 MCP 暴露的工具。
    /// 典型用途：查看/取消本会话或同用户其他会话启动的 job；服务端授权/全局开关仍照常生效。
    /// </summary>
    public async Task<object?> InvokeBuiltinToolAsync(string toolName, IDictionary<string, object?>? arguments,
        CancellationToken ct = default)
    {
        var host = Hosts.FirstOrDefault(h => h.Tools.Any(t =>
            string.Equals(t.Name, toolName, StringComparison.Ordinal)));
        var tool = host?.Tools.FirstOrDefault(t =>
            string.Equals(t.Name, toolName, StringComparison.Ordinal));
        if (tool is null)
            return $"(内置 MCP 未提供工具: {toolName})";

        return await tool.InvokeAsync(
            new AIFunctionArguments(arguments ?? new Dictionary<string, object?>()), ct);
    }

    /// <summary>用当前配置与工具重新构建对话会话（仅换历史/模型，不重连 MCP）。</summary>
    public void ResetSession(AgentProviderConfig provider, IEnumerable<ChatMessage>? history)
    {
        Provider = provider;
        Session = BuildSession(provider, history);
    }

    /// <summary>构建对话会话。计划模式不改变工具集（保持前缀稳定），只设置运行期标志。</summary>
    private AgentSession BuildSession(AgentProviderConfig provider, IEnumerable<ChatMessage>? history)
    {
        var client = ChatClientFactory.Create(provider);
        var tools = new List<IAgentTool>(_baseTools);
        AgentSession? session = null;

        // 批量只读查询：把内置只读目标工具扇出到多台；策略检查延迟到调用时读取当前会话策略。
        IAgentTool? fleetTool = null;
        if (ToolProfileFilter.AllowsLocal(FleetTools.ToolName, _config.Profile))
        {
            fleetTool = FleetTools.Create(_baseTools, name => session?.IsDenied(name) ?? false);
            if (fleetTool is not null)
                tools.Add(fleetTool);
        }

        Func<long, long, bool>? budgetCheck = null;
        SessionCostBudget? budget = null;
        var limit = _config.Budget?.MaxSessionCost ?? 0;
        var inputPrice = provider.InputPricePerMTok;
        var outputPrice = provider.OutputPricePerMTok;
        if (limit > 0 && (inputPrice > 0 || outputPrice > 0))
        {
            budget = new SessionCostBudget(limit, inputPrice, outputPrice);
            budgetCheck = (_, _) => budget.Check();
        }

        if (_config.EnableSubAgent && ToolProfileFilter.AllowsLocal(SubAgents.ToolName, _config.Profile))
        {
            var subAgentTools = _subTools.ToList();
            if (fleetTool is not null)
                subAgentTools.Add(fleetTool);
            tools.Add(SubAgents.Create(client, provider, _config, subAgentTools, _readOnlyNote, _spill,
                onUsage: (input, output) => session?.AddChildUsage(input, output),
                budgetCheck: budgetCheck,
                onUsageDelta: budget is null ? null : budget.Add,
                toolPolicyProvider: () => _toolPolicy,
                planModeProvider: () => _planMode));
        }
        IReadOnlyList<PlanItem> latestPlan = Array.Empty<PlanItem>();
        if (_onPlan is not null && ToolProfileFilter.AllowsLocal("update_plan", _config.Profile))
        {
            tools.Add(PlanTools.Create(items =>
            {
                latestPlan = items;
                _onPlan(items);
            }));
        }

        // 会话级工具目录（由 mcp_usage_guide 升级）：只从本次会话真实注册的工具生成。
        // local_shell 等由配置开关控制的工具未启用时根本不在 tools 里，自然不会进目录。
        // 旧 guide 对主助手模型隐藏（宿主仍可调用、外部 MCP 客户端不受影响），避免两套目录并存。
        var hiddenForModel = new HashSet<string>(ModelHiddenLocalTools, StringComparer.Ordinal)
        {
            "mcp_usage_guide"
        };
        tools.Add(ToolCatalogTool.Create(tools, hiddenForModel));

        session = new AgentSession(client, provider, tools, _prompt, _config, history, _recall, _spill,
            roundNotifier: _roundNotifier, graphContext: _graphContext, budgetCheck: budgetCheck,
            onUsageDelta: budget is null ? null : budget.Add, workLog: _workLog, assetGraph: _assetGraph,
            workingMemoryJson: Session?.WorkingMemory.ExportJson() ?? _initialWorkingMemoryJson,
            modelHiddenTools: hiddenForModel);
        session.SetToolPolicy(_toolPolicy);
        if (_hookPolicy is not null)
            session.SetHooks(_hookPolicy);
        session.SetPlanMode(_planMode);
        session.SetPlanProvider(() => latestPlan);
        session.SetToolLimitContinuation(_toolLimitContinuation);
        return session;
    }

    /// <summary>
    /// 连接 MCP 服务器、装配工具与系统提示、构建对话会话（含可选长期记忆）。
    /// <paramref name="sessionWorkspaceDir"/>：本会话工作目录（需求 D；空=共享工作区，现状行为）；
    /// <paramref name="ownerUserId"/>：会话归属用户，随宿主 spawn 注入 MCP 子进程做审计归因（D1，空=local）。
    /// <paramref name="ownerRole"/>：会话用户角色（Web 注入 admin/user），供子进程判断能否查看全局历史/会话。
    /// <paramref name="scopeSpillByOwner"/>：大结果落盘按 owner 子目录隔离（Web 多用户必开；桌面默认关闭）。
    /// <paramref name="scopeMemoryByOwner"/>：长期记忆按 owner/scope 隔离（Web 多用户必开；桌面默认关闭）。
    /// </summary>
    public static async Task<AgentRuntime> StartAsync(
        AgentConfig config,
        AgentProviderConfig provider,
        string? bundledSkillsDir,
        IEnumerable<ChatMessage>? history = null,
        Action<IReadOnlyList<PlanItem>>? onPlan = null,
        IReadOnlyCollection<string>? activeSkillIds = null,
        bool planMode = false,
        AgentPromptContext? activeAgent = null,
        CancellationToken ct = default,
        IEnumerable<IAgentTool>? extraTools = null,
        string? assetGraph = null,
        string? sessionWorkspaceDir = null,
        string? ownerUserId = null,
        IReadOnlyCollection<string>? enabledMcpIds = null,
        string? ownerUsername = null,
        string? ownerRole = null,
        bool scopeSpillByOwner = false,
        bool scopeMemoryByOwner = false,
        bool enableWorkLog = true,
        long? sessionId = null,
        IFleetPlanStore? fleetPlanStore = null,
        AgentSession.ToolLimitContinuation? toolLimitContinuation = null,
        string? workingMemoryJson = null,
        bool shareBuiltinHost = false,
        int configGeneration = 0)
    {
        // D8 启用层：会话级连接器子集只在全局启用集合内收窄（null=继承全局默认集合；全局停用恒出局）
        var servers = McpSubsetPolicy.EffectiveServers(AgentMcpServerConfig.Normalize(config.McpServers), enabledMcpIds);
        var builtin = servers.FirstOrDefault(s => s.Builtin);
        var hosts = new List<McpToolHost>();
        var externalHosts = new List<(AgentMcpServerConfig Server, McpToolHost Host)>();
        var mcpWarnings = new List<string>();
        var infoById = new Dictionary<string, ExternalMcpServerInfo>(StringComparer.Ordinal);
        var serverInstructions = new List<string>();
        McpToolHost? builtinHost = null;
        McpToolHost? builtinConnecting = null;
        Task? builtinConnectTask = null;
        McpHostLease? builtinLease = null;
        Task<McpHostLease>? builtinLeaseTask = null;

        try
        {
            // 1) 内置 LitSSH MCP：默认启用；停用则**跳过 exe 解析**（缺 exe 不再导致整个助手不可用）
            //    与外部 MCP 并行连接：内置常见 1~2s，外部服务器可能更慢，串行会叠加首开时间。
            if (builtin is { Enabled: true })
            {
                var launch = AgentPaths.ResolveLaunch(config.McpServerPath)
                    ?? throw new InvalidOperationException(
                        "未找到 MCP 服务器(LitSSHmcp.McpServer.exe): 请将服务器放到 App 的 mcp/ 目录, 或在「AI 助手设置」中指定路径。");
                // 归因身份与会话工作目录都由宿主 spawn 时注入（评估报告 D1 / §10.A.5、需求 D / §5.3.1），子进程不自行决定；
                // ownerUsername/ownerRole 供子进程匹配授权矩阵与数据可见范围（M3-4 / P0-2，仅 Web 宿主注入）
                if (shareBuiltinHost)
                {
                    // 进程级宿主池：相同身份 + 工作目录 + 配置代际复用已连接子进程（约省 1.5s）。
                    var key = McpBuiltinHostPool.CreateKey(launch, ownerUserId, sessionWorkspaceDir,
                        ownerUsername, ownerRole, configGeneration);
                    builtinLeaseTask = McpBuiltinHostPool.AcquireAsync(key, launch, ct);
                }
                else
                {
                    builtinConnecting = McpToolHost.ForBuiltin(launch, ownerUserId, sessionWorkspaceDir, ownerUsername, ownerRole);
                    builtinConnectTask = builtinConnecting.ConnectAsync(ct);
                }
            }

            // 2) 外部 MCP：并行连接 + 单台 10 秒超时；单个失败只降级为警告（不阻断会话启动）
            var externalServers = servers.Where(s => s is { Builtin: false, Enabled: true }).ToArray();
            if (externalServers.Length > 0)
            {
                var externalResults = await Task.WhenAll(
                    externalServers.Select(server => ConnectExternalMcpAsync(server, ct))).ConfigureAwait(false);

                foreach (var result in externalResults)
                {
                    if (result.Host is not null)
                    {
                        hosts.Add(result.Host);
                        externalHosts.Add((result.Server, result.Host));
                        if (!string.IsNullOrWhiteSpace(result.Host.ServerInstructions))
                            serverInstructions.Add($"[{result.Server.Name}] {result.Host.ServerInstructions!.Trim()}");
                    }
                    else
                    {
                        var error = result.Error ?? "连接失败";
                        mcpWarnings.Add($"{result.Server.Name}: {error}");
                        infoById[result.Server.Id] = new ExternalMcpServerInfo(
                            result.Server.Name, 0, Array.Empty<string>(), error);
                    }
                }
            }

            // 内置连接失败仍按原语义抛错（外部已连上的 host 由下方 catch 统一释放）
            if (builtinLeaseTask is not null)
            {
                builtinLease = await builtinLeaseTask.ConfigureAwait(false);
                builtinHost = builtinLease.Host;
                hosts.Add(builtinHost);
                if (!string.IsNullOrWhiteSpace(builtinHost.ServerInstructions))
                    serverInstructions.Add(builtinHost.ServerInstructions!.Trim());
            }
            else if (builtinConnectTask is not null && builtinConnecting is not null)
            {
                try
                {
                    await builtinConnectTask.ConfigureAwait(false);
                }
                catch
                {
                    await builtinConnecting.DisposeAsync();
                    throw;
                }

                builtinHost = builtinConnecting;
                hosts.Add(builtinConnecting);
                if (!string.IsNullOrWhiteSpace(builtinConnecting.ServerInstructions))
                    serverInstructions.Add(builtinConnecting.ServerInstructions!.Trim());
            }

            ct.ThrowIfCancellationRequested();
        }
        catch
        {
            // 池化内置宿主只归还租约；未池化宿主仍需显式关停。
            if (builtinLeaseTask is not null && builtinLease is null)
            {
                try { builtinLease = await builtinLeaseTask; } catch { /* 连接失败无需释放 */ }
            }
            if (builtinLease is not null)
            {
                hosts.Remove(builtinLease.Host);
                try { await builtinLease.DisposeAsync(); } catch { /* 忽略归还失败 */ }
                builtinLease = null;
            }

            // 内置连接可能在外部连接期间仍在进行：先等它结束再释放，避免子进程泄漏。
            if (builtinConnecting is not null && !hosts.Contains(builtinConnecting))
            {
                if (builtinConnectTask is not null)
                {
                    try { await builtinConnectTask; } catch { /* 失败已在主流程处理 */ }
                }
                try { await builtinConnecting.DisposeAsync(); } catch { /* 忽略关停失败 */ }
            }

            foreach (var h in hosts)
            {
                try { await h.DisposeAsync(); } catch { /* 忽略关停失败 */ }
            }
            throw;
        }

        // 工具装配：内置在前（工具名原样保留），外部按重名冲突加服务器前缀
        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        var builtinTools = new List<IAgentTool>();
        // 内部轮次通知工具：在 ToolFilter 过滤前单独捕获引用（过滤后模型不可见，但会话仍可程序化调用）
        McpClientTool? roundTool = builtinHost?.Tools.FirstOrDefault(t => t.Name == ToolFilter.InternalRoundTool);
        IAgentTool? roundNotifier = roundTool is null ? null : new McpAgentTool(roundTool);
        if (builtinHost is not null)
        {
            foreach (var tool in ToolFilter.Apply(builtinHost.Tools, config, allowLocalCacheProbes: true))
                builtinTools.Add(new McpAgentTool(tool, config.CompactToolDescriptions));
        }
        // 会话 profile 先裁剪远程工具；后续技能索引/能力边界/Graph-RAG 都基于裁剪后的工具集。
        builtinTools = builtinTools.Where(t => ToolProfileFilter.AllowsRemote(t, config.Profile)).ToList();
        usedNames = new HashSet<string>(builtinTools.Select(t => t.Name), StringComparer.Ordinal);

        // mcp_usage_guide 按本次会话实际暴露的工具裁剪返回内容（profile/只读/分组过滤后的结果），
        // 避免模型看到“已不可用”的路由。工具声明/参数不变，只在调用结果上后处理。
        if (builtinHost is not null)
        {
            var allBuiltinNames = builtinHost.Tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            var allowedBuiltinNames = builtinTools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            builtinTools = builtinTools
                .Select(t => string.Equals(t.Name, "mcp_usage_guide", StringComparison.Ordinal)
                    ? new GuideFilterTool(t, allBuiltinNames, allowedBuiltinNames)
                    : t)
                .ToList();
        }

        // Graph-RAG：仅在内置 topology 工具存在时启用；每次发送前自动解析资产并拉 1 跳邻域。
        var graphContext = AssetGraphContextProvider.Create(
            builtinTools.FirstOrDefault(t => string.Equals(t.Name, "topology_query", StringComparison.Ordinal)),
            assetGraph);

        var mcpTools = new List<IAgentTool>(builtinTools);
        foreach (var (server, host) in externalHosts)
        {
            var renamed = new List<string>();
            var count = 0;
            foreach (var tool in ToolFilter.Apply(host.Tools, config))
            {
                if (!ToolProfileFilter.AllowsRemote(
                        new McpAgentTool(tool, config.CompactToolDescriptions), config.Profile))
                    continue;

                var name = tool.Name;
                if (!usedNames.Add(name))
                {
                    name = PrefixToolName(server.Id, tool.Name, usedNames);
                    renamed.Add($"`{name}` → 原名 `{tool.Name}`");
                }
                count++;
                mcpTools.Add(new McpAgentTool(tool, config.CompactToolDescriptions, name));
            }
            infoById[server.Id] = new ExternalMcpServerInfo(server.Name, count, renamed, null);
        }

        // 外部 MCP 摘要按配置顺序（含连接失败的），供系统提示渲染
        var externalInfos = servers
            .Where(s => s is { Builtin: false, Enabled: true })
            .Select(s => infoById.TryGetValue(s.Id, out var info) ? info : null)
            .Where(info => info is not null)
            .Select(info => info!)
            .ToList();

        // 本次会话实际暴露的**内置** MCP 工具域（经服务端分组 + Agent 只读/分组 两层过滤后的交集），注入系统提示做"能力边界"护栏；
        // 外部 MCP 工具不计入（其分组由第三方自定，且可能被重名改写）。
        var availableGroups = builtinTools
            .Select(t => t.ToolGroup)
            .Where(g => g is not null)
            .Select(g => g!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var serverInstructionsText = serverInstructions.Count == 0 ? null : string.Join("\n\n", serverInstructions);

        // 两层工作区（需求 D）：共享工作区恒在；会话分配独立目录时主根=会话目录（产出落会话），
        // 共享根经 WorkspaceTools 的 shared/ 前缀继续可达（资产档案/脚本库不被割裂）。
        var sharedRoot = WorkspaceTools.ResolveDir(config.WorkspaceDir);
        var sessionRoot = string.IsNullOrWhiteSpace(sessionWorkspaceDir)
            ? null
            : Path.GetFullPath(sessionWorkspaceDir);
        var workspaceRoot = sessionRoot ?? sharedRoot;
        var isAdmin = string.Equals(ownerRole, HostEnv.AdminRole, StringComparison.OrdinalIgnoreCase);
        var sharedWritable = ownerRole is null || isAdmin;
        var workspaceTools = WorkspaceTools.Create(workspaceRoot, sessionRoot is null ? null : sharedRoot,
            sharedWritable).ToList();
        // P0-1/P0-2 本地 Harness 原语：工作区级检索与精确补丁编辑。
        var searchTools = SearchTools.Create(workspaceRoot, sessionRoot is null ? null : sharedRoot);
        var editTools = new[] { EditTools.Create(workspaceRoot, sessionRoot is null ? null : sharedRoot, sharedWritable) };
        // 桌面端工作日志恒落在共享工作区（不随会话目录删除/清扫），Web 端由宿主显式关闭。
        var workLog = enableWorkLog
            ? WorkLogStore.TryCreate(config.WorkLog ?? new AgentWorkLogConfig(), sharedRoot, ownerUserId,
                scopeByOwner: false)
            : null;
        // 工作日志路径（系统提示用）：会话模式写共享区，单根模式写根目录；日期取会话启动日，保持提示词稳定。
        var workLogRoot = sessionRoot is null ? WorkLogStore.DirName : $"{WorkspaceTools.SharedPrefix}{WorkLogStore.DirName}";
        var workLogDate = DateTime.Now;
        var workLogPath = workLog is null
            ? null
            : $"{workLogRoot}/{workLogDate:yyyy}/{workLogDate:yyyy-MM-dd}.md";
        var skillsDir = SkillRegistry.ResolveDir(config.SkillsDir, bundledSkillsDir);
        var skillTools = skillsDir is null
            ? new List<IAgentTool>()
            : SkillTools.Create(skillsDir, availableGroups).ToList();

        var spill = TryCreateSpill(config, ownerUserId, scopeSpillByOwner);
        var spillTools = spill is null
            ? new List<IAgentTool>()
            : SpillTools.Create(spill, ToolResultBudget.ResolveSpillRead(config.ToolResultMaxChars)).ToList();

        // 记忆先于工具装配：memory != null 时注册 ops_memory_*（否则不暴露，提示词同步不注入该段）
        var (memory, memoryDisabledReason) = await TryCreateMemoryAsync(config, provider, ownerUserId,
            scopeMemoryByOwner, isAdmin, ct, assetGraph).ConfigureAwait(false);
        var memoryTools = memory is null ? new List<IAgentTool>() : MemoryTools.Create(memory).ToList();
        var incidentTools = memory is null ? new List<IAgentTool>() : IncidentTools.Create(memory).ToList();
        // 诊断/变更报告契约：无记忆/只读模式下降级为“只生成报告、不落库”的只读工具。
        var diagnosisTool = DiagnosisTools.Create(config.ReadOnly ? null : memory);
        // 单一知识写入口：诊断/变更报告 + 可复用记忆；旧的 diagnosis/memory_write 仅保留为宿主兼容工具。
        var opsRecordTool = OpsRecordTools.Create(diagnosisTool,
            config.ReadOnly
                ? null
                : memoryTools.FirstOrDefault(t => string.Equals(t.Name, "ops_memory_write", StringComparison.Ordinal)));
        var diagnosisEnabled = ToolProfileFilter.AllowsLocal(OpsRecordTools.ToolName, config.Profile);
        // 洞察工具（时间线 + 资产画像）只在记忆启用时注册：无记忆时两者没有可读数据，避免默认工具面冗余。
        IAgentTool? insightTool = null;
        if (memory is not null)
        {
            var timelineTool = TimelineTools.Create(memory.Store);
            var assetProfileTool = AssetProfileTools.Create(memory.Store,
                mcpTools.FirstOrDefault(t => string.Equals(t.Name, "topology_query", StringComparison.Ordinal)));
            insightTool = InsightTools.Create(timelineTool, assetProfileTool);
        }
        var fleetPlans = fleetPlanStore ??
                         (sessionId is null ? new MemoryFleetPlanStore() : new SqliteFleetPlanStore());
        AgentRuntime? fleetRuntime = null;
        Func<string, bool> fleetDenied = name => fleetRuntime?.Session.IsDenied(name) ?? false;
        var listServersTool = mcpTools.FirstOrDefault(t => string.Equals(t.Name, "ssh_list_servers",
            StringComparison.Ordinal));
        var fleetTargetsTool = FleetTargetTools.Create(listServersTool, fleetDenied);
        var fleetTargetsEnabled = fleetTargetsTool is not null &&
                                  ToolProfileFilter.AllowsLocal(FleetTargetTools.ToolName, config.Profile);
        var fleetChangeTool = FleetChangeTools.Create(
            mcpTools.FirstOrDefault(t => string.Equals(t.Name, "ssh_execute_fleet", StringComparison.Ordinal)),
            mcpTools.FirstOrDefault(t => string.Equals(t.Name, "ssh_test_connection", StringComparison.Ordinal)),
            fleetPlans, ownerUserId ?? "local", sessionId, listServersTool, fleetDenied);
        var fleetChangeEnabled = fleetChangeTool is not null &&
                                 ToolProfileFilter.AllowsLocal(FleetChangeTools.ToolName, config.Profile);
        // 批量执行工具只作为 fleet_change 的底层能力，不直接暴露给模型，强制走 plan/canary/apply/rollback。
        if (fleetChangeTool is not null)
            mcpTools = mcpTools
                .Where(t => !string.Equals(t.Name, "ssh_execute_fleet", StringComparison.Ordinal))
                .ToList();
        // 脚本复用登记（写 MANIFEST + 可选同步记忆）：台账恒在共享区（D6 scripts/ 留共享，不随会话割裂）
        var scriptTools = ScriptTools.Create(sharedRoot, memory, sharedWritable).ToList();
        var recallSessionId = sessionId?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Func<string, IReadOnlyCollection<string>?, CancellationToken, Task<string?>>? recall =
            memory is null
                ? null
                : (query, assetIds, token) => memory.RecallAsync(query, assetIds: assetIds, ct: token,
                    sessionId: recallSessionId);

        // 系统提示按"激活技能"动态构建（未选技能=仅注入索引）；切换技能时用同一定义重算。
        // 技能参考文件只列当前激活技能目录下的文件；索引模式不注入（避免把所有技能的 references 都塞进前缀）。
        Func<IEnumerable<string>?, AgentPromptContext?, string> promptBuilder = (activeSkills, agent) =>
        {
            var active = activeSkills?.ToList();
            var skillFiles = skillsDir is null || active is not { Count: > 0 }
                ? null
                : SkillRegistry.ListReferenceFiles(skillsDir, activeSkillIds: active);
            return SystemPromptBuilder.Build(
            serverInstructionsText,
            SkillRegistry.Load(config.SkillsDir, bundledSkillsDir, availableGroups, active),
            config.SystemPrompt,
            skillFiles: skillFiles,
            spillTools: spill is not null,
            subAgent: config.EnableSubAgent,
            responseStyle: config.ResponseStyle,
            availableGroups: availableGroups,
            agentName: agent?.Name,
            agentPrompt: agent?.SystemPrompt,
            agentStyle: agent?.ResponseStyle,
            skillsRoot: skillsDir,
            externalMcp: externalInfos,
            builtinMcpDisabled: builtin is not { Enabled: true },   // 全局停用或本会话子集排除（D8 例外：会话级整体关闭）
            memoryTools: memory is not null,
            scriptTools: scriptTools.Count > 0,
            assetGraph: availableGroups.Contains(ToolGroups.Topology) ? assetGraph : null,
            sessionWorkspaceDir: sessionRoot,
            sharedWorkspaceDir: sessionRoot is null ? null : sharedRoot,
            workLog: workLog is not null,
            workLogDir: workLog?.RootDir,
            workLogPath: workLogPath,
            workLogRoot: workLog is null ? null : workLogRoot,
            fleetTools: FleetTools.HasEligible(mcpTools),
            fleetChangeTools: fleetChangeEnabled,
            profileName: ToolProfileFilter.Display(config.Profile),
            diagnosisTools: diagnosisEnabled,
            insightTools: insightTool is not null,
            toolCatalogTools: true,
            availableToolNames: mcpTools.Select(t => t.Name)
                .Where(n => !string.Equals(n, "mcp_usage_guide", StringComparison.OrdinalIgnoreCase))
                .ToArray());
        };

        // 主代理基础工具 = MCP + 工作区文档 + 技能参考 + 落盘读取 + 记忆/脚本登记 + 宿主注入的本地工具（不含子代理/计划，它们依赖 client/回调，按会话构建）
        var baseTools = mcpTools.Concat(workspaceTools).Concat(searchTools).Concat(editTools)
            .Concat(skillTools).Concat(spillTools)
            .Concat(memoryTools).Concat(incidentTools)
            .Concat(diagnosisEnabled ? new[] { opsRecordTool } : Array.Empty<IAgentTool>())
            .Concat(insightTool is null ? Array.Empty<IAgentTool>() : new[] { insightTool })
            .Concat(fleetTargetsEnabled ? new[] { fleetTargetsTool! } : Array.Empty<IAgentTool>())
            .Concat(fleetChangeEnabled ? new[] { fleetChangeTool! } : Array.Empty<IAgentTool>())
            .Concat(scriptTools)
            .Concat(extraTools ?? Enumerable.Empty<IAgentTool>()).ToList();
        // 子代理硬只读闸（此前仅有系统提示词约束）：远程 MCP 工具只放行 ReadOnly 注解，
        // 或“只写本地缓存、远端仅固定只读命令”的安全探测白名单；本地 skill/spill 工具
        // 无远端副作用，保持放行。避免隔离子代理在用户不可见处执行写操作（含提示词注入诱发的路径）。
        var subTools = mcpTools.Where(ToolProfileFilter.IsProfileReadOnly)
            .Concat(searchTools).Concat(skillTools).Concat(spillTools).ToList();
        // profile 的本地工具白名单（远程工具已在上方按分组/只读裁剪）。
        baseTools = baseTools.Where(t => t.ToolGroup is not null ||
                                         ToolProfileFilter.AllowsLocal(t.Name, config.Profile)).ToList();
        subTools = subTools.Where(t => t.ToolGroup is not null ||
                                       ToolProfileFilter.AllowsLocal(t.Name, config.Profile)).ToList();
        // 全局只读：MCP 工具已由 ToolFilter 过滤，这里再过滤本地工具（写文档工具等），保证运行时工具集一次性恒定。
        // 放行“只写本地缓存、不改远端”的安全探测（快照刷新/拓扑发现）：
        // 这类工具注解是 ReadOnly=false（会写本地 snapshots.db / 拓扑缓存），但远端只执行固定只读命令，
        // 若在这里一并挡掉，只读巡检就只能读旧快照，无法刷新磁盘/拓扑数据。
        if (config.ReadOnly)
        {
            baseTools = baseTools.Where(ToolProfileFilter.IsProfileReadOnly).ToList();
            subTools = subTools.Where(ToolProfileFilter.IsProfileReadOnly).ToList();
        }

        // 连接器状态快照：内置 + 启用的外部（按配置顺序），供会话窗口「连接器」列表展示工具数/错误
        var hostStatuses = new List<McpHostStatus>();
        if (builtin is { Enabled: true } && builtinHost is not null)
        {
            var name = string.IsNullOrWhiteSpace(builtin.Name) ? "LitSSH MCP" : builtin.Name;
            hostStatuses.Add(new McpHostStatus(builtin.Id, name, true, true, builtinTools.Count, null));
        }
        foreach (var s in servers.Where(x => x is { Builtin: false, Enabled: true }))
        {
            if (infoById.TryGetValue(s.Id, out var info))
                hostStatuses.Add(new McpHostStatus(s.Id, s.Name, false, info.Error is null, info.ToolCount, info.Error));
        }

        var runtime = new AgentRuntime(hosts, mcpWarnings, hostStatuses, provider, memory, fleetPlans, ownerUserId ?? "local", sessionId, memoryDisabledReason, config, promptBuilder, activeAgent, baseTools, subTools, roundNotifier, onPlan, recall, graphContext, spill, workLog, history, assetGraph, toolLimitContinuation, workingMemoryJson, builtinLease);
        fleetRuntime = runtime;
        runtime.WorkspaceRoot = workspaceRoot;
        // P0-3 外置 Hook：工作区根 agent-hooks.json 存在时加载；版本/JSON 错误显式告警，不静默放行。
        var hookPolicyPath = Path.Combine(sharedRoot, AgentHookPolicy.DefaultFileName);
        if (File.Exists(hookPolicyPath))
        {
            try
            {
                runtime.SetHookFile(hookPolicyPath);
            }
            catch (Exception ex)
            {
                mcpWarnings.Add($"Hook 策略加载失败（未启用）: {ex.Message}");
            }
        }
        if (activeSkillIds is { Count: > 0 })
            runtime.SetActiveSkills(activeSkillIds);
        if (planMode)
            runtime.SetPlanMode(true);
        runtime.StartWorkspaceIndexing(workspaceRoot);
        if (sessionRoot is not null)
            runtime.StartWorkspaceIndexing(sharedRoot);   // 会话模式下共享区资产索引不丢
        return runtime;
    }

    private static SpillStore? TryCreateSpill(AgentConfig config, string? ownerUserId, bool scopeByOwner)
    {
        if (!config.SpillLargeToolResults)
            return null;
        try
        {
            var dir = string.IsNullOrWhiteSpace(config.SpillDir)
                ? ConfigPaths.SpillsDir
                : config.SpillDir;
            return new SpillStore(dir, config.SpillRetentionDays,
                scopeByOwner ? (string.IsNullOrWhiteSpace(ownerUserId) ? "local" : ownerUserId) : null);
        }
        catch
        {
            return null;   // 目录不可用则退回截断
        }
    }

    /// <summary>把一轮对话（用户+助手）加入长期记忆（无记忆时为空操作；按会话分桶、脱敏后入库）。</summary>
    /// <param name="assetIds">可选的资产归属快照；省略时从本轮工具调用 + 文本自动解析。</param>
    public async Task IndexTurnAsync(string? sessionId, string userText, string assistantText,
        CancellationToken ct = default, IReadOnlyList<string>? assetIds = null)
    {
        if (Memory is null)
            return;
        try
        {
            var content = MemoryQuality.PrepareRawContent(userText, assistantText);
            if (content is null)
                return;
            var assets = assetIds ?? ResolveTurnAssets(userText, assistantText);
            var source = RawSource(sessionId);
            await Memory.IndexAsync(source, content, ct,
                assets.Count == 0 ? null : string.Join(",", assets));
            await Memory.PruneRawAsync(source, RawKeepPerSource, ct);
            await MarkRecallOutcomeAsync(sessionId, userText, assistantText, ct);
        }
        catch
        {
            // 记忆写入失败不影响主流程
        }
    }

    /// <summary>
    /// 回合收尾时回填召回遥测：本轮回答是否引用了召回的 key；本轮用户输入是否在纠正上一轮结论。
    /// 后续可据此量化"召回有没有用"并自动调阈值/清噪声。全程尽力而为。
    /// </summary>
    private async Task MarkRecallOutcomeAsync(string? sessionId, string userText, string assistantText,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return;
        try
        {
            var logs = await Memory!.Store.ListRecentRecallLogsAsync(sessionId!, 2, ct);
            if (logs.Count == 0)
                return;
            await Memory.Store.MarkRecallOutcomeAsync(logs[0].Id,
                ContainsAnyKey(assistantText, logs[0].HitKeys), false, ct);
            // logs[1] 是上一轮召回；本轮用户输入即用户对上一轮结论的反馈。
            if (logs.Count > 1 && LooksLikeCorrection(userText))
                await Memory.Store.MarkRecallOutcomeAsync(logs[1].Id, false, true, ct);
        }
        catch
        {
            // 遥测失败不影响主流程
        }
    }

    private static bool ContainsAnyKey(string text, string hitKeys)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(hitKeys))
            return false;
        foreach (var key in hitKeys.Split(',',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (key.Length >= 3 && text.Contains(key, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static bool LooksLikeCorrection(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        foreach (var word in new[] { "不对", "错了", "不是这样", "搞错", "纠正", "别用", "不要按", "重新查", "不准确" })
            if (text.Contains(word, StringComparison.Ordinal))
                return true;
        return false;
    }

    /// <summary>后台索引一轮对话：不阻塞回合收尾；失败静默（记住内容已脱敏，写入失败不影响主流程）。</summary>
    public void IndexTurnInBackground(string? sessionId, string userText, string assistantText)
    {
        if (Memory is null)
            return;
        // 在主线程/调用线程同步取快照，避免下一轮工具调用清空 LastTurnAssetIds 后串到旧回合。
        var assets = ResolveTurnAssets(userText, assistantText);
        _ = Task.Run(() => IndexTurnAsync(sessionId, userText, assistantText, CancellationToken.None, assets));
    }

    /// <summary>
    /// 本轮记忆归属：优先用工具调用实际触达的资产（serverId/assetId/dataSourceId 等），
    /// 再补用户/助手文本里出现的资产；最多 5 个。
    /// </summary>
    private IReadOnlyList<string> ResolveTurnAssets(string userText, string assistantText)
    {
        var assets = new List<string>(AssetAttribution.MaxAssets);
        void AddRange(IEnumerable<string> ids)
        {
            foreach (var id in ids)
            {
                if (assets.Count >= AssetAttribution.MaxAssets)
                    return;
                if (!string.IsNullOrWhiteSpace(id) && !assets.Contains(id, StringComparer.OrdinalIgnoreCase))
                    assets.Add(id);
            }
        }

        if (Session is not null)
            AddRange(Session.LastTurnAssetIds);
        AddRange(AssetGraphContextProvider.ResolveSeeds(_assetGraph, userText));
        if (assets.Count == 0)
            AddRange(AssetGraphContextProvider.ResolveSeeds(_assetGraph, assistantText));
        return assets;
    }

    /// <summary>同一会话 raw 片段默认保留条数（agent.memory.rawKeepPerSource 未配置/非法时）。</summary>
    public const int DefaultRawKeepPerSource = 50;

    private int RawKeepPerSource =>
        _config.Memory?.RawKeepPerSource is > 0 ? _config.Memory.RawKeepPerSource : DefaultRawKeepPerSource;

    /// <summary>raw 记忆按会话分桶，避免所有会话共享一个全局上限。</summary>
    private static string RawSource(string? sessionId) =>
        string.IsNullOrWhiteSpace(sessionId) ? "会话" : "会话:" + sessionId.Trim();

    /// <summary>
    /// 尝试创建长期记忆服务。返回 (服务, 禁用原因)：
    /// 未启用 → (null, null)；已启用但配置不全/初始化失败 → (null, 原因)，由 UI 展示（不再静默）。
    /// </summary>
    private static async Task<(AgentMemoryService? Memory, string? Reason)> TryCreateMemoryAsync(
        AgentConfig config, AgentProviderConfig provider, string? ownerUserId, bool scopeByOwner, bool isAdmin,
        CancellationToken ct, string? assetGraph = null)
    {
        if (config.Memory?.Enabled != true)
            return (null, null);
        if (string.IsNullOrWhiteSpace(config.Memory.Model))
            return (null, "已启用但未填写 Embeddings 模型名");
        if (scopeByOwner && string.IsNullOrWhiteSpace(ownerUserId))
            return (null, "无法确定当前用户，已禁用长期记忆");
        try
        {
            var embedder = EmbeddingClientFactory.Create(config.Memory, provider.ApiKey);
            var access = scopeByOwner ? new MemoryAccessScope(ownerUserId!, isAdmin) : null;
            IChatClient? reranker = null;
            var rerankId = config.Memory.RerankProviderId?.Trim();
            if (!string.IsNullOrWhiteSpace(rerankId))
            {
                var rerankProvider = AgentProviderGroupConfig.Flatten(config.Providers)
                    .FirstOrDefault(p => string.Equals(p.Id, rerankId, StringComparison.Ordinal));
                if (rerankProvider is not null)
                {
                    try { reranker = ChatClientFactory.Create(rerankProvider); }
                    catch { /* 重排模型不可用时回退规则重排 */ }
                }
            }
            var memory = new AgentMemoryService(new AgentMemoryStore(null, access), embedder, config.Memory.TopK,
                config.Memory.RecallThreshold,
                config.Memory.Model, config.Memory.RecencyHalfLifeDays,
                config.Memory.MaxRecallChars, config.Memory.EmbeddingTimeoutSeconds, reranker,
                config.Memory.RecallRelativeMargin, AssetLabelMap.FromPrompt(assetGraph));
            await memory.InitializeAsync(ct).ConfigureAwait(false);
            // 维护是一次性幂等任务：每进程只调度一次并放到后台，不阻塞会话装配/切换
            //（此前每次装配 Runtime 都同步跑一遍蒸馏，单次 2~5 秒，切会话即可感知卡顿）。
            ScheduleMemoryMaintenance(memory, assetGraph);
            return (memory, null);
        }
        catch (Exception ex)
        {
            var msg = ex.Message.Length <= 120 ? ex.Message : ex.Message[..120] + "…";
            return (null, "Embeddings 初始化失败: " + msg);
        }
    }

    /// <summary>
    /// 启动时的一次性记忆维护，两步都幂等：
    /// 1) 旧 raw 资产归属回填（只处理 AttributionState 为空的条目）；
    /// 2) 已解决事件自动蒸馏成待确认经验草稿（DedupeKey 去重）。
    /// 任一失败都静默跳过，绝不让维护任务拖垮记忆初始化。
    /// 进程内只调度一次（后台执行）：维护不需要阻塞首开/切会话，且重复执行只是重复扫描。
    /// </summary>
    private static int _memoryMaintenanceScheduled;

    private static void ScheduleMemoryMaintenance(AgentMemoryService memory, string? assetGraph)
    {
        if (Interlocked.Exchange(ref _memoryMaintenanceScheduled, 1) != 0)
            return;
        _ = Task.Run(async () =>
        {
            try { await RunMemoryMaintenanceAsync(memory, assetGraph, CancellationToken.None).ConfigureAwait(false); }
            catch { /* 维护失败不影响记忆可用性；下次进程启动按幂等条件重试 */ }
        });
    }

    private static async Task RunMemoryMaintenanceAsync(AgentMemoryService memory, string? assetGraph,
        CancellationToken ct)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(assetGraph))
                await MemoryAssetBackfiller.RunAsync(memory.Store, assetGraph, ct).ConfigureAwait(false);
        }
        catch
        {
            // 回填失败不影响记忆可用性；下次启动会按幂等条件重试
        }
        try
        {
            await ExperienceDistiller.RunAsync(memory.Store, ct).ConfigureAwait(false);
        }
        catch
        {
            // 同上
        }
    }

    private void StartWorkspaceIndexing(string workspaceDir)
    {
        if (Memory is null)
            return;

        var indexer = new DocumentIndexer(Memory);
        _ = Task.Run(async () =>
        {
            try
            {
                await indexer.IndexAsync(workspaceDir);
            }
            catch
            {
                // 后台索引失败忽略；下次启动会按 hash 重试
            }
        });
    }

    /// <summary>外部工具与既有工具重名时加服务器前缀（冲突则再加序号），并登记到已用名集合。</summary>
    private static string PrefixToolName(string serverId, string toolName, HashSet<string> used)
    {
        var prefix = string.IsNullOrWhiteSpace(serverId) ? "mcp" : serverId.Trim();
        var candidate = $"{prefix}_{toolName}";
        for (var i = 2; used.Contains(candidate); i++)
            candidate = $"{prefix}_{toolName}_{i}";
        used.Add(candidate);
        return candidate;
    }

    private static string Shorten(string? message)
    {
        var text = (message ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
        if (text.Length == 0)
            text = "连接失败";
        return text.Length > 200 ? text[..200] + "…" : text;
    }

    private sealed record ExternalMcpConnectResult(AgentMcpServerConfig Server, McpToolHost? Host, string? Error);

    private const int ExternalMcpConnectTimeoutSeconds = 10;

    /// <summary>
    /// 外部 MCP 单台独立超时连接。弱网/断网时不等待每个服务器的默认长超时，
    /// 失败只记为该连接器未连接，不影响内置 MCP 与本地会话加载。
    /// </summary>
    private static async Task<ExternalMcpConnectResult> ConnectExternalMcpAsync(
        AgentMcpServerConfig server, CancellationToken ct)
    {
        McpToolHost? host = null;
        try
        {
            host = McpToolHost.Create(server);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(ExternalMcpConnectTimeoutSeconds));
            await host.ConnectAsync(timeout.Token);
            return new ExternalMcpConnectResult(server, host, null);
        }
        catch (Exception ex)
        {
            try { if (host is not null) await host.DisposeAsync(); } catch { /* 忽略关停失败 */ }
            return new ExternalMcpConnectResult(server, null, Shorten(ex.Message));
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in Hosts)
        {
            // 池化内置宿主由池统一管理，这里只归还租约。
            if (ReferenceEquals(host, _builtinHostLease?.Host))
                continue;
            try { await host.DisposeAsync(); } catch { /* 关停子进程失败忽略 */ }
        }

        if (_builtinHostLease is not null)
        {
            try { await _builtinHostLease.DisposeAsync(); } catch { /* 忽略归还失败 */ }
        }
    }
}
