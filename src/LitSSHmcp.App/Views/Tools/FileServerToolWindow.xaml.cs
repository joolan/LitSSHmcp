using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LitSSHmcp.App.Services;
using LitSSHmcp.Core.Services.FileServer;
using LitSSHmcp.Core.Services.Proxy;
using Microsoft.Win32;
using Wpf.Ui.Controls;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace LitSSHmcp.App.Views.Tools;

/// <summary>
/// 简易 HTTP 文件服务器管理窗口：监听/根目录、权限、安全策略、请求日志与说明。
/// 与代理/DNS 一样随 App 进程运行，窗口关闭不会停止服务。
/// </summary>
public partial class FileServerToolWindow : FluentWindow
{
    private readonly FileServerHostService _service = AppServiceFactory.FileServerHost;
    private readonly FileServerFirewallService _security = new();
    private readonly UserDialogService _dialogs = new();
    private readonly DispatcherTimer _timer;
    private FileServerDocument _document = new();
    private FileServerLogEntry[] _filteredLogs = Array.Empty<FileServerLogEntry>();
    private bool _loaded;
    private bool _starting;

    public FileServerToolWindow()
    {
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _timer.Tick += (_, _) =>
        {
            RefreshStatus();
            if (MainTabs.SelectedIndex == 3 && LogPauseCheck.IsChecked != true)
                RefreshLogs();
        };
        Loaded += OnLoaded;
        Closed += (_, _) => _timer.Stop();
    }

    private void OnLoaded(object sender, RoutedEventArgs e) =>
        AsyncOperation.Run("加载文件服务器配置", async () =>
        {
            await LoadAsync();
            if (IsLoaded)
                _timer.Start();
        });

    private async Task LoadAsync()
    {
        try
        {
            _document = await _service.LoadAsync();
            PopulateControls();
            RefreshStatus();
            RefreshLogs();
            UpdateAbout();
            FooterStatus.Text = "配置文件：" + _service.ConfigPath;
            _loaded = true;
            _ = RefreshSecurityStatusAsync();
        }
        catch (Exception ex)
        {
            FooterStatus.Text = "加载文件服务器配置失败：" + ex.Message;
        }
    }

    private void PopulateControls()
    {
        var options = _document.Options;
        BindAddressBox.ItemsSource = ProxyNetworkInterfaces.GetBindAddressOptions(options.BindAddress);
        BindAddressBox.SelectedValue = options.BindAddress;
        if (BindAddressBox.SelectedValue is null)
            BindAddressBox.Text = options.BindAddress;

        PortBox.Text = options.Port.ToString(CultureInfo.InvariantCulture);
        RootDirectoryBox.Text = options.RootDirectory;
        EnabledCheck.IsChecked = options.Enabled;
        TemporaryBox.Text = options.TemporaryEnableMinutes.ToString(CultureInfo.InvariantCulture);
        AllowPublicCheck.IsChecked = options.AllowPublicClients;
        AllowedClientsBox.Text = string.Join(Environment.NewLine, options.AllowedClientCidrs);

        AllowDownloadCheck.IsChecked = options.AllowDownload;
        AllowFolderZipCheck.IsChecked = options.AllowFolderZip;
        ShowHiddenCheck.IsChecked = options.ShowHiddenFiles;
        SelectFolderDownloadMode(options.FolderDownloadMode);

        AllowUploadCheck.IsChecked = options.AllowUpload;
        AllowAnonymousUploadCheck.IsChecked = options.AllowAnonymousUpload;
        AllowAnonymousUploadCheck.IsEnabled = options.AllowUpload;
        if (!options.AllowUpload)
            AllowAnonymousUploadCheck.IsChecked = false;
        AllowOverwriteCheck.IsChecked = options.AllowOverwrite;
        MaxUploadMbBox.Text = (options.MaxUploadBytes / (1024 * 1024))
            .ToString(CultureInfo.InvariantCulture);
        MaxConcurrentUploadsBox.Text =
            options.MaxConcurrentUploads.ToString(CultureInfo.InvariantCulture);

        SessionMinutesBox.Text = options.SessionMinutes.ToString(CultureInfo.InvariantCulture);
        MaxConcurrentRequestsBox.Text =
            options.MaxConcurrentRequests.ToString(CultureInfo.InvariantCulture);
        LogRequestsCheck.IsChecked = options.LogRequests;
        AuthFailureLimitBox.Text = options.AuthFailureLimit.ToString(CultureInfo.InvariantCulture);
        AuthFailureWindowBox.Text =
            options.AuthFailureWindowSeconds.ToString(CultureInfo.InvariantCulture);
        AuthFailureBlockBox.Text =
            options.AuthFailureBlockSeconds.ToString(CultureInfo.InvariantCulture);
        ZipWarnEntriesBox.Text = options.ZipWarnEntries.ToString(CultureInfo.InvariantCulture);
        ZipWarnGbBox.Text =
            (options.ZipWarnBytes / (1024d * 1024 * 1024)).ToString("0.###", CultureInfo.InvariantCulture);

        SecurityCommandsBox.Text = _security.BuildAddCommands(options);
        PasswordStatusText.Text = BuildPasswordStatus(options);
        NewPasswordBox.Password = string.Empty;
        ConfirmPasswordBox.Password = string.Empty;
        FooterVersion.Text = $"HTTP 文件服务器 · {(FileServerFirewallService.RequiresElevation(options) ? "局域网" : "仅本机")}";
    }

    private void SelectFolderDownloadMode(string? mode)
    {
        foreach (var item in FolderDownloadModeBox.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag as string, mode, StringComparison.OrdinalIgnoreCase))
            {
                FolderDownloadModeBox.SelectedItem = item;
                return;
            }
        }
        FolderDownloadModeBox.SelectedIndex = 0;
    }

    private string SelectedFolderDownloadMode() =>
        (FolderDownloadModeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "zip";

    private bool ApplyUiToDocument()
    {
        var errors = new List<string>();
        var options = _document.Options;

        options.BindAddress = GetBindAddress();
        if (!IsValidBindAddress(options.BindAddress))
            errors.Add("监听地址无效，请填写 127.0.0.1、0.0.0.0 或本机局域网 IP");
        options.Port = ReadInt(PortBox, "端口", 1, 65535, errors);
        options.RootDirectory = RootDirectoryBox.Text.Trim();
        options.Enabled = EnabledCheck.IsChecked == true;
        options.TemporaryEnableMinutes = ReadInt(TemporaryBox, "临时开启分钟数", 0, 10080, errors);
        options.AllowPublicClients = AllowPublicCheck.IsChecked == true;
        options.AllowedClientCidrs = ParseClientList(AllowedClientsBox.Text, errors);

        options.AllowDownload = AllowDownloadCheck.IsChecked == true;
        options.AllowFolderZip = AllowFolderZipCheck.IsChecked == true;
        options.ShowHiddenFiles = ShowHiddenCheck.IsChecked == true;
        options.FolderDownloadMode = SelectedFolderDownloadMode();

        options.AllowUpload = AllowUploadCheck.IsChecked == true;
        options.AllowAnonymousUpload = AllowAnonymousUploadCheck.IsChecked == true;
        options.AllowOverwrite = AllowOverwriteCheck.IsChecked == true;
        var maxMb = ReadInt(MaxUploadMbBox, "单文件上传上限", 1, 102400, errors);
        options.MaxUploadBytes = maxMb * 1024L * 1024L;
        options.MaxConcurrentUploads = ReadInt(MaxConcurrentUploadsBox, "同时上传数", 1, 64, errors);

        options.SessionMinutes = ReadInt(SessionMinutesBox, "登录会话时长", 5, 10080, errors);
        options.MaxConcurrentRequests = ReadInt(MaxConcurrentRequestsBox, "最大并发请求数", 1, 1024, errors);
        options.LogRequests = LogRequestsCheck.IsChecked == true;
        options.AuthFailureLimit = ReadInt(AuthFailureLimitBox, "失败次数", 0, 1000, errors);
        options.AuthFailureWindowSeconds =
            ReadInt(AuthFailureWindowBox, "失败统计窗口", 30, 86400, errors);
        options.AuthFailureBlockSeconds =
            ReadInt(AuthFailureBlockBox, "封禁时长", 30, 86400, errors);
        options.ZipWarnEntries = ReadInt(ZipWarnEntriesBox, "ZIP 条目提示阈值", 0, 10_000_000, errors);
        var warnGb = ReadDouble(ZipWarnGbBox, "ZIP 大小提示阈值", 0, 10240, errors);
        options.ZipWarnBytes = (long)(warnGb * 1024d * 1024 * 1024);

        options.Normalize();

        if (options.MaxConcurrentUploads > options.MaxConcurrentRequests)
            errors.Add("同时上传数不能大于最大并发请求数");

        if (errors.Count > 0)
        {
            FooterStatus.Text = "请检查：" + string.Join("；", errors.Distinct());
            return false;
        }

        return true;
    }

    private void OnSave(object sender, RoutedEventArgs e) =>
        AsyncOperation.Run("保存文件服务器设置", SaveAsync);

    private async Task SaveAsync()
    {
        if (!ApplyUiToDocument())
            return;
        try
        {
            var result = await _service.SaveAndApplyAsync(_document);
            SecurityCommandsBox.Text = _security.BuildAddCommands(_document.Options);
            PasswordStatusText.Text = BuildPasswordStatus(_document.Options);
            FooterStatus.Text = result.Message;
            UpdateAbout();
            _ = RefreshSecurityStatusAsync();
        }
        catch (Exception ex)
        {
            FooterStatus.Text = "保存失败：" + ex.Message;
        }
    }

    private void OnStart(object sender, RoutedEventArgs e) =>
        AsyncOperation.Run("启动文件服务器", StartAsync);

    private async Task StartAsync()
    {
        if (_starting)
            return;
        if (!ApplyUiToDocument())
            return;

        var options = _document.Options;
        if (string.IsNullOrWhiteSpace(options.RootDirectory))
        {
            _dialogs.Warn("请先选择要共享的根目录。", "启动文件服务器");
            return;
        }

        if (options.AllowUpload && !options.AllowAnonymousUpload && !options.HasPassword)
        {
            _dialogs.Warn("已开启上传，请先在「基本 → 上传口令」中设置口令，或允许匿名上传。",
                "启动文件服务器");
            return;
        }

        if (options.AllowPublicClients &&
            !_dialogs.Confirm(
                "当前允许公网客户端访问文件服务器。如果端口暴露到公网，目录内容可能被扫描或下载。\n" +
                "建议只允许局域网 CIDR，并缩短临时开启时间。\n\n确认继续启动？",
                "启动文件服务器", warning: true, defaultNo: true))
            return;

        if (FileServerFirewallService.RequiresElevation(options) &&
            (options.AllowedClientCidrs.Count == 0 || options.AllowPublicClients) &&
            !_dialogs.Confirm(
                "监听地址不是本机回环，局域网设备可通过本机 IP 访问共享目录。\n" +
                "默认仅允许回环与私有网段客户端，仍建议在「权限」页授权 URL ACL 并只放行 private 配置文件。\n\n确认启动？",
                "启动文件服务器", warning: true, defaultNo: true))
            return;

        if (options.AllowAnonymousUpload &&
            !_dialogs.Confirm(
                "已允许匿名上传：局域网内任何能访问该端口的人都可以向共享目录写入文件。\n" +
                "确认继续启动？", "启动文件服务器", warning: true, defaultNo: true))
            return;

        _starting = true;
        StartButton.IsEnabled = false;
        FooterStatus.Text = "正在启动文件服务器…";
        try
        {
            await _service.StartAsync(_document);
            SecurityCommandsBox.Text = _security.BuildAddCommands(options);
            FooterStatus.Text = "文件服务器已启动；退出 App 或临时开启到期会自动停止。";
            UpdateAbout();
            _ = RefreshSecurityStatusAsync();
        }
        catch (Exception ex)
        {
            FooterStatus.Text = "启动失败：" + ex.Message;
            _dialogs.Error(ex.Message, "启动文件服务器");
        }
        finally
        {
            _starting = false;
            RefreshStatus();
        }
    }

    private void OnStop(object sender, RoutedEventArgs e) =>
        AsyncOperation.Run("停止文件服务器", StopAsync);

    private async Task StopAsync()
    {
        if (!_dialogs.Confirm("停止后，正在使用浏览器访问的设备会立即断开。\n继续？",
                "停止文件服务器", warning: true, defaultNo: true))
            return;

        StopButton.IsEnabled = false;
        FooterStatus.Text = "正在停止文件服务器…";
        try
        {
            await _service.StopAsync();
            FooterStatus.Text = "文件服务器已停止。";
        }
        catch (Exception ex)
        {
            FooterStatus.Text = "停止失败：" + ex.Message;
        }
        finally
        {
            RefreshStatus();
        }
    }

    private void RefreshStatus()
    {
        if (!_loaded)
            return;

        var status = _service.Status;
        if (status.Running)
        {
            var expiry = status.ExpiresAt is { } expires
                ? " · 临时剩余 " + FormatRemaining(expires - DateTimeOffset.Now)
                : string.Empty;
            StatusTitle.Text = "文件服务器运行中";
            StatusTitle.Foreground = TryFindResource("AppSuccessBrush") as System.Windows.Media.Brush;
            StatusDetail.Text =
                $"{status.Endpoint ?? "-"}" +
                $" · 请求 {status.TotalRequests}" +
                $" · 上传 {status.Uploads}" +
                $" · 入 {FormatBytes(status.BytesIn)} / 出 {FormatBytes(status.BytesOut)}" +
                $" · 活动 {status.ActiveRequests}{expiry}";
            StartButton.IsEnabled = false;
            StopButton.IsEnabled = true;
            OpenBrowserButton.IsEnabled = true;
        }
        else
        {
            StatusTitle.Text = "文件服务器未启动";
            StatusTitle.ClearValue(System.Windows.Controls.TextBlock.ForegroundProperty);
            StatusDetail.Text =
                "默认匿名只读；监听 0.0.0.0 或局域网 IP 时需要一次性授权 URL ACL。" +
                " 退出 App、休眠或 Windows 重启都会停止服务。";
            StartButton.IsEnabled = !_starting;
            StopButton.IsEnabled = false;
            OpenBrowserButton.IsEnabled = _document.Options.Port is >= 1 and <= 65535;
        }

        var error = status.LastError ?? _service.LastError;
        StatusError.Text = error ?? string.Empty;
        StatusError.Visibility = string.IsNullOrWhiteSpace(error)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void UpdateAbout()
    {
        var options = _document.Options;
        var host = AdvertisedHost(options);
        AboutEndpointText.Text = "访问地址：http://" + host + ":" + options.Port + "/";
        AboutRootText.Text = "共享根目录：" +
                             (string.IsNullOrWhiteSpace(options.RootDirectory)
                                 ? "（尚未选择）"
                                 : options.RootDirectory);
        AboutConfigText.Text = "配置文件：" + _service.ConfigPath;
        AboutPasswordText.Text = options.HasPassword
            ? "上传口令：已设置（PBKDF2-SHA256 加盐存储）"
            : "上传口令：未设置";
        FooterVersion.Text =
            $"HTTP 文件服务器 · {(FileServerFirewallService.RequiresElevation(options) ? "局域网" : "仅本机")}";
    }

    private void OnBrowseRoot(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择要共享的根目录",
            Multiselect = false
        };
        var current = RootDirectoryBox.Text.Trim();
        if (Directory.Exists(current))
            dialog.InitialDirectory = current;

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            RootDirectoryBox.Text = dialog.FolderName;
            FooterStatus.Text = "已选择根目录；点击「保存设置」后生效。";
        }
    }

    private void OnUploadOptionChanged(object sender, RoutedEventArgs e)
    {
        var allowUpload = AllowUploadCheck.IsChecked == true;
        AllowAnonymousUploadCheck.IsEnabled = allowUpload;
        if (!allowUpload)
            AllowAnonymousUploadCheck.IsChecked = false;
        UpdatePasswordHint();
    }

    private void UpdatePasswordHint()
    {
        if (PasswordStatusText is null)
            return;

        var options = _document.Options;
        options.AllowUpload = AllowUploadCheck.IsChecked == true;
        options.AllowAnonymousUpload = AllowAnonymousUploadCheck.IsChecked == true;
        PasswordStatusText.Text = BuildPasswordStatus(options);
    }

    private static string BuildPasswordStatus(FileServerOptions options)
    {
        if (!options.AllowUpload)
            return "上传当前关闭；浏览与下载保持匿名。开启上传后建议设置口令。";
        if (options.AllowAnonymousUpload)
            return "上传已开启且允许匿名：局域网内任何人都可以写入共享目录，请仅在完全可信的网络中使用。";
        return options.HasPassword
            ? "已设置上传口令；上传需要登录，浏览与下载保持匿名。"
            : "上传已开启但尚未设置口令；请先设置口令，或勾选允许匿名上传。";
    }

    private void OnSetPassword(object sender, RoutedEventArgs e) =>
        AsyncOperation.Run("设置上传口令", SetPasswordAsync);

    private async Task SetPasswordAsync()
    {
        var password = NewPasswordBox.Password;
        var confirm = ConfirmPasswordBox.Password;
        if (string.IsNullOrEmpty(password))
        {
            _dialogs.Warn("请输入新的上传口令。", "设置口令");
            return;
        }
        if (!string.Equals(password, confirm, StringComparison.Ordinal))
        {
            _dialogs.Warn("两次输入的口令不一致。", "设置口令");
            return;
        }
        if (password.Length < 6)
        {
            _dialogs.Warn("口令至少 6 个字符，建议使用更长的随机口令。", "设置口令");
            return;
        }
        if (!ApplyUiToDocument())
            return;

        try
        {
            _document.Options.SetPassword(password);
            var result = await _service.SaveAndApplyAsync(_document);
            NewPasswordBox.Password = string.Empty;
            ConfirmPasswordBox.Password = string.Empty;
            PasswordStatusText.Text = BuildPasswordStatus(_document.Options);
            AboutPasswordText.Text = "上传口令：已设置（PBKDF2-SHA256 加盐存储）";
            FooterStatus.Text = "上传口令已设置并注销所有旧会话。" + result.Message;
        }
        catch (Exception ex)
        {
            FooterStatus.Text = "设置口令失败：" + ex.Message;
        }
    }

    private void OnClearPassword(object sender, RoutedEventArgs e) =>
        AsyncOperation.Run("清除上传口令", ClearPasswordAsync);

    private async Task ClearPasswordAsync()
    {
        if (!ApplyUiToDocument())
            return;
        if (_document.Options.AllowUpload && !_document.Options.AllowAnonymousUpload)
        {
            _dialogs.Warn("当前已开启上传且未允许匿名上传。请先关闭上传或允许匿名上传，再清除口令。",
                "清除口令");
            return;
        }
        if (!_dialogs.Confirm("清除上传口令后，已登录的浏览器会话会立即失效。继续？",
                "清除口令", warning: true, defaultNo: true))
            return;

        try
        {
            _document.Options.ClearPassword();
            var result = await _service.SaveAndApplyAsync(_document);
            PasswordStatusText.Text = BuildPasswordStatus(_document.Options);
            AboutPasswordText.Text = "上传口令：未设置";
            FooterStatus.Text = "上传口令已清除。" + result.Message;
        }
        catch (Exception ex)
        {
            FooterStatus.Text = "清除口令失败：" + ex.Message;
        }
    }

    private void OnResetSessions(object sender, RoutedEventArgs e)
    {
        _service.ClearSessions();
        SessionHint.Text = "已于 " + DateTime.Now.ToString("HH:mm:ss") + " 注销所有上传会话。";
        FooterStatus.Text = "所有上传登录会话已注销。";
    }

    private void OnAddSecurity(object sender, RoutedEventArgs e) =>
        AsyncOperation.Run("授权 URL ACL", AddSecurityAsync);

    private async Task AddSecurityAsync()
    {
        if (!ApplyUiToDocument())
            return;
        if (!FileServerFirewallService.RequiresElevation(_document.Options))
        {
            _dialogs.Info("仅监听 127.0.0.1，不需要 URL ACL 或防火墙规则。", "权限");
            return;
        }
        if (!_dialogs.Confirm(
                "将通过 UAC 提权执行 netsh：添加 URL ACL，并放行 TCP 入站端口（仅 private 配置文件）。\n继续？",
                "授权 URL ACL", warning: true, defaultNo: true))
            return;

        var result = await _security.AddAsync(_document.Options);
        SecurityCommandsBox.Text = result.Commands;
        FooterStatus.Text = result.Message;
        await RefreshSecurityStatusAsync();
        if (result.Success)
            _dialogs.Info(result.Message, "权限");
        else
            _dialogs.Error(result.Message, "权限");
    }

    private void OnRemoveSecurity(object sender, RoutedEventArgs e) =>
        AsyncOperation.Run("删除 URL ACL", RemoveSecurityAsync);

    private async Task RemoveSecurityAsync()
    {
        if (!ApplyUiToDocument())
            return;
        if (!_dialogs.Confirm("将删除 LitSSH 文件服务器的 URL ACL 与防火墙规则，继续？",
                "删除授权/规则", warning: true, defaultNo: true))
            return;

        var result = await _security.RemoveAsync(_document.Options);
        SecurityCommandsBox.Text = _security.BuildAddCommands(_document.Options);
        FooterStatus.Text = result.Message;
        await RefreshSecurityStatusAsync();
        if (result.Success)
            _dialogs.Info(result.Message, "权限");
        else
            _dialogs.Error(result.Message, "权限");
    }

    private void OnCheckSecurity(object sender, RoutedEventArgs e) =>
        AsyncOperation.Run("检测 URL ACL", RefreshSecurityStatusAsync);

    private async Task RefreshSecurityStatusAsync()
    {
        if (!_loaded)
            return;
        try
        {
            if (!ApplyUiToDocument())
                return;
            SecurityCommandsBox.Text = _security.BuildAddCommands(_document.Options);
            var status = await _security.GetStatusAsync(_document.Options);
            if (!status.UrlAclRequired)
            {
                SecurityStatusText.Text = "仅监听 127.0.0.1：不需要 URL ACL 或防火墙规则。";
                return;
            }

            SecurityStatusText.Text =
                $"URL ACL：{(status.UrlAclExists ? "已授权" : "未授权")}（{status.UrlAclDetail}）；" +
                $"防火墙：{(status.FirewallExists ? "已放行" : "未放行")}（{status.FirewallDetail}）。";
        }
        catch (Exception ex)
        {
            SecurityStatusText.Text = "检测失败：" + ex.Message;
        }
    }

    private void OnCopySecurity(object sender, RoutedEventArgs e) =>
        CopyText(SecurityCommandsBox.Text, "URL ACL / 防火墙命令");

    private FileServerLogEntry[] FilterLogs()
    {
        var filter = (LogFilterBox?.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty;
        var search = LogSearchBox?.Text?.Trim() ?? string.Empty;

        IEnumerable<FileServerLogEntry> query = _service.Log.Snapshot();
        query = filter switch
        {
            "ok" => query.Where(entry => entry.Status is >= 200 and < 400),
            "fail" => query.Where(entry => entry.Status >= 400),
            "system" => query.Where(entry => string.Equals(entry.Method, "SYSTEM",
                StringComparison.OrdinalIgnoreCase)),
            _ => query
        };

        if (search.Length > 0)
        {
            query = query.Where(entry =>
                entry.Client.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                entry.Path.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                entry.Note.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        return query.Reverse().ToArray();
    }

    private void RefreshLogs()
    {
        _filteredLogs = FilterLogs();
        LogGrid.ItemsSource = _filteredLogs;
    }

    private void OnRefreshLogs(object sender, RoutedEventArgs e) => RefreshLogs();

    private void OnLogFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LogGrid is not null)
            RefreshLogs();
    }

    private void OnLogSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (LogGrid is not null)
            RefreshLogs();
    }

    private void OnClearLogs(object sender, RoutedEventArgs e)
    {
        _service.Log.Clear();
        RefreshLogs();
        FooterStatus.Text = "请求日志已清空。";
    }

    private void OnCopyLogs(object sender, RoutedEventArgs e)
    {
        var entries = _filteredLogs.Length > 0 ? _filteredLogs : FilterLogs();
        if (entries.Length == 0)
        {
            FooterStatus.Text = "当前没有可复制的请求日志。";
            return;
        }

        var builder = new StringBuilder();
        foreach (var entry in entries)
        {
            builder.AppendLine(string.Join('\t',
                entry.Timestamp.ToString("yyyy-MM-dd HH:mm:ss"),
                entry.Client, entry.Method, entry.Path, entry.Status, entry.Bytes,
                entry.DurationMs, entry.Note));
        }
        CopyText(builder.ToString(), "请求日志");
    }

    private void OnExportLogs(object sender, RoutedEventArgs e)
    {
        var entries = FilterLogs();
        if (entries.Length == 0)
        {
            FooterStatus.Text = "当前筛选结果为空，未导出。";
            return;
        }

        var dialog = new SaveFileDialog
        {
            FileName = $"litssh-file-server-log-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
            Filter = "CSV 文件|*.csv|所有文件|*.*"
        };
        if (dialog.ShowDialog() != true)
            return;

        var builder = new StringBuilder();
        builder.AppendLine("时间,客户端,方法,路径,状态,字节,耗时(ms),说明");
        foreach (var entry in entries)
        {
            builder.AppendLine(string.Join(',',
                Csv(entry.Timestamp.ToString("yyyy-MM-dd HH:mm:ss")),
                Csv(entry.Client),
                Csv(entry.Method),
                Csv(entry.Path),
                entry.Status,
                entry.Bytes,
                entry.DurationMs,
                Csv(entry.Note)));
        }

        try
        {
            File.WriteAllText(dialog.FileName, builder.ToString(), new UTF8Encoding(true));
            FooterStatus.Text = $"已导出 {entries.Length} 条请求日志：{dialog.FileName}";
        }
        catch (Exception ex)
        {
            FooterStatus.Text = "导出失败：" + ex.Message;
        }
    }

    private static string Csv(string value)
    {
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        return value;
    }

    private void OnTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MainTabs.SelectedIndex == 3)
            RefreshLogs();
        else if (MainTabs.SelectedIndex == 4)
            UpdateAbout();
    }

    private void OnOpenConfigFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            var directory = Path.GetDirectoryName(_service.ConfigPath);
            NativeShell.OpenFolder(string.IsNullOrWhiteSpace(directory)
                ? AppContext.BaseDirectory
                : directory);
        }
        catch (Exception ex)
        {
            FooterStatus.Text = "打开配置目录失败：" + ex.Message;
        }
    }

    private void OnOpenBrowser(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!ApplyUiToDocument())
                return;
            NativeShell.OpenFile(AdvertisedEndpoint(_document.Options, preferLoopback: true));
        }
        catch (Exception ex)
        {
            FooterStatus.Text = "打开网页失败：" + ex.Message;
        }
    }

    private void OnCopyAddress(object sender, RoutedEventArgs e)
    {
        if (!ApplyUiToDocument())
            return;
        CopyText(AdvertisedEndpoint(_document.Options, preferLoopback: false), "访问地址");
    }

    private static string AdvertisedEndpoint(FileServerOptions options, bool preferLoopback)
    {
        var host = preferLoopback ? "127.0.0.1" : AdvertisedHost(options);
        return "http://" + host + ":" + options.Port + "/";
    }

    private static string AdvertisedHost(FileServerOptions options)
    {
        var bind = options.BindAddress;
        if (!string.IsNullOrWhiteSpace(bind) &&
            bind is not ("0.0.0.0" or "::" or "*" or "127.0.0.1" or "localhost"))
            return bind;
        if (bind is "127.0.0.1" or "localhost" or "::1")
            return "127.0.0.1";
        return ProxyNetworkInterfaces.FindLanIpv4() ?? "127.0.0.1";
    }

    private string GetBindAddress()
    {
        var text = BindAddressBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(text) &&
            (IPAddress.TryParse(text, out _) || text is "0.0.0.0" or "::" or "*" or "localhost"))
            return text;
        return (BindAddressBox.SelectedValue as string ?? text).Trim();
    }

    private static bool IsValidBindAddress(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        if (value is "0.0.0.0" or "::" or "*")
            return true;
        if (string.Equals(value, "localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        return IPAddress.TryParse(value, out _);
    }

    private static List<string> ParseClientList(string text, List<string> errors)
    {
        var result = new List<string>();
        foreach (var value in text.Split(
                     new[] { '\r', '\n', ',', '，', ';', '；' },
                     StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = value.Trim();
            if (trimmed.Length == 0)
                continue;
            if (!ProxyCidr.TryParse(trimmed, out _))
                errors.Add($"客户端白名单“{trimmed}”不是合法的 IP/CIDR");
            else
                result.Add(trimmed);
        }
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static int ReadInt(WpfTextBox box, string name, int min, int max, List<string> errors)
    {
        if (int.TryParse(box.Text.Trim(), out var value) && value >= min && value <= max)
            return value;
        errors.Add($"{name}应为 {min}~{max} 的整数");
        return Math.Clamp(value, min, max);
    }

    private static double ReadDouble(WpfTextBox box, string name, double min, double max,
        List<string> errors)
    {
        if (double.TryParse(box.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture,
                out var value) && value >= min && value <= max)
            return value;
        errors.Add($"{name}应为 {min}~{max} 的数字");
        return Math.Clamp(double.IsNaN(value) ? min : value, min, max);
    }

    private void CopyText(string text, string title)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            FooterStatus.Text = $"{title}为空。";
            return;
        }
        try
        {
            Clipboard.SetText(text);
            FooterStatus.Text = $"已复制{title}。";
        }
        catch (Exception ex)
        {
            FooterStatus.Text = $"复制{title}失败：{ex.Message}";
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 0)
            return "-";
        if (bytes < 1024)
            return bytes + " B";
        var units = new[] { "KB", "MB", "GB", "TB", "PB" };
        var value = bytes / 1024d;
        var index = 0;
        while (value >= 1024 && index < units.Length - 1)
        {
            value /= 1024;
            index++;
        }
        return (value >= 100 ? value.ToString("0", CultureInfo.CurrentCulture)
            : value.ToString("0.0", CultureInfo.CurrentCulture)) + " " + units[index];
    }

    private static string FormatRemaining(TimeSpan remaining)
    {
        if (remaining <= TimeSpan.Zero)
            return "已到期";
        return remaining.TotalHours >= 1
            ? $"{(int)remaining.TotalHours:00}:{remaining.Minutes:00}:{remaining.Seconds:00}"
            : $"{remaining.Minutes:00}:{remaining.Seconds:00}";
    }
}
