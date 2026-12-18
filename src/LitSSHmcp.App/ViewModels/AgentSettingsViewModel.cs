using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using AsyncOperation = LitSSHmcp.App.Services.AsyncOperation;
using LitSSHmcp.Agent;
using LitSSHmcp.App.Services;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Security;
using LitSSHmcp.Core.Services.Storage;
using Microsoft.Extensions.AI;

namespace LitSSHmcp.App.ViewModels;

/// <summary>AI 助手设置：多模型接入（启用/停用）+ 系统提示/技能/上下文/只读/服务器路径。</summary>
public partial class AgentSettingsViewModel : INotifyPropertyChanged
{
    private readonly IConfigService _configService;
    private readonly IContextStore _contextStore = new ContextStore();
    private readonly AgentMemoryStore _memoryStore = new();

    public AgentSettingsViewModel(IConfigService? configService = null)
    {
        _configService = configService ?? AppServiceFactory.CreateConfigService();
        Load();
    }

    public ObservableCollection<AgentProviderEdit> Providers { get; } = new();

    /// <summary>智能体列表（“智能体”标签页可编辑/新增/删除）。</summary>
    public ObservableCollection<ChatAgentEdit> Agents { get; } = new();

    private ChatAgentEdit? _selectedAgent;
    public ChatAgentEdit? SelectedAgent
    {
        get => _selectedAgent;
        set => Set(ref _selectedAgent, value);
    }

    private string _activeAgentId = string.Empty;

    /// <summary>回答风格覆盖选项（首项=跟随全局）。</summary>
    public IReadOnlyList<string> AgentStyleOptions { get; } = new[] { "", "concise", "standard", "detailed" };

    public void AddAgent()
    {
        var a = new ChatAgentEdit { Name = "新智能体", Description = string.Empty, SystemPrompt = string.Empty };
        Agents.Add(a);
        SelectedAgent = a;
        StatusMessage = "已添加智能体（点右下角「保存」生效）";
    }

    /// <summary>删除所选智能体（调用方负责弹窗确认）。</summary>
    public void RemoveSelectedAgent()
    {
        if (SelectedAgent is null) return;
        var idx = Agents.IndexOf(SelectedAgent);
        Agents.Remove(SelectedAgent);
        SelectedAgent = Agents.Count > 0 ? Agents[Math.Max(0, Math.Min(idx, Agents.Count - 1))] : null;
        StatusMessage = "已移除智能体（点右下角「保存」生效）";
    }

    /// <summary>MCP 服务器列表（首条为内置 LitSSH MCP，只能启停；其余为可增删的外部 MCP）。</summary>
    public ObservableCollection<McpServerEdit> McpServers { get; } = new();

    private McpServerEdit? _selectedMcpServer;
    public McpServerEdit? SelectedMcpServer
    {
        get => _selectedMcpServer;
        set => Set(ref _selectedMcpServer, value);
    }

    /// <summary>传输方式选项（MCP 编辑区下拉）。</summary>
    public IReadOnlyList<string> McpTransportOptions { get; } = new[] { "stdio", "http" };

    public void AddMcpServer()
    {
        var edit = new McpServerEdit { Name = "新 MCP 服务器", Transport = "stdio" };
        McpServers.Add(edit);
        SelectedMcpServer = edit;
        StatusMessage = "已添加外部 MCP 服务器：填好配置后先「校验连接」，通过才能「启用」，最后点右下角「保存」。";
    }

    /// <summary>删除所选外部 MCP（内置不可删；调用方负责弹窗确认）。</summary>
    public void RemoveSelectedMcpServer()
    {
        var server = SelectedMcpServer;
        if (server is null || server.Builtin)
            return;
        var idx = McpServers.IndexOf(server);
        McpServers.Remove(server);
        SelectedMcpServer = McpServers.Count > 0 ? McpServers[Math.Max(0, Math.Min(idx, McpServers.Count - 1))] : null;
        StatusMessage = "已移除（点右下角「保存」生效）";
    }

    /// <summary>连接校验（<c>initialize + tools/list</c>，15 秒超时）；只记录结果，不改变启用状态。</summary>
    public async Task ValidateMcpServerAsync(McpServerEdit? edit)
    {
        if (edit is null)
            return;
        StatusMessage = $"正在连接「{edit.Name}」…";
        var result = await McpServerValidator.ValidateAsync(edit.ToModel(), McpServerPath);
        edit.ApplyValidation(result);
        StatusMessage = result.Ok
            ? $"「{edit.Name}」连接成功 · {result.ToolCount} 个工具"
            : $"「{edit.Name}」连接失败: {result.Error}";
    }

    /// <summary>
    /// 启用外部 MCP：**必须先连接校验通过**；失败则保持停用（配置仍可保存，即"停用态"）。
    /// 内置 MCP 不做校验（其 exe 缺失会在运行时给出明确提示）。
    /// </summary>
    public async Task<bool> EnableMcpServerAsync(McpServerEdit? edit)
    {
        if (edit is null)
            return false;

        if (!edit.Builtin)
        {
            StatusMessage = $"正在校验「{edit.Name}」以启用…";
            var result = await McpServerValidator.ValidateAsync(edit.ToModel(), McpServerPath);
            edit.ApplyValidation(result);
            if (!result.Ok)
            {
                edit.Enabled = false;
                StatusMessage = $"启用「{edit.Name}」失败: {result.Error}（已保持停用，可修正后重新校验；配置可保存）";
                return false;
            }
        }

        edit.Enabled = true;
        StatusMessage = edit.Builtin
            ? $"已启用内置 MCP（点右下角「保存」生效）"
            : $"已启用「{edit.Name}」· {edit.LastToolCount} 个工具（点右下角「保存」生效）";
        return true;
    }

    /// <summary>停用所选服务器（内置停用后 AI 将没有本机运维工具）。</summary>
    public void DisableMcpServer(McpServerEdit? edit)
    {
        if (edit is null)
            return;
        edit.Enabled = false;
        StatusMessage = edit.Builtin
            ? "已停用内置 MCP：AI 将没有本机服务器/数据源等运维工具（点「保存」生效）"
            : $"已停用「{edit.Name}」（点右下角「保存」生效）";
    }

    /// <summary>已归档的会话（“归档记录”标签页）。</summary>
    public ObservableCollection<AgentSessionRow> ArchivedSessions { get; } = new();

    /// <summary>加载已归档会话列表。</summary>
    public async Task LoadArchivedAsync(CancellationToken ct = default)
    {
        try
        {
            await _contextStore.InitializeAsync(ct);
            var list = await _contextStore.ListArchivedSessionsAsync(ct);
            ct.ThrowIfCancellationRequested();
            ArchivedSessions.Clear();
            foreach (var s in list)
                ArchivedSessions.Add(s);
            StatusMessage = list.Count == 0 ? "暂无归档会话" : $"已归档 {list.Count} 个会话";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            StatusMessage = "读取归档失败: " + ex.Message;
        }
    }

    /// <summary>把归档会话恢复到会话区。</summary>
    public async Task RestoreArchivedAsync(AgentSessionRow? session)
    {
        if (session is null)
            return;
        await _contextStore.RestoreSessionAsync(session.Id);
        ArchivedSessions.Remove(session);
        StatusMessage = $"已恢复到会话区: {session.Title}";
    }

    /// <summary>永久删除归档会话。</summary>
    public async Task DeleteArchivedAsync(AgentSessionRow? session)
    {
        if (session is null)
            return;
        // 归档永久删除同样入审计（§10.A.1 会话删除事件）
        var sessionDir = await _contextStore.GetSessionWorkspaceDirAsync(session.Id);
        await _contextStore.DeleteSessionAsync(session.Id);
        // 附件/会话产出随会话删除清理（§5.3.5）：仅限共享区 jobs/ 内的会话目录（PathGuard 物理判定）
        var (removedDir, cleanedFiles) = await CleanupSessionWorkspaceAsync(sessionDir);
        await LitSSHmcp.Core.Services.Storage.LocalAudit.LogAsync(
            "session_delete", $"SESSION_DELETE(archive): {session.Title}", CommandStatus.Executed,
            result: removedDir ? $"已清理会话目录({cleanedFiles} 个文件)" : null,
            filePath: string.IsNullOrWhiteSpace(sessionDir) ? null : sessionDir,
            sessionId: $"agent-{session.Id}");   // UI 动作显式归因（主窗口可能有会话在跑 §4.1）
        ArchivedSessions.Remove(session);
        StatusMessage = $"已删除归档会话: {session.Title}";
    }

    /// <summary>归档永久删除时清理会话工作目录（§5.3.5）；读取失败/越界/失败不影响会话删除，仅返回未删。</summary>
    private async Task<(bool Removed, int Files)> CleanupSessionWorkspaceAsync(string? sessionDir)
    {
        if (string.IsNullOrWhiteSpace(sessionDir)) return (false, 0);
        try
        {
            var config = await _configService.LoadConfigAsync();
            var (removed, files, _) = LitSSHmcp.Agent.WorkspaceLayout.TryRemoveSessionDir(
                LitSSHmcp.Agent.WorkspaceTools.ResolveDir(config.Agent.WorkspaceDir), sessionDir);
            return (removed, files);
        }
        catch
        {
            return (false, 0);
        }
    }

    private AgentProviderEdit? _selectedProvider;
    public AgentProviderEdit? SelectedProvider
    {
        get => _selectedProvider;
        set
        {
            if (ReferenceEquals(_selectedProvider, value)) return;
            if (_selectedProvider is not null)
                _selectedProvider.PropertyChanged -= OnSelectedProviderPropertyChanged;
            Set(ref _selectedProvider, value);
            if (value is not null)
                value.PropertyChanged += OnSelectedProviderPropertyChanged;
            SyncPresetFromProvider();
        }
    }

    /// <summary>服务商预设列表（类型下拉）。</summary>
    public IReadOnlyList<ModelProviderPreset> ProviderPresets => ModelProviderPreset.All;

    private ModelProviderPreset _selectedPreset = ModelProviderPreset.Custom;

    /// <summary>当前选中的服务商预设；切换时自动覆盖填写 Endpoint 与模型列表。</summary>
    public ModelProviderPreset SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            if (value is null || ReferenceEquals(_selectedPreset, value)) return;
            _selectedPreset = value;
            OnPropertyChanged(nameof(SelectedPreset));
            OnPropertyChanged(nameof(SelectedPresetModelNames));
            ApplyPreset(value);
        }
    }

    /// <summary>当前预设的模型名候选（“添加模型”下拉可选项，仍可手动输入任意模型名）。</summary>
    public IReadOnlyList<string> SelectedPresetModelNames =>
        _selectedPreset.Models.Select(m => m.Name).ToArray();

    private string _newModelName = string.Empty;

    /// <summary>“添加模型”输入框内容。</summary>
    public string NewModelName { get => _newModelName; set => Set(ref _newModelName, value); }

    /// <summary>按已填 Endpoint 反向匹配预设（不覆盖任何字段）。</summary>
    private void SyncPresetFromProvider()
    {
        var preset = ModelProviderPreset.FindByEndpoint(_selectedProvider?.Endpoint);
        var changed = !ReferenceEquals(_selectedPreset, preset);
        _selectedPreset = preset;
        if (changed)
            OnPropertyChanged(nameof(SelectedPreset));
        OnPropertyChanged(nameof(SelectedPresetModelNames));
    }

    private void OnSelectedProviderPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AgentProviderEdit.Endpoint))
            SyncPresetFromProvider();
    }

    /// <summary>应用预设：覆盖 Type/Endpoint，并用预设模型重建模型列表（自定义预设不动任何字段）。</summary>
    private void ApplyPreset(ModelProviderPreset preset)
    {
        if (preset.IsCustom || SelectedProvider is null)
            return;
        SelectedProvider.Type = preset.Type;
        SelectedProvider.Endpoint = preset.Endpoint;
        if (string.IsNullOrWhiteSpace(SelectedProvider.Name) || SelectedProvider.Name is "新模型" or "新服务商")
            SelectedProvider.Name = preset.Name;

        SelectedProvider.Models.Clear();
        foreach (var m in preset.Models)
            SelectedProvider.Models.Add(new ModelItemEdit { Name = m.Name, Enabled = true, SupportsVision = m.Vision });

        StatusMessage = $"已应用预设「{preset.Name}」：Endpoint 与 {preset.Models.Count} 个模型已自动填写，请输入 API Key，并按需勾选模型/视觉";
    }

    /// <summary>添加一个模型（可从预设候选选择，也可手动输入任意模型名）。</summary>
    public void AddModel()
    {
        if (SelectedProvider is null)
            return;
        var name = NewModelName?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            StatusMessage = "请输入或从下拉选择要添加的模型名";
            return;
        }
        if (SelectedProvider.Models.Any(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            StatusMessage = $"模型已存在: {name}";
            return;
        }

        var presetHit = _selectedPreset.Models.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
        SelectedProvider.Models.Add(new ModelItemEdit
        {
            Name = name,
            Enabled = true,
            SupportsVision = presetHit?.Vision ?? SelectedProvider.SupportsVision
        });
        NewModelName = string.Empty;
        StatusMessage = $"已添加模型 {name}（点右下角「保存」生效）";
    }

    /// <summary>删除一个模型条目（调用方在行内“删除”按钮触发）。</summary>
    public void RemoveModel(ModelItemEdit? model)
    {
        if (model is null || SelectedProvider is null)
            return;
        SelectedProvider.Models.Remove(model);
    }

    private string _systemPrompt = string.Empty;
    public string SystemPrompt { get => _systemPrompt; set => Set(ref _systemPrompt, value); }

    private string _skillsDir = string.Empty;
    public string SkillsDir { get => _skillsDir; set => Set(ref _skillsDir, value); }

    private string _workspaceDir = string.Empty;
    public string WorkspaceDir { get => _workspaceDir; set => Set(ref _workspaceDir, value); }

    private string _mcpServerPath = string.Empty;
    public string McpServerPath { get => _mcpServerPath; set => Set(ref _mcpServerPath, value); }

    private string _contextLimit = "40";
    public string ContextLimit { get => _contextLimit; set => Set(ref _contextLimit, value); }

    private string _contextTokenLimit = "96000";
    public string ContextTokenLimit { get => _contextTokenLimit; set => Set(ref _contextTokenLimit, value); }

    private string _coldStartRecentTurns = "30";
    public string ColdStartRecentTurns { get => _coldStartRecentTurns; set => Set(ref _coldStartRecentTurns, value); }

    private bool _autoSummarize = true;
    public bool AutoSummarize { get => _autoSummarize; set => Set(ref _autoSummarize, value); }

    private string _toolResultMaxChars = "4000";
    public string ToolResultMaxChars { get => _toolResultMaxChars; set => Set(ref _toolResultMaxChars, value); }

    private bool _compactToolDescriptions = true;
    public bool CompactToolDescriptions { get => _compactToolDescriptions; set => Set(ref _compactToolDescriptions, value); }

    private bool _spillLargeToolResults = true;
    public bool SpillLargeToolResults { get => _spillLargeToolResults; set => Set(ref _spillLargeToolResults, value); }

    private string _spillDir = string.Empty;
    public string SpillDir { get => _spillDir; set => Set(ref _spillDir, value); }

    private string _spillRetentionDays = "7";
    public string SpillRetentionDays { get => _spillRetentionDays; set => Set(ref _spillRetentionDays, value); }

    private bool _enableSubAgent = true;
    public bool EnableSubAgent { get => _enableSubAgent; set => Set(ref _enableSubAgent, value); }

    private string _subAgentMaxIterations = "8";
    public string SubAgentMaxIterations { get => _subAgentMaxIterations; set => Set(ref _subAgentMaxIterations, value); }

    private string _subAgentTimeoutSeconds = "240";
    public string SubAgentTimeoutSeconds { get => _subAgentTimeoutSeconds; set => Set(ref _subAgentTimeoutSeconds, value); }

    private string _subAgentSummaryMaxChars = "2000";
    public string SubAgentSummaryMaxChars { get => _subAgentSummaryMaxChars; set => Set(ref _subAgentSummaryMaxChars, value); }

    private bool _workLogEnabled = true;
    public bool WorkLogEnabled { get => _workLogEnabled; set => Set(ref _workLogEnabled, value); }

    private string _workLogDir = string.Empty;
    public string WorkLogDir { get => _workLogDir; set => Set(ref _workLogDir, value); }

    private bool _workLogIncludeFailures = true;
    public bool WorkLogIncludeFailures { get => _workLogIncludeFailures; set => Set(ref _workLogIncludeFailures, value); }

    private bool _workLogIncludeReadOnly;
    public bool WorkLogIncludeReadOnly { get => _workLogIncludeReadOnly; set => Set(ref _workLogIncludeReadOnly, value); }

    /// <summary>回答风格选项。</summary>
    public IReadOnlyList<string> ResponseStyles { get; } = new[] { "concise", "standard", "detailed" };

    private string _responseStyle = "concise";
    public string ResponseStyle { get => _responseStyle; set => Set(ref _responseStyle, value); }

    /// <summary>会话工具 profile 选项；运行时按场景收窄工具面。</summary>
    public IReadOnlyList<string> ProfileOptions { get; } = new[] { "auto", "ops", "diagnose", "change", "assets", "chat" };

    private string _selectedProfile = "auto";
    public string SelectedProfile { get => _selectedProfile; set => Set(ref _selectedProfile, value); }

    private string _suggestedProfileText = string.Empty;
    public string SuggestedProfileText { get => _suggestedProfileText; set => Set(ref _suggestedProfileText, value); }

    private string _suggestedProfile = string.Empty;

    public RelayCommand ApplySuggestedProfileCommand => _applySuggestedProfile ??= new RelayCommand(_ =>
    {
        if (_suggestedProfile.Length == 0) return;
        SelectedProfile = _suggestedProfile;
        SuggestedProfileText = $"已采用推荐模式：{_suggestedProfile}（保存后新会话生效）";
    });

    public bool HasProfileSuggestion => _suggestedProfile.Length > 0;

    private RelayCommand? _applySuggestedProfile;

    private string _maxToolIterations = "20";
    public string MaxToolIterations { get => _maxToolIterations; set => Set(ref _maxToolIterations, value); }

    private string _budgetMaxTurnSeconds = "0";
    public string BudgetMaxTurnSeconds { get => _budgetMaxTurnSeconds; set => Set(ref _budgetMaxTurnSeconds, value); }

    private string _budgetMaxSessionCost = "0";
    public string BudgetMaxSessionCost { get => _budgetMaxSessionCost; set => Set(ref _budgetMaxSessionCost, value); }

    private bool _readOnly;
    public bool ReadOnly { get => _readOnly; set => Set(ref _readOnly, value); }

    /// <summary>允许的工具分组勾选项（全勾=不限制）。</summary>
    public ObservableCollection<GroupOption> ToolGroupOptions { get; } = new();

    private bool _memoryEnabled;
    public bool MemoryEnabled
    {
        get => _memoryEnabled;
        set
        {
            if (_memoryEnabled == value) return;
            _memoryEnabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MemoryConfigWarning));
            OnPropertyChanged(nameof(HasMemoryConfigWarning));
        }
    }

    private string _memoryEndpoint = string.Empty;
    public string MemoryEndpoint { get => _memoryEndpoint; set => Set(ref _memoryEndpoint, value); }

    private string _memoryModel = string.Empty;
    public string MemoryModel
    {
        get => _memoryModel;
        set
        {
            if (_memoryModel == value) return;
            _memoryModel = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MemoryConfigWarning));
            OnPropertyChanged(nameof(HasMemoryConfigWarning));
        }
    }

    private string _memoryApiKey = string.Empty;
    public string MemoryApiKey { get => _memoryApiKey; set => Set(ref _memoryApiKey, value); }

    private string _memoryTopK = "5";
    public string MemoryTopK { get => _memoryTopK; set => Set(ref _memoryTopK, value); }

    /// <summary>
    /// 召回相似度绝对下限（0~1，可自由配置）。字符串绑定以便校验；保存时经
    /// NormalizeRecallThreshold 归一化，语义与运行时 AgentMemoryService 构造函数一致。
    /// </summary>
    private string _memoryRecallThreshold = FormatRecallThreshold(AgentMemoryConfig.DefaultRecallThreshold);
    public string MemoryRecallThreshold { get => _memoryRecallThreshold; set => Set(ref _memoryRecallThreshold, value); }

    /// <summary>用不变文化格式化，避免部分区域设置把 0.45 写成 0,45 导致解析失败。</summary>
    private static string FormatRecallThreshold(double value) =>
        value.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>
    /// 归一化输入框里的召回阈值：合法范围 (0,1]，超出或非法一律回退默认值。
    /// 与 AgentMemoryService 构造函数「&lt;=0 或 &gt;1 用默认」保持一致，确保界面所见即运行时所用。
    /// </summary>
    internal static double NormalizeRecallThreshold(string? text) =>
        double.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 && v <= 1
            ? v
            : AgentMemoryConfig.DefaultRecallThreshold;

    /// <summary>记忆配置警告（启用但缺模型名时提示；运行时会静默禁用——此处提前可见）。</summary>
    public string MemoryConfigWarning =>
        MemoryEnabled && string.IsNullOrWhiteSpace(MemoryModel)
            ? "已启用长期记忆但未填写 Embeddings 模型名：运行时将禁用记忆（不注册 ops_memory_* 工具、不召回历史）。请填写模型名（如 text-embedding-3-small）。"
            : string.Empty;

    public bool HasMemoryConfigWarning => MemoryConfigWarning.Length > 0;

    private string _retentionMaxSessions = "50";
    public string RetentionMaxSessions { get => _retentionMaxSessions; set => Set(ref _retentionMaxSessions, value); }

    private string _retentionMaxMessages = "200";
    public string RetentionMaxMessages { get => _retentionMaxMessages; set => Set(ref _retentionMaxMessages, value); }

    private string _retentionDays = "90";
    public string RetentionDays { get => _retentionDays; set => Set(ref _retentionDays, value); }

    // ---- 本机终端（AI 本地 CLI）----
    private bool _localEnabled;
    public bool LocalEnabled { get => _localEnabled; set => Set(ref _localEnabled, value); }

    private string _localShellPath = string.Empty;
    public string LocalShellPath { get => _localShellPath; set => Set(ref _localShellPath, value); }

    private string _localWorkingDirectory = string.Empty;
    public string LocalWorkingDirectory { get => _localWorkingDirectory; set => Set(ref _localWorkingDirectory, value); }

    private string _localAllowedCommands = string.Empty;
    public string LocalAllowedCommands { get => _localAllowedCommands; set => Set(ref _localAllowedCommands, value); }

    private string _localTimeoutSeconds = "60";
    public string LocalTimeoutSeconds { get => _localTimeoutSeconds; set => Set(ref _localTimeoutSeconds, value); }

    private string _localMaxOutputChars = "200000";
    public string LocalMaxOutputChars { get => _localMaxOutputChars; set => Set(ref _localMaxOutputChars, value); }

    /// <summary>已记住「总是允许」的本机命令（可逐条移除；按完整命令哈希匹配）。</summary>
    public ObservableCollection<string> LocalAutoApproved { get; } = new();
    private readonly List<string> _autoApprovedRules = new();

    private RelayCommand? _removeAutoApproved;
    public RelayCommand RemoveAutoApprovedCommand => _removeAutoApproved ??= new RelayCommand(p =>
    {
        if (p is not string s)
            return;
        var index = LocalAutoApproved.IndexOf(s);
        if (index < 0)
            return;
        LocalAutoApproved.RemoveAt(index);
        if (index < _autoApprovedRules.Count)
            _autoApprovedRules.RemoveAt(index);
    });

    private string _statusMessage = string.Empty;
    public string StatusMessage { get => _statusMessage; set => Set(ref _statusMessage, value); }

    /// <summary>当前选用的模型 Id（厂家下具体模型；本窗口只读保留，删除模型后由主窗口按需回退）。</summary>
    private string _activeProviderId = string.Empty;

    public RelayCommand AddProviderCommand => _addProviderCommand ??= new RelayCommand(_ =>
    {
        var p = new AgentProviderEdit { Name = "新服务商", Type = "openai", Enabled = true };
        Providers.Add(p);
        SelectedProvider = p;
    });
    private RelayCommand? _addProviderCommand;

    public void RemoveSelectedProvider()
    {
        if (SelectedProvider is null) return;
        var idx = Providers.IndexOf(SelectedProvider);
        Providers.Remove(SelectedProvider);
        SelectedProvider = Providers.Count > 0 ? Providers[Math.Max(0, Math.Min(idx, Providers.Count - 1))] : null;
    }

    /// <summary>删除所选模型并**立即保存生效**（调用方负责弹窗确认）。</summary>
    public async Task RemoveSelectedProviderAsync()
    {
        if (SelectedProvider is null)
            return;
        var name = SelectedProvider.Name;
        RemoveSelectedProvider();
        StatusMessage = $"已删除 {name}";
        await SaveAsync();
    }

    public void AddProvider() => (AddProviderCommand).Execute(null);

    /// <summary>切换所选模型的启用/停用（右键菜单），**立即保存生效**。</summary>
    public async Task ToggleSelectedEnabledAsync()
    {
        if (SelectedProvider is null)
            return;
        SelectedProvider.Enabled = !SelectedProvider.Enabled;
        StatusMessage = SelectedProvider.Enabled ? $"已启用 {SelectedProvider.Name}" : $"已停用 {SelectedProvider.Name}";
        await SaveAsync();
    }

    /// <summary>测试所选模型连通性（右键菜单），结果写入状态栏。</summary>
    public async Task TestSelectedProviderAsync()
    {
        if (SelectedProvider is null)
            return;

        StatusMessage = $"测试连接中… ({SelectedProvider.Name})";
        try
        {
            var flat = AgentProviderGroupConfig.Flatten(new[] { SelectedProvider.ToModel() }).FirstOrDefault();
            if (flat is null)
            {
                StatusMessage = "无法测试：请填写 Endpoint 并在模型列表中至少启用一个模型";
                return;
            }
            var client = ChatClientFactory.Create(flat);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await client.GetResponseAsync(
                new[] { new ChatMessage(ChatRole.User, "ping") },
                new ChatOptions { MaxOutputTokens = 8, Temperature = 0 },
                CancellationToken.None);
            sw.Stop();
            StatusMessage = $"连接正常 · {SelectedProvider.Name} / {flat.Model}（{sw.ElapsedMilliseconds} ms）";
        }
        catch (Exception ex)
        {
            StatusMessage = "连接失败: " + ChatErrorClassifier.Describe(ex);
        }
    }

    /// <summary>记忆统计展示（"查看记忆统计"按钮填充）。</summary>
    private string _memoryStatsText = string.Empty;
    public string MemoryStatsText
    {
        get => _memoryStatsText;
        set => Set(ref _memoryStatsText, value);
    }

    /// <summary>测试 Embeddings 连通性（用当前页填写的端点/模型/Key，无需先保存；Key 留空复用当前启用对话模型的 Key）。</summary>
    public async Task TestEmbeddingsAsync()
    {
        if (string.IsNullOrWhiteSpace(MemoryModel))
        {
            StatusMessage = "请先填写 Embeddings 模型名（如 text-embedding-3-small）";
            return;
        }

        StatusMessage = "正在测试 Embeddings…";
        try
        {
            var cfg = new AgentMemoryConfig
            {
                Enabled = true,
                Endpoint = MemoryEndpoint ?? string.Empty,
                Model = MemoryModel,
                ApiKey = string.IsNullOrWhiteSpace(MemoryApiKey) ? null : MemoryApiKey
            };
            var generator = EmbeddingClientFactory.Create(cfg, ResolveFallbackApiKey());
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = await generator.GenerateAsync(new[] { "Embeddings 连通性测试 ping" });
            sw.Stop();
            StatusMessage = $"Embeddings 连通正常 · {cfg.Model} · 维度 {result[0].Vector.Length}（{sw.ElapsedMilliseconds} ms）";
        }
        catch (Exception ex)
        {
            StatusMessage = "Embeddings 测试失败: " + ChatErrorClassifier.Describe(ex);
        }
    }

    /// <summary>查看记忆库统计（agent.db 的 agent_memory 表；不受"是否已保存"影响，读当前磁盘库）。</summary>
    public async Task LoadMemoryStatsAsync()
    {
        try
        {
            var store = _memoryStore;
            var stats = await store.GetStatsAsync();
            var dbPath = ConfigPaths.AgentDb;
            var size = File.Exists(dbPath) ? new FileInfo(dbPath).Length : 0;
            var sizeText = size >= 1024 * 1024 ? $"{size / 1024.0 / 1024.0:F1} MB" : $"{Math.Max(1, size / 1024)} KB";

            MemoryStatsText = stats.Total == 0
                ? $"记忆库为空（共 0 条）· {dbPath}"
                : $"共 {stats.Total} 条 · " +
                  string.Join(" / ", stats.ByKind
                      .OrderByDescending(kv => kv.Value)
                      .Select(kv => $"{(string.IsNullOrEmpty(kv.Key) ? "会话片段" : kv.Key)} {kv.Value}")) +
                  $" · 已过时(superseded) {stats.Superseded} 条 · 库 {sizeText} · {dbPath}";
            StatusMessage = stats.Total == 0 ? "记忆库为空（启用记忆并对话/登记脚本后开始积累）" : "已显示记忆统计";
        }
        catch (Exception ex)
        {
            StatusMessage = "读取记忆统计失败: " + ex.Message;
        }
    }

    /// <summary>Key 留空时复用对话模型 Key：优先当前启用模型，回退第一个启用模型（与运行时 TryCreateMemoryAsync 一致）。</summary>
    private string? ResolveFallbackApiKey()
    {
        var active = Providers.FirstOrDefault(p => p.Id == _activeProviderId)
                     ?? Providers.FirstOrDefault(p => p.Enabled)
                     ?? Providers.FirstOrDefault();
        return active?.ToModel().ApiKey;
    }

    public void ReloadConfig() => Load();

    public void Load() => AsyncOperation.Run("加载助手设置", async () =>
    {
        try
        {
            var config = await _configService.LoadConfigAsync();
            var agent = config.Agent ?? new AgentConfig();
            Providers.Clear();
            foreach (var p in agent.Providers)
                Providers.Add(AgentProviderEdit.From(p));
            _activeProviderId = agent.ActiveProviderId ?? string.Empty;
            SelectedProvider = Providers.FirstOrDefault();

            Agents.Clear();
            var agentList = agent.Agents is { Length: > 0 } ? agent.Agents : ChatAgentConfig.Defaults();
            foreach (var a in agentList)
                Agents.Add(ChatAgentEdit.From(a));
            _activeAgentId = agent.ActiveAgentId ?? string.Empty;
            SelectedAgent = Agents.FirstOrDefault(a => a.Id == _activeAgentId) ?? Agents.FirstOrDefault();

            McpServers.Clear();
            foreach (var m in AgentMcpServerConfig.Normalize(agent.McpServers))
                McpServers.Add(McpServerEdit.From(m));
            SelectedMcpServer = McpServers.FirstOrDefault();

            SystemPrompt = agent.SystemPrompt;
            // 目录设置只读展示：优先旧配置显式值（如暂不迁移的旧工作区），否则跟随数据目录默认布局。
            SkillsDir = ConfigPaths.EffectiveSkillsDir(agent.SkillsDir);
            WorkspaceDir = ConfigPaths.EffectiveWorkspaceDir(agent.WorkspaceDir);
            McpServerPath = agent.McpServerPath;
        ContextLimit = agent.ContextLimit.ToString();
        ContextTokenLimit = agent.ContextTokenLimit.ToString();
        ColdStartRecentTurns = agent.ColdStartRecentTurns.ToString();
            AutoSummarize = agent.AutoSummarize;
            ToolResultMaxChars = agent.ToolResultMaxChars.ToString();
            CompactToolDescriptions = agent.CompactToolDescriptions;
            SpillLargeToolResults = agent.SpillLargeToolResults;
            SpillDir = ConfigPaths.EffectiveSpillsDir(agent.SpillDir);
            SpillRetentionDays = agent.SpillRetentionDays.ToString();
            EnableSubAgent = agent.EnableSubAgent;
            SubAgentMaxIterations = agent.SubAgentMaxIterations.ToString();
            SubAgentTimeoutSeconds = agent.SubAgentTimeoutSeconds.ToString();
            SubAgentSummaryMaxChars = agent.SubAgentSummaryMaxChars.ToString();
            WorkLogEnabled = agent.WorkLog?.Enabled ?? true;
            WorkLogDir = ConfigPaths.EffectiveWorkLogDir(agent.WorkLog?.Dir, agent.WorkspaceDir);
            WorkLogIncludeFailures = agent.WorkLog?.IncludeFailures ?? true;
            WorkLogIncludeReadOnly = agent.WorkLog?.IncludeReadOnly ?? false;
            ResponseStyle = string.IsNullOrWhiteSpace(agent.ResponseStyle) ? "concise" : agent.ResponseStyle;
            SelectedProfile = agent.Profile.ToString().ToLowerInvariant();
            MaxToolIterations = agent.MaxToolIterations.ToString();
            BudgetMaxTurnSeconds = (agent.Budget?.MaxTurnSeconds ?? 0).ToString();
            BudgetMaxSessionCost = (agent.Budget?.MaxSessionCost ?? 0).ToString();
            ReadOnly = agent.ReadOnly;

            ToolGroupOptions.Clear();
            var enabledGroups = new HashSet<string>(agent.AllowedToolGroups ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            foreach (var group in ToolGroups.All)
                ToolGroupOptions.Add(new GroupOption(group, GroupLabel(group), enabledGroups.Count == 0 || enabledGroups.Contains(group)));

            MemoryEnabled = agent.Memory?.Enabled ?? false;
            MemoryEndpoint = agent.Memory?.Endpoint ?? string.Empty;
            MemoryModel = agent.Memory?.Model ?? string.Empty;
            MemoryApiKey = agent.Memory?.ApiKey ?? string.Empty;
            MemoryTopK = (agent.Memory?.TopK ?? 5).ToString();
            MemoryRecallThreshold = FormatRecallThreshold(agent.Memory?.RecallThreshold ?? AgentMemoryConfig.DefaultRecallThreshold);

            RetentionMaxSessions = agent.RetentionMaxSessions.ToString();
            RetentionMaxMessages = agent.RetentionMaxMessages.ToString();
            RetentionDays = agent.RetentionDays.ToString();

            var lt = agent.LocalTerminal ?? new LocalTerminalConfig();
            LocalEnabled = lt.Enabled;
            LocalShellPath = lt.ShellPath;
            LocalWorkingDirectory = lt.WorkingDirectory;
            LocalAllowedCommands = string.Join(Environment.NewLine, lt.AllowedCommands ?? Array.Empty<string>());
            LocalTimeoutSeconds = lt.TimeoutSeconds.ToString();
            LocalMaxOutputChars = lt.MaxOutputChars.ToString();
            LocalAutoApproved.Clear();
            _autoApprovedRules.Clear();
            foreach (var c in lt.AutoApprovedCommands ?? Array.Empty<string>())
            {
                var rule = AutoApprovedCommandRule.IsEncoded(c) ? c : AutoApprovedCommandRule.Create(c);
                _autoApprovedRules.Add(rule);
                LocalAutoApproved.Add(AutoApprovedCommandRule.Display(rule));
            }

            await LoadProfileSuggestionAsync();
            StatusMessage = "已加载";
        }
        catch (Exception ex)
        {
            StatusMessage = "加载失败: " + ex.Message;
        }
    });

    private async Task LoadProfileSuggestionAsync()
    {
        try
        {
            var sessions = await _contextStore.ListSessionsAsync();
            var latest = sessions.FirstOrDefault();
            _suggestedProfile = string.Empty;
            SuggestedProfileText = string.Empty;
            if (latest is not null)
            {
                var messages = await _contextStore.GetMessagesAsync(latest.Id);
                var firstUser = messages.FirstOrDefault(m => m.Role == "user")?.Content;
                var suggestion = ToolProfileSuggester.Suggest(firstUser);
                if (suggestion is not null)
                {
                    _suggestedProfile = suggestion.Value.ToString().ToLowerInvariant();
                    SuggestedProfileText = $"最近会话更像「{_suggestedProfile}」模式，可一键采用";
                }
            }
            OnPropertyChanged(nameof(HasProfileSuggestion));
        }
        catch
        {
            _suggestedProfile = string.Empty;
            SuggestedProfileText = string.Empty;
            OnPropertyChanged(nameof(HasProfileSuggestion));
        }
    }

    public void Save() => AsyncOperation.Run("保存助手设置", SaveAsync);

    public async Task SaveAsync()
    {
        try
        {
            var config = await _configService.LoadConfigAsync();
            config.Agent ??= new AgentConfig();
            config.Agent.Providers = Providers.Select(p => p.ToModel()).ToArray();
            config.Agent.ActiveProviderId = _activeProviderId ?? string.Empty;
            config.Agent.Agents = Agents.Select(a => a.ToModel()).ToArray();
            // 当前智能体被删除时回退到第一个（空列表由运行时优雅回退到无智能体提示）
            var activeAgent = Agents.FirstOrDefault(a => a.Id == _activeAgentId) ?? Agents.FirstOrDefault();
            config.Agent.ActiveAgentId = activeAgent?.Id ?? string.Empty;
            config.Agent.McpServers = AgentMcpServerConfig.Normalize(McpServers.Select(m => m.ToModel()).ToArray());
            config.Agent.SystemPrompt = SystemPrompt ?? string.Empty;
            // 5 个目录覆盖字段（skillsDir/workspaceDir/spillDir/workLog.dir/web.jobsRoot）在设置页已改为只读，
            // 不在此写入：保持 config.json 原值（通常为空跟随数据目录；暂不迁移场景保留指向旧工作区的覆盖值）。
            config.Agent.McpServerPath = McpServerPath ?? string.Empty;
        config.Agent.ContextLimit = (int)Math.Max(0, ParseLong(ContextLimit, 40));
        config.Agent.ContextTokenLimit = (int)Math.Max(0, ParseLong(ContextTokenLimit, 96000));
        config.Agent.ColdStartRecentTurns = (int)Math.Max(0, ParseLong(ColdStartRecentTurns, 30));
            config.Agent.AutoSummarize = AutoSummarize;
            config.Agent.ToolResultMaxChars = (int)Math.Max(0, ParseLong(ToolResultMaxChars, 4000));
            config.Agent.CompactToolDescriptions = CompactToolDescriptions;
            config.Agent.SpillLargeToolResults = SpillLargeToolResults;
            config.Agent.SpillRetentionDays = (int)Math.Max(0, ParseLong(SpillRetentionDays, 7));
            config.Agent.EnableSubAgent = EnableSubAgent;
            config.Agent.SubAgentMaxIterations = (int)Math.Clamp(ParseLong(SubAgentMaxIterations, 8), 0, 20);
            config.Agent.SubAgentTimeoutSeconds = (int)Math.Clamp(ParseLong(SubAgentTimeoutSeconds, 240), 0, 3600);
            config.Agent.SubAgentSummaryMaxChars = (int)Math.Clamp(ParseLong(SubAgentSummaryMaxChars, 2000), 0, 8000);
            config.Agent.WorkLog ??= new AgentWorkLogConfig();
            config.Agent.WorkLog.Enabled = WorkLogEnabled;
            config.Agent.WorkLog.IncludeFailures = WorkLogIncludeFailures;
            config.Agent.WorkLog.IncludeReadOnly = WorkLogIncludeReadOnly;
            config.Agent.ResponseStyle = string.IsNullOrWhiteSpace(ResponseStyle) ? "concise" : ResponseStyle;
            config.Agent.Profile = Enum.TryParse<AgentToolProfile>(SelectedProfile, ignoreCase: true, out var profile)
                ? profile : AgentToolProfile.Auto;
            config.Agent.MaxToolIterations = (int)Math.Max(1, ParseLong(MaxToolIterations, 20));
            config.Agent.Budget ??= new AgentBudgetConfig();
            config.Agent.Budget.MaxTurnSeconds = (int)Math.Max(0, ParseLong(BudgetMaxTurnSeconds, 0));
            config.Agent.Budget.MaxSessionCost = Math.Max(0, ParseDouble(BudgetMaxSessionCost, 0));
            config.Agent.ReadOnly = ReadOnly;

            var checkedGroups = ToolGroupOptions.Where(o => o.IsChecked).Select(o => o.Key).ToArray();
            config.Agent.AllowedToolGroups = checkedGroups.Length == ToolGroups.All.Length ? Array.Empty<string>() : checkedGroups;

            config.Agent.Memory ??= new AgentMemoryConfig();
            config.Agent.Memory.Enabled = MemoryEnabled;
            config.Agent.Memory.Endpoint = MemoryEndpoint ?? string.Empty;
            config.Agent.Memory.Model = MemoryModel ?? string.Empty;
            config.Agent.Memory.ApiKey = MemoryApiKey;
            config.Agent.Memory.TopK = (int)Math.Max(1, ParseLong(MemoryTopK, 5));
            config.Agent.Memory.RecallThreshold = NormalizeRecallThreshold(MemoryRecallThreshold);
            // 回写归一化结果：非法输入（如 0 / 1.5 / 空）已回退默认，界面显示值与运行时生效值保持一致。
            MemoryRecallThreshold = FormatRecallThreshold(config.Agent.Memory.RecallThreshold);

            config.Agent.RetentionMaxSessions = (int)Math.Max(0, ParseLong(RetentionMaxSessions, 50));
            config.Agent.RetentionMaxMessages = (int)Math.Max(0, ParseLong(RetentionMaxMessages, 200));
            config.Agent.RetentionDays = (int)Math.Max(0, ParseLong(RetentionDays, 90));

            config.Agent.LocalTerminal ??= new LocalTerminalConfig();
            config.Agent.LocalTerminal.Enabled = LocalEnabled;
            config.Agent.LocalTerminal.ShellPath = LocalShellPath ?? string.Empty;
            config.Agent.LocalTerminal.WorkingDirectory = LocalWorkingDirectory ?? string.Empty;
            var allowed = (LocalAllowedCommands ?? string.Empty)
                .Split(new[] { '\r', '\n', ',', ';', '\t' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            config.Agent.LocalTerminal.AllowedCommands = allowed.Length == 0
                ? LocalTerminalConfig.DefaultAllowedCommands() : allowed;
            config.Agent.LocalTerminal.TimeoutSeconds = (int)Math.Clamp(ParseLong(LocalTimeoutSeconds, 60), 1, 1800);
            config.Agent.LocalTerminal.MaxOutputChars = (int)Math.Max(200, ParseLong(LocalMaxOutputChars, 200000));
            config.Agent.LocalTerminal.AutoApprovedCommands = _autoApprovedRules.ToArray();

            await _configService.SaveConfigAsync(config);
            StatusMessage = "已保存（重新打开「AI 运维助手」生效）";
        }
        catch (Exception ex)
        {
            StatusMessage = "保存失败: " + ex.Message;
        }
    }

    private static long ParseLong(string? text, long fallback) =>
        long.TryParse(text?.Trim(), out var v) && v >= 0 ? v : fallback;

    private static double ParseDouble(string? text, double fallback) =>
        double.TryParse(text?.Trim(), out var v) && v >= 0 ? v : fallback;

    private static string GroupLabel(string key) => key switch
    {
        "ssh" => "SSH服务器/快照",
        "command" => "命令执行/提权",
        "fileTransfer" => "文件传输",
        "datasource" => "数据源",
        "mysql" => "MySQL",
        "postgres" => "PostgreSQL",
        "redis" => "Redis",
        "docker" => "Docker容器",
        "service" => "systemd服务",
        "log" => "日志文件",
        "java" => "JVM",
        "topology" => "拓扑",
        "app" => "应用体检",
        "guide" => "指南/自检",
        _ => key
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>设置界面里可编辑的大模型厂家配置（endpoint/key 共享，下挂多个模型）。</summary>
public class AgentProviderEdit : INotifyPropertyChanged
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    private string _name = string.Empty;
    public string Name { get => _name; set => Set(ref _name, value); }

    private string _type = "openai";
    public string Type { get => _type; set => Set(ref _type, value); }

    private string _endpoint = string.Empty;
    public string Endpoint { get => _endpoint; set => Set(ref _endpoint, value); }

    /// <summary>该厂家下的模型列表（勾选启用 + 逐模型视觉）。</summary>
    public ObservableCollection<ModelItemEdit> Models { get; } = new();

    private string _apiKey = string.Empty;
    public string ApiKey { get => _apiKey; set => Set(ref _apiKey, value); }

    private bool _enabled = true;
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }

    private string _temperature = "0.3";
    public string Temperature { get => _temperature; set => Set(ref _temperature, value); }

    private string _maxTokens = "0";
    public string MaxTokens { get => _maxTokens; set => Set(ref _maxTokens, value); }

    private string _timeoutSeconds = "120";
    public string TimeoutSeconds { get => _timeoutSeconds; set => Set(ref _timeoutSeconds, value); }

    private string _maxRetries = "1";
    public string MaxRetries { get => _maxRetries; set => Set(ref _maxRetries, value); }

    private string _maxConcurrency = "3";
    public string MaxConcurrency { get => _maxConcurrency; set => Set(ref _maxConcurrency, value); }

    private bool _supportsVision;
    public bool SupportsVision { get => _supportsVision; set => Set(ref _supportsVision, value); }

    public static AgentProviderEdit From(AgentProviderGroupConfig p)
    {
        var edit = new AgentProviderEdit
        {
            Id = p.Id,
            Name = p.Name,
            Type = p.Type,
            Endpoint = p.Endpoint,
            ApiKey = p.ApiKey ?? string.Empty,
            Enabled = p.Enabled,
            Temperature = p.Temperature.ToString("0.##"),
            MaxTokens = p.MaxTokens.ToString(),
            TimeoutSeconds = p.TimeoutSeconds.ToString(),
            MaxRetries = p.MaxRetries.ToString(),
            MaxConcurrency = p.MaxConcurrency.ToString(),
            SupportsVision = p.SupportsVision
        };
        foreach (var m in p.Models ?? Array.Empty<AgentModelConfig>())
        {
            if (m is not null)
                edit.Models.Add(ModelItemEdit.From(m));
        }
        return edit;
    }

    public AgentProviderGroupConfig ToModel() => new()
    {
        Id = string.IsNullOrWhiteSpace(Id) ? Guid.NewGuid().ToString("N") : Id,
        Name = Name ?? string.Empty,
        Type = string.IsNullOrWhiteSpace(Type) ? "openai" : Type.Trim(),
        Endpoint = Endpoint ?? string.Empty,
        ApiKey = ApiKey,
        Enabled = Enabled,
        Temperature = double.TryParse(Temperature, out var t) ? t : 0.3,
        MaxTokens = int.TryParse(MaxTokens, out var m) && m > 0 ? m : 0,
        TimeoutSeconds = int.TryParse(TimeoutSeconds, out var to) && to > 0 ? to : 120,
        MaxRetries = int.TryParse(MaxRetries, out var mr) && mr >= 0 ? mr : 1,
        MaxConcurrency = int.TryParse(MaxConcurrency, out var mc) && mc > 0 ? mc : 3,
        SupportsVision = SupportsVision,
        Models = Models.Where(x => !string.IsNullOrWhiteSpace(x.Name)).Select(x => x.ToModel()).ToArray()
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>设置界面里可编辑的单个模型条目（模型名 + 启用 + 视觉）。</summary>
public class ModelItemEdit : INotifyPropertyChanged
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    private string _name = string.Empty;
    public string Name { get => _name; set => Set(ref _name, value); }

    private bool _enabled = true;
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }

    private bool _supportsVision;
    public bool SupportsVision { get => _supportsVision; set => Set(ref _supportsVision, value); }

    private string _inputPrice = "0";
    public string InputPrice { get => _inputPrice; set => Set(ref _inputPrice, value); }

    private string _outputPrice = "0";
    public string OutputPrice { get => _outputPrice; set => Set(ref _outputPrice, value); }

    public static ModelItemEdit From(AgentModelConfig m) => new()
    {
        Id = m.Id,
        Name = m.Name,
        Enabled = m.Enabled,
        SupportsVision = m.SupportsVision,
        InputPrice = m.InputPricePerMTok.ToString("0.####"),
        OutputPrice = m.OutputPricePerMTok.ToString("0.####")
    };

    public AgentModelConfig ToModel() => new()
    {
        Id = string.IsNullOrWhiteSpace(Id) ? Guid.NewGuid().ToString("N") : Id,
        Name = Name?.Trim() ?? string.Empty,
        Enabled = Enabled,
        SupportsVision = SupportsVision,
        InputPricePerMTok = double.TryParse(InputPrice, out var ip) ? ip : 0,
        OutputPricePerMTok = double.TryParse(OutputPrice, out var op) ? op : 0
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>工具分组勾选项。</summary>
public class GroupOption : INotifyPropertyChanged
{
    public GroupOption(string key, string label, bool isChecked)
    {
        Key = key;
        Label = label;
        _isChecked = isChecked;
    }

    public string Key { get; }
    public string Label { get; }

    private bool _isChecked;
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value) return;
            _isChecked = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>设置界面里可编辑的智能体条目（名称/描述/系统提示附加段/回答风格覆盖）。</summary>
public class ChatAgentEdit : INotifyPropertyChanged
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    private string _name = string.Empty;
    public string Name { get => _name; set => Set(ref _name, value); }

    private string _description = string.Empty;
    public string Description { get => _description; set => Set(ref _description, value); }

    private string _systemPrompt = string.Empty;
    public string SystemPrompt { get => _systemPrompt; set => Set(ref _systemPrompt, value); }

    private string _responseStyle = string.Empty;
    public string ResponseStyle { get => _responseStyle; set => Set(ref _responseStyle, value); }

    private bool _builtin;
    public bool Builtin { get => _builtin; set => Set(ref _builtin, value); }

    public string BuiltinText => Builtin ? "预置" : "自定义";

    public static ChatAgentEdit From(ChatAgentConfig a) => new()
    {
        Id = string.IsNullOrWhiteSpace(a.Id) ? Guid.NewGuid().ToString("N") : a.Id,
        Name = a.Name ?? string.Empty,
        Description = a.Description ?? string.Empty,
        SystemPrompt = a.SystemPrompt ?? string.Empty,
        ResponseStyle = a.ResponseStyle ?? string.Empty,
        Builtin = a.Builtin
    };

    public ChatAgentConfig ToModel() => new()
    {
        Id = string.IsNullOrWhiteSpace(Id) ? Guid.NewGuid().ToString("N") : Id,
        Name = Name?.Trim() ?? string.Empty,
        Description = Description?.Trim() ?? string.Empty,
        SystemPrompt = SystemPrompt ?? string.Empty,
        ResponseStyle = string.IsNullOrWhiteSpace(ResponseStyle) ? null : ResponseStyle.Trim(),
        Builtin = Builtin
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>MCP 服务器编辑项（“MCP 服务器”标签页）；内置条目只允许启停。</summary>
public class McpServerEdit : INotifyPropertyChanged
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>内置 LitSSH MCP（传输配置固定，UI 只读）。</summary>
    public bool Builtin { get; set; }

    private string _name = string.Empty;
    public string Name { get => _name; set => Set(ref _name, value); }

    private bool _enabled;
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (!Set(ref _enabled, value)) return;
            OnPropertyChanged(nameof(EnabledText));
            OnPropertyChanged(nameof(EnableButtonText));
        }
    }

    private string _transport = "stdio";
    public string Transport
    {
        get => _transport;
        set
        {
            if (!Set(ref _transport, value)) return;
            OnPropertyChanged(nameof(IsHttp));
            OnPropertyChanged(nameof(ShowStdio));
            OnPropertyChanged(nameof(ShowHttp));
        }
    }

    private string _command = string.Empty;
    public string Command { get => _command; set => Set(ref _command, value); }

    /// <summary>启动参数（UI 多行文本，每行一个）。</summary>
    private string _argsText = string.Empty;
    public string ArgsText { get => _argsText; set => Set(ref _argsText, value); }

    /// <summary>环境变量（UI 多行文本，每行 <c>KEY=VALUE</c>，值落盘为 DPAPI 密文）。</summary>
    private string _envText = string.Empty;
    public string EnvText { get => _envText; set => Set(ref _envText, value); }

    private string _url = string.Empty;
    public string Url { get => _url; set => Set(ref _url, value); }

    /// <summary>附加请求头（UI 多行文本，每行 <c>Name: Value</c>）。</summary>
    private string _headersText = string.Empty;
    public string HeadersText { get => _headersText; set => Set(ref _headersText, value); }

    private string _lastError = string.Empty;
    public string LastError { get => _lastError; set => Set(ref _lastError, value); }

    private string _lastValidatedAt = string.Empty;
    public string LastValidatedAt { get => _lastValidatedAt; set => Set(ref _lastValidatedAt, value); }

    private int _lastToolCount;
    public int LastToolCount { get => _lastToolCount; set => Set(ref _lastToolCount, value); }

    public bool IsHttp => string.Equals(Transport, "http", StringComparison.OrdinalIgnoreCase);
    public bool ShowStdio => !Builtin && !IsHttp;
    public bool ShowHttp => !Builtin && IsHttp;
    public bool IsExternal => !Builtin;

    public string EnabledText => Enabled ? "启用中" : "已停用";

    /// <summary>启停按钮文案（同一按钮按状态切换语义）。</summary>
    public string EnableButtonText => Enabled ? "停用" : "启用";
    public string TypeText => Builtin ? "内置" : "外部";
    public string TransportText => Builtin ? "stdio（本机子进程）" : Transport;

    public string ValidationText
    {
        get
        {
            if (string.IsNullOrEmpty(LastValidatedAt))
                return "尚未校验";
            return string.IsNullOrEmpty(LastError)
                ? $"上次校验 {LastValidatedAt} · {LastToolCount} 个工具"
                : $"上次校验 {LastValidatedAt} 失败: {LastError}";
        }
    }

    public void ApplyValidation(McpValidationResult result)
    {
        LastError = result.Ok ? string.Empty : result.Error ?? "连接失败";
        LastToolCount = result.Ok ? result.ToolCount : 0;
        LastValidatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        OnPropertyChanged(nameof(ValidationText));
    }

    public static McpServerEdit From(AgentMcpServerConfig m) => new()
    {
        Id = string.IsNullOrWhiteSpace(m.Id) ? Guid.NewGuid().ToString("N") : m.Id,
        Name = m.Name ?? string.Empty,
        Builtin = m.Builtin,
        Enabled = m.Enabled,
        Transport = string.Equals(m.Transport, "http", StringComparison.OrdinalIgnoreCase) ? "http" : "stdio",
        Command = m.Command ?? string.Empty,
        ArgsText = string.Join(Environment.NewLine, m.Args ?? Array.Empty<string>()),
        EnvText = string.Join(Environment.NewLine, m.Env ?? Array.Empty<string>()),
        Url = m.Url ?? string.Empty,
        HeadersText = string.Join(Environment.NewLine, m.Headers ?? Array.Empty<string>()),
        LastError = m.LastError ?? string.Empty,
        LastValidatedAt = m.LastValidatedAt ?? string.Empty,
        LastToolCount = m.LastToolCount,
    };

    public AgentMcpServerConfig ToModel() => new()
    {
        Id = string.IsNullOrWhiteSpace(Id) ? Guid.NewGuid().ToString("N") : Id,
        Name = string.IsNullOrWhiteSpace(Name) ? (Builtin ? "LitSSH MCP（内置）" : "MCP 服务器") : Name.Trim(),
        Builtin = Builtin,
        Enabled = Enabled,
        Transport = Builtin ? "stdio" : (IsHttp ? "http" : "stdio"),
        Command = Command?.Trim() ?? string.Empty,
        Args = SplitLines(ArgsText),
        Env = SplitLines(EnvText),
        Url = Url?.Trim() ?? string.Empty,
        Headers = SplitLines(HeadersText),
        LastError = LastError ?? string.Empty,
        LastValidatedAt = LastValidatedAt ?? string.Empty,
        LastToolCount = LastToolCount,
    };

    private static string[] SplitLines(string? text) =>
        (text ?? string.Empty)
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}
