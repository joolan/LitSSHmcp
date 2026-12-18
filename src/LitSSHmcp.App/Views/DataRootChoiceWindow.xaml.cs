using System.Windows;
using System.Windows.Controls;

namespace LitSSHmcp.App.Views;

public sealed record DataRootChoiceButton(string Label, string Id, bool IsDefault = false);

/// <summary>启动阶段数据目录决策弹窗（不可用时重试/恢复备份/默认目录/退出；迁移失败时重试/取消/退出）。</summary>
public partial class DataRootChoiceWindow : Window
{
    public string Choice { get; private set; } = string.Empty;

    private DataRootChoiceWindow(string title, string message, IReadOnlyList<DataRootChoiceButton> buttons)
    {
        InitializeComponent();
        Title = title;
        MessageText.Text = message;
        foreach (var item in buttons)
        {
            var button = new Button
            {
                Content = item.Label,
                MinWidth = 88,
                Margin = new Thickness(8, 0, 0, 0),
                Padding = new Thickness(12, 4, 12, 4),
                IsDefault = item.IsDefault
            };
            var id = item.Id;
            button.Click += (_, _) =>
            {
                Choice = id;
                Close();
            };
            ButtonPanel.Children.Add(button);
            if (item.IsDefault)
                Loaded += (_, _) => button.Focus();
        }
    }

    public static string Show(string title, string message, IReadOnlyList<DataRootChoiceButton> buttons)
    {
        var window = new DataRootChoiceWindow(title, message, buttons);
        window.ShowDialog();
        return string.IsNullOrEmpty(window.Choice) ? "exit" : window.Choice;
    }
}
