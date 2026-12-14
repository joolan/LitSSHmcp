using System.IO;
using LitSSHmcp.Agent;
using LitSSHmcp.App.Services.DatasourceAi;
using LitSSHmcp.App.Views;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>经验草稿窗口 UI 改版：结构化卡片解析与布局守门。</summary>
public class DraftsWindowUiTests
{
    [Fact]
    public void ToCard_splits_question_sql_conclusion_and_database()
    {
        var candidate = DatasourceAiExperienceDrafts.Build(
            "orders 是订单表，看下有哪些订单",
            "SELECT o.id, o.order_no FROM orders o WHERE o.status = 2 AND o.created_at > '2024-03-01'",
            "orders 中共有 12 条订单记录，对应 10 个用户", "ds1", "shop");
        Assert.NotNull(candidate);
        var draft = new ExperienceDraft(7, "asset", candidate!.Key, candidate.Content,
            "ds:ds1", candidate.Evidence, 0.65, "pending", "2026-12-12");

        var card = DatasourceAiDraftsWindow.ToCard(draft);

        Assert.Equal("orders 是订单表，看下有哪些订单", card.Question);
        Assert.Contains("o.order_no", card.Sql);
        Assert.Contains("? ", card.Sql);
        Assert.DoesNotContain("2024-03-01", card.Sql);
        Assert.Equal("orders 中共有 12 条订单记录，对应 10 个用户", card.Conclusion);
        Assert.Equal("shop", card.Database);
        Assert.True(card.KeyShort.Length <= 12);
        Assert.Equal(7, card.Id);
    }

    [Fact]
    public void ToCard_falls_back_to_key_when_content_is_unstructured()
    {
        var draft = new ExperienceDraft(1, "asset", "ds-query:ds1:1EE993E36", "一整段旧格式文本",
            "ds:ds1", "datasource-ai:ds1/shop", 0.65, "pending", "2026-12-12");

        var card = DatasourceAiDraftsWindow.ToCard(draft);

        Assert.Equal("ds-query:ds1:1EE993E36", card.Question);
        Assert.Equal(string.Empty, card.Sql);
        Assert.Equal(string.Empty, card.Database);
        Assert.Equal("1EE993E36", card.KeyShort);
        Assert.Equal("一整段旧格式文本", card.Draft.Content);
    }

    [Fact]
    public void Drafts_window_uses_structured_cards_and_bottom_actions()
    {
        var root = FindRepoRoot();
        var xaml = File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.App", "Views",
            "DatasourceAiDraftsWindow.xaml"));
        var cards = File.ReadAllText(Path.Combine(root, "src", "LitSSHmcp.App", "Views",
            "DatasourceAiDraftsWindow.Cards.cs"));

        // 内容分层：问题做标题、SQL 独立块、结论单独一行、技术标识弱化
        Assert.Contains("{Binding Question}", xaml);
        Assert.Contains("{Binding Sql}", xaml);
        Assert.Contains("{Binding Conclusion}", xaml);
        Assert.Contains("{Binding KeyShort,", xaml);
        Assert.Contains("AppFontMonoFamily", xaml);
        // 长 SQL 不能把横向滚动条带回主列表
        Assert.Contains("ScrollViewer.HorizontalScrollBarVisibility=\"Disabled\"", xaml);
        // 按钮从右侧竖排改为底部横排，常驻可见
        Assert.Contains("x:Name=\"ConfirmButton\"", xaml);
        Assert.Contains("x:Name=\"RejectButton\"", xaml);
        Assert.Contains("Grid.Row=\"3\"", xaml);
        Assert.DoesNotContain("Width=\"118\"", xaml);
        // 解析覆盖服务层写入的四个字段前缀
        Assert.Contains("StartsWith(\"问题:\"", cards);
        Assert.Contains("StartsWith(\"可复用查询骨架:\"", cards);
        Assert.Contains("StartsWith(\"结论要点:\"", cards);
        Assert.Contains("StartsWith(\"适用范围:\"", cards);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LitSSHmcp.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("未找到仓库根目录(缺少 LitSSHmcp.slnx)");
    }
}
