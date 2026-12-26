using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using AsyncOperation = LitSSHmcp.App.Services.AsyncOperation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using LitSSHmcp.App.Services;
using LitSSHmcp.App.ViewModels;
using LitSSHmcp.Core.Models;
using LitSSHmcp.Core.Services.Storage;
using Wpf.Ui.Controls;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;
using MenuItem = System.Windows.Controls.MenuItem;
using Button = System.Windows.Controls.Button;

namespace LitSSHmcp.App.Views;

/// <summary>
/// 内嵌远程桌面多标签窗口（RDP / VNC）。标签内容用独立的 <see cref="RemoteDesktopTabView"/> 实例常驻
/// （放在同一 Grid 内切换可见性，避免 ActiveX / WebView2 因切换标签被销毁重连）；标签可分离为独立窗口 / 收回。
/// </summary>
public partial class RemoteDesktopSessionWindow : FluentWindow
{
    private readonly IConfigService _configService;
    private readonly RemoteDesktopSessionWindowViewModel _vm = new();
    private readonly Dictionary<RemoteDesktopSessionViewModel, RemoteDesktopTabView> _views = new();
    private readonly Dictionary<RemoteDesktopSessionViewModel, RemoteDesktopFloatWindow> _floatWindows = new();
    private bool _allowClose;

    public RemoteDesktopSessionWindow(IConfigService configService)
    {
        InitializeComponent();
        _configService = configService;
        DataContext = _vm;
        WindowLayout.Attach(this, "remote-desktop-session");
        _vm.PropertyChanged += OnVmPropertyChanged;
        SizeChanged += (_, _) => { if (_isFullscreen) FullscreenBarContent.Width = RootGrid.ActualWidth; };
        StateChanged += OnWindowStateChanged;
        Closed += (_, _) => CloseAll();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RemoteDesktopSessionWindowViewModel.SelectedSession))
            ApplySelection();
    }

    /// <summary>打开或激活某个远程桌面的标签页。</summary>
    public void AddOrActivateSession(RemoteDesktopConfig config, SshServerConfig? tunnelServer)
    {
        var existing = _vm.Sessions.FirstOrDefault(s => s.Config.Id == config.Id);
        if (existing is not null)
        {
            if (_floatWindows.TryGetValue(existing, out var fw) && fw.IsLoaded)
                fw.Activate();
            else
                Select(existing);
            return;
        }

        var sessionVm = new RemoteDesktopSessionViewModel(config, tunnelServer);
        var view = new RemoteDesktopTabView(sessionVm) { Visibility = Visibility.Collapsed };
        _views[sessionVm] = view;
        ContentHost.Children.Add(view);
        _vm.Sessions.Add(sessionVm);
        _vm.DockedSessions.Add(sessionVm);
        _vm.RaiseCounts();
        Select(sessionVm);
    }

    private void Select(RemoteDesktopSessionViewModel? sessionVm)
    {
        _vm.SelectedSession = sessionVm;   // 触发 ApplySelection
    }

    private void ApplySelection()
    {
        foreach (var s in _vm.Sessions)
            s.IsSelected = ReferenceEquals(s, _vm.SelectedSession);

        foreach (var kv in _views)
        {
            if (_floatWindows.ContainsKey(kv.Key))
                continue;   // 已分离：不参与主窗口内容切换
            kv.Value.Visibility = ReferenceEquals(kv.Key, _vm.SelectedSession) ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    // ---- 分离 / 收回 ----

    private void Float(RemoteDesktopSessionViewModel sessionVm)
    {
        if (_floatWindows.TryGetValue(sessionVm, out var existing) && existing.IsLoaded)
        {
            existing.Activate();
            return;
        }

        // 交出隧道（不释放），独立窗口只重建查看器控件 —— 重连最短
        (string Host, int Port, string? ForwardId)? tunnel = null;
        if (_views.Remove(sessionVm, out var view))
        {
            tunnel = view.DetachForMove();
            ContentHost.Children.Remove(view);
        }
        _vm.DockedSessions.Remove(sessionVm);
        _vm.RaiseCounts();

        var win = tunnel is { } t
            ? new RemoteDesktopFloatWindow(sessionVm, t.Host, t.Port, t.ForwardId) { Topmost = false }
            : new RemoteDesktopFloatWindow(sessionVm) { Topmost = false };
        win.DockRequested += Dock;
        win.CloseRequested += Close;
        _floatWindows[sessionVm] = win;
        win.Show();

        if (ReferenceEquals(_vm.SelectedSession, sessionVm))
            Select(_vm.DockedSessions.FirstOrDefault());
    }

    private void Dock(RemoteDesktopSessionViewModel sessionVm)
    {
        RemoteDesktopTabView view;
        if (_floatWindows.Remove(sessionVm, out var win))
        {
            var tunnel = win.TakeTunnelForDock();   // 交出隧道（不释放）
            win.Close();
            view = tunnel is { } t
                ? new RemoteDesktopTabView(sessionVm, t.Host, t.Port, t.ForwardId)
                : new RemoteDesktopTabView(sessionVm);
        }
        else
        {
            view = new RemoteDesktopTabView(sessionVm);
        }

        view.Visibility = Visibility.Collapsed;
        _views[sessionVm] = view;
        ContentHost.Children.Add(view);

        if (!_vm.DockedSessions.Contains(sessionVm))
            _vm.DockedSessions.Add(sessionVm);
        _vm.RaiseCounts();
        Select(sessionVm);
    }

    // ---- 关闭 ----

    private void Close(RemoteDesktopSessionViewModel sessionVm)
    {
        if (MessageBox.Show(this, $"确定关闭远程桌面「{sessionVm.Title}」？该连接将断开。",
                "关闭标签", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        if (_floatWindows.Remove(sessionVm, out var win))
        {
            win.SuppressDock();
            win.Close();
        }

        if (_views.Remove(sessionVm, out var view))
        {
            view.CloseSession();
            ContentHost.Children.Remove(view);
        }

        _vm.Sessions.Remove(sessionVm);
        _vm.DockedSessions.Remove(sessionVm);
        _vm.RaiseCounts();
        if (ReferenceEquals(_vm.SelectedSession, sessionVm))
            Select(_vm.DockedSessions.FirstOrDefault());
    }

    private void CloseAll()
    {
        _vm.PropertyChanged -= OnVmPropertyChanged;
        foreach (var win in _floatWindows.Values)
        {
            win.SuppressDock();
            win.Close();
        }
        _floatWindows.Clear();

        foreach (var view in _views.Values)
            view.CloseSession();
        _views.Clear();
        ContentHost.Children.Clear();
        _vm.Sessions.Clear();
        _vm.DockedSessions.Clear();
        _vm.RaiseCounts();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // 应用级退出（退出程序）时跳过二次确认，保证 Shutdown 不被中断
        if (!AppShutdown.IsShuttingDown && !_allowClose && _vm.Sessions.Count > 0)
        {
            var result = MessageBox.Show(this,
                $"确定关闭「远程桌面」窗口？当前 {_vm.Sessions.Count} 个连接将断开。",
                "关闭", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (result != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            _allowClose = true;
        }
        // 关窗前恢复原样式/尺寸，避免 WindowLayout 记住全屏状态与整屏尺寸
        if (_isFullscreen)
            ExitFullscreen();
        base.OnClosing(e);
    }

    // ---- 全屏（窗口内切换，不搬动控件 → 零重连） ----

    /// <summary>鼠标进入窗口顶部该高度（DIP）即浮现操作栏，需不小于操作栏自身高度。</summary>
    private const double FullscreenHotZone = 40;

    private bool _isFullscreen;
    private WindowStyle _fsSavedStyle;
    private ResizeMode _fsSavedResize;
    private WindowState _fsSavedState;
    private bool _fsSavedTopmost;
    private WindowChrome? _fsSavedChrome;
    private Rect _fsSavedBounds;
    private DispatcherTimer? _fsHotTimer;
    private RemoteDesktopSessionViewModel? _fsSession;

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private void OnFullscreenItem(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is RemoteDesktopSessionViewModel sessionVm)
            EnterFullscreen(sessionVm);
    }

    /// <summary>双击标签进入全屏（双击关闭按钮 / 标签栏空白处不触发，且不启动拖拽分离）。</summary>
    private void OnTabsMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        _dragItem = null;
        if (_isFullscreen || FindAncestor<Button>(e.OriginalSource as DependencyObject) is not null)
            return;
        if (FindAncestor<TabItem>(e.OriginalSource as DependencyObject)?.DataContext is RemoteDesktopSessionViewModel sessionVm
            && _views.ContainsKey(sessionVm))
        {
            e.Handled = true;
            EnterFullscreen(sessionVm);
        }
    }

    /// <summary>
    /// 进入全屏：隐藏自绘标题栏 / 标签栏 / 状态栏，把本窗口切成无边框并铺满所在显示器。
    /// 查看器控件（WebView2 / RDP ActiveX）保持原样，不卸载、不重建 → 不重连。
    /// </summary>
    private void EnterFullscreen(RemoteDesktopSessionViewModel sessionVm)
    {
        if (_isFullscreen)
            return;

        _fsSavedStyle = WindowStyle;
        _fsSavedResize = ResizeMode;
        _fsSavedState = WindowState;
        _fsSavedTopmost = Topmost;
        _fsSavedBounds = RestoreBounds;
        _fsSession = sessionVm;
        _isFullscreen = true;

        Select(sessionVm);   // 只显示该标签的常驻视图
        TitleBarChrome.Visibility = Visibility.Collapsed;
        TabBarChrome.Visibility = Visibility.Collapsed;
        StatusBarChrome.Visibility = Visibility.Collapsed;

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        WindowState = WindowState.Normal;
        // FluentWindow 的 WindowChrome 会把客户区顶部当作标题栏做命中测试，
        // 全屏时会吞掉远程桌面顶部的鼠标操作；暂时移除，退出时恢复。
        try
        {
            _fsSavedChrome = WindowChrome.GetWindowChrome(this);
            if (_fsSavedChrome is not null)
                WindowChrome.SetWindowChrome(this, null);
        }
        catch
        {
            // 忽略：某些运行时版本不允许置空 chrome
        }
        ApplyFullscreenBounds();

        if (_views.TryGetValue(sessionVm, out var view))
            view.SetFullscreenChrome(true);

        FullscreenTitle.Text = sessionVm.Title;
        FullscreenStatus.Text = sessionVm.Status;
        FullscreenSendCad.IsEnabled = sessionVm.Config.Protocol == RemoteDesktopProtocol.Vnc;
        FullscreenBarContent.Width = RootGrid.ActualWidth;
        sessionVm.PropertyChanged += OnFullscreenSessionPropertyChanged;

        // WebView2 / ActiveX 是独立 HWND，WPF 的 MouseMove 在其上方不会触发；
        // 因此用定时器轮询光标屏幕坐标判断顶部热区（不受 airspace 影响）。
        _fsHotTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _fsHotTimer.Tick += (_, _) => UpdateFullscreenBar();
        _fsHotTimer.Start();
    }

    private void ExitFullscreen()
    {
        if (!_isFullscreen)
            return;

        _fsHotTimer?.Stop();
        _fsHotTimer = null;
        FullscreenBar.IsOpen = false;
        if (_fsSession is not null)
            _fsSession.PropertyChanged -= OnFullscreenSessionPropertyChanged;

        if (_fsSession is not null && _views.TryGetValue(_fsSession, out var view))
            view.SetFullscreenChrome(false);

        _isFullscreen = false;
        _fsSession = null;
        Topmost = _fsSavedTopmost;
        WindowStyle = _fsSavedStyle;
        ResizeMode = _fsSavedResize;
        try
        {
            if (_fsSavedChrome is not null)
                WindowChrome.SetWindowChrome(this, _fsSavedChrome);
        }
        catch
        {
            // 忽略
        }
        _fsSavedChrome = null;
        WindowState = _fsSavedState;
        if (_fsSavedState == WindowState.Normal && _fsSavedBounds.Width > 0 && _fsSavedBounds.Height > 0)
        {
            Left = _fsSavedBounds.Left;
            Top = _fsSavedBounds.Top;
            Width = _fsSavedBounds.Width;
            Height = _fsSavedBounds.Height;
        }

        // 标签栏原本受 HasSessions 绑定控制，清除局部值以恢复（无标签时仍隐藏）
        TitleBarChrome.ClearValue(UIElement.VisibilityProperty);
        TabBarChrome.ClearValue(UIElement.VisibilityProperty);
        StatusBarChrome.ClearValue(UIElement.VisibilityProperty);
    }

    /// <summary>铺满窗口所在显示器的整个矩形（含任务栏区域），按 DPI 换算成 WPF DIP。</summary>
    private void ApplyFullscreenBounds()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var monitor = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
                return;

            var dpi = VisualTreeHelper.GetDpi(this);
            var sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1;
            var sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1;
            Left = info.rcMonitor.Left / sx;
            Top = info.rcMonitor.Top / sy;
            Width = (info.rcMonitor.Right - info.rcMonitor.Left) / sx;
            Height = (info.rcMonitor.Bottom - info.rcMonitor.Top) / sy;
        }
        catch
        {
            // 取显示器信息失败时退回无边框最大化（一般也能盖住任务栏）
            WindowState = WindowState.Maximized;
        }
    }

    /// <summary>顶部热区命中时浮现操作栏，移开自动收起（类似 mstsc 连接栏）。</summary>
    private void UpdateFullscreenBar()
    {
        if (!_isFullscreen)
            return;
        try
        {
            if (!GetCursorPos(out var pt))
                return;

            var origin = PointToScreen(new Point(0, 0));   // 物理像素，与 GetCursorPos 同一坐标系
            var dpi = VisualTreeHelper.GetDpi(this);
            var w = ActualWidth * dpi.DpiScaleX;
            var h = ActualHeight * dpi.DpiScaleY;
            var inside = pt.X >= origin.X && pt.Y >= origin.Y && pt.X <= origin.X + w && pt.Y <= origin.Y + h;
            var nearTop = inside && (pt.Y - origin.Y) <= FullscreenHotZone * dpi.DpiScaleY;
            if (FullscreenBar.IsOpen != nearTop)
                FullscreenBar.IsOpen = nearTop;
            if (nearTop)
                FullscreenBarContent.Width = RootGrid.ActualWidth;
        }
        catch
        {
            // 忽略光标查询异常
        }
    }

    private void OnFullscreenSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_fsSession is null)
            return;
        if (e.PropertyName == nameof(RemoteDesktopSessionViewModel.Title))
            FullscreenTitle.Text = _fsSession.Title;
        else if (e.PropertyName == nameof(RemoteDesktopSessionViewModel.Status))
            FullscreenStatus.Text = _fsSession.Status;
    }

    private void OnExitFullscreen(object sender, RoutedEventArgs e) => ExitFullscreen();

    /// <summary>最小化全屏窗口但保持全屏状态；点击任务栏恢复后仍是全屏，查看器不重建、不重连。</summary>
    private void OnFullscreenMinimize(object sender, RoutedEventArgs e)
    {
        if (!_isFullscreen)
            return;
        FullscreenBar.IsOpen = false;
        try
        {
            WindowState = WindowState.Minimized;
        }
        catch
        {
            // 某些运行时不允许无边框（无 WS_MINIMIZEBOX）窗口经 WPF 最小化，退回 Win32
            ShowWindow(new WindowInteropHelper(this).Handle, 6 /* SW_MINIMIZE */);
        }
    }

    /// <summary>从任务栏恢复时重新铺满所在显示器；最小化/恢复不改变全屏状态与查看器连接。</summary>
    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (!_isFullscreen || WindowState == WindowState.Minimized)
            return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_isFullscreen || WindowState == WindowState.Minimized)
                return;
            ApplyFullscreenBounds();
            FullscreenBarContent.Width = RootGrid.ActualWidth;
        }), DispatcherPriority.Background);
    }

    private void OnFullscreenSendCtrlAltDel(object sender, RoutedEventArgs e)
    {
        if (_fsSession is not null && _views.TryGetValue(_fsSession, out var view))
            view.SendCtrlAltDel();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _isFullscreen)
        {
            ExitFullscreen();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F11)
        {
            if (_isFullscreen)
                ExitFullscreen();
            else if (_vm.SelectedSession is { } s && _views.ContainsKey(s))
                EnterFullscreen(s);
            e.Handled = true;
        }
    }

    // ---- 自绘顶部栏 ----

    private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<Button>(e.OriginalSource as DependencyObject) is not null)
            return;
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { /* ignore */ }
        }
    }

    private void OnMinimizeWindow(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeWindow(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void OnCloseWindow(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximize()
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    // ---- 工具栏 / 标签 ----

    private void OnNewConnection(object sender, RoutedEventArgs e) => AsyncOperation.Run("新建远程桌面连接", async () =>
    {
        var config = await _configService.LoadConfigAsync();
        if (config.RemoteDesktops.Length == 0)
        {
            MessageBox.Show("尚未配置任何远程桌面连接。请先到「远程桌面」管理页添加。",
                "远程桌面", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var menu = new ContextMenu();
        foreach (var rd in config.RemoteDesktops)
        {
            var captured = rd;
            var withTunnel = !string.IsNullOrWhiteSpace(captured.TunnelServerId)
                ? $"（经 {config.Servers.FirstOrDefault(s => s.Id == captured.TunnelServerId)?.Name ?? "?"}）"
                : string.Empty;
            var item = new MenuItem { Header = $"{captured.ProtocolText} · {captured.DisplayName}{withTunnel}" };
            item.Click += (_, _) =>
            {
                var tunnel = string.IsNullOrWhiteSpace(captured.TunnelServerId)
                    ? null
                    : config.Servers.FirstOrDefault(s => s.Id == captured.TunnelServerId);
                AddOrActivateSession(captured, tunnel);
            };
            menu.Items.Add(item);
        }

        if (sender is FrameworkElement fe)
        {
            menu.PlacementTarget = fe;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        }
        menu.IsOpen = true;
    });

    private void OnExternalOpen(object sender, RoutedEventArgs e) => AsyncOperation.Run("外部客户端打开远程桌面", async () =>
    {
        var sessionVm = _vm.SelectedSession;
        if (sessionVm is null)
        {
            MessageBox.Show("请先选择一个标签。", "远程桌面", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var (ok, message) = await AppServiceFactory.RemoteDesktopService.ConnectAsync(sessionVm.Config, sessionVm.TunnelServer);
        sessionVm.Status = message;
        if (!ok)
            MessageBox.Show(message, "远程桌面", MessageBoxButton.OK, MessageBoxImage.Warning);
    });

    private void OnTabsSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Tabs.SelectedItem is RemoteDesktopSessionViewModel vm)
            _vm.SelectedSession = vm;
    }

    private void OnDetachItem(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is RemoteDesktopSessionViewModel sessionVm)
            Float(sessionVm);
    }

    // ---- 标签拖出分离（与「SSH 会话管理」一致） ----

    private const string TabDragFormat = "LitSshRdpTab";
    private Point _dragStart;
    private RemoteDesktopSessionViewModel? _dragItem;
    private bool _dragOutside;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    private void OnTabsPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragItem = null;
        var tab = FindAncestor<TabItem>(e.OriginalSource as DependencyObject);
        if (tab is null || FindAncestor<Button>(e.OriginalSource as DependencyObject) is not null)
            return;
        _dragStart = e.GetPosition(null);
        _dragItem = tab.DataContext as RemoteDesktopSessionViewModel;
    }

    private void OnTabsPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragItem is null || e.LeftButton != MouseButtonState.Pressed)
            return;
        var pos = e.GetPosition(null);
        if (Math.Abs(pos.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        var item = _dragItem;
        _dragItem = null;
        if (item is null)
            return;

        _dragOutside = false;
        DragDrop.DoDragDrop((DependencyObject)sender, new DataObject(TabDragFormat, item), DragDropEffects.Move);
        if (_dragOutside)
            Float(item);
        _dragOutside = false;
    }

    /// <summary>拖拽中用屏幕坐标判断光标是否离开窗口范围（离开=拖出，松开即分离为独立窗口）。</summary>
    private void OnDragQueryContinueDrag(object sender, QueryContinueDragEventArgs e)
    {
        if (e.EscapePressed)
        {
            _dragOutside = false;
            return;
        }
        if ((e.KeyStates & DragDropKeyStates.LeftMouseButton) == 0)
            return;

        try
        {
            if (!GetCursorPos(out var pt))
                return;
            var topLeft = PointToScreen(new Point(0, 0));
            var bottomRight = PointToScreen(new Point(ActualWidth, ActualHeight));
            _dragOutside = pt.X < topLeft.X || pt.Y < topLeft.Y || pt.X > bottomRight.X || pt.Y > bottomRight.Y;
        }
        catch
        {
            // 忽略
        }
    }

    private void OnTabClose(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is RemoteDesktopSessionViewModel sessionVm)
            Close(sessionVm);
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
                return match;
            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return null;
    }
}
