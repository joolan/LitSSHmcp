using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using System.Windows.Input;
using AsyncOperation = LitSSHmcp.App.Services.AsyncOperation;
using LitSSHmcp.App.Services;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Security;
using LitSSHmcp.Core.Services.Storage;
using Microsoft.Win32;

namespace LitSSHmcp.App.ViewModels;

/// <summary>配置导入 / 导出（从主界面设置入口整合而来）。</summary>
public class ConfigTransferViewModel : INotifyPropertyChanged
{
    private readonly IConfigService _configService;
    private readonly IUserDialogService _dialogs;
    private readonly AppLockService _appLock;
    private readonly PlaintextConfigExportGate _plaintextGate;
    private readonly Func<string?> _passwordPrompt;
    private readonly IStrictConfigService? _strictConfig;
    private readonly DispatcherTimer _gateTimer;

    public ConfigTransferViewModel(
        IConfigService configService,
        IUserDialogService? dialogs = null,
        AppLockService? appLock = null,
        PlaintextConfigExportGate? plaintextGate = null,
        Func<string?>? passwordPrompt = null)
    {
        _configService = configService;
        _dialogs = dialogs ?? new UserDialogService();
        _appLock = appLock ?? new AppLockService(configService);
        _plaintextGate = plaintextGate ?? PlaintextConfigExportGate.Default;
        _strictConfig = configService as IStrictConfigService;
        _passwordPrompt = passwordPrompt ?? (() => Views.AppLockPasswordDialog.Prompt(null, "验证解锁密码（明文导出）", _appLock));

        ExportCommand = new RelayCommand(_ => Export());
        ImportCommand = new RelayCommand(_ => Import());
        ExportPlaintextCommand = new RelayCommand(_ => ExportPlaintext());
        ImportPlaintextCommand = new RelayCommand(_ => ImportPlaintext());
        CancelPlaintextRequestCommand = new RelayCommand(_ =>
        {
            _plaintextGate.Reset();
            RefreshGateStatus();
            StatusMessage = "已取消明文导出申请";
        });

        _gateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _gateTimer.Tick += (_, _) => RefreshGateStatus();
        RefreshGateStatus();
    }

    /// <summary>设置页可见时每秒刷新倒计时；离开时停表。</summary>
    public void StartTicker() { if (!_gateTimer.IsEnabled) _gateTimer.Start(); }
    public void StopTicker() => _gateTimer.Stop();

    public ICommand ExportCommand { get; }
    public ICommand ImportCommand { get; }
    public ICommand ExportPlaintextCommand { get; }
    public ICommand ImportPlaintextCommand { get; }
    public ICommand CancelPlaintextRequestCommand { get; }

    private string _statusMessage = string.Empty;
    public string StatusMessage
    {
        get => _statusMessage;
        set { _statusMessage = value; OnPropertyChanged(); }
    }

    private string _plaintextGateText = string.Empty;
    public string PlaintextGateText
    {
        get => _plaintextGateText;
        private set { _plaintextGateText = value; OnPropertyChanged(); }
    }

    public bool CanCancelPlaintext => _plaintextGate.GetStatus().State != PlaintextExportGateState.Idle;
    public bool IsPlaintextWindowOpen => _plaintextGate.GetStatus().IsWindowOpen;

    public string PlaintextUptimeLabel => PlaintextConfigExportGate.RequiredUptimeLabel;
    public string CancelPlaintextTooltip => $"取消本次明文导出申请（需重新点击并再等 {PlaintextUptimeLabel}）";
    public string ExportPlaintextTooltip => $"需先设置解锁密码并连续运行 {PlaintextUptimeLabel}；导出时再次校验密码";
    public string PlaintextHelpText =>
        "· 常规导出可选「包含密钥（DPAPI 密文，仅本机当前用户可用）」或「脱敏导出（不含任何密码）」。" + "\n\n" +
        $"· 明文导出需要先在「安全设置」设置解锁密码，并保持本程序连续运行 {PlaintextUptimeLabel}；" +
        $"满足后进入 {PlaintextConfigExportGate.WindowDuration.TotalMinutes:0} 分钟窗口期，每次导出都要重新校验解锁密码。" +
        "倒计时只存在于内存中，退出程序或连续 5 次密码错误都会重置，" +
        $"需重新点击「导出明文配置…」并再等 {PlaintextUptimeLabel}。修改电脑时间无效。" + "\n\n" +
        "· 明文导出不包含应用锁的哈希与盐；明文导入不校验密码，会覆盖当前全部配置，但保留当前电脑的解锁密码。导入前可选择自动备份当前配置。" + "\n\n" +
        "· 明文文件包含所有密码与密钥且不受 DPAPI 保护，请妥善保管并在用完后删除。" + "\n\n" +
        "· 导入将覆盖当前全部配置，操作前请确认已有备份。" + "\n\n" +
        "· 密钥为 DPAPI 密文，导入到其他计算机/用户后需重新填写密码。";

    public void RefreshGateStatus()
    {
        PlaintextGateText = _plaintextGate.GetStatus().DisplayText;
        OnPropertyChanged(nameof(CanCancelPlaintext));
        OnPropertyChanged(nameof(IsPlaintextWindowOpen));
    }

    private void Export() => AsyncOperation.Run("导出配置", async () =>
    {
        var dialog = new SaveFileDialog
        {
            FileName = $"litssh-config-{DateTime.Now:yyyyMMdd-HHmmss}.json",
            Filter = "JSON 文件|*.json|所有文件|*.*"
        };

        if (dialog.ShowDialog() != true)
            return;

        var choice = _dialogs.AskYesNoCancel(
            "导出包含:\n\n[是] 导出密钥（DPAPI 密文，仅限当前用户配置）\n[否] 导出配置（不包含任何密码）",
            "导出配置", warning: false);

        if (choice == UserDialogAnswer.Cancel)
            return;

        try
        {
            if (choice == UserDialogAnswer.Yes)
            {
                File.Copy(_configService.GetConfigPath(), dialog.FileName, overwrite: true);
            }
            else
            {
                var config = await _configService.LoadConfigAsync();
                foreach (var server in config.Servers)
                {
                    server.Password = null;
                    server.KeyFilePassphrase = null;
                    server.SudoPassword = null;
                }
                foreach (var ds in config.DataSources)
                    ds.Password = null;

                var json = JsonSerializer.Serialize(config, AppConfigJson.Options);
                await File.WriteAllTextAsync(dialog.FileName, json);
            }

            StatusMessage = $"已导出配置: {dialog.FileName}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"导出失败: {ex.Message}";
        }
    });

    private void Import() => AsyncOperation.Run("导入配置", async () =>
    {
        var dialog = new OpenFileDialog { Filter = "JSON 文件|*.json|所有文件|*.*" };
        if (dialog.ShowDialog() != true)
            return;

        if (!_dialogs.Confirm("导入将覆盖当前配置（含服务器/数据源/应用/关系/安全设置），确定继续？",
                "导入配置"))
            return;

        try
        {
            var json = await File.ReadAllTextAsync(dialog.FileName, Encoding.UTF8);
            var config = JsonSerializer.Deserialize<AppConfig>(json, AppConfigJson.Options);
            if (config == null)
            {
                StatusMessage = "导入失败: 文件内容不是有效的配置";
                return;
            }

            await _configService.SaveConfigAsync(config);
            StatusMessage = $"已导入配置: {dialog.FileName}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"导入失败: {ex.Message}";
        }
    });

    /// <summary>
    /// 明文导出：Idle 点击 = 校验是否已设置解锁密码并开始 RequiredUptime 倒计时；Arming 点击 = 只显示剩余时间；
    /// Window 点击 = 再次校验解锁密码后导出。失败 5 次闸门重置，进程退出也会重置。
    /// </summary>
    private void ExportPlaintext() => AsyncOperation.Run("导出明文配置", async () =>
    {
        try
        {
            var status = _plaintextGate.GetStatus();
            if (status.State == PlaintextExportGateState.Idle)
            {
                var lockConfig = await LoadForLockCheckAsync();
                if (!AppLockService.IsConfigured(lockConfig.AppLock))
                {
                    _dialogs.Warn("请先到「安全设置」设置解锁密码，再重新点击「导出明文配置」。", "明文导出");
                    return;
                }
                _plaintextGate.Arm();
                RefreshGateStatus();
                _dialogs.Info($"已开始 {PlaintextUptimeLabel} 的连续运行倒计时。期间请保持本程序连续运行；退出程序会重置计时。",
                    "明文导出");
                return;
            }

            if (status.State == PlaintextExportGateState.Arming)
            {
                _dialogs.Info($"尚未满足连续运行 {PlaintextUptimeLabel}。{status.DisplayText}。", "明文导出");
                return;
            }

            if (!_dialogs.Confirm(
                    "即将导出明文配置，文件包含所有服务器密码、API Key、kubeconfig 等敏感信息。\n\n" +
                    "· 不包含应用锁密码信息，导入后仍使用当前电脑的解锁密码\n" +
                    "· 明文文件不受 DPAPI 保护，请妥善保管并在用完后删除\n" +
                    "· 窗口期内每次导出都需要重新校验解锁密码\n\n确定继续？",
                    "导出明文配置"))
                return;

            // 申请期间用户可能关闭了应用锁：导出前重新确认，避免用旧状态放行。
            var currentLockConfig = await LoadForLockCheckAsync();
            if (!AppLockService.IsConfigured(currentLockConfig.AppLock))
            {
                _plaintextGate.Reset();
                RefreshGateStatus();
                _dialogs.Warn("解锁密码已被移除，明文导出申请已取消。请重新设置密码并重新申请。", "明文导出");
                return;
            }

            var password = _passwordPrompt();
            if (password is null)
                return;

            if (!await _appLock.VerifyAsync(password))
            {
                var reset = _plaintextGate.RecordFailure();
                RefreshGateStatus();
                if (reset)
                    _dialogs.Warn($"密码校验失败 5 次，申请已重置。请重新点击「导出明文配置」并再等 {PlaintextUptimeLabel}。", "明文导出");
                else
                    _dialogs.Warn($"密码错误，还可尝试 {_plaintextGate.GetStatus().RemainingAttempts} 次。", "明文导出");
                return;
            }
            if (!_plaintextGate.Authorize())
            {
                _dialogs.Warn($"{PlaintextConfigExportGate.WindowDuration.TotalMinutes:0} 分钟窗口已到期，请重新点击「导出明文配置」并再等 {PlaintextUptimeLabel}。", "明文导出");
                RefreshGateStatus();
                return;
            }

            _dialogs.Info("解锁密码验证成功，请选择明文配置的保存位置。", "明文导出");

            var saveDialog = new SaveFileDialog
            {
                FileName = $"litssh-config-plaintext-{DateTime.Now:yyyyMMdd-HHmmss}.json",
                Filter = "JSON 文件|*.json|所有文件|*.*"
            };
            if (saveDialog.ShowDialog() != true)
                return;

            var config = await _configService.LoadConfigAsync();
            var json = JsonSerializer.Serialize(PreparePlaintextExport(config), AppConfigJson.Options);
            await File.WriteAllTextAsync(saveDialog.FileName, json, Encoding.UTF8);
            StatusMessage = $"已导出明文配置: {saveDialog.FileName}（窗口期内仍可再次导出）";
        }
        catch (ConfigLoadException ex)
        {
            StatusMessage = "明文导出已取消：配置读取失败（" + ex.Message + "）";
        }
        catch (Exception ex)
        {
            StatusMessage = $"明文导出失败: {ex.Message}";
        }
    });

    /// <summary>明文导入：不校验密码，强制覆盖确认 + 可选自动备份，导入后保留本地解锁密码。</summary>
    private void ImportPlaintext() => AsyncOperation.Run("导入明文配置", async () =>
    {
        var dialog = new OpenFileDialog { Filter = "JSON 文件|*.json|所有文件|*.*" };
        if (dialog.ShowDialog() != true)
            return;

        var choice = _dialogs.AskYesNoCancel(
            "明文导入不校验密码，将覆盖当前全部配置（服务器、数据源、应用、关系、安全设置等）。\n\n" +
            "提示：建议先备份当前配置。导入后仍保留当前电脑的解锁密码。\n\n" +
            "[是] 先备份当前配置再导入（推荐）\n[否] 直接导入\n[取消] 不导入",
            "导入明文配置");

        if (choice == UserDialogAnswer.Cancel)
            return;

        string? backupPath = null;
        if (choice == UserDialogAnswer.Yes)
        {
            try
            {
                var source = _configService.GetConfigPath();
                backupPath = BuildPlaintextImportBackupPath(source, DateTime.Now);
                File.Copy(source, backupPath, overwrite: false);
            }
            catch (Exception ex)
            {
                _dialogs.Error("备份失败，已取消导入：" + ex.Message, "导入明文配置");
                return;
            }
        }

        try
        {
            var json = await File.ReadAllTextAsync(dialog.FileName, Encoding.UTF8);
            var imported = JsonSerializer.Deserialize<AppConfig>(json, AppConfigJson.Options);
            if (imported is null)
            {
                StatusMessage = backupPath is null
                    ? "导入失败: 文件内容不是有效的配置"
                    : $"导入失败: 文件内容不是有效的配置（备份已保留: {backupPath}）";
                return;
            }

            var current = await _configService.LoadConfigAsync();
            await _configService.SaveConfigAsync(PreparePlaintextImport(imported, current));
            StatusMessage = backupPath is null
                ? $"已导入明文配置: {dialog.FileName}"
                : $"已导入明文配置: {dialog.FileName}；备份: {backupPath}";
            if (backupPath is not null)
                _dialogs.Info($"已导入明文配置: {dialog.FileName}\n\n当前配置的备份文件:\n{backupPath}", "导入明文配置");
        }
        catch (Exception ex)
        {
            StatusMessage = backupPath is null
                ? $"导入失败: {ex.Message}"
                : $"导入失败: {ex.Message}（备份已保留: {backupPath}）";
        }
    });

    /// <summary>配置损坏时用严格读取拒绝明文导出，避免 fail-open 当成「未设置应用锁」。</summary>
    private async Task<AppConfig> LoadForLockCheckAsync()
    {
        if (_strictConfig is { } strict)
            return await strict.LoadStrictAsync();
        return await _configService.LoadConfigAsync();
    }

    /// <summary>明文导出前深拷贝并剔除应用锁哈希/盐，避免把解锁密码信息带到其它机器。</summary>
    internal static AppConfig PreparePlaintextExport(AppConfig config)
    {
        var clone = JsonSerializer.Deserialize<AppConfig>(
                        JsonSerializer.Serialize(config, AppConfigJson.Options), AppConfigJson.Options)
                    ?? new AppConfig();
        clone.AppLock = new AppLockConfig();
        return clone;
    }

    /// <summary>明文导入时保留当前电脑的解锁密码，导入文件中的应用锁字段一律忽略。</summary>
    internal static AppConfig PreparePlaintextImport(AppConfig imported, AppConfig current)
    {
        imported.AppLock = current.AppLock ?? new AppLockConfig();
        return imported;
    }

    /// <summary>明文导入前的备份路径：与当前配置同目录，带时间戳且永不覆盖已有备份。</summary>
    internal static string BuildPlaintextImportBackupPath(string source, DateTime timestamp)
        => source + $".plaintext-import-backup-{timestamp:yyyyMMdd-HHmmss}.json";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
