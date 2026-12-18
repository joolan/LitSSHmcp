using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using AsyncOperation = LitSSHmcp.App.Services.AsyncOperation;
using LitSSHmcp.App.Services;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Security;
using LitSSHmcp.Core.Services.Storage;

namespace LitSSHmcp.App.ViewModels;

public class SecuritySettingsViewModel : INotifyPropertyChanged, IConfigReloadable
{
    private readonly IConfigService _configService;

    private bool _mcpEnabled = true;
    private string _blockedCommands = string.Empty;
    private string _sensitiveCommands = string.Empty;
    private string _sensitivePatterns = string.Empty;
    private bool _scriptRulesEnabled = true;
    private string _scriptExtraBlockedPatterns = string.Empty;
    private string _scriptExtraSensitivePatterns = string.Empty;
    private string _scriptDisabledRuleLabels = string.Empty;
    private string _sqlBlockedPatterns = string.Empty;
    private string _sqlSensitivePatterns = string.Empty;
    private bool _fileTransferEnabled = true;
    private bool _fileTransferRequireApproval = true;
    private string _maxFileSizeMb = "100";
    private string _allowedLocalPaths = string.Empty;
    private string _allowedRemotePaths = string.Empty;
    private string _sshHostKeyMode = "Tofu";
    private string _discoveryPaths = string.Empty;
    private bool _discoveryUseSudo;
    private string _logAllowedPaths = string.Empty;
    private string _maxConcurrent = "3";
    private string _maxPerMinute = "60";
    private string _maxConcurrentBackups = "2";
    private bool _auditStoreSqlText = true;
    private bool _auditMaskLiterals;
    private string _auditRetentionDays = "90";
    private string _approvalTimeout = "45";
    private bool _approvalTopMost = true;
    private string _approvalStyle = "dialog";
    private int _approvalModeIndex;
    private int _approvalChannelIndex;
    private string[]? _loadedChannels;
    private string _maskingRules = string.Empty;
    private bool _snapshotUseSudo = true;
    private string _snapshotRetention = "30";
    private string _snapshotTimeout = "180";
    private string _snapshotMinRefresh = "60";
    private bool _snapshotCollectAccounts = true;
    private bool _snapshotCollectAuthorizedKeys = true;
    private bool _snapshotCollectLoginHistory = true;
    private bool _connectionPoolEnabled = true;
    private string _connectionPoolIdle = "300";
    private string _connectionPoolKeepAlive = "30";
    private string _connectionPoolConnectTimeout = "20";
    private string _connectionPoolMaxPerServer = "1";
    private string _connectionPoolAcquireTimeout = "30";
    private bool _authzEnabled = true;
    private string _webJobsRoot = string.Empty;
    private string _statusMessage = string.Empty;

    public SecuritySettingsViewModel(IConfigService? configService = null)
    {
        _configService = configService ?? AppServiceFactory.CreateConfigService();
        Load();
    }

    public bool McpEnabled { get => _mcpEnabled; set => Set(ref _mcpEnabled, value); }
    public string BlockedCommands { get => _blockedCommands; set => Set(ref _blockedCommands, value); }
    public string SensitiveCommands { get => _sensitiveCommands; set => Set(ref _sensitiveCommands, value); }
    public string SensitivePatterns { get => _sensitivePatterns; set => Set(ref _sensitivePatterns, value); }
    public bool ScriptRulesEnabled { get => _scriptRulesEnabled; set => Set(ref _scriptRulesEnabled, value); }
    public string ScriptExtraBlockedPatterns { get => _scriptExtraBlockedPatterns; set => Set(ref _scriptExtraBlockedPatterns, value); }
    public string ScriptExtraSensitivePatterns { get => _scriptExtraSensitivePatterns; set => Set(ref _scriptExtraSensitivePatterns, value); }
    public string ScriptDisabledRuleLabels { get => _scriptDisabledRuleLabels; set => Set(ref _scriptDisabledRuleLabels, value); }

    /// <summary>内置脚本规则标签提示（设置页展示，供"禁用的内置规则标签"参照）。</summary>
    public string BuiltinScriptRuleLabelsHint => string.Join(" / ", ScriptRiskAnalyzer.BuiltinRuleLabels);
    public string SqlBlockedPatterns { get => _sqlBlockedPatterns; set => Set(ref _sqlBlockedPatterns, value); }
    public string SqlSensitivePatterns { get => _sqlSensitivePatterns; set => Set(ref _sqlSensitivePatterns, value); }
    public bool FileTransferEnabled { get => _fileTransferEnabled; set => Set(ref _fileTransferEnabled, value); }
    public bool FileTransferRequireApproval { get => _fileTransferRequireApproval; set => Set(ref _fileTransferRequireApproval, value); }
    public string MaxFileSizeMb { get => _maxFileSizeMb; set => Set(ref _maxFileSizeMb, value); }
    public string AllowedLocalPaths { get => _allowedLocalPaths; set => Set(ref _allowedLocalPaths, value); }
    public string AllowedRemotePaths { get => _allowedRemotePaths; set => Set(ref _allowedRemotePaths, value); }
    public string SshHostKeyMode { get => _sshHostKeyMode; set => Set(ref _sshHostKeyMode, value); }
    public string DiscoveryPaths { get => _discoveryPaths; set => Set(ref _discoveryPaths, value); }
    public bool DiscoveryUseSudo { get => _discoveryUseSudo; set => Set(ref _discoveryUseSudo, value); }
    public string LogAllowedPaths { get => _logAllowedPaths; set => Set(ref _logAllowedPaths, value); }
    public string MaxConcurrent { get => _maxConcurrent; set => Set(ref _maxConcurrent, value); }
    public string MaxPerMinute { get => _maxPerMinute; set => Set(ref _maxPerMinute, value); }
    public string MaxConcurrentBackups { get => _maxConcurrentBackups; set => Set(ref _maxConcurrentBackups, value); }
    public bool AuditStoreSqlText { get => _auditStoreSqlText; set => Set(ref _auditStoreSqlText, value); }
    public bool AuditMaskLiterals { get => _auditMaskLiterals; set => Set(ref _auditMaskLiterals, value); }
    public string AuditRetentionDays { get => _auditRetentionDays; set => Set(ref _auditRetentionDays, value); }
    public string ApprovalTimeout { get => _approvalTimeout; set => Set(ref _approvalTimeout, value); }
    public bool ApprovalTopMost { get => _approvalTopMost; set => Set(ref _approvalTopMost, value); }
    public string ApprovalStyle { get => _approvalStyle; set => Set(ref _approvalStyle, value); }
    public int ApprovalModeIndex { get => _approvalModeIndex; set => Set(ref _approvalModeIndex, value); }
    public string[] ApprovalModeOptions { get; } = { "手动处理 (默认)", "自动允许授权 (危险)", "自动拒绝授权" };
    public int ApprovalChannelIndex { get => _approvalChannelIndex; set => Set(ref _approvalChannelIndex, value); }
    public string[] ApprovalChannelOptions { get; } = { "桌面弹窗 (desktop)", "命令行带外 (cli)", "桌面 + 命令行" };
    public string MaskingRules { get => _maskingRules; set => Set(ref _maskingRules, value); }
    public bool SnapshotUseSudo { get => _snapshotUseSudo; set => Set(ref _snapshotUseSudo, value); }
    public string SnapshotRetention { get => _snapshotRetention; set => Set(ref _snapshotRetention, value); }
    public string SnapshotTimeout { get => _snapshotTimeout; set => Set(ref _snapshotTimeout, value); }
    public string SnapshotMinRefresh { get => _snapshotMinRefresh; set => Set(ref _snapshotMinRefresh, value); }
    public bool SnapshotCollectAccounts { get => _snapshotCollectAccounts; set => Set(ref _snapshotCollectAccounts, value); }
    public bool SnapshotCollectAuthorizedKeys { get => _snapshotCollectAuthorizedKeys; set => Set(ref _snapshotCollectAuthorizedKeys, value); }
    public bool SnapshotCollectLoginHistory { get => _snapshotCollectLoginHistory; set => Set(ref _snapshotCollectLoginHistory, value); }
    public bool ConnectionPoolEnabled { get => _connectionPoolEnabled; set => Set(ref _connectionPoolEnabled, value); }
    public string ConnectionPoolIdle { get => _connectionPoolIdle; set => Set(ref _connectionPoolIdle, value); }
    public string ConnectionPoolKeepAlive { get => _connectionPoolKeepAlive; set => Set(ref _connectionPoolKeepAlive, value); }
    public string ConnectionPoolConnectTimeout { get => _connectionPoolConnectTimeout; set => Set(ref _connectionPoolConnectTimeout, value); }
    public string ConnectionPoolMaxPerServer { get => _connectionPoolMaxPerServer; set => Set(ref _connectionPoolMaxPerServer, value); }
    public string ConnectionPoolAcquireTimeout { get => _connectionPoolAcquireTimeout; set => Set(ref _connectionPoolAcquireTimeout, value); }

    /// <summary>Web 授权矩阵启用开关（config.security.authorization.enabled；关闭=放弃该防线）。</summary>
    public bool AuthzEnabled { get => _authzEnabled; set => Set(ref _authzEnabled, value); }

    /// <summary>Web 授权矩阵规则行（界面上的可编辑集合）。</summary>
    public ObservableCollection<AuthzRuleRow> AuthzRules { get; } = new();

    /// <summary>可信脚本哈希（完整 SHA-256；仅跳过脚本内容硬拦截，仍需人工审批）。</summary>
    public ObservableCollection<TrustedScriptHashRow> TrustedScriptHashes { get; } = new();

    /// <summary>允许下发 Web 的外部连接器（来自 agent.mcpServers 非内置条目）。</summary>
    public ObservableCollection<WebConnectorOption> WebConnectors { get; } = new();

    /// <summary>Web 会话工作区根只读展示（实际生效路径：显式 web.jobsRoot 优先，否则 &lt;数据目录&gt;\jobs）。</summary>
    public string WebJobsRoot { get => _webJobsRoot; set => Set(ref _webJobsRoot, value); }

    public string StatusMessage
    {
        get => _statusMessage;
        set => Set(ref _statusMessage, value);
    }

    public void ReloadConfig() => Load();

    public void Load() => AsyncOperation.Run("加载安全设置", async () =>
    {
        try
        {
            var config = await _configService.LoadConfigAsync();
            var s = config.Security;

            McpEnabled = s.Enabled;
            BlockedCommands = Join(s.CommandFilter.BlockedCommands);
            SensitiveCommands = Join(s.CommandFilter.SensitiveCommands);
            SensitivePatterns = Join(s.CommandFilter.SensitivePatterns);
            ScriptRulesEnabled = s.ScriptRules.Enabled;
            ScriptExtraBlockedPatterns = Join(s.ScriptRules.ExtraBlockedPatterns);
            ScriptExtraSensitivePatterns = Join(s.ScriptRules.ExtraSensitivePatterns);
            ScriptDisabledRuleLabels = Join(s.ScriptRules.DisabledBuiltinRuleLabels);
            TrustedScriptHashes.Clear();
            foreach (var entry in s.ScriptRules.TrustedScriptHashes ?? Array.Empty<TrustedScriptHash>())
            {
                TrustedScriptHashes.Add(new TrustedScriptHashRow
                {
                    Sha256 = entry.Sha256,
                    Label = entry.Label,
                    Note = entry.Note ?? string.Empty,
                    AddedAt = entry.AddedAt
                });
            }
            SqlBlockedPatterns = Join(s.SqlFilter.BlockedPatterns);
            SqlSensitivePatterns = Join(s.SqlFilter.SensitivePatterns);

            FileTransferEnabled = s.FileTransfer.Enabled;
            FileTransferRequireApproval = s.FileTransfer.RequireApproval;
            MaxFileSizeMb = (s.FileTransfer.MaxFileSizeBytes / 1024 / 1024).ToString();
            AllowedLocalPaths = Join(s.FileTransfer.AllowedLocalPaths);
            AllowedRemotePaths = Join(s.FileTransfer.AllowedRemotePaths);

            SshHostKeyMode = s.SshHostKey.Mode.ToString();
            DiscoveryPaths = Join(s.Discovery.AllowedSearchPaths);
            DiscoveryUseSudo = s.Discovery.UseSudo;
            LogAllowedPaths = Join(s.Logs.AllowedPaths);
            MaxConcurrent = s.Limits.MaxConcurrentPerTarget.ToString();
            MaxPerMinute = s.Limits.MaxCallsPerMinutePerTarget.ToString();
            MaxConcurrentBackups = s.Limits.MaxConcurrentBackups.ToString();

            AuditStoreSqlText = s.Audit.StoreSqlText;
            AuditMaskLiterals = s.Audit.MaskLiterals;
            AuditRetentionDays = s.Audit.RetentionDays.ToString();
            ApprovalTimeout = s.Approval.TimeoutSeconds.ToString();
            ApprovalTopMost = s.Approval.TopMost;
            ApprovalStyle = s.Approval.Style;
            ApprovalModeIndex = ResolveApprovalModeIndex(s.Approval.Mode);
            _loadedChannels = s.Approval.Channels;
            ApprovalChannelIndex = ResolveChannelIndex(s.Approval.Channels);
            MaskingRules = Join(s.Masking.Rules.Select(r => $"{r.Column}={r.Mode}").ToArray());

            SnapshotUseSudo = config.Snapshot.UseSudo;
            SnapshotRetention = config.Snapshot.RetentionPerServer.ToString();
            SnapshotTimeout = config.Snapshot.TimeoutSeconds.ToString();
            SnapshotMinRefresh = config.Snapshot.MinRefreshIntervalSeconds.ToString();
            SnapshotCollectAccounts = config.Snapshot.CollectAccounts;
            SnapshotCollectAuthorizedKeys = config.Snapshot.CollectAuthorizedKeys;
            SnapshotCollectLoginHistory = config.Snapshot.CollectLoginHistory;

            var pool = config.ConnectionPool ?? new ConnectionPoolConfig();
            ConnectionPoolEnabled = pool.Enabled;
            ConnectionPoolIdle = pool.IdleTimeoutSeconds.ToString();
            ConnectionPoolKeepAlive = pool.KeepAliveSeconds.ToString();
            ConnectionPoolConnectTimeout = pool.ConnectTimeoutSeconds.ToString();
            ConnectionPoolMaxPerServer = pool.MaxPerServer.ToString();
            ConnectionPoolAcquireTimeout = pool.AcquireTimeoutSeconds.ToString();

            var authz = s.Authorization ?? new AuthorizationConfig();
            AuthzEnabled = authz.Enabled;
            AuthzRules.Clear();
            foreach (var row in ToRows(authz))
                AuthzRules.Add(row);
            WebConnectors.Clear();
            foreach (var row in ToWebConnectorRows(config.Agent?.McpServers, authz.WebConnectors))
                WebConnectors.Add(row);

            WebJobsRoot = ConfigPaths.EffectiveJobsDir(config.Web?.JobsRoot);

            StatusMessage = "已加载当前安全配置";
        }
        catch (Exception ex)
        {
            StatusMessage = $"加载失败: {ex.Message}";
        }
    });

    public void Save() => AsyncOperation.Run("保存安全设置", async () =>
    {
        try
        {
            var config = await _configService.LoadConfigAsync();
            var s = config.Security;

            s.Enabled = McpEnabled;
            s.CommandFilter.BlockedCommands = Split(BlockedCommands);
            s.CommandFilter.SensitiveCommands = Split(SensitiveCommands);
            s.CommandFilter.SensitivePatterns = Split(SensitivePatterns);
            s.ScriptRules ??= new ScriptRiskConfig();
            s.ScriptRules.Enabled = ScriptRulesEnabled;
            s.ScriptRules.ExtraBlockedPatterns = Split(ScriptExtraBlockedPatterns);
            s.ScriptRules.ExtraSensitivePatterns = Split(ScriptExtraSensitivePatterns);
            s.ScriptRules.DisabledBuiltinRuleLabels = Split(ScriptDisabledRuleLabels);
            var trustedHashes = ToTrustedScriptHashes(TrustedScriptHashes, out var trustedError);
            if (trustedHashes is null)
            {
                StatusMessage = trustedError ?? "可信脚本哈希校验失败";
                return;
            }
            s.ScriptRules.TrustedScriptHashes = trustedHashes;
            s.SqlFilter.BlockedPatterns = Split(SqlBlockedPatterns);
            s.SqlFilter.SensitivePatterns = Split(SqlSensitivePatterns);

            s.FileTransfer.Enabled = FileTransferEnabled;
            s.FileTransfer.RequireApproval = FileTransferRequireApproval;
            s.FileTransfer.MaxFileSizeBytes = ParseLong(MaxFileSizeMb, 100) * 1024 * 1024;
            s.FileTransfer.AllowedLocalPaths = Split(AllowedLocalPaths);
            s.FileTransfer.AllowedRemotePaths = Split(AllowedRemotePaths);

            s.SshHostKey.Mode = Enum.TryParse<SshHostKeyMode>(SshHostKeyMode, ignoreCase: true, out var mode)
                ? mode
                : LitSSHmcp.Core.Models.SshHostKeyMode.Tofu;
            s.Discovery.AllowedSearchPaths = Split(DiscoveryPaths);
            s.Discovery.UseSudo = DiscoveryUseSudo;
            s.Logs.AllowedPaths = Split(LogAllowedPaths);
            s.Limits.MaxConcurrentPerTarget = (int)Math.Max(1, ParseLong(MaxConcurrent, 3));
            s.Limits.MaxCallsPerMinutePerTarget = (int)Math.Max(0, ParseLong(MaxPerMinute, 60));
            s.Limits.MaxConcurrentBackups = (int)Math.Clamp(ParseLong(MaxConcurrentBackups, 2), 1, 16);

            s.Audit.StoreSqlText = AuditStoreSqlText;
            s.Audit.MaskLiterals = AuditMaskLiterals;
            s.Audit.RetentionDays = (int)Math.Max(0, ParseLong(AuditRetentionDays, 90));
            s.Approval.TimeoutSeconds = (int)Math.Max(0, ParseLong(ApprovalTimeout, 45));
            s.Approval.TopMost = ApprovalTopMost;
            s.Approval.Style = ApprovalStyle?.Trim().ToLowerInvariant() switch
            {
                "process" => "process",
                "native" => "native",
                _ => "dialog"
            };
            s.Approval.Mode = ApprovalModeIndex switch
            {
                1 => "auto-approve",
                2 => "auto-reject",
                _ => "manual"
            };
            // 未改动通道下拉时保留原值(这样 config 里自定义/未知的通道不会被静默覆盖)；
            // 改动了才按下拉索引重写。
            var mappedChannels = ApprovalChannelIndex switch
            {
                1 => new[] { "cli" },
                2 => new[] { "desktop", "cli" },
                _ => new[] { "desktop" }
            };
            s.Approval.Channels = _loadedChannels is not null && ApprovalChannelIndex == ResolveChannelIndex(_loadedChannels)
                ? _loadedChannels
                : mappedChannels;
            s.Masking.Rules = ParseMaskRules(MaskingRules);

            config.Snapshot ??= new SnapshotConfig();
            config.Snapshot.UseSudo = SnapshotUseSudo;
            config.Snapshot.RetentionPerServer = (int)Math.Max(0, ParseLong(SnapshotRetention, 30));
            config.Snapshot.TimeoutSeconds = (int)Math.Max(1, ParseLong(SnapshotTimeout, 180));
            config.Snapshot.MinRefreshIntervalSeconds = (int)Math.Max(0, ParseLong(SnapshotMinRefresh, 60));
            config.Snapshot.CollectAccounts = SnapshotCollectAccounts;
            config.Snapshot.CollectAuthorizedKeys = SnapshotCollectAuthorizedKeys;
            config.Snapshot.CollectLoginHistory = SnapshotCollectLoginHistory;

            config.ConnectionPool ??= new ConnectionPoolConfig();
            config.ConnectionPool.Enabled = ConnectionPoolEnabled;
            config.ConnectionPool.IdleTimeoutSeconds = (int)Math.Max(0, ParseLong(ConnectionPoolIdle, 300));
            config.ConnectionPool.KeepAliveSeconds = (int)Math.Max(0, ParseLong(ConnectionPoolKeepAlive, 30));
            config.ConnectionPool.ConnectTimeoutSeconds = (int)Math.Max(5, ParseLong(ConnectionPoolConnectTimeout, 20));
            config.ConnectionPool.MaxPerServer = (int)Math.Clamp(ParseLong(ConnectionPoolMaxPerServer, 1), 1, 16);
            config.ConnectionPool.AcquireTimeoutSeconds = (int)Math.Clamp(ParseLong(ConnectionPoolAcquireTimeout, 30), 1, 600);

            s.Authorization ??= new AuthorizationConfig();
            s.Authorization.Enabled = AuthzEnabled;
            s.Authorization.Users = ToRules(AuthzRules);
            s.Authorization.WebConnectors = ToWebConnectorIds(WebConnectors);

            // web.jobsRoot 在安全设置页已改为只读展示，保存时不回写：保持原值（通常为空跟随数据目录）。
            config.Web ??= new WebHostConfig();

            await _configService.SaveConfigAsync(config);
            StatusMessage = "已保存 (过滤器/限流规则无需重启即刻生效)";
        }
        catch (Exception ex)
        {
            StatusMessage = $"保存失败: {ex.Message}";
        }
    });

    private static int ResolveChannelIndex(string[]? channels)
    {
        var set = (channels ?? Array.Empty<string>()).Select(c => c.ToLowerInvariant()).ToHashSet();
        var desktop = set.Contains("desktop");
        var cli = set.Contains("cli");
        return (desktop, cli) switch
        {
            (true, true) => 2,
            (false, true) => 1,
            _ => 0
        };
    }

    private static int ResolveApprovalModeIndex(string? mode) => (mode ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "auto-approve" or "auto_approve" or "autoapprove" or "allow" or "approve" => 1,
        "auto-reject" or "auto_reject" or "autoreject" or "deny" or "reject" => 2,
        _ => 0
    };

    private static string Join(string[]? values) => values == null ? string.Empty : string.Join(Environment.NewLine, values);

    // 每行 "列名正则=模式"(模式缺省 full)
    private static MaskRule[] ParseMaskRules(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? Array.Empty<MaskRule>()
            : text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => line.TrimEnd('\r').Trim())
                .Where(line => line.Length > 0 && line.Contains('='))
                .Select(line =>
                {
                    var separator = line.IndexOf('=');
                    var mode = line[(separator + 1)..].Trim();
                    return new MaskRule
                    {
                        Column = line[..separator].Trim(),
                        Mode = string.IsNullOrEmpty(mode) ? "full" : mode
                    };
                })
                .Where(rule => rule.Column.Length > 0)
                .ToArray();

    private static string[] Split(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? Array.Empty<string>()
            : text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => x.TrimEnd('\r')).ToArray();

    /// <summary>把 UI 行转换为可信脚本哈希；非法/重复哈希返回 null 并给出错误。</summary>
    public static TrustedScriptHash[]? ToTrustedScriptHashes(IEnumerable<TrustedScriptHashRow> rows,
        out string? error)
    {
        error = null;
        var result = new List<TrustedScriptHash>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var raw = (row.Sha256 ?? string.Empty).Trim();
            if (raw.Length == 0)
            {
                if (!string.IsNullOrWhiteSpace(row.Label) || !string.IsNullOrWhiteSpace(row.Note))
                {
                    error = "可信脚本哈希不能为空（标签/备注所在行仍需填写 SHA-256）";
                    return null;
                }
                continue;
            }

            var hash = ScriptRiskAnalyzer.NormalizeHash(raw);
            if (hash.Length != 64 || !hash.All(IsHexChar))
            {
                error = $"可信脚本哈希格式错误（需完整 64 位 SHA-256）: {raw}";
                return null;
            }
            if (!seen.Add(hash))
            {
                error = $"可信脚本哈希重复: {hash}";
                return null;
            }

            result.Add(new TrustedScriptHash
            {
                Sha256 = hash,
                Label = string.IsNullOrWhiteSpace(row.Label) ? "未命名" : row.Label.Trim(),
                Note = string.IsNullOrWhiteSpace(row.Note) ? null : row.Note.Trim(),
                AddedAt = row.AddedAt ?? DateTimeOffset.Now
            });
        }
        return result.ToArray();
    }

    private static bool IsHexChar(char c) =>
        c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';

    /// <summary>
    /// 规则行 → 授权矩阵规则（保存路径）：User 为空白的草稿行丢弃；
    /// 目标按空白/逗号/分号分割去空；级别按下拉索引映射（2=exec、1=write、其余=read，宁严勿松）。
    /// </summary>
    public static AuthorizationUserRule[] ToRules(IEnumerable<AuthzRuleRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return rows
            .Where(r => !string.IsNullOrWhiteSpace(r?.UserText))
            .Select(r => new AuthorizationUserRule
            {
                User = r!.UserText.Trim(),
                Targets = SplitTargets(r.TargetsText),
                Level = r.LevelIndex switch
                {
                    2 => "exec",
                    1 => "write",
                    _ => "read"
                }
            })
            .ToArray();
    }

    /// <summary>授权矩阵规则 → 可编辑行（加载路径）：目标以空格连接为单行文本，exec→索引2、write→1。</summary>
    public static AuthzRuleRow[] ToRows(AuthorizationConfig? policy) =>
        (policy?.Users ?? Array.Empty<AuthorizationUserRule>())
            .Where(r => r is not null)
            .Select(r => new AuthzRuleRow
            {
                UserText = r.User ?? string.Empty,
                TargetsText = string.Join(' ', (r.Targets ?? Array.Empty<string>()).Where(t => !string.IsNullOrWhiteSpace(t))),
                LevelIndex = r.Level?.Trim().ToLowerInvariant() switch
                {
                    "exec" => 2,
                    "write" => 1,
                    _ => 0
                }
            })
            .ToArray();

    /// <summary>
    /// 外部连接器配置 → 可编辑勾选项（加载路径）：只展示非内置条目，
    /// 已配白名单的 Id 预勾选；已停用条目仍展示但标注，全局启停由 agent.mcpServers 决定。
    /// </summary>
    public static WebConnectorOption[] ToWebConnectorRows(
        IEnumerable<AgentMcpServerConfig>? servers, IEnumerable<string>? selected)
    {
        var selectedSet = new HashSet<string>(
            (selected ?? Array.Empty<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim()),
            StringComparer.Ordinal);

        return (servers ?? Array.Empty<AgentMcpServerConfig>())
            .Where(s => s is { Builtin: false } && !string.IsNullOrWhiteSpace(s.Id))
            .Select(s => new WebConnectorOption
            {
                Id = s.Id,
                Name = string.IsNullOrWhiteSpace(s.Name) ? s.Id : s.Name,
                Enabled = s.Enabled,
                IsSelected = selectedSet.Contains(s.Id)
            })
            .ToArray();
    }

    /// <summary>勾选项 → 下发白名单（保存路径）：只保留勾选且非空的 Id，去重。</summary>
    public static string[] ToWebConnectorIds(IEnumerable<WebConnectorOption> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return rows
            .Where(r => r is { IsSelected: true } && !string.IsNullOrWhiteSpace(r.Id))
            .Select(r => r.Id.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static string[] SplitTargets(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? Array.Empty<string>()
            : text.Split(new[] { ' ', ',', ';', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static long ParseLong(string? text, long fallback) =>
        long.TryParse(text?.Trim(), out var value) && value >= 0 ? value : fallback;

    public sealed class TrustedScriptHashRow
    {
        public string Sha256 { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public string Note { get; set; } = string.Empty;
        public DateTimeOffset? AddedAt { get; set; }
        public string AddedAtText => AddedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "-";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
