using System.Windows;
using LitSSHmcp.Core.Services.Storage;

namespace LitSSHmcp.App.Views;

/// <summary>数据目录迁移进度窗：显示阶段/字节/文件数；关闭或取消按钮均视为放弃本次迁移。</summary>
public partial class DataRootMigrationWindow : Window
{
    private bool _allowClose;
    private bool _cancelRaised;

    public event EventHandler? CancelRequested;

    public DataRootMigrationWindow() => InitializeComponent();

    public DataRootMigrationWindow(string? heading, string? footnote, string? cancelText) : this()
    {
        if (!string.IsNullOrWhiteSpace(heading))
            HeadingText.Text = heading!;
        if (!string.IsNullOrWhiteSpace(footnote))
            FootnoteText.Text = footnote!;
        if (!string.IsNullOrWhiteSpace(cancelText))
            CancelButton.Content = cancelText!;
    }

    public void UpdateProgress(DataRootMigrationProgress progress)
    {
        PhaseText.Text = progress.Phase;
        if (progress.TotalBytes > 0)
        {
            Progress.IsIndeterminate = false;
            Progress.Maximum = progress.TotalBytes;
            Progress.Value = Math.Min(progress.BytesCopied, progress.TotalBytes);
            DetailText.Text =
                $"{DataRootPathPolicy.FormatBytes(progress.BytesCopied)} / {DataRootPathPolicy.FormatBytes(progress.TotalBytes)}" +
                $"（{progress.FilesCopied}/{progress.TotalFiles} 个文件）";
        }
        else
        {
            Progress.IsIndeterminate = true;
            DetailText.Text = $"{progress.FilesCopied}/{Math.Max(progress.TotalFiles, progress.FilesCopied)} 个文件";
        }
    }

    public void CloseAfterFinish()
    {
        _allowClose = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        if (_cancelRaised)
            return;
        _cancelRaised = true;
        CancelButton.IsEnabled = false;
        PhaseText.Text = "正在取消并清理临时副本…";
        CancelRequested?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            OnCancel(this, new RoutedEventArgs());
        }
        base.OnClosing(e);
    }
}
