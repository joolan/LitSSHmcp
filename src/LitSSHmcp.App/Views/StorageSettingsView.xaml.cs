using System.Windows;
using System.Windows.Controls;
using LitSSHmcp.App.Services;
using LitSSHmcp.App.ViewModels;
using LitSSHmcp.Core.Services.Storage;
using Microsoft.Win32;

namespace LitSSHmcp.App.Views;

public partial class StorageSettingsView : UserControl
{
    private StorageSettingsViewModel _viewModel = new();
    private readonly UserDialogService _dialogs = new();
    private bool _statisticsRequested;

    public StorageSettingsView()
    {
        InitializeComponent();
        DataContext = _viewModel;
    }

    public void Initialize(IAppServices? services)
    {
        _viewModel = new StorageSettingsViewModel(services?.Config);
        DataContext = _viewModel;
        _statisticsRequested = false;
    }


    public void EnsureStatisticsLoaded()
    {
        if (_statisticsRequested)
            return;
        _statisticsRequested = true;
        AsyncOperation.Run("刷新存储统计", () => _viewModel.RefreshAllAsync());
    }

    private void OnRefresh(object sender, RoutedEventArgs e)
    {
        _statisticsRequested = true;
        AsyncOperation.Run("刷新存储统计", () => _viewModel.RefreshAllAsync());
    }

    private void OnEditDataDir(object sender, RoutedEventArgs e)
    {
        var settings = _viewModel.DataDirectorySettings;
        if (settings.IsEnvOverride)
        {
            _dialogs.Warn("当前通过环境变量 LITSSH_DATA_DIR 指定数据目录，设置页修改不会生效；请先移除该环境变量。",
                "无法修改数据目录");
            return;
        }
        settings.BeginEdit();
    }

    private void OnBrowseDataDir(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this);
        var dialog = new OpenFolderDialog { Title = "选择新的数据目录" };
        if (dialog.ShowDialog(owner) == true)
            _viewModel.DataDirectorySettings.EditPath = dialog.FolderName;
    }

    private void OnSaveDataDir(object sender, RoutedEventArgs e)
    {
        var settings = _viewModel.DataDirectorySettings;
        AsyncOperation.Run("保存数据目录", async () =>
        {
            var validation = await settings.ValidateAsync(allowNonEmptyTarget: true);
            if (!validation.IsValid)
            {
                _dialogs.Warn(string.Join("\n", validation.Errors), "数据目录无效");
                return;
            }

            var mode = DataRootMigrationMode.Copy;
            if (validation.TargetHasExistingContent)
            {
                var buttons = new List<DataRootChoiceButton>
                {
                    new("覆盖迁移", "overwrite", IsDefault: true)
                };
                if (validation.TargetHasConfigFile)
                    buttons.Add(new DataRootChoiceButton("仅切换指针", "relink"));
                buttons.Add(new DataRootChoiceButton("取消", "cancel"));

                var choiceMessage =
                    $"目标目录已存在非空内容：\n{validation.ResolvedTarget}\n\n" +
                    "请选择处理方式：\n" +
                    "· 覆盖迁移：先把目标目录现有内容移到同级备份目录（.litssh-replaced-…），再把当前数据目录完整复制过去。\n" +
                    "· 仅切换指针：不复制当前数据目录、保留目标目录现有文件，只把数据目录指针切到目标，并重写目标目录 config.json 与 agent.db 中的旧绝对路径（适合目标已是完整数据副本，或从其他电脑拷来的数据目录）。" +
                    (validation.TargetHasConfigFile
                        ? string.Empty
                        : "\n\n注意：目标目录缺少 config.json，无法使用“仅切换指针”。");
                var choice = DataRootChoiceWindow.Show("目标目录已有内容", choiceMessage, buttons);
                if (choice == "overwrite")
                {
                    mode = DataRootMigrationMode.Overwrite;
                }
                else if (choice == "relink" && validation.TargetHasConfigFile)
                {
                    mode = DataRootMigrationMode.Relink;
                }
                else
                {
                    return;
                }
            }

            if (validation.Warnings.Count > 0)
            {
                var modeHint = mode switch
                {
                    DataRootMigrationMode.Overwrite => "重启时将执行“覆盖迁移”：目标原有内容会先移到同级备份目录，再复制当前数据目录。",
                    DataRootMigrationMode.Relink => "重启时将执行“仅切换指针”：保留目标现有文件，不复制当前数据目录，只重写配置/数据库中的旧路径。",
                    _ => "保存后重启 App 时才会迁移，当前仍使用旧目录。"
                };
                if (!_dialogs.Confirm(
                        modeHint + "\n\n注意：\n" +
                        string.Join("\n", validation.Warnings) +
                        "\n\n是否继续保存待迁移设置？",
                        "确认修改数据目录", defaultNo: true))
                    return;
            }

            if (!await settings.SavePendingAsync(validation, mode) &&
                !string.IsNullOrWhiteSpace(settings.ValidationMessage))
                _dialogs.Warn(settings.ValidationMessage, "保存数据目录失败");
        });
    }

    private void OnCancelEditDataDir(object sender, RoutedEventArgs e) =>
        _viewModel.DataDirectorySettings.CancelEdit();

    private void OnCancelPendingMigration(object sender, RoutedEventArgs e)
    {
        if (!_dialogs.Confirm("取消待迁移设置后，重启时不会迁移，当前仍使用原数据目录。确认取消？",
                "取消待迁移", defaultNo: true))
            return;
        AsyncOperation.Run("取消待迁移", async () =>
        {
            if (!await _viewModel.DataDirectorySettings.CancelPendingAsync())
                _dialogs.Warn(_viewModel.DataDirectorySettings.StatusMessage, "取消待迁移");
        });
    }

    private void OnOpenDataDir(object sender, RoutedEventArgs e) =>
        NativeShell.OpenFolder(_viewModel.DataDir);

    private void OnCleanupRetainedDir(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string path } || string.IsNullOrWhiteSpace(path))
            return;
        if (!_dialogs.Confirm(DataRootMaintenanceService.BuildCleanupConfirmMessage(path),
                "清理旧目录", defaultNo: true))
            return;
        AsyncOperation.Run("清理旧目录", async () =>
        {
            if (!await _viewModel.DataDirectorySettings.CleanupRetainedAsync(path))
                _dialogs.Warn(_viewModel.DataDirectorySettings.StatusMessage, "清理旧目录失败");
        });
    }

    private void OnSwitchBackDataDir(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string path } || string.IsNullOrWhiteSpace(path))
            return;
        if (!_dialogs.Confirm(
                $"将把数据目录切回旧目录并重启 App：\n\n{path}\n\n当前数据目录会保留在磁盘。确认切回？",
                "切回旧数据目录", defaultNo: true))
            return;
        AsyncOperation.Run("切回旧数据目录", async () =>
        {
            if (!await _viewModel.DataDirectorySettings.SwitchBackAsync(path))
            {
                _dialogs.Warn(_viewModel.DataDirectorySettings.StatusMessage, "切回旧数据目录失败");
                return;
            }
            if (_dialogs.Confirm("数据目录已切换，重启 App 后生效。是否立即重启？",
                    "重启生效", warning: false, defaultNo: false))
                App.RequestRestartForDataRoot();
        });
    }

    private void OnPruneMemoryHistory(object sender, RoutedEventArgs e)
    {
        if (_dialogs.Confirm(
                "清理全部 Memory 历史快照？\n\n每记忆保留最近 40 版，并删除超过 30 天的孤儿快照。",
                "清理记忆历史", defaultNo: true))
            AsyncOperation.Run("清理记忆历史", _viewModel.PruneMemoryHistoryAsync);
    }

    private void OnPruneSpills(object sender, RoutedEventArgs e)
    {
        if (_dialogs.Confirm(
                "按 agent.spillRetentionDays 清理过期的大结果 spill 文件？\n\n仅清理默认 spills 根目录，不递归子目录。",
                "清理过期 spill", defaultNo: true))
            AsyncOperation.Run("清理过期 spill", _viewModel.PruneSpillsAsync);
    }

    private void OnPruneAuditArchive(object sender, RoutedEventArgs e)
    {
        if (_dialogs.Confirm(
                "按 audit.retentionDays 删除过期审计归档？\n\n删除后会按剩余记录重建哈希链；此操作不可恢复，建议先备份 audit.db。",
                "清理审计归档", defaultNo: true))
            AsyncOperation.Run("清理审计归档", _viewModel.PruneAuditArchiveAsync);
    }

    private void OnPruneOrphanSessions(object sender, RoutedEventArgs e)
    {
        if (_dialogs.Confirm(
                "按 agent.orphanSessionDirRetentionDays 清理工作区 jobs 下已无会话引用的目录？\n\n此操作会删除目录内文件，建议先备份。",
                "清理孤儿会话目录", defaultNo: true))
            AsyncOperation.Run("清理孤儿会话目录", _viewModel.PruneOrphanSessionsAsync);
    }
}
