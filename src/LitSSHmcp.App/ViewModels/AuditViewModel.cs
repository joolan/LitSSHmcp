using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;
using AsyncOperation = LitSSHmcp.App.Services.AsyncOperation;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Storage;
using LitSSHmcp.Core.Services.Web;

namespace LitSSHmcp.App.ViewModels;

public class AuditViewModel : INotifyPropertyChanged
{
    private readonly AuditLogService _audit = new();
    private readonly WebAccountsStore _accounts = new();
    private bool _initialized;
    private string _statusMessage = string.Empty;

    public ObservableCollection<CommandAuditLog> CommandLogs { get; } = new();
    public ObservableCollection<CommandAuditLog> PlatformLogs { get; } = new();
    public ObservableCollection<SqlAuditLog> SqlLogs { get; } = new();
    public ObservableCollection<AuditSession> Sessions { get; } = new();

    public string FilterText { get; set; } = string.Empty;
    public string Keyword { get; set; } = string.Empty;
    public string LimitText { get; set; } = "200";

    /// <summary>按 MCP 会话 ID 过滤（可选）。</summary>
    public string SessionFilter { get; set; } = string.Empty;

    private bool _includeHistory;
    /// <summary>是否包含超期已归档的历史记录（永久保留）。</summary>
    public bool IncludeHistory
    {
        get => _includeHistory;
        set { _includeHistory = value; OnPropertyChanged(); OnPropertyChanged(nameof(SummaryText)); }
    }

    private int _categoryIndex;
    /// <summary>事件类型过滤：0=全部, 1=Exec, 2=Gate, 3=Probe, 4=Meta, 5=Transfer, 6=Local, 7=终端 AI。</summary>
    public int CategoryIndex
    {
        get => _categoryIndex;
        set { _categoryIndex = value; OnPropertyChanged(); }
    }

    public string[] CategoryOptions { get; } = { "全部", "执行 (Exec)", "审批拦截 (Gate)", "只读探测 (Probe)", "列表元数据 (Meta)", "文件传输 (Transfer)", "本地工具 (Local)", "AI 终端 (AI)" };

    public string StatusMessage
    {
        get => _statusMessage;
        set { _statusMessage = value; OnPropertyChanged(); }
    }

    private object? _selectedAuditItem;

    /// <summary>当前选中的审计记录（命令 / SQL / 会话），用于右侧详情抽屉。</summary>
    public object? SelectedAuditItem
    {
        get => _selectedAuditItem;
        set
        {
            if (ReferenceEquals(_selectedAuditItem, value)) return;
            _selectedAuditItem = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedAuditItem));
        }
    }

    public bool HasSelectedAuditItem => SelectedAuditItem is not null;

    public int FailureCount =>
        CommandLogs.Count(l => l.Status == CommandStatus.Failed)
        + SqlLogs.Count(l => l.Status == CommandStatus.Failed);

    public int GateCount =>
        CommandLogs.Count(l => l.Category == AuditCategory.Gate)
        + SqlLogs.Count(l => l.Category == AuditCategory.Gate);

    public string SummaryText =>
        $"命令 {CommandLogs.Count} · 平台 {PlatformLogs.Count} · SQL {SqlLogs.Count} · 拦截 {GateCount} · 失败 {FailureCount} · 会话 {Sessions.Count}"
        + (IncludeHistory ? " · 含归档" : string.Empty);

    public void Load()
    {
        SelectedAuditItem = null;
        AsyncOperation.Run("加载审计日志", async () =>
        {
        try
        {
            if (!_initialized)
            {
                await _audit.InitializeAsync();
                _initialized = true;
            }

            var filter = string.IsNullOrWhiteSpace(FilterText) ? null : FilterText.Trim();
            var keyword = string.IsNullOrWhiteSpace(Keyword) ? null : Keyword.Trim();
            var session = string.IsNullOrWhiteSpace(SessionFilter) ? null : SessionFilter.Trim();
            var limit = int.TryParse(LimitText, out var parsed) && parsed > 0 ? parsed : 200;

            var aiOnly = CategoryIndex == 7;
            var category = CategoryIndex switch
            {
                1 => AuditCategory.Exec,
                2 => AuditCategory.Gate,
                3 => AuditCategory.Probe,
                4 => AuditCategory.Meta,
                5 => AuditCategory.Transfer,
                6 => AuditCategory.Local,
                _ => (AuditCategory?)null
            };
            var toolPrefix = aiOnly ? "terminal_ai_" : null;

            // 归因展示：Web 会话审计存用户 Id → 映射为 web.db 用户名（桌面登录本身存用户名）
            Dictionary<string, string>? idToName = null;
            string[]? keywordUserIds = null;
            try
            {
                await _accounts.InitializeAsync();
                var users = await _accounts.ListUsersAsync();
                idToName = users.ToDictionary(u => u.Id.ToString(), u => u.Username, StringComparer.Ordinal);
                if (!string.IsNullOrWhiteSpace(keyword))
                {
                    var matched = users
                        .Where(u => u.Username.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                        .Select(u => u.Id.ToString())
                        .ToArray();
                    if (matched.Length > 0)
                        keywordUserIds = matched;
                }
            }
            catch
            {
                // 无 web.db / 读取失败：按原始 Id 展示
            }

            var commands = await _audit.GetLogsAsync(filter, limit, keyword, IncludeHistory, sessionId: session,
                category: category, userIds: keywordUserIds, toolPrefix: toolPrefix);
            CommandLogs.Clear();
            foreach (var item in commands)
            {
                if (idToName is not null && item.UserId is not null && idToName.TryGetValue(item.UserId, out var name))
                    item.UserName = name;
                CommandLogs.Add(item);
            }

            PlatformLogs.Clear();
            SqlLogs.Clear();
            if (!aiOnly)
            {
                var platformItems = new List<CommandAuditLog>();
                foreach (var tool in new[] { "jenkins", "kubernetes" })
                {
                    var items = await _audit.GetLogsAsync(filter, limit, keyword, IncludeHistory, sessionId: session, tool: tool, category: category, userIds: keywordUserIds);
                    platformItems.AddRange(items);
                }
                foreach (var item in platformItems.OrderByDescending(item => item.Timestamp).ThenByDescending(item => item.Id).Take(limit))
                {
                    if (idToName is not null && item.UserId is not null && idToName.TryGetValue(item.UserId, out var name))
                        item.UserName = name;
                    PlatformLogs.Add(item);
                }

                var sqls = await _audit.GetSqlLogsAsync(filter, limit, keyword, IncludeHistory, sessionId: session,
                    category: category, userIds: keywordUserIds);
                foreach (var item in sqls)
                {
                    if (idToName is not null && item.UserId is not null && idToName.TryGetValue(item.UserId, out var name))
                        item.UserName = name;
                    SqlLogs.Add(item);
                }
            }

            var sessions = await _audit.GetSessionsAsync(200);
            Sessions.Clear();
            foreach (var item in sessions)
                Sessions.Add(item);

            OnPropertyChanged(nameof(SummaryText));
            OnPropertyChanged(nameof(FailureCount));
            OnPropertyChanged(nameof(GateCount));
            StatusMessage = $"命令审计 {commands.Length} 条, 平台操作 {PlatformLogs.Count} 条, SQL审计 {SqlLogs.Count} 条, 会话 {sessions.Length} 个" + (IncludeHistory ? "（含归档）" : "");
        }
        catch (Exception ex)
        {
            StatusMessage = $"加载失败: {ex.Message}";
        }
        });
    }

    public async Task<AuditVerifyResult?> VerifyIntegrityAsync()
    {
        try
        {
            if (!_initialized)
            {
                await _audit.InitializeAsync();
                _initialized = true;
            }

            var result = await _audit.VerifyChainAsync();
            if (result.Ok)
            {
                var warnings = new List<string>();
                if (result.WeakUnkeyed > 0)
                    warnings.Add($"{result.WeakUnkeyed} 条历史弱签名");
                if (result.LegacyFormatRows > 0)
                    warnings.Add($"{result.LegacyFormatRows} 条历史旧版客户端旧格式");
                StatusMessage = warnings.Count > 0
                    ? $"审计完整性校验: 通过（{result.Checked} 条，含 {string.Join("、", warnings)}）"
                    : $"审计完整性校验: 通过（{result.Checked} 条链记录）";
            }
            else
            {
                StatusMessage = result.MissingKey
                    ? $"审计完整性校验: 无法完成 — {result.Message}"
                    : $"审计完整性校验: 失败！首个异常 Seq={result.FirstBadSeq}：{result.Message}";
            }
            return result;
        }
        catch (Exception ex)
        {
            StatusMessage = $"完整性校验异常: {ex.Message}";
            return new AuditVerifyResult { Ok = false, Message = "完整性校验异常：" + ex.Message };
        }
    }

    public string BuildCommandsCsv()
    {
        var sb = new StringBuilder();
        sb.AppendLine("时间,会话,用户,工具,类型,服务器,命令,状态,决策,退出码,是否文件传输,文件,结果");
        foreach (var log in CommandLogs)
        {
            sb.AppendLine(string.Join(',',
                Escape(log.Timestamp.ToString("yyyy-MM-dd HH:mm:ss")),
                Escape(log.SessionId ?? string.Empty),
                Escape(log.UserDisplay),
                Escape(log.Tool ?? string.Empty),
                Escape(log.Category.ToString()),
                Escape(log.ServerName),
                Escape(log.Command),
                Escape(log.Status.ToString()),
                Escape(log.Decision ?? string.Empty),
                Escape(log.ExitCode?.ToString() ?? string.Empty),
                Escape(log.IsFileTransfer ? "是" : "否"),
                Escape(log.FilePath ?? string.Empty),
                Escape(log.Result ?? string.Empty)));
        }

        return sb.ToString();
    }

    public string BuildPlatformCsv()
    {
        var sb = new StringBuilder();
        sb.AppendLine("时间,会话,用户,工具,类型,服务器,命令,状态,决策,退出码,结果");
        foreach (var log in PlatformLogs)
        {
            sb.AppendLine(string.Join(',',
                Escape(log.Timestamp.ToString("yyyy-MM-dd HH:mm:ss")),
                Escape(log.SessionId ?? string.Empty),
                Escape(log.UserDisplay),
                Escape(log.Tool ?? string.Empty),
                Escape(log.Category.ToString()),
                Escape(log.ServerName),
                Escape(log.Command),
                Escape(log.Status.ToString()),
                Escape(log.Decision ?? string.Empty),
                Escape(log.ExitCode?.ToString() ?? string.Empty),
                Escape(log.Result ?? string.Empty)));
        }
        return sb.ToString();
    }
    public string BuildSqlCsv()
    {
        var sb = new StringBuilder();
        sb.AppendLine("时间,会话,用户,工具,数据源,类型,操作,SQL,状态,决策,影响行数,耗时ms,结果");
        foreach (var log in SqlLogs)
        {
            sb.AppendLine(string.Join(',',
                Escape(log.Timestamp.ToString("yyyy-MM-dd HH:mm:ss")),
                Escape(log.SessionId ?? string.Empty),
                Escape(log.UserDisplay),
                Escape(log.Tool ?? string.Empty),
                Escape(log.DataSourceName),
                Escape(log.Category.ToString()),
                Escape(log.Operation.ToString()),
                Escape(log.Sql),
                Escape(log.Status.ToString()),
                Escape(log.Decision ?? string.Empty),
                Escape(log.RowsAffected?.ToString() ?? string.Empty),
                Escape(log.DurationMs?.ToString("0") ?? string.Empty),
                Escape(log.Result ?? string.Empty)));
        }

        return sb.ToString();
    }

    public string BuildSessionsCsv()
    {
        var sb = new StringBuilder();
        sb.AppendLine("会话ID,客户端,版本,首次活动,最近活动");
        foreach (var s in Sessions)
        {
            sb.AppendLine(string.Join(',',
                Escape(s.SessionId),
                Escape(s.ClientName ?? string.Empty),
                Escape(s.ClientVersion ?? string.Empty),
                Escape(s.StartedAt.ToString("yyyy-MM-dd HH:mm:ss")),
                Escape(s.LastSeenAt.ToString("yyyy-MM-dd HH:mm:ss"))));
        }

        return sb.ToString();
    }

    private static string Escape(string value)
    {
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
            return "\"" + value.Replace("\"", "\"\"") + "\"";

        return value;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
