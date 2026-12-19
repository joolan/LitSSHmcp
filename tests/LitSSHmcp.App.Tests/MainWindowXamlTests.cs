using System.IO;
using System.Reflection;
using System.Threading;
using LitSSHmcp.App.Views;
using LitSSHmcp.Core.Services.Storage;
using Xunit;

namespace LitSSHmcp.App.Tests;

/// <summary>
/// 冒烟测试：构造主窗口、设置窗口及主区域/设置页 UserControl，确保 XAML 能成功解析。
/// </summary>
public class MainWindowXamlTests
{
    private static Exception? RunSta(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { captured = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return captured;
    }

    [Fact]
    public void Main_window_parses_xaml()
    {
        var ex = RunSta(() => _ = new MainWindow());
        Assert.Null(ex);
    }

    [Fact]
    public void Main_window_side_nav_can_scroll()
    {
        var ex = RunSta(() =>
        {
            var window = new MainWindow();
            var scroll = (System.Windows.Controls.ScrollViewer)window.FindName("SideNavScroll")!;
            Assert.Equal(System.Windows.Controls.ScrollBarVisibility.Auto, scroll.VerticalScrollBarVisibility);
        });
        Assert.Null(ex);
    }

    [Fact]
    public void Main_window_pages_do_not_overlap()
    {
        var ex = RunSta(() =>
        {
            var window = new MainWindow();
            var vm = (LitSSHmcp.App.ViewModels.MainViewModel)window.DataContext;
            var home = (System.Windows.UIElement)window.FindName("HomeView")!;
            var servers = (System.Windows.UIElement)window.FindName("ServersView")!;
            var dataSources = (System.Windows.UIElement)window.FindName("DataSourcesView")!;
            var applications = (System.Windows.UIElement)window.FindName("ApplicationsView")!;

            window.UpdateLayout();
            Pump(window);
            Assert.Equal(System.Windows.Visibility.Visible, home.Visibility);
            Assert.Equal(System.Windows.Visibility.Collapsed, servers.Visibility);
            Assert.Equal(System.Windows.Visibility.Collapsed, dataSources.Visibility);
            Assert.Equal(System.Windows.Visibility.Collapsed, applications.Visibility);

            vm.CurrentPage = LitSSHmcp.App.ViewModels.MainPage.Applications;
            window.UpdateLayout();
            Pump(window);
            Assert.Equal(System.Windows.Visibility.Collapsed, home.Visibility);
            Assert.Equal(System.Windows.Visibility.Collapsed, servers.Visibility);
            Assert.Equal(System.Windows.Visibility.Collapsed, dataSources.Visibility);
            Assert.Equal(System.Windows.Visibility.Visible, applications.Visibility);

            vm.CurrentPage = LitSSHmcp.App.ViewModels.MainPage.Servers;
            window.UpdateLayout();
            Pump(window);
            Assert.Equal(System.Windows.Visibility.Collapsed, home.Visibility);
            Assert.Equal(System.Windows.Visibility.Visible, servers.Visibility);
            Assert.Equal(System.Windows.Visibility.Collapsed, dataSources.Visibility);
            Assert.Equal(System.Windows.Visibility.Collapsed, applications.Visibility);
        });
        Assert.Null(ex);
    }

    [Fact]
    public void Encrypted_vault_window_can_show()
    {
        var ex = RunSta(() =>
        {
            var window = new LitSSHmcp.App.Views.Tools.EncryptedVaultWindow();
            window.Show();
            window.UpdateLayout();
            Pump(window);
            Assert.True(window.IsVisible);
            window.Close();
        });
        Assert.Null(ex);
    }

    private static void Pump(System.Windows.Window window)
        => window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.DataBind);

    [Fact]
    public void Close_choice_dialog_has_cancel_button()
    {
        var ex = RunSta(() =>
        {
            var dialog = new CloseChoiceDialog();
            var cancel = (System.Windows.Controls.Button)dialog.FindName("CancelButton")!;
            Assert.True(cancel.IsCancel);
        });
        Assert.Null(ex);
    }

    [Fact]
    public void Agent_view_parses_xaml()
    {
        var ex = RunSta(() =>
        {
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "litssh-agentview-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(dir);
            try
            {
                var configService = new ConfigService(
                    System.IO.Path.Combine(dir, "config.json"),
                    new LitSSHmcp.Core.Services.Security.DpapiSecretProtector());
                var store = new LitSSHmcp.Agent.ContextStore(System.IO.Path.Combine(dir, "agent.db"));
                var view = new AgentView(configService, store, System.IO.Path.Combine(dir, "skills"));
                view.Measure(new System.Windows.Size(1200, 800));
                view.Arrange(new System.Windows.Rect(0, 0, 1200, 800));
                view.UpdateLayout();
            }
            finally
            {
                try { System.IO.Directory.Delete(dir, recursive: true); } catch { /* 忽略 */ }
            }
        });
        Assert.Null(ex);
    }

    [Fact]
    public void Notification_center_window_parses_xaml()
    {
        var ex = RunSta(() => _ = new NotificationCenterWindow());
        Assert.Null(ex);
    }

    [Fact]
    public void App_settings_window_parses_xaml()
    {
        var ex = RunSta(() => _ = new AppSettingsWindow(new ConfigService()));
        Assert.Null(ex);
    }

    [Fact]
    public void Main_area_views_parse_xaml()
    {
        var ex = RunSta(() =>
        {
            _ = new ServerManageView();
            _ = new DatasourceManageView();
            _ = new ApplicationManageView();
            _ = new JenkinsView();
            _ = new JenkinsConnectionWindow();
            _ = new KubernetesView();
            _ = new KubernetesConnectionWindow();
            _ = new SshSessionWindow();
            _ = new TopologyWindow();
            _ = new AuditWindow();
            _ = new ServerEditWindow();
            _ = new DatasourceEditWindow();
            _ = new RemoteDesktopEditWindow();
            _ = new DbWritePreviewWindow(new LitSSHmcp.App.ViewModels.WritePreviewInfo
            {
                Sql = "UPDATE demo SET value = 1 WHERE id = 2",
                DataSourceName = "demo",
                DatabaseName = "test",
                AffectedRows = 1
            });
            _ = new LitSSHmcp.App.Controls.RemoteFileBrowserView();
            _ = new LitSSHmcp.App.Controls.TerminalTabView();
            _ = new LitSSHmcp.App.Views.HomeDashboardView();
            _ = new LitSSHmcp.App.Views.ToolboxView();
            _ = new LitSSHmcp.App.Views.ToolboxItemEditWindow();
            _ = new LitSSHmcp.App.Views.Tools.HostsEditorWindow();
            _ = new LitSSHmcp.App.Views.Tools.CertificateToolWindow();
            _ = new LitSSHmcp.App.Views.Tools.TextCodecToolWindow();
            _ = new LitSSHmcp.App.Views.Tools.SshKeyToolWindow();
            _ = new LitSSHmcp.App.Views.Tools.LocalPortToolWindow();
            _ = new LitSSHmcp.App.Views.Tools.EncryptedVaultWindow();
            _ = new LitSSHmcp.App.Views.Tools.VaultCreateWindow();
            _ = new LitSSHmcp.App.Views.Tools.VaultChangePasswordWindow("test");
            _ = new LitSSHmcp.App.Views.Tools.VaultPasswordPromptWindow("test");
            var quickToolbox = new LitSSHmcp.App.ViewModels.ToolboxQuickLaunchViewModel(
                new LitSSHmcp.App.Services.Toolbox.ToolboxService(new LitSSHmcp.App.Services.UserDialogService()),
                new LitSSHmcp.App.Services.UserDialogService());
            _ = new LitSSHmcp.App.Views.ToolboxQuickLaunchWindow(quickToolbox);
            var server = new LitSSHmcp.Core.Models.SshServerConfig { Name = "t", Host = "127.0.0.1" };
            var vm = new LitSSHmcp.App.ViewModels.RemoteFileBrowserViewModel(server, new LitSSHmcp.Core.Services.SSH.SshService());
            _ = new RemoteFilePropertiesWindow(vm, new LitSSHmcp.App.ViewModels.RemoteFileItem { Name = "a.txt", FullName = "/home/u/a.txt" });
            _ = new BatchExecWindow();
            _ = new TerminalLogWindow();
            _ = new ServerMonitorWindow(new LitSSHmcp.App.ViewModels.ServerMonitorViewModel(server, new LitSSHmcp.Core.Services.SSH.SshService()));
            _ = new DockerManagerWindow(new LitSSHmcp.App.ViewModels.DockerManagerViewModel(server, new LitSSHmcp.Core.Services.SSH.SshService()));
            _ = new FirewallManagerWindow(new LitSSHmcp.App.ViewModels.FirewallManagerViewModel(server, new LitSSHmcp.Core.Services.SSH.SshService()));
            _ = new SiteDiscoveryWindow(new LitSSHmcp.App.ViewModels.SiteDiscoveryViewModel(server, new LitSSHmcp.Core.Services.SSH.SshService()));
            _ = new SiteAssetDashboardWindow(new LitSSHmcp.App.ViewModels.SiteAssetDashboardViewModel());
            _ = new BatchProbeSelectionWindow(new LitSSHmcp.App.ViewModels.BatchProbeSelectionViewModel(new[] { server }));
            _ = new UserManagerWindow(new LitSSHmcp.App.ViewModels.UserManagerViewModel(server, new LitSSHmcp.Core.Services.SSH.SshService()));
            var dataSource = new LitSSHmcp.Core.Models.DataSourceConfig
            {
                Id = "test-db",
                Name = "demo",
                Type = "mysql",
                Host = "127.0.0.1",
                Port = 3306
            };
            _ = new DatabaseUserManagerWindow(new LitSSHmcp.App.ViewModels.DatabaseUserManagerViewModel(
                dataSource,
                LitSSHmcp.App.Services.AppServiceFactory.CreateDriverRegistry(new ConfigService())));
            _ = new DatabaseCreateUserWindow();
            _ = new ServerSnippetsWindow(server);
            _ = new SftpManagerWindow(new LitSSHmcp.App.ViewModels.SftpManagerViewModel(server, new LitSSHmcp.Core.Services.SSH.SshService()));
            _ = new ConflictDialog("a.txt");
            _ = new SessionBatchExecWindow();
            _ = new OpenWithDialog("a.txt");
        });
        Assert.Null(ex);
    }

    [Fact]
    public void Topology_inspector_follows_selection()
    {
        var ex = RunSta(() =>
        {
            var window = new TopologyWindow();
            var vm = (LitSSHmcp.App.ViewModels.TopologyViewModel)window.DataContext;
            var inspector = (System.Windows.UIElement)window.FindName("NodeInspector")!;

            Pump(window);
            Assert.Equal(System.Windows.Visibility.Collapsed, inspector.Visibility);

            vm.SelectNode("demo-node");
            Pump(window);
            Assert.Equal(System.Windows.Visibility.Visible, inspector.Visibility);

            vm.ClearSelection();
            Pump(window);
            Assert.Equal(System.Windows.Visibility.Collapsed, inspector.Visibility);
        });
        Assert.Null(ex);
    }

    [Fact]
    public void Audit_detail_drawer_opens_on_row_selection()
    {
        var ex = RunSta(() =>
        {
            var window = new AuditWindow();
            var vm = (LitSSHmcp.App.ViewModels.AuditViewModel)window.DataContext;
            var list = (System.Windows.Controls.ListView)window.FindName("CommandList")!;
            var drawer = (System.Windows.UIElement)window.FindName("AuditDetailDrawer")!;
            var log = new LitSSHmcp.Core.Models.CommandAuditLog
            {
                Timestamp = DateTime.UtcNow,
                Tool = "ssh_execute",
                ServerName = "web01",
                Command = "uptime",
                Status = LitSSHmcp.Core.Models.CommandStatus.Executed
            };

            window.Show();
            Pump(window);
            vm.CommandLogs.Add(log);
            Pump(window);
            Assert.Equal(System.Windows.Visibility.Collapsed, drawer.Visibility);

            list.SelectedItem = log;
            Pump(window);
            Assert.Equal(System.Windows.Visibility.Visible, drawer.Visibility);
            Assert.Same(log, vm.SelectedAuditItem);
            window.Close();
        });
        Assert.Null(ex);
    }

    [Fact]
    public void Command_palette_parses_xaml()
    {
        var ex = RunSta(() => _ = new CommandPaletteWindow(new LitSSHmcp.App.ViewModels.MainViewModel()));
        Assert.Null(ex);
    }

    [Fact]
    public void Form_controls_parse_xaml()
    {
        var ex = RunSta(() =>
        {
            _ = new LitSSHmcp.App.Controls.FormRow();
            _ = new LitSSHmcp.App.Controls.PathPicker();
        });
        Assert.Null(ex);
    }

    [Fact]
    public void Settings_views_parse_xaml()
    {
        var ex = RunSta(() =>
        {
            _ = new SecuritySettingsView();
            _ = new ToolGroupsView();
            _ = new ConfigTransferView();
            _ = new McpToolsView();
            _ = new AppearanceSettingsView();
            _ = new TerminalSettingsView();
            _ = new SnippetEditorView();
        });
        Assert.Null(ex);
    }

    [Fact]
    public void Log_dialogs_parse_xaml()
    {
        var ex = RunSta(() =>
        {
            var sliceCtor = typeof(LogSliceDialog).GetConstructor(
                BindingFlags.Instance | BindingFlags.NonPublic, null,
                new[] { typeof(string), typeof(string) }, null);
            Assert.NotNull(sliceCtor);
            _ = sliceCtor.Invoke(new object[] { "/var/log/a.log", "/var/log/a.slice.log" });

            var searchCtor = typeof(LogSearchDialog).GetConstructor(
                BindingFlags.Instance | BindingFlags.NonPublic, null,
                new[] { typeof(string), typeof(bool) }, null);
            Assert.NotNull(searchCtor);
            _ = searchCtor.Invoke(new object[] { "搜索日志", true });
        });
        Assert.Null(ex);
    }

    [Fact]
    public void Remote_desktop_and_about_views_parse_xaml()
    {
        var ex = RunSta(() =>
        {
            _ = new RemoteDesktopManageView();
            _ = new AboutView();
        });
        Assert.Null(ex);
    }

    [Fact]
    public void About_view_uses_assembly_version_and_current_highlights()
    {
        var root = FindRepoRoot();
        var xaml = File.ReadAllText(Path.Combine(root,
            "src", "LitSSHmcp.App", "Views", "AboutView.xaml"));
        var code = File.ReadAllText(Path.Combine(root,
            "src", "LitSSHmcp.App", "Views", "AboutView.xaml.cs"));

        Assert.DoesNotContain("1.8.", xaml);
        Assert.Contains("AssemblyInformationalVersionAttribute", code);
        Assert.Contains("明文导出闸门", xaml);
        Assert.Contains("复制全部", xaml);
        Assert.Contains("纯 SFTP", xaml);
        Assert.Contains("运行态徽章", xaml);
        Assert.Contains("统一数据目录", xaml);
        Assert.Contains("旧格式审计记录", xaml);
        Assert.Contains("关于 LitSSHmcp 桌面端", xaml);
        Assert.Contains("关于页面与版本号同步至 1.8.2", File.ReadAllText(
            Path.Combine(root, "docs", "CHANGELOG.md")));
    }

    [Fact]
    public void Help_window_parses_xaml()
    {
        var ex = RunSta(() => _ = new HelpWindow("QuickStart"));
        Assert.Null(ex);
    }

    [Fact]
    public void Help_section_ignores_heading_like_code_comments()
    {
        var method = typeof(HelpWindow).GetMethod(
            "ExtractSection", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        const string markdown = """
# Web 端

```bash
# 默认访问 http://localhost:5000
```

## 账号

内容

# 快捷键
""";
        var section = (string)method!.Invoke(null, new object[] { markdown, "Web 端" })!;

        Assert.Contains("## 账号", section);
        Assert.Contains("内容", section);
        Assert.DoesNotContain("# 快捷键", section);
    }

    [Fact]
    public void Temporary_ssh_window_parses_xaml()
    {
        var ex = RunSta(() =>
        {
            _ = new TemporarySshWindow(
                Array.Empty<LitSSHmcp.Core.Models.SshServerConfig>(),
                _ => Task.FromResult(new LitSSHmcp.Core.Services.SSH.ConnectionProbeResult()));
        });
        Assert.Null(ex);
    }

    [Fact]
    public void Tunnel_mark_shows_check_only_when_tunnel_configured()
    {
        var conv = LitSSHmcp.App.Controls.TunnelMarkConverter.Instance;
        Assert.Equal("√", conv.Convert("server-1", typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(string.Empty, conv.Convert("", typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(string.Empty, conv.Convert("   ", typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(string.Empty, conv.Convert(null, typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "LitSSHmcp.App")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("找不到仓库根目录");
    }
}
