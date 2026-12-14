using System.IO;
using System.Threading;
using System.Windows.Controls;
using System.Windows.Documents;
using LitSSHmcp.App.Controls;
using Xunit;

namespace LitSSHmcp.App.Tests;

public class MarkdownRendererTests
{
    // FlowDocument 及其元素有 Dispatcher 线程亲和性：渲染与断言都必须在同一个 STA 线程内完成。
    private static void OnSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (error is not null)
            throw error;
    }

    [Fact]
    public void Renders_table_with_header_and_rows() => OnSta(() =>
    {
        var doc = MarkdownRenderer.Render("| 名称 | 端口 |\n|---|---|\n| nginx | 80 |\n| mysql | 3306 |");

        var table = Assert.Single(doc.Blocks.OfType<Table>());
        Assert.Equal(3, table.RowGroups[0].Rows.Count);   // 表头 + 2 行
    });

    [Fact]
    public void Renders_fenced_code_block() => OnSta(() =>
    {
        var doc = MarkdownRenderer.Render("说明:\n\n```bash\nls -la\n```\n");

        var container = doc.Blocks.OfType<BlockUIContainer>().First();
        var border = container.Child as Border;
        var stack = border?.Child as System.Windows.Controls.StackPanel;
        var codeBox = stack?.Children.OfType<System.Windows.Controls.RichTextBox>().LastOrDefault();
        Assert.NotNull(codeBox);
        Assert.True(codeBox!.IsReadOnly);
        Assert.False(codeBox.IsTabStop);
        var codeText = new System.Windows.Documents.TextRange(codeBox.Document.ContentStart, codeBox.Document.ContentEnd).Text;
        Assert.Contains("ls -la", codeText);
    });

    [Fact]
    public void Streaming_code_block_uses_lightweight_textblock() => OnSta(() =>
    {
        var doc = MarkdownRenderer.Render("```bash\nls -la\n```", selectableCode: false);

        var stack = (doc.Blocks.OfType<BlockUIContainer>().First().Child as Border)?.Child as System.Windows.Controls.StackPanel;
        Assert.NotNull(stack);
        Assert.Empty(stack!.Children.OfType<System.Windows.Controls.RichTextBox>());
        Assert.Contains("ls -la", new System.Windows.Documents.TextRange(
            stack.Children.OfType<System.Windows.Controls.TextBlock>().Last().ContentStart,
            stack.Children.OfType<System.Windows.Controls.TextBlock>().Last().ContentEnd).Text);
    });

    [Fact]
    public void Code_block_keeps_syntax_highlight_runs_and_is_selectable() => OnSta(() =>
    {
        var doc = MarkdownRenderer.Render("```bash\necho \"hi\" # 注释\n```");

        var codeBox = Assert.IsType<System.Windows.Controls.RichTextBox>(
            (doc.Blocks.OfType<BlockUIContainer>().First().Child as Border)?.Child is System.Windows.Controls.StackPanel stack
                ? stack.Children.OfType<System.Windows.Controls.RichTextBox>().Last()
                : null);
        Assert.True(codeBox.IsReadOnly);
        Assert.True(codeBox.IsInactiveSelectionHighlightEnabled);

        var runs = codeBox.Document.Blocks.OfType<Paragraph>().SelectMany(p => p.Inlines).OfType<Run>().ToList();
        Assert.Contains(runs, r => r.Text.Contains("注释"));               // 注释仍单独着色
        Assert.Contains(runs, r => r.Foreground is not null);
        Assert.Equal("echo \"hi\" # 注释", new TextRange(codeBox.Document.ContentStart, codeBox.Document.ContentEnd).Text.Trim());
    });

    [Fact]
    public void Single_newlines_are_soft_breaks_inside_one_paragraph() => OnSta(() =>
    {
        // 模型用单换行排版时，不能再把每行拆成独立段落（截图里 **13 / %**（99 被拦腰换行）。
        var doc = MarkdownRenderer.Render("第一行\n第二行\n正常）。## 已执行完成 **13%**（99G 已用）");

        var paragraph = Assert.Single(doc.Blocks.OfType<Paragraph>());
        var text = new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text;
        Assert.Equal("第一行 第二行 正常）。## 已执行完成 13%（99G 已用）", text);
    });

    [Fact]
    public void Blank_lines_still_start_new_paragraphs() => OnSta(() =>
    {
        var doc = MarkdownRenderer.Render("第一段\n\n第二段");

        var paragraphs = doc.Blocks.OfType<Paragraph>().ToList();
        Assert.Equal(2, paragraphs.Count);
        Assert.Equal("第一段", new TextRange(paragraphs[0].ContentStart, paragraphs[0].ContentEnd).Text);
        Assert.Equal("第二段", new TextRange(paragraphs[1].ContentStart, paragraphs[1].ContentEnd).Text);
    });

    [Fact]
    public void Soft_breaks_do_not_swallow_tables_or_lists() => OnSta(() =>
    {
        var doc = MarkdownRenderer.Render("说明文字\n- 项目一\n- 项目二\n\n| 名称 | 值 |\n|---|---|\n| a | 1 |");

        Assert.Contains(doc.Blocks.OfType<Paragraph>(), p =>
            new TextRange(p.ContentStart, p.ContentEnd).Text.Trim() == "说明文字");
        Assert.Contains(doc.Blocks.OfType<System.Windows.Documents.List>(), _ => true);
        Assert.Single(doc.Blocks.OfType<Table>());
    });

    [Fact]
    public void Renders_heading_and_bold() => OnSta(() =>
    {
        var doc = MarkdownRenderer.Render("# 标题\n\n这是 **重点** 内容");

        Assert.Contains(doc.Blocks.OfType<Paragraph>(), p => p.FontWeight == System.Windows.FontWeights.Bold);
    });

    [Theory]
    [InlineData("https://example.com/docs")]
    [InlineData("http://example.com")]
    [InlineData("mailto:ops@example.com")]
    public void Allows_only_external_safe_link_schemes(string url) => OnSta(() =>
    {
        var doc = MarkdownRenderer.Render($"[链接]({url})");

        var link = Assert.Single(doc.Blocks.OfType<Paragraph>().SelectMany(p => p.Inlines).OfType<Hyperlink>());
        Assert.Equal(url, link.NavigateUri.OriginalString);
    });

    [Theory]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData("ms-msdt:/id PCWDiagnostic")]
    [InlineData("javascript:alert(1)")]
    public void Blocks_local_and_unknown_link_schemes(string url) => OnSta(() =>
    {
        var doc = MarkdownRenderer.Render($"[链接]({url})");

        var inlines = doc.Blocks.OfType<Paragraph>().SelectMany(p => p.Inlines).ToList();
        Assert.Empty(inlines.OfType<Hyperlink>());
        Assert.Contains(inlines.OfType<Run>(), r => r.Text == "链接");
    });

    // ---------- 流式长文本预览的软换行一致性 ----------

    [Theory]
    [InlineData("**13\n%**（99\nG 已用", "**13 %**（99 G 已用")]
    [InlineData("第一行\r\n第二行\r第三行", "第一行 第二行 第三行")]
    [InlineData("上段\n上段续\n\n下段", "上段 上段续\n\n下段")]
    [InlineData("", "")]
    public void Soft_break_normalization_matches_final_render(string input, string expected)
    {
        Assert.Equal(expected, MarkdownRenderer.NormalizeSoftBreaks(input));
    }

    [Fact]
    public void Streaming_preview_uses_soft_break_normalization()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, ".git", "HEAD")))
            root = root.Parent;
        Assert.NotNull(root);

        var markdownBox = File.ReadAllText(Path.Combine(root.FullName, "src", "LitSSHmcp.App", "Controls", "MarkdownBox.cs"));
        Assert.Contains("MarkdownRenderer.NormalizeSoftBreaks(text)", markdownBox, StringComparison.Ordinal);
    }
}
