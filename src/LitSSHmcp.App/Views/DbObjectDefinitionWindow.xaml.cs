using System.Windows;
using ICSharpCode.AvalonEdit.Highlighting;
using LitSSHmcp.App.Services;
using Wpf.Ui.Controls;

namespace LitSSHmcp.App.Views;

/// <summary>
/// 只读对象定义窗口：AvalonEdit 提供行号、语法高亮和可拖动的横 / 纵滚动条，
/// 避免通用结果弹窗在长 DDL 下只能滚轮滚动、看不到滚动条。
/// </summary>
public partial class DbObjectDefinitionWindow : FluentWindow
{
    public DbObjectDefinitionWindow(string title, string headline, string definition)
    {
        InitializeComponent();
        Title = title;
        Bar.Title = title;
        Headline.Text = headline;

        var lineCount = definition.Replace("\r\n", "\n").Split('\n').Length;
        MetaText.Text = $"{lineCount} 行 · 只读";
        StatusText.Text = "可选中 / 复制，或拖动右侧、底部滚动条查看长定义。";
        Editor.Text = definition;
        Editor.SyntaxHighlighting =
            HighlightingManager.Instance.GetDefinition("TSQL") ??
            HighlightingManager.Instance.GetDefinition("SQL") ??
            HighlightingManager.Instance.GetDefinition("MySQL");

        WindowLayout.Attach(this, "db-object-definition");
    }

    public static void Show(Window? owner, string title, string headline, string definition)
    {
        var dialog = new DbObjectDefinitionWindow(title, headline, definition) { Owner = owner };
        dialog.ShowDialog();
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(Editor.Text ?? string.Empty); } catch { /* 剪贴板偶发占用 */ }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
