using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Storage;

namespace LitSSHmcp.App.ViewModels;

/// <summary>旧目录列表项（迁移后保留；可手动清理/切回）。</summary>
public sealed class RetainedDirectoryItem
{
    public string Path { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    public string SizeText { get; init; } = string.Empty;
    public bool CanSwitchBack { get; init; }
    public string SwitchBackVisibility => CanSwitchBack ? "Visible" : "Collapsed";
}

/// <summary>
/// 存储维护 → 数据目录设置：修改为待迁移（重启生效）、取消待迁移、旧目录清理与切回。
/// 只写锚点文件 pending，不直接迁移；实际复制/校验/切换由重启启动门卫完成。
/// </summary>
public sealed class DataDirectorySettingsViewModel : INotifyPropertyChanged
{
    private readonly IConfigService _configService;
    private readonly string _currentDataDir;
    private readonly DataRootStore _store;
    private readonly string _appBase;
    private readonly DataRootMaintenanceService _maintenance = new();
    private DataRootAnchor _anchor = new();
    private string _sourceText = string.Empty;
    private string _pendingText = string.Empty;
    private string _editPath = string.Empty;
    private string _previewText = string.Empty;
    private string _validationMessage = string.Empty;
    private string _statusMessage = string.Empty;
    private bool _hasPending;
    private bool _isEditing;
    private bool _canSave;
    private bool _busy;
    private bool _isEnvOverride;

    public DataDirectorySettingsViewModel(IConfigService configService, string currentDataDir)
        : this(configService, currentDataDir, DataRootStore.Default, AppContext.BaseDirectory)
    {
    }

    internal DataDirectorySettingsViewModel(IConfigService configService, string currentDataDir,
        DataRootStore store, string appBase)
    {
        _configService = configService;
        _currentDataDir = currentDataDir;
        _store = store;
        _appBase = appBase;
    }

    public ObservableCollection<RetainedDirectoryItem> RetainedDirectories { get; } = new();

    public bool HasRetainedDirectories => RetainedDirectories.Count > 0;
    public bool IsEnvOverride => _isEnvOverride;
    public string CurrentDataDir => _currentDataDir;
    public string SourceText { get => _sourceText; private set { _sourceText = value; OnPropertyChanged(); } }
    public string PendingText { get => _pendingText; private set { _pendingText = value; OnPropertyChanged(); } }
    public string ValidationMessage { get => _validationMessage; private set { _validationMessage = value; OnPropertyChanged(); } }
    public string StatusMessage { get => _statusMessage; private set { _statusMessage = value; OnPropertyChanged(); } }
    public string PreviewText { get => _previewText; private set { _previewText = value; OnPropertyChanged(); } }
    public bool HasPending { get => _hasPending; private set { _hasPending = value; OnPropertyChanged(); } }
    public bool IsEditing { get => _isEditing; private set { _isEditing = value; OnPropertyChanged(); } }
    public bool CanSave { get => _canSave; private set { _canSave = value; OnPropertyChanged(); } }
    public bool Busy { get => _busy; private set { _busy = value; OnPropertyChanged(); } }

    public string EditPath
    {
        get => _editPath;
        set
        {
            if (string.Equals(_editPath, value, StringComparison.Ordinal))
                return;
            _editPath = value ?? string.Empty;
            OnPropertyChanged();
            UpdatePreview();
        }
    }

    public async Task RefreshAsync()
    {
        if (Busy)
            return;
        Busy = true;
        try
        {
            var load = _store.TryLoad();
            var anchor = load.Anchor ?? new DataRootAnchor();
            _anchor = anchor;
            var envDir = Environment.GetEnvironmentVariable(DataRootResolver.EnvironmentVariable);
            _isEnvOverride = !string.IsNullOrWhiteSpace(envDir);
            OnPropertyChanged(nameof(IsEnvOverride));

            if (_isEnvOverride)
                SourceText = $"环境变量 {DataRootResolver.EnvironmentVariable}（{envDir}）优先于锚点与设置页，修改设置不会生效。";
            else if (load.Error is not null)
                SourceText = "锚点文件异常：" + load.Error;
            else if (anchor.Pending is not null)
                SourceText = $"当前数据目录（重启前）：{_currentDataDir}；待迁移目标：{anchor.Pending.Target}";
            else if (!string.IsNullOrWhiteSpace(anchor.DataDir))
                SourceText = $"锚点文件：{anchor.DataDir}" +
                             (string.IsNullOrWhiteSpace(anchor.Raw) ? string.Empty : $"（原始输入：{anchor.Raw}）");
            else
                SourceText = "默认目录（%APPDATA%\\LitSSH，未写入锚点）";

            HasPending = anchor.Pending is not null;
            var pendingModeSuffix = anchor.Pending?.Mode switch
            {
                DataRootMigrationMode.Overwrite => "（覆盖迁移：目标已有内容会先移至同级备份目录）",
                DataRootMigrationMode.Relink => "（仅切换指针：保留目标现有文件，只重写配置/数据库路径）",
                _ => string.Empty
            };
            PendingText = anchor.Pending is null
                ? string.Empty
                : $"数据目录已设置为 {anchor.Pending.Target}" +
                  (string.IsNullOrWhiteSpace(anchor.Pending.Raw) ? string.Empty : $"（原始输入：{anchor.Pending.Raw}）") +
                  pendingModeSuffix +
                  $"。重启 App 后自动迁移生效；当前仍使用 {_currentDataDir}。";

            var entries = await Task.Run(() => _maintenance.ListRetained(anchor, _currentDataDir));
            RetainedDirectories.Clear();
            foreach (var entry in entries.Where(item => item.Exists)
                         .OrderBy(item => item.Kind, StringComparer.Ordinal)
                         .ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase))
            {
                RetainedDirectories.Add(new RetainedDirectoryItem
                {
                    Path = entry.Path,
                    Kind = entry.Kind,
                    SizeText = DataRootPathPolicy.FormatBytes(entry.SizeBytes),
                    CanSwitchBack = entry.CanSwitchBack
                });
            }
            OnPropertyChanged(nameof(HasRetainedDirectories));
        }
        catch (Exception ex)
        {
            StatusMessage = "读取数据目录设置失败：" + ex.Message;
        }
        finally
        {
            Busy = false;
        }
    }

    public void BeginEdit()
    {
        if (_isEnvOverride)
        {
            StatusMessage = "当前通过 LITSSH_DATA_DIR 指定数据目录，无法在设置页修改。";
            return;
        }
        IsEditing = true;
        EditPath = _anchor.Pending?.Raw ?? _anchor.Pending?.Target ?? string.Empty;
        UpdatePreview();
    }

    public void CancelEdit()
    {
        IsEditing = false;
        ValidationMessage = string.Empty;
        PreviewText = string.Empty;
    }

    public async Task<DataRootTargetValidation> ValidateAsync(bool allowNonEmptyTarget = false)
    {
        if (_isEnvOverride)
        {
            var blocked = new DataRootTargetValidation
            {
                RawInput = EditPath,
                Errors = new[]
                {
                    $"当前由环境变量 {DataRootResolver.EnvironmentVariable} 指定数据目录；请先移除该环境变量再使用设置页修改。"
                }
            };
            ApplyValidation(blocked);
            return blocked;
        }

        var backupTargets = new List<string>();
        try
        {
            var config = await _configService.LoadConfigAsync();
            foreach (var plan in config.Backup?.Plans ?? Array.Empty<BackupPlanConfig>())
            {
                if (!string.IsNullOrWhiteSpace(plan.TargetDirectory))
                    backupTargets.Add(plan.TargetDirectory);
            }
        }
        catch
        {
            // 配置读取失败不影响路径校验
        }

        var validation = await Task.Run(() =>
            DataRootPathPolicy.Validate(_currentDataDir, EditPath, _appBase, backupTargets, null, allowNonEmptyTarget));
        ApplyValidation(validation);
        return validation;
    }

    public async Task<bool> SavePendingAsync(DataRootTargetValidation validation,
        DataRootMigrationMode mode = DataRootMigrationMode.Copy)
    {
        if (!validation.IsValid)
        {
            ApplyValidation(validation);
            return false;
        }
        if (mode == DataRootMigrationMode.Relink && !validation.TargetHasConfigFile)
        {
            ValidationMessage = "仅切换指针模式要求目标目录已存在且包含 config.json。";
            return false;
        }

        var load = _store.TryLoad();
        if (load.Error is not null)
        {
            ValidationMessage = load.Error;
            return false;
        }
        if (load.Anchor is null && load.Exists)
            return false;

        var anchor = load.Anchor ?? new DataRootAnchor();
        anchor.Pending = new PendingDataRootMigration
        {
            Target = validation.ResolvedTarget,
            Raw = validation.IsRelative ? validation.RawInput : null,
            AppBase = validation.IsRelative ? _appBase : null,
            RequestedAt = DateTimeOffset.Now.ToString("O"),
            MigrationId = Guid.NewGuid().ToString("N"),
            Mode = mode
        };
        try
        {
            _store.Save(anchor);
        }
        catch (Exception ex)
        {
            ValidationMessage = "保存待迁移失败：" + ex.Message;
            return false;
        }

        IsEditing = false;
        ValidationMessage = string.Empty;
        PreviewText = string.Empty;
        await RefreshAsync();
        StatusMessage = mode switch
        {
            DataRootMigrationMode.Relink => "已保存仅切换指针设置；请重启 App 完成指针切换与路径重写。",
            DataRootMigrationMode.Overwrite => "已保存覆盖迁移设置；请重启 App 完成迁移（目标已有内容会先移至同级备份目录）。",
            _ => "已保存待迁移设置；请重启 App 完成自动复制迁移。"
        };
        return true;
    }

    public async Task<bool> CancelPendingAsync()
    {
        var load = _store.TryLoad();
        if (load.Error is not null)
        {
            StatusMessage = load.Error;
            return false;
        }
        var result = _maintenance.CancelPending(_store, load.Anchor ?? new DataRootAnchor());
        if (!result.Succeeded)
        {
            StatusMessage = result.ErrorMessage ?? "取消待迁移失败。";
            return false;
        }
        await RefreshAsync();
        StatusMessage = "已取消待迁移；当前仍使用原数据目录。";
        return true;
    }

    public async Task<bool> CleanupRetainedAsync(string directory)
    {
        var load = _store.TryLoad();
        if (load.Error is not null || load.Anchor is null)
        {
            StatusMessage = load.Error ?? "数据目录锚点文件不存在或无效。";
            return false;
        }
        var result = await Task.Run(() => _maintenance.Cleanup(_store, load.Anchor, directory, _currentDataDir));
        if (!result.Succeeded)
        {
            StatusMessage = "清理旧目录失败：" + string.Join("；", result.Errors.Take(3));
            return false;
        }
        await RefreshAsync();
        StatusMessage =
            $"已清理旧目录：{directory}（{result.RemovedFiles} 个文件，{DataRootPathPolicy.FormatBytes(result.RemovedBytes)}）。";
        return true;
    }

    public async Task<bool> SwitchBackAsync(string directory)
    {
        var load = _store.TryLoad();
        if (load.Error is not null || load.Anchor is null)
        {
            StatusMessage = load.Error ?? "数据目录锚点文件不存在或无效。";
            return false;
        }
        var result = _maintenance.RevertTo(_store, load.Anchor, directory, _currentDataDir);
        if (!result.Succeeded)
        {
            StatusMessage = result.ErrorMessage ?? "切回旧数据目录失败。";
            return false;
        }
        await RefreshAsync();
        StatusMessage = $"已切换到旧数据目录：{directory}；重启 App 后生效。";
        return true;
    }

    private void UpdatePreview()
    {
        if (string.IsNullOrWhiteSpace(EditPath))
        {
            PreviewText = string.Empty;
            ValidationMessage = string.Empty;
            CanSave = false;
            return;
        }
        var validation = DataRootPathPolicy.Validate(_currentDataDir, EditPath, _appBase, null, 0,
            allowNonEmptyTarget: true);
        ApplyValidation(validation);
        PreviewText = validation.IsValid
            ? $"保存后目标目录：{validation.ResolvedTarget}" +
              (validation.IsRelative ? "（按程序目录解析）" : string.Empty) +
              (validation.TargetHasExistingContent ? "（已有内容：保存时可选择覆盖迁移或仅切换指针）" : string.Empty)
            : validation.ResolvedTarget.Length > 0
                ? $"解析结果：{validation.ResolvedTarget}"
                : string.Empty;
    }

    private void ApplyValidation(DataRootTargetValidation validation)
    {
        CanSave = validation.IsValid;
        if (validation.Errors.Count > 0)
        {
            ValidationMessage = string.Join("；", validation.Errors);
            return;
        }

        var parts = new List<string>();
        if (validation.TargetHasExistingContent)
        {
            parts.Add(validation.TargetHasConfigFile
                ? "目标目录已存在非空内容：保存时可选择“覆盖迁移”或“仅切换指针”。"
                : "目标目录已存在非空内容：缺少 config.json 时只能选择“覆盖迁移”。");
        }
        if (validation.Warnings.Count > 0)
            parts.Add("注意：" + string.Join("；", validation.Warnings));
        ValidationMessage = string.Join(" ", parts);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
