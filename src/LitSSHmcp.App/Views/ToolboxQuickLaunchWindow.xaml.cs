using System.Windows;
using System.Windows.Input;
using LitSSHmcp.App.Services;
using LitSSHmcp.App.ViewModels;
using Wpf.Ui.Controls;

namespace LitSSHmcp.App.Views;

public partial class ToolboxQuickLaunchWindow : FluentWindow
{
    private readonly ToolboxQuickLaunchViewModel _viewModel;

    public ToolboxQuickLaunchWindow(ToolboxQuickLaunchViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        _viewModel.BuiltinRequested += OnBuiltinRequested;
        Loaded += (_, _) =>
        {
            SearchBox.Focus();
            Keyboard.Focus(SearchBox);
            AsyncOperation.Run("加载快速启动", LoadAsync);
        };
        Closed += (_, _) => _viewModel.BuiltinRequested -= OnBuiltinRequested;
        WindowLayout.Attach(this, "toolbox.quick");
    }

    private async Task LoadAsync()
    {
        await _viewModel.LoadAsync();
        if (_viewModel.Results.Count > 0)
            ResultsList.SelectedIndex = 0;
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                Close();
                e.Handled = true;
                break;
            case Key.Enter:
                _ = LaunchSelectedAsync();
                e.Handled = true;
                break;
            case Key.Down:
                MoveSelection(1);
                e.Handled = true;
                break;
            case Key.Up:
                MoveSelection(-1);
                e.Handled = true;
                break;
        }
    }

    private void MoveSelection(int delta)
    {
        if (_viewModel.Results.Count == 0)
            return;
        var index = Math.Clamp(ResultsList.SelectedIndex + delta, 0, _viewModel.Results.Count - 1);
        ResultsList.SelectedIndex = index;
        ResultsList.ScrollIntoView(ResultsList.SelectedItem);
    }

    private void OnResultsDoubleClick(object sender, MouseButtonEventArgs e) => _ = LaunchSelectedAsync();

    private async Task LaunchSelectedAsync()
    {
        var item = ResultsList.SelectedItem as ToolboxItemViewModel ?? _viewModel.SelectedItem;
        if (item is null)
            return;

        if (await _viewModel.LaunchAsync(item))
            Close();
        else
        {
            SearchBox.Focus();
            Keyboard.Focus(SearchBox);
        }
    }

    private void OnBuiltinRequested(string id)
    {
        // 本窗口随后会 Close；owner 传 null，否则新开的窗口会作为子窗口一起被关闭。
        if (!_viewModel.BuiltinWindows.Open(id, null))
        {
            new UserDialogService().Warn($"未识别的内置工具：{id}", "工具箱");
            return;
        }
        Close();
    }
}
