using System.Text.Json;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Topology;

namespace LitSSHmcp.McpServer.Services;

/// <summary>工具的目标形态：决定授权过滤器如何解析和校验目标。</summary>
public enum ToolTargetKind
{
    /// <summary>无目标工具（使用指南、自检等）。</summary>
    None,

    /// <summary>必须有单个 SSH 服务器目标。</summary>
    Server,

    /// <summary>服务器目标或 URL 目标：优先 serverId，缺失时用 url 解析到最终服务器。</summary>
    ServerOrUrl,

    /// <summary>必须有单个数据源目标。</summary>
    Datasource,

    /// <summary>可选 SSH 服务器目标；未提供时暂不做目标级校验（后续按用户裁剪）。</summary>
    OptionalServer,

    /// <summary>可选数据源目标；未提供时暂不做目标级校验（后续按用户裁剪）。</summary>
    OptionalDatasource,

    /// <summary>多服务器目标（如拓扑发现）；要求调用者拥有全部涉及目标的权限。</summary>
    MultiServer,

    /// <summary>应用目标：授权校验扩展到该应用关联的服务器/数据源。</summary>
    Application,

    /// <summary>全局只读工具；当前放行，后续按用户裁剪返回内容。</summary>
    Global
}

/// <summary>用户对目标的最低访问级别。级别是有序的：read &lt; write &lt; exec。</summary>
public enum ToolAccessLevel
{
    Read = 1,
    Write = 2,
    Exec = 3
}

/// <summary>
/// 工具安全元数据的单一事实源：目标参数、最低访问级别、是否需要写锁、是否按参数动态判定读写。
/// 新增工具必须在此登记；<c>ToolCatalogConsistencyTests</c> 会用反射校验注册工具与目录一致。
/// <param name="SelfScopedGlobal">目标形态为 Global 时，工具自身按调用者裁剪返回内容（如服务器/数据源/会话清单），
/// 强制模式下允许普通成员调用；为 false 的无目标全局工具仅管理员可用。</param>
/// <param name="JobRouted">job_start 专用：静态条目仅作登记标记，实际授权按 operation 参数路由到
/// JobManager operation 注册表指向的底层工具描述符（方案A，详见长任务 Job 模型设计 §3.6）。</param>
/// </summary>
public sealed record ToolSecurityDescriptor(
    string Name,
    ToolTargetKind TargetKind,
    string[] TargetArguments,
    ToolAccessLevel RequiredAccess,
    bool RequiresWriteLock,
    bool IsConditionalWrite,
    bool SelfScopedGlobal = false,
    bool JobRouted = false);

/// <summary>已注册 MCP 工具的安全目录。</summary>
public static class ToolSecurityCatalog
{
    private static readonly IReadOnlyDictionary<string, ToolSecurityDescriptor> Descriptors = Build();

    public static IReadOnlyCollection<string> Names => Descriptors.Keys.ToArray();

    public static ToolSecurityDescriptor? Find(string? name) =>
        !string.IsNullOrEmpty(name) && Descriptors.TryGetValue(name, out var descriptor) ? descriptor : null;

    public static bool TryGet(string? name, out ToolSecurityDescriptor descriptor)
    {
        if (!string.IsNullOrEmpty(name) && Descriptors.TryGetValue(name, out var found))
        {
            descriptor = found;
            return true;
        }

        descriptor = null!;
        return false;
    }

    private static IReadOnlyDictionary<string, ToolSecurityDescriptor> Build()
    {
        var list = new List<ToolSecurityDescriptor>();

        void Add(
            string name,
            ToolTargetKind kind,
            ToolAccessLevel access,
            bool writeLock = false,
            bool conditionalWrite = false,
            bool selfScopedGlobal = false,
            bool jobRouted = false,
            params string[] targetArguments)
        {
            list.Add(new ToolSecurityDescriptor(
                name, kind, targetArguments, access, writeLock, conditionalWrite, selfScopedGlobal, jobRouted));
        }

        void LocalRead(string name) => Add(name, ToolTargetKind.None, ToolAccessLevel.Read);
        void GlobalRead(string name, bool selfScoped = false) =>
            Add(name, ToolTargetKind.Global, ToolAccessLevel.Read, selfScopedGlobal: selfScoped);
        void ServerRead(string name) => Add(name, ToolTargetKind.Server, ToolAccessLevel.Read, targetArguments: "serverId");
        void DatasourceRead(string name) => Add(name, ToolTargetKind.Datasource, ToolAccessLevel.Read, targetArguments: "datasourceId");
        void ServerWrite(string name) => Add(name, ToolTargetKind.Server, ToolAccessLevel.Write, writeLock: true, targetArguments: "serverId");
        void ServerExec(string name, bool writeLock = true) => Add(name, ToolTargetKind.Server, ToolAccessLevel.Exec, writeLock: writeLock, targetArguments: "serverId");
        void DatasourceConditional(string name) => Add(name, ToolTargetKind.Datasource, ToolAccessLevel.Read, writeLock: true, conditionalWrite: true, targetArguments: "datasourceId");

        // 指南/自检：无目标。
        LocalRead("mcp_usage_guide");
        LocalRead("mcp_self_check");
        LocalRead("mcp_approval_round");

        // 服务器清单/状态。
        GlobalRead("ssh_list_servers", selfScoped: true);
        ServerRead("ssh_test_connection");
        ServerRead("ssh_snapshot_get");
        ServerRead("ssh_snapshot_diff");
        // 快照刷新：远端只执行内置固定只读采集命令、仅写本地快照缓存，
        // 与 Agent 只读模式（ToolProfileFilter）放行它的语义保持一致 → 登记为 read，不占目标写锁。
        ServerRead("ssh_snapshot_refresh");
        ServerRead("ssh_list_files");
        ServerRead("ssh_download");

        // 命令执行：任意 shell 执行都要求 exec，不再用“首词只读”降低授权。
        ServerExec("ssh_execute_command");
        Add("ssh_execute_fleet", ToolTargetKind.MultiServer, ToolAccessLevel.Exec, writeLock: true,
            targetArguments: "serverIds");
        ServerExec("ssh_execute_sudo");
        ServerRead("ssh_get_sudo_status");

        // 文件上传。
        ServerWrite("ssh_upload");

        // 日志 / Java / Docker / systemd。
        Add("log_query", ToolTargetKind.ServerOrUrl, ToolAccessLevel.Read,
            targetArguments: new[] { "serverId", "url" });
        ServerRead("java_processes");
        ServerRead("java_diagnostics");
        ServerRead("docker_query");
        ServerWrite("docker_restart");
        ServerExec("docker_exec");
        ServerRead("service_query");
        ServerWrite("service_restart");

        // 数据源。
        GlobalRead("datasource_list", selfScoped: true);
        DatasourceRead("datasource_test_connection");
        DatasourceRead("sql_query");
        DatasourceConditional("sql_execute");
        DatasourceRead("mysql_query");
        DatasourceConditional("mysql_execute");
        DatasourceRead("postgres_query");
        DatasourceConditional("postgres_execute");
        DatasourceRead("redis_read");
        DatasourceConditional("redis_execute");
        DatasourceRead("redis_diagnostics");

        // 拓扑查询：当前为全局只读，后续按用户裁剪图数据。
        GlobalRead("topology_query");
        Add("topology_history", ToolTargetKind.Server, ToolAccessLevel.Read, targetArguments: "serverId");
        Add("topology_discover", ToolTargetKind.MultiServer, ToolAccessLevel.Exec, targetArguments: "serverIds");

        // 应用聚合体检：扩展到应用关联的服务器/数据源。
        Add("app_health_snapshot", ToolTargetKind.Application, ToolAccessLevel.Read, targetArguments: "appId");

        // 会话列表：全局清单，由工具按用户裁剪。

        // 长任务 Job 工具面（设计 §3.5/§3.6）。job_start 按 operation 参数路由到
        // JobManager operation 注册表指向的底层工具描述符（方案A）；其余 5 个为本人任务管理工具。
        Add("job_start", ToolTargetKind.None, ToolAccessLevel.Read, jobRouted: true);
        LocalRead("job_status");
        LocalRead("job_result");
        LocalRead("job_events");
        Add("job_cancel", ToolTargetKind.None, ToolAccessLevel.Exec);
        LocalRead("job_list");

        var duplicate = list.GroupBy(d => d.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new InvalidOperationException($"工具安全目录存在重复项: {duplicate.Key}");

        return list.ToDictionary(d => d.Name, StringComparer.Ordinal);
    }

    /// <summary>
    /// 解析一次调用的有效描述符与有效参数：job_start 通过 operationResolver（来自 JobManager
    /// 的 operation 注册表）拿到本次 operation 的请求描述符，并把 arguments(JSON 文本) 展开为内层
    /// 参数字典供目标解析；其余工具原样返回。resolver 缺失/operation 未注册 = fail-closed。
    /// </summary>
    public static (ToolSecurityDescriptor? Descriptor, IDictionary<string, JsonElement>? EffectiveArgs)
        ResolveForCall(string? tool, IDictionary<string, JsonElement>? args,
            Func<string, ToolSecurityDescriptor?>? operationResolver = null)
    {
        var descriptor = Find(tool);
        if (descriptor is null)
            return (null, args);

        if (!descriptor.JobRouted)
            return (descriptor, args);

        var operation = ToolTargetResolver.GetStringArg(args, "operation");
        if (string.IsNullOrWhiteSpace(operation) || operationResolver is null)
            return (null, args);

        var routed = operationResolver(operation);
        if (routed is null)
            return (null, args);

        return (routed, UnwrapJobArguments(args));
    }

    /// <summary>把 job_start 的 arguments(JSON 对象文本) / argumentsObject(结构化对象) 展开为内层参数字典；解析失败返回外层参数。</summary>
    public static IDictionary<string, JsonElement>? UnwrapJobArguments(IDictionary<string, JsonElement>? args)
    {
        // argumentsObject（job_start 描述标注为“推荐”的结构化传参）此前只有工具体认识，
        // 授权/目标解析只认 arguments 字符串 → 推荐形态会被 enforce 拒绝或回退为全量目标。
        if (args is not null && args.TryGetValue("argumentsObject", out var structured) &&
            structured.ValueKind == JsonValueKind.Object)
        {
            var direct = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in structured.EnumerateObject())
                direct[property.Name] = property.Value.Clone();
            return direct;
        }

        var raw = ToolTargetResolver.GetStringArg(args, "arguments");
        if (string.IsNullOrWhiteSpace(raw))
            return args;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return args;
            var inner = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in doc.RootElement.EnumerateObject())
                inner[property.Name] = property.Value.Clone();
            return inner;
        }
        catch (JsonException)
        {
            return args; // 非法 JSON：按空参数处理，由 job_start 工具体给出 invalid_arguments 错误
        }
    }
}

/// <summary>目标解析结果：规范目标键（ssh:&lt;id&gt; / ds:&lt;id&gt;）、错误和用于审计的展示键。</summary>
public sealed record ToolTargetResolution(
    IReadOnlyList<string> TargetKeys,
    string? Error,
    string? DisplayKey);

/// <summary>按工具安全元数据解析并归一化目标引用。</summary>
public static class ToolTargetResolver
{
    public static ToolTargetResolution Resolve(
        AppConfig config,
        ToolSecurityDescriptor descriptor,
        IDictionary<string, JsonElement>? args)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(descriptor);

        return descriptor.TargetKind switch
        {
            ToolTargetKind.None or ToolTargetKind.Global => new(Array.Empty<string>(), null, null),
            ToolTargetKind.Server => ResolveServer(config, GetStringArg(args, "serverId")),
            ToolTargetKind.ServerOrUrl => ResolveServerOrUrl(
                config, GetStringArg(args, "serverId"), GetStringArg(args, "url")),
            ToolTargetKind.Datasource => ResolveDatasource(config, GetStringArg(args, "datasourceId"), required: true),
            ToolTargetKind.OptionalServer => ResolveOptionalServer(config, GetStringArg(args, "serverId")),
            ToolTargetKind.OptionalDatasource => ResolveDatasource(config, GetStringArg(args, "datasourceId"), required: false),
            ToolTargetKind.MultiServer => ResolveServers(config, GetStringArg(args, "serverIds")),
            ToolTargetKind.Application => ResolveApplication(config, GetStringArg(args, "appId")),
            _ => new(Array.Empty<string>(), "unsupported_target_kind", null)
        };
    }

    private static ToolTargetResolution ResolveServer(AppConfig config, string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
            return new(Array.Empty<string>(), "serverId 参数不能为空", null);

        var (server, status, error) = ToolSupport.ResolveServer(config, reference);
        if (server is null)
            return new(Array.Empty<string>(), error ?? status ?? "server_not_found", $"ssh:{reference}");

        var key = $"ssh:{server.Id}";
        return new(new[] { key }, null, key);
    }

    private static ToolTargetResolution ResolveOptionalServer(AppConfig config, string? reference) =>
        string.IsNullOrWhiteSpace(reference)
            ? new(Array.Empty<string>(), null, null)
            : ResolveServer(config, reference);

    private static ToolTargetResolution ResolveServerOrUrl(
        AppConfig config, string? serverReference, string? url)
    {
        if (!string.IsNullOrWhiteSpace(serverReference))
            return ResolveServer(config, serverReference);

        if (string.IsNullOrWhiteSpace(url))
            return new(Array.Empty<string>(), "serverId 或 url 至少提供一个", null);

        var resolution = UrlResolutionService.Resolve(config, url);
        if (!resolution.Success)
            return new(Array.Empty<string>(), resolution.Error ?? "url_not_found", $"url:{url}");

        var keys = resolution.RuntimeChains
            .Select(c => c.ServerId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => $"ssh:{id}")
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (keys.Length == 0)
            return new(Array.Empty<string>(), "URL 已匹配应用，但未解析到服务器运行环境", $"url:{url}");

        return new(keys, null, $"url:{resolution.NormalizedUrl ?? url}");
    }

    private static ToolTargetResolution ResolveDatasource(AppConfig config, string? reference, bool required)
    {
        if (string.IsNullOrWhiteSpace(reference))
            return required
                ? new(Array.Empty<string>(), "datasourceId 参数不能为空", null)
                : new(Array.Empty<string>(), null, null);

        var (datasource, status, error) = ToolSupport.ResolveDatasource(config, reference);
        if (datasource is null)
            return new(Array.Empty<string>(), error ?? status ?? "datasource_not_found", $"ds:{reference}");

        var key = $"ds:{datasource.Id}";
        // 远程 SQLite 实际经 SSH 服务器读取文件：授权矩阵必须同时允许该 SSH 目标。
        if (datasource.SqliteLocation == SqliteLocation.RemoteSsh &&
            !string.IsNullOrWhiteSpace(datasource.RemoteServerId))
            return new(new[] { key, $"ssh:{datasource.RemoteServerId}" }, null, key);
        return new(new[] { key }, null, key);
    }

    private static ToolTargetResolution ResolveServers(AppConfig config, string? reference)
    {
        var references = string.IsNullOrWhiteSpace(reference)
            ? config.Servers.Where(s => !s.Disabled).Select(s => s.Id).ToArray()
            : SplitReferences(reference);

        if (references.Length == 0)
            return new(Array.Empty<string>(), "没有可校验的服务器目标", "ssh:*");

        var keys = new List<string>();
        foreach (var item in references)
        {
            var (server, status, error) = ToolSupport.ResolveServer(config, item);
            if (server is null)
                return new(Array.Empty<string>(), error ?? status ?? "server_not_found", $"ssh:{item}");

            var key = $"ssh:{server.Id}";
            if (!keys.Contains(key, StringComparer.Ordinal))
                keys.Add(key);
        }

        return new(keys, null, keys.Count == 1 ? keys[0] : "ssh:multiple");
    }

    private static ToolTargetResolution ResolveApplication(AppConfig config, string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
            return new(Array.Empty<string>(), "appId 参数不能为空", null);

        var (application, status, error) = ToolSupport.ResolveApplication(config, reference);
        if (application is null)
            return new(Array.Empty<string>(), error ?? status ?? "application_not_found", $"app:{reference}");

        var keys = new HashSet<string>(StringComparer.Ordinal);
        var applicationNode = AssetNode.App(application.Id);

        foreach (var relation in config.Relations ?? Array.Empty<RelationConfig>())
        {
            if (!string.Equals(relation.From, applicationNode, StringComparison.Ordinal))
                continue;

            AddAssetKey(config, relation.To, keys);
        }

        if (keys.Count == 0 && !string.IsNullOrWhiteSpace(application.Host))
        {
            var (server, _, _) = ToolSupport.ResolveServer(config, application.Host);
            if (server is not null)
                keys.Add($"ssh:{server.Id}");
        }

        if (keys.Count == 0)
            return new(Array.Empty<string>(), "应用没有可校验的服务器/数据源目标", $"app:{application.Id}");

        return new(keys.ToArray(), null, $"app:{application.Id}");
    }

    private static void AddAssetKey(AppConfig config, string asset, ISet<string> keys)
    {
        if (asset.StartsWith(AssetNode.SshPrefix, StringComparison.Ordinal))
        {
            var (server, _, _) = ToolSupport.ResolveServer(config, asset[AssetNode.SshPrefix.Length..]);
            if (server is not null)
                keys.Add($"ssh:{server.Id}");
            return;
        }

        if (asset.StartsWith(AssetNode.DsPrefix, StringComparison.Ordinal))
        {
            var (datasource, _, _) = ToolSupport.ResolveDatasource(config, asset[AssetNode.DsPrefix.Length..]);
            if (datasource is not null)
                keys.Add($"ds:{datasource.Id}");
        }
    }

    private static string[] SplitReferences(string value) =>
        value.Split(new[] { ',', ';', ' ', '\t', '\r', '\n' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    internal static string? GetStringArg(IDictionary<string, JsonElement>? args, string name)
    {
        if (args is null || !args.TryGetValue(name, out var element))
            return null;

        return element.ValueKind == JsonValueKind.String ? element.GetString() : null;
    }
}
