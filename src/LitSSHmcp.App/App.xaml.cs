using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LitSSHmcp.Agent.Scheduling;
using LitSSHmcp.App.Services;
using LitSSHmcp.App.Services.AiTasks;
using LitSSHmcp.App.Services.Backup;
using LitSSHmcp.App.Views;
using LitSSHmcp.App.Services.Notifications;
using LitSSHmcp.App.Services.Pet;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Security;
using LitSSHmcp.App.Services.Toolbox;
using LitSSHmcp.Core.Services.Storage;
using Microsoft.Win32;
using ImageIcon = Wpf.Ui.Controls.ImageIcon;
using TitleBar = Wpf.Ui.Controls.TitleBar;

namespace LitSSHmcp.App;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        ProcessJob.EnsureKillOnClose();
        if (TryGetBackupPlanId(e.Args, out var backupPlanId))
        {
            base.OnStartup(e);
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = RunHeadlessBackupAsync(backupPlanId);
            return;
        }
        if (TryGetAiTaskId(e.Args, out var aiTaskId))
        {
            base.OnStartup(e);
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = RunHeadlessAiTaskAsync(aiTaskId);
            return;
        }
        if (TryGetEnvironmentApplyPath(e.Args, out var environmentApplyPath))
        {
            base.OnStartup(e);
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = RunHeadlessEnvironmentApplyAsync(environmentApplyPath);
            return;
        }
        if (e.Args.Any(argument => string.Equals(argument,
                "--environment-elevation-check", StringComparison.OrdinalIgnoreCase)))
        {
            base.OnStartup(e);
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(0);
            return;
        }

        base.OnStartup(e);

        // 普通 GUI 只允许一个实例；备份 / AI 定时任务的无头模式已在上面提前返回，
        // 仍可与桌面实例并行运行。
        if (!TryAcquireSingleInstance())
        {
            SignalExistingInstance();
            Shutdown(0);
            return;
        }

        // 兜底：任何未处理异常都不应让整个 APP 直接退出（例如终端断开时的边界情况）
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => SafeLog(args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) => { SafeLog(args.Exception); args.SetObserved(); };
        ConfigConflictNotifier.ConflictDetected += OnConfigConflict;

        _ = StartGuiAfterDataRootAsync();
    }

    private static bool _restartRequested;

    /// <summary>数据目录迁移/切回后重启：先释放单实例互斥，退出时再拉起新进程，避免新实例被旧进程挡住。</summary>
    internal static void RequestRestartForDataRoot()
    {
        if (_restartRequested)
            return;
        _restartRequested = true;
        if (Current is App app)
        {
            app.DisposeSingleInstance();
            app.Shutdown(0);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        var restart = _restartRequested;
        _restartRequested = false;
        base.OnExit(e);
        if (restart)
            NativeShell.RestartApplication();
    }

    /// <summary>进入主界面前先完成数据目录启动门卫/迁移（不启动任何业务对象/定时器/子进程）。</summary>
    private async Task StartGuiAfterDataRootAsync()
    {
        // 启动门卫/迁移阶段弹出的进度窗、选择窗可能是当前唯一窗口：必须显式管理退出，
        // 否则关闭进度窗会触发 OnLastWindowClose 让整个程序静默退出（主窗口来不及创建）。
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        // 先让 OnStartup 返回并进入 Dispatcher 循环，再弹启动阶段对话框/进度窗。
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        if (!await EnsureDataRootReadyAsync())
        {
            if (!_restartRequested)
                Shutdown(1);
            return;
        }

        if (!await EnsureLegacyWorkspaceUpgradedAsync())
        {
            if (!_restartRequested)
                Shutdown(1);
            return;
        }

        PasswordVaultTempFiles.Cleanup();
        PerfLog.Write("app.startup.begin");
        _ = NotificationCenterService.InitializeAsync();
        NotificationHub.Default.StartDispatcher();

        // 所有窗口统一的标题栏/任务栏图标（窗口自身未显式设置 Icon 时）
        EventManager.RegisterClassHandler(
            typeof(Window),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnWindowLoaded));

        // 异步读取配置并应用主题：**不能**在 UI 线程同步等待（GetAwaiter().GetResult() 会死锁，
        // 导致 OnStartup 不返回、主窗口永不创建——表现为“双击没反应”）。
        _ = ApplyThemeAsync();

        // 启动门卫：未配置应用锁先弹「设置密码」窗口（可「暂不启用」跳过）；
        // 已配置则必须解锁（密码或 Windows Hello）后才创建主窗口——未解锁不实例化任何会话/凭据 UI。
        _ = ShowMainWindowThroughLockAsync();

        // 跟随系统模式下，系统主题变化时自动重应用
        try
        {
            SystemEvents.UserPreferenceChanged += (_, _) => ThemeService.ReapplyIfSystem();
        }
        catch
        {
            // 非关键路径
        }

        // 端口转发：退出时统一停止活动隧道并断开 SSH 连接
        Exit += (_, _) => PetService.Close();
        Exit += (_, _) => AppServiceFactory.DisposePortForwardService();
        // 局域网 HTTP / SOCKS5 代理：退出时停止监听并关闭所有连接
        Exit += (_, _) => AppServiceFactory.DisposeProxyHost();
        // 轻量 DNS：退出时停止监听并释放 UDP/TCP 端口
        Exit += (_, _) => AppServiceFactory.DisposeDnsHost();
        // 简易 HTTP 文件服务器：退出时停止监听并释放 HTTP 端口
        Exit += (_, _) => AppServiceFactory.DisposeFileServerHost();
        // 内置 MCP 宿主池：退出时结束池内常驻子进程（进程级，需在退出前统一释放）
        Exit += (_, _) => _ = LitSSHmcp.Agent.McpBuiltinHostPool.ShutdownAsync();

        // 远程桌面：退出时拆除活动隧道（查看器进程由用户自行关闭）
        Exit += (_, _) => AppServiceFactory.DisposeRemoteDesktopService();
    }

    private static int? GetHeadlessDataRootBlockExitCode(string operation)
    {
        var exitCode = DataRootStartupGuard.TryGetHeadlessBlockExitCode(
            ConfigPaths.Resolution, operation, out var logMessage);
        if (exitCode is not null)
            DataRootLog.Log(logMessage);
        return exitCode;
    }

    private async Task<bool> EnsureDataRootReadyAsync()
    {
        var store = DataRootStore.Default;
        while (true)
        {
            var resolution = DataRootResolver.Resolve();
            if (resolution.Status == DataRootStartupStatus.Ok)
                return true;

            if (resolution.Status == DataRootStartupStatus.Error)
            {
                DataRootLog.Log("启动被阻断（数据目录不可用）：" + resolution.ErrorMessage);
                var buttons = new List<DataRootChoiceButton> { new("重试", "retry", IsDefault: true) };
                if (File.Exists(store.BackupPath))
                    buttons.Add(new DataRootChoiceButton("恢复备份", "restore"));
                buttons.Add(new DataRootChoiceButton("使用默认目录", "default"));
                buttons.Add(new DataRootChoiceButton("退出", "exit"));
                var choice = DataRootChoiceWindow.Show("数据目录不可用",
                    resolution.ErrorMessage + "\n\n锚点文件：" + resolution.AnchorPath, buttons);
                if (choice == "retry")
                    continue;
                if (choice == "restore")
                {
                    var restoreError = store.TryRestoreBackup();
                    if (restoreError is not null)
                    {
                        DataRootLog.Log("恢复锚点备份失败：" + restoreError);
                        DataRootChoiceWindow.Show("恢复备份失败", restoreError,
                            new[] { new DataRootChoiceButton("确定", "ok", IsDefault: true) });
                        continue;
                    }
                    RequestRestartForDataRoot();
                    return false;
                }
                if (choice == "default")
                {
                    try
                    {
                        store.BackupAndResetToDefault();
                        RequestRestartForDataRoot();
                    }
                    catch (Exception ex)
                    {
                        DataRootLog.Log("重置数据目录锚点失败：" + ex.Message);
                        DataRootChoiceWindow.Show("重置锚点失败", ex.Message,
                            new[] { new DataRootChoiceButton("确定", "ok", IsDefault: true) });
                        continue;
                    }
                    return false;
                }
                return false;
            }

            // PendingMigration
            var load = store.TryLoad();
            if (load.Error is not null || load.Anchor?.Pending is null)
                continue; // 锚点被外部修改/清除，重新解析
            var anchor = load.Anchor;

            var processes = DataRootProcessGuard.FindRunningProcesses();
            if (processes.Count > 0)
            {
                var blockMessage = DataRootMigrationService.BuildProcessBlockMessage(processes);
                DataRootLog.Log("迁移被运行中进程阻断：" + blockMessage);
                var blockChoice = DataRootChoiceWindow.Show("无法迁移数据目录",
                    blockMessage + "\n\n关闭后选择“重试”；不允许在 Web/MCP 运行期间迁移。",
                    new[]
                    {
                        new DataRootChoiceButton("重试", "retry", IsDefault: true),
                        new DataRootChoiceButton("退出", "exit")
                    });
                if (blockChoice == "retry")
                    continue;
                return false;
            }

            var progressWindow = new DataRootMigrationWindow();
            using var cts = new CancellationTokenSource();
            progressWindow.CancelRequested += (_, _) => cts.Cancel();
            progressWindow.Show();
            DataRootMigrationResult result;
            try
            {
                var progress = new Progress<DataRootMigrationProgress>(value => progressWindow.UpdateProgress(value));
                result = await Task.Run(() => new DataRootMigrationService().RunPendingAsync(
                    store, anchor, resolution.DataDir, new DataRootMigrationOptions(), progress, cts.Token));
            }
            catch (Exception ex)
            {
                result = new DataRootMigrationResult { ErrorMessage = "迁移过程发生未预期错误：" + ex.Message };
            }
            finally
            {
                progressWindow.CloseAfterFinish();
            }

            if (result.Succeeded)
            {
                var mode = anchor.Pending?.Mode ?? DataRootMigrationMode.Copy;
                var targetText = anchor.Pending?.Target ?? resolution.DataDir;
                DataRootLog.Log($"数据目录{(mode == DataRootMigrationMode.Relink ? "切换" : "迁移")}完成（{mode}）：{resolution.DataDir} → {targetText}");
                var successMessage = mode switch
                {
                    DataRootMigrationMode.Relink =>
                        $"数据目录已切换为：\n{targetText}\n\n" +
                        "目标目录现有文件保持不变，仅切换数据目录指针并重写了目标目录 config.json 与 agent.db 中的旧绝对路径。\n\n" +
                        "点击“确定”后程序将自动重新启动以使用新数据目录；若未自动打开，请手动重新打开程序。",
                    DataRootMigrationMode.Overwrite when !string.IsNullOrWhiteSpace(result.Record?.ReplacedTargetBackupDir) =>
                        $"数据目录已迁移到：\n{targetText}\n\n" +
                        $"目标目录原有内容已备份到：\n{result.Record!.ReplacedTargetBackupDir}\n\n" +
                        "点击“确定”后程序将自动重新启动以使用新数据目录；若未自动打开，请手动重新打开程序。",
                    _ =>
                        $"数据目录已迁移到：\n{targetText}\n\n" +
                        "点击“确定”后程序将自动重新启动以使用新数据目录；若未自动打开，请手动重新打开程序。"
                };
                DataRootChoiceWindow.Show(mode == DataRootMigrationMode.Relink ? "数据目录切换成功" : "数据目录迁移成功",
                    successMessage,
                    new[] { new DataRootChoiceButton("确定", "ok", IsDefault: true) });
                RequestRestartForDataRoot();
                return false;
            }

            if (result.BlockedByProcesses)
            {
                DataRootLog.Log("迁移被运行中进程阻断：" + result.ErrorMessage);
                var blocked = DataRootChoiceWindow.Show("无法迁移数据目录",
                    result.ErrorMessage ?? "检测到运行中的 Web/MCP 进程。",
                    new[]
                    {
                        new DataRootChoiceButton("重试", "retry", IsDefault: true),
                        new DataRootChoiceButton("退出", "exit")
                    });
                if (blocked == "retry")
                    continue;
                return false;
            }

            if (result.Cancelled)
            {
                var cancel = new DataRootMaintenanceService().CancelPending(store, anchor);
                DataRootLog.Log(cancel.Succeeded
                    ? "用户取消数据目录迁移，已清除待迁移并重启使用旧目录。"
                    : "用户取消数据目录迁移，但清除待迁移失败：" + cancel.ErrorMessage);
                RequestRestartForDataRoot();
                return false;
            }

            DataRootLog.Log("数据目录迁移失败：" + result.ErrorMessage);
            var failureButtons = new List<DataRootChoiceButton>
            {
                new("重试", "retry", IsDefault: true)
            };
            var targetPath = anchor.Pending?.Target;
            var targetIsNonEmpty = false;
            var targetHasConfig = false;
            try
            {
                if (!string.IsNullOrWhiteSpace(targetPath) && Directory.Exists(targetPath))
                {
                    targetIsNonEmpty = Directory.EnumerateFileSystemEntries(targetPath).Any();
                    targetHasConfig = targetIsNonEmpty && File.Exists(Path.Combine(targetPath, "config.json"));
                }
            }
            catch
            {
                // 无法读取目标目录信息时仅提供默认选项
            }
            if ((anchor.Pending?.Mode ?? DataRootMigrationMode.Copy) == DataRootMigrationMode.Copy &&
                targetIsNonEmpty)
            {
                failureButtons.Add(new DataRootChoiceButton("覆盖迁移重试", "overwrite"));
                if (targetHasConfig)
                    failureButtons.Add(new DataRootChoiceButton("仅切换指针重试", "relink"));
            }
            failureButtons.Add(new DataRootChoiceButton("取消待迁移并重启使用旧目录", "cancel"));
            failureButtons.Add(new DataRootChoiceButton("退出", "exit"));
            var failureChoice = DataRootChoiceWindow.Show("数据目录迁移失败",
                (result.ErrorMessage ?? "未知错误") +
                "\n\n旧数据目录与旧配置未被修改，待迁移状态仍保留（下次启动可重试）；临时副本已清理。" +
                (targetIsNonEmpty && (anchor.Pending?.Mode ?? DataRootMigrationMode.Copy) == DataRootMigrationMode.Copy
                    ? "\n\n目标目录已有内容：可选择“覆盖迁移重试”（先备份目标现有内容再替换）或“仅切换指针重试”（保留目标现有文件，只重写路径）。"
                    : string.Empty),
                failureButtons);
            if (failureChoice == "overwrite" || failureChoice == "relink")
            {
                try
                {
                    var latest = store.TryLoad();
                    if (latest.Error is null && latest.Anchor?.Pending is not null)
                    {
                        latest.Anchor.Pending.Mode = failureChoice == "overwrite"
                            ? DataRootMigrationMode.Overwrite
                            : DataRootMigrationMode.Relink;
                        store.Save(latest.Anchor);
                    }
                }
                catch (Exception ex)
                {
                    DataRootLog.Log("更新迁移模式失败：" + ex.Message);
                }
                continue;
            }
            if (failureChoice == "retry")
                continue;
            if (failureChoice == "cancel")
            {
                new DataRootMaintenanceService().CancelPending(store, anchor);
                RequestRestartForDataRoot();
                return false;
            }
            return false;
        }
    }

    /// <summary>
    /// 升级后首次启动的同目录布局升级（P1）：把旧默认工作区（我的文档\LitSSH）与 5 个旧显式覆盖目录
    /// 复制到数据目录新默认位置并置空旧覆盖字段；失败/取消可重试或暂不迁移（保持旧工作区可用）。
    /// </summary>
    private async Task<bool> EnsureLegacyWorkspaceUpgradedAsync()
    {
        var store = DataRootStore.Default;
        var dataDir = ConfigPaths.AppDataDir;
        var service = new LegacyWorkspaceUpgradeService();
        while (true)
        {
            var load = store.TryLoad();
            if (load.Error is not null)
                return true;
            var anchor = load.Anchor;
            if (!service.IsUpgradeNeeded(anchor, dataDir))
                return true;

            var window = new DataRootMigrationWindow(
                "正在升级旧版工作区布局（复制旧工作区/覆盖目录 → 校验 → 重写配置与数据库路径）",
                "升级期间不执行其他任务；旧工作区与旧外部目录会保留，完成校验后再切换。关闭窗口/取消将中止本次升级并保留旧配置。",
                "取消升级");
            using var cts = new CancellationTokenSource();
            window.CancelRequested += (_, _) => cts.Cancel();
            window.Show();
            LegacyWorkspaceUpgradeResult result;
            try
            {
                var progress = new Progress<DataRootMigrationProgress>(value => window.UpdateProgress(value));
                result = await Task.Run(() => service.RunAsync(store, anchor, dataDir,
                    new LegacyWorkspaceUpgradeOptions(), progress, cts.Token));
            }
            catch (Exception ex)
            {
                result = new LegacyWorkspaceUpgradeResult { ErrorMessage = "旧工作区升级发生未预期错误：" + ex.Message };
            }
            finally
            {
                window.CloseAfterFinish();
            }

            if (result.Succeeded)
            {
                DataRootLog.Log($"旧版工作区布局已升级：已收编 {result.Record?.Overrides?.Count(o => o.Adopted) ?? 0} 个旧目录。");
                var adoptedLines = (result.Record?.Overrides ?? new List<DataRootOverrideRecord>())
                    .Where(item => item.Adopted)
                    .Select(item => $"· {item.Field} → {item.TargetRelativePath}")
                    .ToList();
                var detail = adoptedLines.Count > 0
                    ? "\n\n已复制并收编的旧目录设置：\n" + string.Join("\n", adoptedLines)
                    : "\n\n旧默认工作区已复制到数据目录的 workspace 默认位置。";
                DataRootChoiceWindow.Show("旧版工作区布局升级完成",
                    "旧版工作区与旧目录设置已复制到新数据目录的默认布局，并已重写配置与会话路径。" + detail +
                    "\n\n旧目录仍保留在磁盘上，可在「设置 → 存储维护」中查看与清理。\n\n点击“确定”继续启动。",
                    new[] { new DataRootChoiceButton("确定", "ok", IsDefault: true) });
                return true;
            }
            if (result.NotNeeded)
                return true;

            if (result.BlockedByProcesses)
            {
                DataRootLog.Log("旧工作区升级被运行中进程阻断：" + result.ErrorMessage);
                var choice = DataRootChoiceWindow.Show("无法升级旧工作区",
                    (result.ErrorMessage ?? "检测到运行中的 Web/MCP 进程。") +
                    "\n\n关闭后选择“重试”；也可选择“暂不迁移”继续使用旧工作区。",
                    new[]
                    {
                        new DataRootChoiceButton("重试", "retry", IsDefault: true),
                        new DataRootChoiceButton("暂不迁移（保持旧工作区）", "defer"),
                        new DataRootChoiceButton("退出", "exit")
                    });
                if (choice == "retry")
                    continue;
                if (choice == "defer")
                {
                    if (!service.Defer(store, anchor, dataDir))
                        DataRootLog.Log("记录暂不迁移旧工作区失败。");
                    return true;
                }
                return false;
            }

            if (result.Cancelled)
            {
                var choice = DataRootChoiceWindow.Show("已取消旧工作区升级",
                    "已中止本次升级，旧配置未被修改。",
                    new[]
                    {
                        new DataRootChoiceButton("重试", "retry", IsDefault: true),
                        new DataRootChoiceButton("暂不迁移（保持旧工作区）", "defer"),
                        new DataRootChoiceButton("退出", "exit")
                    });
                if (choice == "retry")
                    continue;
                if (choice == "defer")
                {
                    if (!service.Defer(store, anchor, dataDir))
                        DataRootLog.Log("记录暂不迁移旧工作区失败。");
                    return true;
                }
                return false;
            }

            DataRootLog.Log("旧工作区升级失败：" + result.ErrorMessage);
            var failed = DataRootChoiceWindow.Show("旧工作区升级失败",
                (result.ErrorMessage ?? "未知错误") +
                "\n\n旧数据目录与旧配置未被修改，临时副本已清理。可重试；或选择“暂不迁移”继续使用旧工作区（保持旧行为）。",
                new[]
                {
                    new DataRootChoiceButton("重试", "retry", IsDefault: true),
                    new DataRootChoiceButton("暂不迁移（保持旧工作区）", "defer"),
                    new DataRootChoiceButton("退出", "exit")
                });
            if (failed == "retry")
                continue;
            if (failed == "defer")
            {
                if (!service.Defer(store, anchor, dataDir))
                    DataRootLog.Log("记录暂不迁移旧工作区失败。");
                return true;
            }
            return false;
        }
    }

    private const string SingleInstanceMutexName = @"Local\LitSSHmcp.App.SingleInstance.v1";
    private const string SingleInstanceActivateEventName = @"Local\LitSSHmcp.App.Activate.v1";
    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _singleInstanceActivateEvent;
    private CancellationTokenSource? _singleInstanceCts;

    /// <summary>
    /// 桌面 GUI 单实例：拿到命名互斥锁的进程继续启动；其他进程信号已有实例后退出。
    /// 启动失败时 fail-open，避免因权限/命名对象异常导致 App 完全无法打开。
    /// </summary>
    private bool TryAcquireSingleInstance()
    {
        try
        {
            // 先建/打开激活事件，确保第二个实例即使抢在监听线程前也能发出信号。
            _singleInstanceActivateEvent = new EventWaitHandle(
                false, EventResetMode.AutoReset, SingleInstanceActivateEventName);
            _singleInstanceMutex = new Mutex(
                initiallyOwned: true, SingleInstanceMutexName, out var createdNew);

            if (!createdNew)
            {
                _singleInstanceMutex.Dispose();
                _singleInstanceMutex = null;
                _singleInstanceActivateEvent.Dispose();
                _singleInstanceActivateEvent = null;
                return false;
            }

            _singleInstanceCts = new CancellationTokenSource();
            var token = _singleInstanceCts.Token;
            var activateEvent = _singleInstanceActivateEvent;

            _ = Task.Run(() =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        if (!activateEvent.WaitOne(250))
                            continue;

                        if (Dispatcher.HasShutdownStarted)
                            return;
                        Dispatcher.BeginInvoke(new Action(ActivateExistingInstance));
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }
                    catch
                    {
                        // 单实例唤前失败不应影响 App 主流程
                    }
                }
            }, token);

            Exit += (_, _) => DisposeSingleInstance();
            return true;
        }
        catch
        {
            DisposeSingleInstance();
            return true;   // fail-open
        }
    }

    private static void SignalExistingInstance()
    {
        try
        {
            using var activateEvent = EventWaitHandle.OpenExisting(SingleInstanceActivateEventName);
            activateEvent.Set();
        }
        catch
        {
            // 已有实例可能正在退出，或命名对象不可用；直接退出当前实例即可。
        }
    }

    private void ActivateExistingInstance()
    {
        if (MainWindow is MainWindow main)
        {
            main.ActivateFromSecondInstance();
            return;
        }

        var window = Windows.OfType<Window>().FirstOrDefault(w => w.IsVisible);
        if (window is null)
            return;

        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        window.Show();
        window.Activate();
    }

    private void DisposeSingleInstance()
    {
        try { _singleInstanceCts?.Cancel(); } catch { /* ignore */ }
        _singleInstanceCts?.Dispose();
        _singleInstanceCts = null;

        _singleInstanceActivateEvent?.Dispose();
        _singleInstanceActivateEvent = null;

        try { _singleInstanceMutex?.ReleaseMutex(); } catch { /* ignore */ }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
    }

    private static bool TryGetBackupPlanId(string[] args, out string planId)
    {
        planId = string.Empty;
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (!string.Equals(args[i], "--run-backup", StringComparison.OrdinalIgnoreCase))
                continue;
            planId = args[i + 1];
            return !string.IsNullOrWhiteSpace(planId);
        }
        return false;
    }

    private static bool TryGetEnvironmentApplyPath(string[] args, out string path)
    {
        path = string.Empty;
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (!string.Equals(args[i], "--apply-environment", StringComparison.OrdinalIgnoreCase))
                continue;
            path = args[i + 1];
            return !string.IsNullOrWhiteSpace(path);
        }
        return false;
    }

    private static async Task RunHeadlessEnvironmentApplyAsync(string payloadPath)
    {
        var exitCode = 1;
        var resultPath = payloadPath + ".result.json";
        var result = new EnvironmentVariableElevatedResult(false, "无法读取环境变量变更。");
        try
        {
            var json = EnvironmentVariableService.ReadElevatedPayload(payloadPath);
            if (!string.IsNullOrWhiteSpace(json))
            {
                var payload = JsonSerializer.Deserialize<EnvironmentVariableApplyPayload>(json,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (payload is not null)
                    result = EnvironmentVariableService.ApplySystemChangesDirect(payload.Changes);
            }
            exitCode = result.Success ? 0 : 1;
            await File.WriteAllTextAsync(resultPath, JsonSerializer.Serialize(result));
        }
        catch (Exception ex)
        {
            result = new EnvironmentVariableElevatedResult(false, ex.Message);
            try { await File.WriteAllTextAsync(resultPath, JsonSerializer.Serialize(result)); }
            catch { /* ignore */ }
            exitCode = 1;
        }
        finally
        {
            Current.Shutdown(exitCode);
        }
    }

    private static async Task RunHeadlessBackupAsync(string planId)
    {
        var exitCode = 1;
        using var mutex = new Mutex(false, "LitSSHmcp.Backup." + planId);
        try
        {
            if (GetHeadlessDataRootBlockExitCode("--run-backup") is { } dataRootBlock)
            {
                exitCode = dataRootBlock;
                return;
            }
            if (!mutex.WaitOne(0))
            {
                exitCode = 0;
                return;
            }
            var config = await AppServiceFactory.CreateConfigService().LoadConfigAsync();
            var plan = config.Backup.Plans.FirstOrDefault(item =>
                string.Equals(item.Id, planId, StringComparison.Ordinal));
            if (plan is null)
            {
                exitCode = 2;
                return;
            }
            var service = new BackupService(new AliyunOssBackupUploader(), new DpapiSecretProtector());
            var result = await service.RunAsync(plan, config);
            BackupStateStore.Save(plan.Id, new BackupState
            {
                LastRunAt = DateTime.Now,
                LastBackupFile = result.LocalPath,
                LastUploadResult = result.UploadMessage,
                LastResult = result.Success
                    ? result.Uploaded ? "ok" : result.UploadMessage is null ? "ok" : "oss-fail"
                    : "fail:" + result.Message
            });
            exitCode = result.Success ? 0 : 1;
        }
        catch
        {
            exitCode = 1;
        }
        finally
        {
            try { mutex.ReleaseMutex(); } catch { /* ignore */ }
            Current.Shutdown(exitCode);
        }
    }

    private static SyncScheduler? _syncScheduler;
    private static TriggerScheduler? _triggerScheduler;
    private static BackupScheduler? _backupScheduler;
    private static WakeOnLanScheduler? _wakeOnLanScheduler;
    private static AiTaskScheduler? _aiTaskScheduler;
    private bool _backgroundSchedulersStarted;

    private void StartBackgroundSchedulers()
    {
        if (_backgroundSchedulersStarted)
            return;
        _backgroundSchedulersStarted = true;

        // 局域网代理：只有配置 Enabled=true 才启动；失败不阻断 App。
        _ = AppServiceFactory.ProxyHost.StartIfEnabledAsync();

        // 轻量 DNS：只有配置 Enabled=true 才启动；失败不阻断 App。
        _ = AppServiceFactory.DnsHost.StartIfEnabledAsync();

        // 简易 HTTP 文件服务器：只有配置 Enabled=true 才启动；失败不阻断 App。
        _ = AppServiceFactory.FileServerHost.StartIfEnabledAsync();

        try
        {
            _syncScheduler = new SyncScheduler(new ConfigService());
            _syncScheduler.Start();

            _triggerScheduler = new TriggerScheduler(new ConfigService());
            _syncScheduler.TaskCompleted += _triggerScheduler.OnSyncCompleted;
            _triggerScheduler.Start();

            _backupScheduler = new BackupScheduler(AppServiceFactory.CreateConfigService());
            _backupScheduler.Completed += (plan, result) =>
            {
                var severity = result.Success
                    ? (result.UploadMessage is null || result.Uploaded
                        ? NotificationSeverity.Success
                        : NotificationSeverity.Warning)
                    : NotificationSeverity.Error;
                var type = result.Success && (result.UploadMessage is null || result.Uploaded)
                    ? LitSSHmcp.Core.Models.NotificationTypes.BackupSucceeded
                    : LitSSHmcp.Core.Models.NotificationTypes.BackupFailed;
                NotificationCenterService.Add("备份", plan.Name,
                    result.Success ? result.Message : result.Message, severity, type);
            };
            _backupScheduler.Start();

            _wakeOnLanScheduler = new WakeOnLanScheduler();
            _wakeOnLanScheduler.Start();

            _ = StartAiTaskSchedulerAsync();
            _ = AgentStartupPrewarm.RunAsync();

            Exit += (_, _) =>
            {
                _aiTaskScheduler?.Dispose();
                _wakeOnLanScheduler?.Dispose();
                _backupScheduler?.Dispose();
                _triggerScheduler?.Dispose();
                _syncScheduler?.Dispose();
            };
        }
        catch
        {
            // 调度器启动失败不影响 App
        }
    }

    private void OnMainWindowContentRendered(object? sender, EventArgs e)
    {
        if (sender is Window window)
            window.ContentRendered -= OnMainWindowContentRendered;

        var timer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            StartBackgroundSchedulers();
        };
        timer.Start();
    }

    private static bool TryGetAiTaskId(string[] args, out string taskId)
    {
        taskId = string.Empty;
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (!string.Equals(args[i], "--run-ai-task", StringComparison.OrdinalIgnoreCase))
                continue;
            taskId = args[i + 1];
            return !string.IsNullOrWhiteSpace(taskId);
        }
        return false;
    }

    private static async Task StartAiTaskSchedulerAsync()
    {
        try
        {
            var store = AiTaskStore.Default;
            await store.InitializeAsync();
            var runner = new HeadlessAgentRunner(
                AppServiceFactory.CreateConfigService(),
                AppServiceFactory.CreateAgentContextStore(),
                AppServiceFactory.BundledSkillsDir);
            _aiTaskScheduler = new AiTaskScheduler(store, runner);
            _aiTaskScheduler.Start();
        }
        catch
        {
            // 调度器启动失败不影响 App 其他功能
        }
    }

    private static async Task RunHeadlessAiTaskAsync(string taskId)
    {
        var exitCode = 1;
        var leaseOwner = "headless:" + Environment.ProcessId;
        try
        {
            if (GetHeadlessDataRootBlockExitCode("--run-ai-task") is { } dataRootBlock)
            {
                exitCode = dataRootBlock;
                return;
            }
            var store = AiTaskStore.Default;
            await store.InitializeAsync();
            var task = await store.GetAsync(taskId);
            if (task is null)
            {
                exitCode = 2;
                return;
            }

            var leaseDuration = TimeSpan.FromSeconds(Math.Max(300, task.TimeoutSeconds + 120));
            if (!await store.TryAcquireLeaseAsync(task.Id, leaseOwner, leaseDuration))
            {
                exitCode = 0;   // 已有其他宿主在执行
                return;
            }

            try
            {
                var runId = await store.BeginRunAsync(task.Id, AiTaskTrigger.Headless);
                var runner = new HeadlessAgentRunner(
                    AppServiceFactory.CreateConfigService(),
                    AppServiceFactory.CreateAgentContextStore(),
                    AppServiceFactory.BundledSkillsDir);
                var result = await runner.RunAsync(task, AiTaskTrigger.Headless);

                var status = result.Cancelled
                    ? AiTaskRunStatus.Cancelled
                    : result.Success ? AiTaskRunStatus.Succeeded : AiTaskRunStatus.Failed;
                var sessionId = long.TryParse(result.SessionId, out var parsed) ? parsed : (long?)null;
                await store.CompleteRunAsync(runId, status, sessionId, result.Summary, result.Error,
                    result.InputTokens, result.OutputTokens);
                try { await AiTaskReportStore.SaveAsync(task, runId, result); } catch { /* 报告落盘失败不影响无头任务 */ }

                task.LastRunAt = DateTime.Now;
                var nextRun = AiTaskSchedule.ComputeNextRun(task, task.LastRunAt.Value);
                await store.UpdateAfterRunAsync(task.Id, nextRun,
                    result.Success ? "ok" : "fail: " + (result.Error ?? "unknown"),
                    sessionId, task.ScheduleType == AiTaskScheduleType.Once);

                exitCode = result.Success ? 0 : 1;
            }
            finally
            {
                await store.ReleaseLeaseAsync(task.Id, leaseOwner);
            }
        }
        catch
        {
            exitCode = 1;
        }
        finally
        {
            Current.Shutdown(exitCode);
        }
    }

    /// <summary>
    /// 启动门卫：未配置应用锁先弹「设置密码」窗口（可「暂不启用」跳过，下次启动仍会提示）；
    /// 已配置则必须解锁后才创建主窗口。直接关闭锁窗口 = 退出程序。
    /// </summary>
    private async Task ShowMainWindowThroughLockAsync()
    {
        // 门卫阶段显式管理退出：OnLastWindowClose 下锁窗口一关（解锁成功/取消）窗口数即为 0，
        // WPF 会直接 Shutdown，主窗口根本来不及创建。
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        var configService = new ConfigService();
        bool configured;
        try
        {
            var config = await configService.LoadStrictAsync().ConfigureAwait(false);
            configured = Core.Services.Security.AppLockService.IsConfigured(config.AppLock);
        }
        catch (Exception ex)
        {
            // 配置损坏时不能当作“未设置密码”继续进入，否则应用锁被绕过。保持 fail-closed 并退出。
            await Dispatcher.InvokeAsync(() =>
            {
                System.Windows.MessageBox.Show(
                    "无法读取配置文件，为避免绕过应用锁，程序将退出。\n\n" + ex.Message +
                    "\n\n请修复或从备份恢复配置后重试。",
                    "LitSSH", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown();
            });
            return;
        }

        // 首次启动选择“暂不启用”后记住该选择；后续仍可从设置页启用。
        if (!configured &&
            bool.TryParse(UiPrefs.GetString("applock.setupSkipped", "false"), out var skipped) &&
            skipped)
        {
            if (!await ShowDisclaimerIfNeededAsync())
            {
                await Dispatcher.InvokeAsync(Shutdown);
                return;
            }
            await Dispatcher.InvokeAsync(CreateMainWindow);
            return;
        }

        var tcs = new TaskCompletionSource<bool>();
        await Dispatcher.InvokeAsync(() =>
        {
            var mode = configured
                ? Views.AppLockWindowMode.Unlock
                : Views.AppLockWindowMode.SetPassword;
            var lockWindow = new Views.AppLockWindow(new Core.Services.Security.AppLockService(configService), mode, relock: false);
            lockWindow.Unlocked += (_, _) => tcs.TrySetResult(true);    // 解锁 / 设置成功 → 进入
            lockWindow.Skipped += (_, _) =>
            {
                UiPrefs.SetString("applock.setupSkipped", "true");
                tcs.TrySetResult(false);                                 // 暂不启用 → 进入（保持未锁定）
            };
            lockWindow.Closed += (_, _) => tcs.TrySetCanceled();        // 直接关闭 → 退出
            lockWindow.Show();
        });

        try
        {
            await tcs.Task;
        }
        catch (OperationCanceledException)
        {
            await Dispatcher.InvokeAsync(Shutdown);
            return;
        }

        if (!await ShowDisclaimerIfNeededAsync())
        {
            await Dispatcher.InvokeAsync(Shutdown);
            return;
        }
        await Dispatcher.InvokeAsync(CreateMainWindow);
    }

    private async Task<bool> ShowDisclaimerIfNeededAsync()
    {
        var skipMonth = UiPrefs.GetString(DisclaimerPolicy.SkipMonthKey, string.Empty);
        if (!DisclaimerPolicy.ShouldShow(skipMonth, DateTime.Now))
        {
            PerfLog.Write("disclaimer.skip");
            return true;
        }

        var accepted = false;
        PerfLog.Write("disclaimer.show.begin");
        await Dispatcher.InvokeAsync(() =>
        {
            var window = new Views.DisclaimerWindow();
            try
            {
                window.ShowDialog();
            }
            catch (Exception ex)
            {
                PerfLog.Write("disclaimer.show.error: " + ex);
                throw;
            }
            accepted = window.Accepted;
            PerfLog.Write("disclaimer.show.end accepted=" + accepted);
        });
        return accepted;
    }

    private void CreateMainWindow()
    {
        using var perf = PerfLog.Scope("mainwindow.create");
        // 主窗口真正关闭（「退出程序」）即连同所有独立窗口一起退出；
        // 托盘「最小化到托盘」走 Closing 取消，不触发。
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        var mainWindow = new MainWindow();
        MainWindow = mainWindow;
        mainWindow.ContentRendered += OnMainWindowContentRendered;
        mainWindow.Show();
        PerfLog.Write("mainwindow.shown");
        AppLockMonitor.Attach(this, mainWindow);   // 跟随 Windows 锁屏：回来时重新上锁
    }

    private static readonly Uri AppIconUri = new("pack://application:,,,/Assets/LitSSH.ico", UriKind.Absolute);
    private static readonly Lazy<BitmapSource?> WindowIcon = new(() => LoadIconFrame(256));
    private static readonly Lazy<BitmapSource?> TitleBarIcon = new(() => LoadIconFrame(32));

    private static void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Window window)
        {
            return;
        }

        // 应用锁生效期间新建的窗口同样禁用（锁窗口创建前已存在的窗口由 AppLockWindowScope 处理）。
        AppLockWindowScope.DisableWindow(window);

        // 任务栏/系统标题栏：用 ico 中最大帧，避免 BitmapImage 默认取 16x16 导致图标过小。
        if (window.Icon is null && WindowIcon.Value is { } windowIcon)
        {
            window.Icon = windowIcon;
        }

        // WPF-UI 自绘标题栏不读取 Window.Icon，需显式给 TitleBar.Icon 设置图标。
        if (FindDescendant<TitleBar>(window) is { Icon: null } titleBar && TitleBarIcon.Value is { } titleBarIcon)
        {
            titleBar.Icon = new ImageIcon { Source = titleBarIcon };
        }
    }

    private static BitmapSource? LoadIconFrame(int preferredSize)
    {
        try
        {
            var decoder = new IconBitmapDecoder(AppIconUri, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames
                .OrderByDescending(f => f.PixelWidth)
                .FirstOrDefault(f => f.PixelWidth <= preferredSize)
                ?? decoder.Frames.OrderBy(f => f.PixelWidth).FirstOrDefault();
            if (frame is { CanFreeze: true })
            {
                frame.Freeze();
            }

            return frame;
        }
        catch
        {
            return null;
        }
    }

    private static T? FindDescendant<T>(DependencyObject root)
        where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                return match;
            }

            if (FindDescendant<T>(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private static readonly HashSet<string> _shownErrors = new();

    private void OnDispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        ReportError(e.Exception, "未处理异常");
        e.Handled = true;
    }

    /// <summary>
    /// 统一错误日志/去重提示（P3-3）：Dispatcher 未处理异常与 AsyncOperation 共用。
    /// 不抛出、不阻塞调用线程。
    /// </summary>
    internal static void ReportError(Exception? ex, string? operation = null)
    {
        if (ex is null)
            return;

        SafeLog(ex);

        // 同一条错误只提示一次，避免定时/绑定类异常反复弹窗被误认为卡死
        var key = (operation ?? "error") + "|" + ex.GetType().Name + ": " + ex.Message;
        bool show;
        lock (_shownErrors)
        {
            show = _shownErrors.Add(key);
            if (_shownErrors.Count > 200)
                _shownErrors.Clear();
        }

        if (!show)
            return;

        NotificationCenterService.Add("应用错误", operation ?? "未处理异常", ex.Message,
            NotificationSeverity.Error);

        void Show()
        {
            try
            {
                var prefix = string.IsNullOrWhiteSpace(operation)
                    ? "发生未处理错误（已拦截，程序继续运行）"
                    : $"“{operation}”执行失败（已拦截，程序继续运行）";
                MessageBox.Show(prefix + "：\n\n" + ex.Message,
                    "LitSSH", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch
            {
                // 忽略弹窗失败
            }
        }

        var dispatcher = Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
            return;
        if (dispatcher.CheckAccess())
            Show();
        else
            dispatcher.BeginInvoke(new Action(Show));
    }

    private static int _configConflictPrompting;

    /// <summary>同一时刻只弹一个配置冲突提示；提示后由用户关闭/重开窗口加载最新配置。</summary>
    private static void OnConfigConflict(ConfigConflictException ex)
    {
        if (Interlocked.Exchange(ref _configConflictPrompting, 1) == 1)
            return;

        var dispatcher = Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            Volatile.Write(ref _configConflictPrompting, 0);
            return;
        }

        void Show()
        {
            try
            {
                var paths = ex.ConflictPaths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct().ToArray();
                var detail = paths.Length == 0
                    ? "（未提供具体字段）"
                    : string.Join("\n", paths.Take(10)) +
                      (paths.Length > 10 ? $"\n… 另 {paths.Length - 10} 项" : string.Empty);
                var dialogs = new UserDialogService();
                if (!dialogs.Confirm(
                        $"配置已被其他窗口或进程修改，以下字段存在冲突：\n\n{detail}\n\n" +
                        "是否立即重新加载已打开窗口？未保存的修改会丢失。",
                        "配置冲突", defaultNo: true))
                    return;

                foreach (Window window in Current.Windows)
                {
                    if (window.DataContext is not IConfigReloadable reloadable)
                        continue;
                    try { reloadable.ReloadConfig(); }
                    catch { /* 单个窗口重新加载失败不阻断其它窗口 */ }
                }
            }
            catch
            {
                // 弹窗失败不掩盖原始保存结果是调用方自身提示的职责
            }
            finally
            {
                Volatile.Write(ref _configConflictPrompting, 0);
            }
        }

        if (dispatcher.CheckAccess())
            Show();
        else
            dispatcher.BeginInvoke(new Action(Show));
    }

    private static void SafeLog(Exception? ex)
    {
        if (ex is null)
            return;
        try
        {
            var dir = ConfigPaths.LogsDir;
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "app-errors.log"),
                $"[{DateTime.Now:O}] {ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // 记录日志失败不影响运行
        }
    }

    private static async Task ApplyThemeAsync()
    {
        string theme;
        string? accent;
        try
        {
            var config = await new ConfigService().LoadConfigAsync();
            theme = config.Ui?.Theme ?? "system";
            accent = config.Ui?.Accent;
        }
        catch
        {
            theme = "system";
            accent = null;
        }

        try
        {
            ThemeService.Apply(theme, accent);
        }
        catch
        {
            // 主题应用失败不影响启动
        }
    }
}
