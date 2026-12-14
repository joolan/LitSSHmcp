using System.Collections.ObjectModel;
using System.Windows;
using LitSSHmcp.Agent;
using LitSSHmcp.App.Services.DatasourceAi;

namespace LitSSHmcp.App.Views;

/// <summary>当前数据源的候选经验草稿：确认后才写入长期记忆，避免自动学习污染召回。</summary>
public partial class DatasourceAiDraftsWindow : Wpf.Ui.Controls.FluentWindow
{
    private readonly AgentMemoryService _memory;
    private readonly string _datasourceId;
    private readonly string _database;

    internal DatasourceAiDraftsWindow(AgentMemoryService memory, string datasourceId, string database)
    {
        InitializeComponent();
        _memory = memory;
        _datasourceId = datasourceId;
        _database = database;
        DataContext = this;
        ScopeText.Text = $"{datasourceId} · {database}";
        Loaded += (_, _) => _ = LoadAsync();
    }

    public ObservableCollection<DraftCard> Drafts { get; } = new();

    private DraftCard? Selected => DraftList.SelectedItem as DraftCard;

    private async Task LoadAsync(long? selectId = null)
    {
        try
        {
            var drafts = await DatasourceAiExperienceDrafts.ListAsync(_memory, _datasourceId);
            Drafts.Clear();
            foreach (var draft in drafts)
                Drafts.Add(ToCard(draft));
            var target = selectId is long id
                ? Drafts.FirstOrDefault(d => d.Id == id)
                : Drafts.FirstOrDefault();
            DraftList.SelectedItem = target;
            if (target is null)
                DraftList.SelectedIndex = -1;

            // 明确展示过滤结果：事件蒸馏的草稿常同时带 ssh: 与 ds: 资产，
            // 过去按「任一命中」会被显示成服务器经验，这里让用户看到它们已被排除。
            var excluded = 0;
            try
            {
                var all = await _memory.Store.ListDraftsAsync(100);
                excluded = Math.Max(0, all.Count - drafts.Count);
            }
            catch { /* 计数失败不影响列表 */ }
            var excludedHint = excluded > 0
                ? $" 已排除 {excluded} 条其它来源 / 混合资产（含 SSH 服务器事件）的草稿。"
                : string.Empty;

            CountText.Text = $"待确认 {Drafts.Count} 条";
            EmptyHint.Visibility = Drafts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            StatusText.Text = (Drafts.Count == 0
                ? "当前数据源没有待确认的候选经验。成功执行查询后会自动生成草稿。"
                : "确认后才会在后续对话中被召回；丢弃后不再出现。") + excludedHint;
            UpdateActions();
        }
        catch (Exception ex)
        {
            StatusText.Text = "加载草稿失败：" + ex.Message;
        }
    }

    private void UpdateActions()
    {
        var hasSelection = Selected is not null;
        ConfirmButton.IsEnabled = hasSelection;
        RejectButton.IsEnabled = hasSelection;
    }

    private void OnSelectionChanged(object sender, RoutedEventArgs e) => UpdateActions();

    private void OnRefresh(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "正在刷新…";
        _ = LoadAsync();
    }

    private void OnConfirm(object sender, RoutedEventArgs e) => _ = ConfirmAsync();

    private async Task ConfirmAsync()
    {
        var selected = Selected;
        if (selected is null)
        {
            StatusText.Text = "请先选择一条草稿。";
            return;
        }
        StatusText.Text = await DatasourceAiExperienceDrafts.ConfirmAsync(
            _memory, selected.Id, _datasourceId, null);
        await LoadAsync();
    }

    private void OnReject(object sender, RoutedEventArgs e) => _ = RejectAsync();

    private async Task RejectAsync()
    {
        var selected = Selected;
        if (selected is null)
        {
            StatusText.Text = "请先选择一条草稿。";
            return;
        }
        StatusText.Text = await DatasourceAiExperienceDrafts.RejectAsync(
            _memory, selected.Id, _datasourceId, "用户在数据源 AI 草稿窗口丢弃");
        await LoadAsync();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
