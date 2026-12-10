using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LitSSHmcp.App.Services;
using LitSSHmcp.App.ViewModels;

namespace LitSSHmcp.App.Controls;

/// <summary>
/// 自绘终端控件：渲染 <see cref="TerminalModel"/>，处理键盘/IME、选区复制粘贴、滚动回看、搜索与尺寸变化。
/// 内含近乎不可见的 <see cref="TextBox"/> 作为输入宿主（支持中文输入法）。
/// </summary>
public sealed class TerminalView : Grid
{
    private readonly Dictionary<uint, SolidColorBrush> _brushCache = new();
    private readonly Dictionary<long, FormattedText> _textCache = new();
    private readonly TextBox _ime;
    private readonly Border _findBar;
    private readonly TextBox _findBox;
    private readonly TextBlock _findCount;
    private readonly DispatcherTimer _findDebounce;
    private readonly DispatcherTimer _cursorTimer;
    private readonly DispatcherTimer _selectionCopyTimer;
    private readonly DispatcherTimer _autoScrollTimer;
    private readonly DispatcherTimer _resizeDebounce;
    private int _pendingCols = 80;
    private int _pendingRows = 24;
    private bool _cursorOn = true;
    private readonly Dictionary<int, string> _lineTextCache = new();
    private static readonly UserDialogService Dialogs = new();

    private Typeface _typeface = new(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private Typeface _boldTypeface = new(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

    private double _fontSize = 14;
    private double _cellWidth = 8;
    private double _cellHeight = 16;
    private double _pixelsPerDip = 1;
    private int _cols = 80;
    private int _rows = 24;
    // 逐行绘制的复用缓冲：避免每帧每行都分配一个 TerminalCell[]。
    private TerminalCell[] _rowCells = Array.Empty<TerminalCell>();
    // 行绘制缓存（内容哈希 -> 行内坐标 DrawingGroup）：滚动输出时复用未变化行。
    private readonly Dictionary<long, DrawingGroup> _rowDrawingCache = new();
    private const int MaxRowDrawingCacheEntries = 768;
    private int _scrollOffset;
    private ITerminalSession? _session;

    // 选区（绝对行号 0..ScrollbackCount+Rows-1 + 视图列号）：滚动时锚点跟随内容而非屏幕
    private bool _selecting;
    private bool _hasSelection;
    private int _selStartAbs, _selStartCol, _selEndAbs, _selEndCol;
    private int _autoScrollDirection; // -1 拖到上边缘，0 停止，1 拖到下边缘
    private Point _lastMousePoint;
    private int _clickCount;
    private long _lastClickTicks;
    private int _lastClickRow = -1, _lastClickCol = -1;
    private bool _mouseCaptured;
    private int _mouseButton = -1;
    private bool _focusReported;

    // 搜索
    private readonly List<(int Line, int Col)> _findMatches = new();
    private int _findIndex = -1;

    public TerminalView()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = Cursors.IBeam;
        Background = Brushes.Transparent;

        _ime = new TextBox
        {
            Width = 1,
            Height = 1,
            Opacity = 0,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = Brushes.Transparent,
            CaretBrush = Brushes.Transparent,
            IsUndoEnabled = false,
            AcceptsReturn = false,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false
        };
        _ime.PreviewKeyDown += OnImePreviewKeyDown;
        _ime.AddHandler(TextInputEvent, new TextCompositionEventHandler(OnImeTextInput), handledEventsToo: true);
        Children.Add(_ime);

        _findBox = new TextBox { Width = 160, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(4, 2, 4, 2) };
        _findCount = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
            MinWidth = 54,
            Foreground = Brushes.White
        };
        _findDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _findDebounce.Tick += (_, _) =>
        {
            _findDebounce.Stop();
            UpdateFind();
        };
        _findBox.TextChanged += (_, _) =>
        {
            _findDebounce.Stop();
            _findDebounce.Start();
        };
        _findBox.PreviewKeyDown += OnFindBoxKeyDown;

        _cursorTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(530) };
        _cursorTimer.Tick += (_, _) =>
        {
            _cursorOn = !_cursorOn;
            if (_session is not null && IsKeyboardFocusWithin)
                InvalidateVisual();
        };
        _selectionCopyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _selectionCopyTimer.Tick += (_, _) =>
        {
            _selectionCopyTimer.Stop();
            if (_hasSelection && TerminalSettings.CopyOnSelect)
                CopySelection();
        };
        _autoScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _autoScrollTimer.Tick += OnAutoScrollTick;
        _resizeDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _resizeDebounce.Tick += (_, _) =>
        {
            _resizeDebounce.Stop();
            if (_pendingCols == _cols && _pendingRows == _rows)
                return;
            _cols = _pendingCols;
            _rows = _pendingRows;
            _session?.Resize(_cols, _rows);
            InvalidateVisual();
        };
        Loaded += (_, _) => _cursorTimer.Start();
        Unloaded += (_, _) =>
        {
            _cursorTimer.Stop();
            _selectionCopyTimer.Stop();
            _autoScrollTimer.Stop();
            _resizeDebounce.Stop();
        };

        var prev = new Button { Content = "上一个", Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(6, 0, 0, 0) };
        prev.Click += (_, _) => FindStep(-1);
        var next = new Button { Content = "下一个", Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(6, 0, 0, 0) };
        next.Click += (_, _) => FindStep(1);
        var close = new Button { Content = "✕", Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(6, 0, 0, 0) };
        close.Click += (_, _) => HideFind();

        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(_findBox);
        panel.Children.Add(_findCount);
        panel.Children.Add(prev);
        panel.Children.Add(next);
        panel.Children.Add(close);

        _findBar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF0, 0x2D, 0x2D, 0x30)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6),
            Margin = new Thickness(0, 6, 8, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Visibility = Visibility.Collapsed,
            Child = panel
        };
        Panel.SetZIndex(_findBar, 10);
        Children.Add(_findBar);

        TerminalSettings.Changed += OnSettingsChanged;
        Unloaded += (_, _) => TerminalSettings.Changed -= OnSettingsChanged;

        ApplySettings();
    }

    private void OnSettingsChanged()
    {
        if (Dispatcher.CheckAccess())
        {
            ApplySettings();
            InvalidateVisual();
        }
        else
        {
            Dispatcher.BeginInvoke(new Action(() => { ApplySettings(); InvalidateVisual(); }));
        }
    }

    private void ApplySettings()
    {
        _fontSize = GetSavedZoom() ?? TerminalSettings.FontSize;
        var family = new FontFamily(string.IsNullOrWhiteSpace(TerminalSettings.FontFamilyName) ? "Consolas" : TerminalSettings.FontFamilyName);
        _typeface = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        _boldTypeface = new Typeface(family, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        _textCache.Clear();
        _lineTextCache.Clear();
        if (_session is not null)
        {
            _session.Model.AnsiPalette = TerminalSettings.Theme.Ansi16Palette;
            _session.Model.ThemeFg = TerminalSettings.Theme.Fg;
            _session.Model.ThemeBg = TerminalSettings.Theme.Bg;
        }
        RecalcCellSize();
        RecalcGrid();
    }

    /// <summary>聚焦输入（切换标签后自动激活终端输入）。应用锁生效时拒绝聚焦。</summary>
    public void FocusInput()
    {
        if (AppLockGate.IsLocked)
            return;
        FocusIme();
        Keyboard.Focus(_ime);
    }

    /// <summary>终端输入宿主聚焦的统一入口，应用锁生效时不抢焦点。</summary>
    private void FocusIme()
    {
        if (!AppLockGate.IsLocked)
            _ime.Focus();
    }

    public static readonly DependencyProperty SessionProperty = DependencyProperty.Register(
        nameof(Session), typeof(ITerminalSession), typeof(TerminalView),
        new PropertyMetadata(null, OnSessionChanged));

    public ITerminalSession? Session
    {
        get => (ITerminalSession?)GetValue(SessionProperty);
        set => SetValue(SessionProperty, value);
    }

    private static void OnSessionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TerminalView view)
            view.AttachSession(e.OldValue as ITerminalSession, e.NewValue as ITerminalSession);
    }

    private void AttachSession(ITerminalSession? oldSession, ITerminalSession? newSession)
    {
        if (oldSession is not null)
        {
            oldSession.Model.Changed -= OnModelChanged;
            oldSession.Model.ResponseRequested -= OnResponseRequested;
            oldSession.Model.ClipboardRequested -= OnClipboardRequested;
        }

        _session = newSession;
        _fontSize = GetSavedZoom() ?? TerminalSettings.FontSize;
        _lineTextCache.Clear();
        _rowDrawingCache.Clear();
        _scrollOffset = 0;
        _hasSelection = false;
        _selecting = false;
        _autoScrollDirection = 0;
        _autoScrollTimer.Stop();
        if (newSession is not null)
        {
            newSession.Model.Changed += OnModelChanged;
            newSession.Model.ResponseRequested += OnResponseRequested;
            newSession.Model.ClipboardRequested += OnClipboardRequested;
            newSession.Model.AnsiPalette = TerminalSettings.Theme.Ansi16Palette;
            newSession.Model.ThemeFg = TerminalSettings.Theme.Fg;
            newSession.Model.ThemeBg = TerminalSettings.Theme.Bg;
            _ = newSession.EnsureStartedAsync(_cols, _rows);
            if (IsLoaded)
                OnViewLoaded(this, new RoutedEventArgs());
            else
            {
                Loaded -= OnViewLoaded;
                Loaded += OnViewLoaded;
            }
        }
        InvalidateVisual();
    }

    private void OnClipboardRequested(string text)
    {
        try
        {
            if (!string.IsNullOrEmpty(text))
                Clipboard.SetText(text);
        }
        catch
        {
            // 剪贴板被占用时忽略
        }
    }

    private void OnResponseRequested(string response)
    {
        var session = _session;
        if (session is null)
            return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try { session.SendInput(response); }
            catch { /* 终端查询响应失败不应中断绘制 */ }
        }), DispatcherPriority.Background);
    }

    private void OnModelChanged()
    {
        _lineTextCache.Clear();
        if (_session?.Model.IsAltScreen == true)
            _scrollOffset = 0;
        if (_session?.Model.SynchronizedOutput == true)
            return; // 等 CSI ?2026l 关闭同步输出时再统一刷新
        if (Dispatcher.CheckAccess())
            InvalidateVisual();
        else
            Dispatcher.BeginInvoke(new Action(InvalidateVisual));
    }

    private void OnViewLoaded(object sender, RoutedEventArgs e)
    {
        _cursorOn = true;
        _cursorTimer.Start();
        RecalcCellSize();
        RecalcGrid();
        FocusIme();
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        _cursorOn = true;
        InvalidateVisual();
        if (AppLockGate.IsLocked)
            return;
        if (_session?.Model.FocusReporting == true && !_focusReported)
        {
            _focusReported = true;
            _session.SendUserInput("\u001b[I");
        }
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        InvalidateVisual();
        if (_session?.Model.FocusReporting == true && _focusReported)
        {
            _focusReported = false;
            _session.SendUserInput("\u001b[O");
        }
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        RecalcGrid();
        InvalidateVisual();
    }

    private void RecalcCellSize()
    {
        _pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var probe = new FormattedText("M", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _typeface, _fontSize, Brushes.White, _pixelsPerDip);
        _cellWidth = Math.Max(4, probe.WidthIncludingTrailingWhitespace);
        _cellHeight = Math.Max(8, probe.Height);
        _textCache.Clear();
        _rowDrawingCache.Clear();
    }

    private void RecalcGrid()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0)
            return;
        var cols = Math.Max(2, (int)(ActualWidth / _cellWidth));
        var rows = Math.Max(2, (int)(ActualHeight / _cellHeight));
        if (cols == _pendingCols && rows == _pendingRows)
            return;

        _pendingCols = cols;
        _pendingRows = rows;
        _resizeDebounce.Stop();
        _resizeDebounce.Start();
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(GetBrush(TerminalSettings.Theme.Bg), null, new Rect(RenderSize));
        if (_session is null)
            return;

        var model = _session.Model;
        _cols = model.Cols;
        _rows = model.Rows;
        if (model.IsAltScreen)
            _scrollOffset = 0;

        var findLines = _findMatches.Count > 0 ? _findMatches : null;
        for (var row = 0; row < _rows; row++)
        {
            var drawing = GetRowDrawing(model, row, findLines);
            if (drawing is null)
                continue;

            if (row == 0)
            {
                dc.DrawDrawing(drawing);
            }
            else
            {
                dc.PushTransform(new TranslateTransform(0, row * _cellHeight));
                dc.DrawDrawing(drawing);
                dc.Pop();
            }
        }

        DrawCursor(dc, model);
    }

    /// <summary>
    /// 取一行缓存好的绘制内容（行内坐标从 0 开始，绘制时再按行号平移）。
    /// 以“行内容 + 选中/搜索高亮”哈希为键：滚动输出时大部分行可直接命中上一帧的绘制结果，
    /// 只有真正变化的行才重建 FormattedText/DrawText。
    /// </summary>
    private DrawingGroup? GetRowDrawing(TerminalModel model, int row, List<(int Line, int Col)>? findMatches)
    {
        var baseIndex = model.IsAltScreen ? row : model.ScrollbackCount + row - _scrollOffset;
        var fromScrollback = !model.IsAltScreen && baseIndex < model.ScrollbackCount;
        var findSet = findMatches is not null ? CollectRowMatches(findMatches, baseIndex) : null;
        var currentFind = _findIndex >= 0 && _findIndex < _findMatches.Count ? _findMatches[_findIndex] : default;
        var hasCurrentFind = _findIndex >= 0 && _findIndex < _findMatches.Count;
        var currentLen = Math.Max(1, _findBox.Text.Length);

        var cells = PrepareRowCells(model, row, baseIndex, fromScrollback);
        var hash = ComputeRowHash(row, cells, baseIndex, findSet, currentFind, hasCurrentFind, currentLen);
        if (_rowDrawingCache.TryGetValue(hash, out var cached))
            return cached;

        var group = BuildRowDrawing(row, cells, baseIndex, findSet, currentFind, hasCurrentFind, currentLen);
        if (_rowDrawingCache.Count >= MaxRowDrawingCacheEntries)
            _rowDrawingCache.Clear();
        _rowDrawingCache[hash] = group;
        return group;
    }

    private TerminalCell[] PrepareRowCells(TerminalModel model, int row, int baseIndex, bool fromScrollback)
    {
        var cells = _rowCells;
        if (cells.Length < _cols)
        {
            cells = _rowCells = new TerminalCell[_cols];
        }
        else
        {
            // 复用缓冲：清掉上一行可能残留的宽字符/超链接等字段。
            Array.Clear(cells, 0, _cols);
        }

        if (baseIndex < 0)
        {
            for (var col = 0; col < _cols; col++)
                cells[col] = new TerminalCell { Ch = '\0', Attr = TerminalAttributes.Default };
        }
        else if (fromScrollback)
        {
            var line = model.ScrollbackLine(model.ScrollbackCount - baseIndex);
            Array.Copy(line, cells, Math.Min(line.Length, _cols));
        }
        else
        {
            var screenRow = model.IsAltScreen ? row : baseIndex - model.ScrollbackCount;
            for (var col = 0; col < _cols; col++)
                cells[col] = model.CellAt(col, screenRow);
        }

        return cells;
    }

    private DrawingGroup BuildRowDrawing(int row, TerminalCell[] cells, int baseIndex, HashSet<int>? findSet,
        (int Line, int Col) currentFind, bool hasCurrentFind, int currentLen)
    {
        var group = new DrawingGroup();
        using (var g = group.Open())
        {
            // 先画完整行背景，再画文字，避免双宽字符右侧单元格的背景覆盖汉字右半部分。
            for (var col = 0; col < _cols; col++)
            {
                var cell = cells[col];
                var (cellFg, bg, reverse) = ResolveColors(cell.Attr);
                if (reverse)
                    bg = cellFg;

                if (IsSelected(row, col))
                {
                    bg = TerminalSettings.Theme.SelectionBg;
                }
                else if (findSet is not null && findSet.Contains(col))
                {
                    bg = hasCurrentFind && currentFind.Line == baseIndex &&
                        col >= currentFind.Col && col < currentFind.Col + currentLen
                        ? TerminalSettings.Theme.FindCurrentBg
                        : TerminalSettings.Theme.FindBg;
                }

                if (bg != TerminalSettings.Theme.Bg)
                    g.DrawRectangle(GetBrush(bg), null, new Rect(col * _cellWidth, 0, _cellWidth, _cellHeight));
            }

            for (var col = 0; col < _cols; col++)
            {
                var cell = cells[col];
                if (cell.WideContinuation || cell.Text == " ")
                    continue;

                var (fg, cellBg, reverse) = ResolveColors(cell.Attr);
                if (reverse)
                    fg = cellBg;
                var drawAttr = cell.Attr;
                if (cell.Hyperlink is { Length: > 0 })
                    drawAttr.Underline = true;
                g.DrawText(GetText(cell.Text, fg, drawAttr), new Point(col * _cellWidth, 0));
            }
        }

        group.Freeze();
        return group;
    }

    private long ComputeRowHash(int row, TerminalCell[] cells, int baseIndex, HashSet<int>? findSet,
        (int Line, int Col) currentFind, bool hasCurrentFind, int currentLen)
    {
        var h = 1469598103934665603UL;
        h = Mix(h, _cols);
        h = Mix(h, _rows);

        for (var col = 0; col < _cols; col++)
        {
            var cell = cells[col];
            h = Mix(h, cell.Ch);
            if (cell.Grapheme is { } grapheme)
                h = Mix(h, grapheme.GetHashCode());
            if (cell.Hyperlink is { } hyperlink)
                h = Mix(h, hyperlink.GetHashCode());
            if (cell.WideContinuation)
                h = Mix(h, 1);

            var attr = cell.Attr;
            h = Mix(h, attr.Fg.HasValue ? attr.Fg.Value : -1);
            h = Mix(h, attr.Bg.HasValue ? attr.Bg.Value : -1);
            h = Mix(h, (attr.Bold ? 1 : 0) | (attr.Italic ? 2 : 0) | (attr.Underline ? 4 : 0) | (attr.Reverse ? 8 : 0));
            if (IsSelected(row, col))
                h = Mix(h, 1);
            if (findSet is not null && findSet.Contains(col))
                h = Mix(h, 1);
        }

        if (hasCurrentFind)
        {
            h = Mix(h, baseIndex);
            h = Mix(h, currentFind.Line);
            h = Mix(h, currentFind.Col);
            h = Mix(h, currentLen);
        }

        return (long)h;

        static ulong Mix(ulong hash, long value) => (hash ^ (ulong)value) * 1099511628211UL;
    }

    private static HashSet<int>? CollectRowMatches(List<(int Line, int Col)> matches, int line)
    {
        HashSet<int>? set = null;
        foreach (var (matchLine, col) in matches)
        {
            if (matchLine != line)
                continue;
            set ??= new HashSet<int>();
            set.Add(col);
        }
        return set;
    }

    private void DrawCursor(DrawingContext dc, TerminalModel model)
    {
        if (_scrollOffset != 0 || !model.CursorVisible || !IsKeyboardFocusWithin || !_cursorOn)
            return;
        if (model.CursorX >= _cols || model.CursorY >= _rows)
            return;

        var x = model.CursorX * _cellWidth;
        var y = model.CursorY * _cellHeight;
        var color = GetBrush(TerminalSettings.Theme.Cursor);
        switch (TerminalSettings.CursorStyle)
        {
            case "bar":
                dc.DrawRectangle(color, null, new Rect(x, y, 2, _cellHeight));
                break;
            case "underline":
                dc.DrawRectangle(color, null, new Rect(x, y + _cellHeight - 2, _cellWidth, 2));
                break;
            default:
                var pen = new Pen(color, 1.0);
                dc.DrawRectangle(null, pen, new Rect(x, y, _cellWidth, _cellHeight));
                break;
        }
    }

    private static (uint Fg, uint Bg, bool Reverse) ResolveColors(TerminalAttributes attr)
    {
        var fg = attr.Fg ?? TerminalSettings.Theme.Fg;
        var bg = attr.Bg ?? TerminalSettings.Theme.Bg;
        if (fg == bg)
            fg = bg > 0x7F7F7Fu ? 0x000000u : 0xFFFFFFu;
        return (fg, bg, attr.Reverse);
    }

    private SolidColorBrush GetBrush(uint rgb)
    {
        if (_brushCache.TryGetValue(rgb, out var brush))
            return brush;
        brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        _brushCache[rgb] = brush;
        return brush;
    }

    private FormattedText GetText(string value, uint fg, TerminalAttributes attr)
    {
        // 必须把 hash 当作无符号 32 位；直接转 long 会让负 hash 把高 32 位全部置 1，
        // 导致同一字符在不同前景色下复用同一个缓存，出现单词局部异色。
        var key = (long)(uint)value.GetHashCode() | ((long)fg << 32) |
                  ((attr.Bold ? 1L : 0L) << 56) | ((attr.Italic ? 1L : 0L) << 57) |
                  ((attr.Underline ? 1L : 0L) << 58);
        if (_textCache.TryGetValue(key, out var cached))
            return cached;

        if (_textCache.Count > 4096)
            _textCache.Clear();

        var typeface = attr.Bold ? _boldTypeface : _typeface;
        var text = new FormattedText(value, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            typeface, _fontSize, GetBrush(fg), _pixelsPerDip);
        if (attr.Italic)
            text.SetFontStyle(FontStyles.Italic);
        if (attr.Underline)
            text.SetTextDecorations(TextDecorations.Underline);
        _textCache[key] = text;
        return text;
    }

    // ---- 选区 ----

    private bool IsSelected(int row, int col)
    {
        if (!_hasSelection || !TryAbsLineForViewRow(row, out var abs))
            return false;
        var (r1, c1, r2, c2) = NormalizedSelection();
        if (abs < r1 || abs > r2)
            return false;
        if (abs == r1 && abs == r2)
            return col >= c1 && col <= c2;
        if (abs == r1)
            return col >= c1;
        if (abs == r2)
            return col <= c2;
        return true;
    }

    private (int, int, int, int) NormalizedSelection()
    {
        var max = Math.Max(0, MaxAbsLine);
        var a = Math.Clamp(_selStartAbs, 0, max);
        var b = Math.Clamp(_selEndAbs, 0, max);
        return a < b || (a == b && _selStartCol <= _selEndCol)
            ? (a, _selStartCol, b, _selEndCol)
            : (b, _selEndCol, a, _selStartCol);
    }

    private int MaxAbsLine
    {
        get
        {
            var model = _session?.Model;
            return model is null ? 0 : Math.Max(0, model.ScrollbackCount + model.Rows - 1);
        }
    }

    /// <summary>视图行 → 缓冲区绝对行；超出实际内容（滚动产生的空白行）不算有效行。</summary>
    private bool TryAbsLineForViewRow(int row, out int abs)
    {
        var model = _session?.Model;
        if (model is null)
        {
            abs = 0;
            return false;
        }
        var raw = model.ScrollbackCount + row - _scrollOffset;
        var max = model.ScrollbackCount + model.Rows - 1;
        abs = Math.Clamp(raw, 0, Math.Max(0, max));
        return raw >= 0 && raw <= max;
    }

    private int AbsLineForViewRow(int row) => TryAbsLineForViewRow(row, out var abs) ? abs : 0;

    private (int Row, int Col) PointToCell(Point p)
    {
        var col = Math.Clamp((int)(p.X / _cellWidth), 0, _cols - 1);
        var row = Math.Clamp((int)(p.Y / _cellHeight), 0, _rows - 1);
        return (row, col);
    }

    private bool ShouldForwardMouse
        => _session?.Model.MouseTracking != MouseTrackingMode.None &&
           !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);

    private void SendMouse(int button, bool press, int row, int col, bool motion = false)
    {
        if (AppLockGate.IsLocked)
            return;
        var model = _session?.Model;
        if (model is null)
            return;

        var modifiers = 0;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) modifiers |= 8;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) modifiers |= 16;
        var code = button + modifiers + (motion ? 32 : 0);
        var x = Math.Clamp(col + 1, 1, Math.Max(1, _cols));
        var y = Math.Clamp(row + 1, 1, Math.Max(1, _rows));

        if (model.MouseSgr)
        {
            _session!.SendUserInput($"\u001b[<{code};{x};{y}{(press ? 'M' : 'm')}");
            return;
        }

        // X10/legacy 编码只支持单字节坐标；release 用 button=3。
        if (!press)
            code = 3 + modifiers + (motion ? 32 : 0);
        var b = Math.Clamp(32 + code, 0, 255);
        var cx = Math.Clamp(32 + x, 0, 255);
        var cy = Math.Clamp(32 + y, 0, 255);
        _session!.SendUserInput($"\u001b[M{(char)b}{(char)cx}{(char)cy}");
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (AppLockGate.IsLocked)
            return;
        if (e.OriginalSource is DependencyObject source && _findBar.IsAncestorOf(source))
            return;
        FocusIme();
        if (e.ChangedButton == MouseButton.Left)
        {
            var pos = e.GetPosition(this);
            _lastMousePoint = pos;
            var (row, col) = PointToCell(pos);
            var clickCount = Math.Max(e.ClickCount, RegisterClickCount(row, col));
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && TryOpenLink(row, col))
            {
                e.Handled = true;
                return;
            }
            if (ShouldForwardMouse)
            {
                _mouseButton = 0;
                _mouseCaptured = true;
                SendMouse(0, press: true, row, col);
                CaptureMouse();
                e.Handled = true;
                return;
            }
            if (clickCount == 2)
            {
                SelectWord(row, col);
                e.Handled = true;
                return;
            }
            if (clickCount >= 3)
            {
                SelectLine(row);
                e.Handled = true;
                return;
            }

            _selStartAbs = _selEndAbs = AbsLineForViewRow(row);
            _selStartCol = _selEndCol = col;
            _selecting = true;
            _hasSelection = false;
            _autoScrollDirection = 0;
            _autoScrollTimer.Stop();
            CaptureMouse();
            InvalidateVisual();
            e.Handled = true;
        }
        base.OnPreviewMouseLeftButtonDown(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_mouseCaptured && _session?.Model.MouseTracking != MouseTrackingMode.None)
        {
            var model = _session!.Model;
            var (row, col) = PointToCell(e.GetPosition(this));
            if (model.MouseTracking is MouseTrackingMode.Button or MouseTrackingMode.Any)
            {
                if (_mouseButton >= 0 || model.MouseTracking == MouseTrackingMode.Any)
                {
                    SendMouse(_mouseButton >= 0 ? _mouseButton : 3, press: true, row, col, motion: true);
                    e.Handled = true;
                    return;
                }
            }
        }

        if (_selecting)
        {
            var pos = e.GetPosition(this);
            _lastMousePoint = pos;
            var (row, col) = PointToCell(pos);
            _selEndAbs = AbsLineForViewRow(row);
            _selEndCol = col;
            _hasSelection = true;
            UpdateAutoScroll(pos);
            InvalidateVisual();
        }
        else if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && _session is not null)
        {
            var (row, col) = PointToCell(e.GetPosition(this));
            Cursor = TryGetLink(row, col, out _) ? Cursors.Hand : Cursors.IBeam;
        }
        else
        {
            Cursor = Cursors.IBeam;
        }
    }

    /// <summary>拖到终端上下边缘时启动自动滚动，模拟 Office 的扩展选区行为。</summary>
    private void UpdateAutoScroll(Point p)
    {
        if (!_selecting)
            return;
        var threshold = Math.Max(8, _cellHeight * 1.5);
        var direction = p.Y <= threshold ? -1 : p.Y >= ActualHeight - threshold ? 1 : 0;
        if (direction == _autoScrollDirection)
            return;
        _autoScrollDirection = direction;
        if (direction == 0)
            _autoScrollTimer.Stop();
        else
            _autoScrollTimer.Start();
    }

    private void OnAutoScrollTick(object? sender, EventArgs e)
    {
        var model = _session?.Model;
        if (!_selecting || _autoScrollDirection == 0 || model is null)
        {
            _autoScrollTimer.Stop();
            return;
        }
        if (model.IsAltScreen)
            return;

        // 上边缘 → 显示更早的行（offset 增大）；下边缘 → 回到较新的行（offset 减小）。
        var next = Math.Clamp(_scrollOffset + (_autoScrollDirection < 0 ? 1 : -1), 0, model.ScrollbackCount);
        if (next == _scrollOffset)
            return;
        _scrollOffset = next;

        var edgeRow = _autoScrollDirection < 0 ? 0 : _rows - 1;
        _selEndAbs = AbsLineForViewRow(edgeRow);
        var (_, col) = PointToCell(_lastMousePoint);
        _selEndCol = col;
        _hasSelection = true;
        InvalidateVisual();
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        _autoScrollDirection = 0;
        _autoScrollTimer.Stop();
        if (_mouseCaptured && e.ChangedButton == MouseButton.Left)
        {
            var (row, col) = PointToCell(e.GetPosition(this));
            SendMouse(_mouseButton >= 0 ? _mouseButton : 0, press: false, row, col);
            _mouseCaptured = false;
            _mouseButton = -1;
            ReleaseMouseCapture();
            e.Handled = true;
            return;
        }

        if (_selecting && e.ChangedButton == MouseButton.Left)
        {
            _selecting = false;
            ReleaseMouseCapture();
            if (_selStartAbs == _selEndAbs && _selStartCol == _selEndCol)
                _hasSelection = false;
            else if (TerminalSettings.CopyOnSelect)
                CopySelection();
            InvalidateVisual();
        }
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        if (ShouldForwardMouse)
        {
            var (row, col) = PointToCell(e.GetPosition(this));
            SendMouse(2, press: true, row, col);
            SendMouse(2, press: false, row, col);
            e.Handled = true;
            return;
        }
        Paste();
        e.Handled = true;
    }

    private void ScheduleSelectionCopy()
    {
        if (!TerminalSettings.CopyOnSelect)
            return;
        _selectionCopyTimer.Stop();
        _selectionCopyTimer.Start();
    }

    private int RegisterClickCount(int row, int col)
    {
        var now = Environment.TickCount64;
        var interval = 900;
        if (now - _lastClickTicks <= interval && row == _lastClickRow && col == _lastClickCol)
            _clickCount = Math.Min(3, _clickCount + 1);
        else
            _clickCount = 1;
        _lastClickTicks = now;
        _lastClickRow = row;
        _lastClickCol = col;
        return _clickCount;
    }

    private string GetRowText(int row)
    {
        if (_session is null || row < 0 || row >= _rows)
            return string.Empty;
        var model = _session.Model;
        var abs = model.ScrollbackCount + row - _scrollOffset;
        if (abs < 0)
            return string.Empty;

        var sb = new System.Text.StringBuilder(_cols);
        if (abs < model.ScrollbackCount)
        {
            var cells = model.ScrollbackLine(model.ScrollbackCount - abs);
            for (var c = 0; c < _cols && c < cells.Length; c++)
            {
                if (!cells[c].WideContinuation)
                    sb.Append(cells[c].Text);
            }
        }
        else
        {
            for (var c = 0; c < _cols; c++)
            {
                var cell = model.CellAt(c, abs - model.ScrollbackCount);
                if (!cell.WideContinuation)
                    sb.Append(cell.Text);
            }
        }
        return sb.ToString().TrimEnd();
    }

    private static bool IsWordChar(char ch) =>
        ch == '\0' || (!char.IsWhiteSpace(ch) && "\"'`()[]{}<>".IndexOf(ch) < 0);

    private void SelectWord(int row, int col)
    {
        var text = GetRowText(row);
        if (col < 0 || col >= text.Length || !IsWordChar(text[col]))
            return;

        var start = col;
        while (start > 0 && IsWordChar(text[start - 1])) start--;
        var end = col;
        while (end < text.Length && IsWordChar(text[end])) end++;

        _selStartAbs = _selEndAbs = AbsLineForViewRow(row);
        _selStartCol = start;
        _selEndCol = Math.Max(start, end - 1);
        _selecting = false;
        _hasSelection = true;
        ScheduleSelectionCopy();
        InvalidateVisual();
    }

    private void SelectLine(int row)
    {
        var text = GetRowText(row);
        _selStartAbs = _selEndAbs = AbsLineForViewRow(row);
        _selStartCol = 0;
        _selEndCol = Math.Max(0, text.Length - 1);
        _selecting = false;
        _hasSelection = text.Length > 0;
        ScheduleSelectionCopy();
        InvalidateVisual();
    }

    private bool TryOpenLink(int row, int col)
    {
        if (!TryGetLink(row, col, out var url))
            return false;
        try
        {
            NativeShell.OpenFile(url);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool TryGetLink(int row, int col, out string url)
    {
        url = string.Empty;
        var cell = CellAtView(row, col);
        if (cell?.Hyperlink is { Length: > 0 } hyperlink)
        {
            url = hyperlink;
            return true;
        }

        var text = GetRowText(row);
        if (col < 0 || col >= text.Length)
            return false;

        static bool IsLinkChar(char ch) =>
            char.IsLetterOrDigit(ch) || ":/?#[]@!$&'()*+,;=%._~-".IndexOf(ch) >= 0;

        if (!IsLinkChar(text[col]))
            return false;
        var start = col;
        while (start > 0 && IsLinkChar(text[start - 1])) start--;
        var end = col + 1;
        while (end < text.Length && IsLinkChar(text[end])) end++;
        var candidate = text[start..end].TrimEnd('.', ',', ';', ')', ']', '}');
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return false;
        url = candidate;
        return true;
    }

    private TerminalCell? CellAtView(int row, int col)
    {
        if (_session is null || row < 0 || row >= _rows || col < 0 || col >= _cols)
            return null;
        var model = _session.Model;
        var abs = model.ScrollbackCount + row - _scrollOffset;
        if (abs < 0)
            return null;
        if (abs < model.ScrollbackCount)
        {
            var line = model.ScrollbackLine(model.ScrollbackCount - abs);
            return col < line.Length ? line[col] : null;
        }
        return model.CellAt(col, abs - model.ScrollbackCount);
    }

    /// <summary>返回当前鼠标选中的终端文本；无选中返回空字符串。</summary>
    public string GetSelectedText() => ExtractSelection();

    private void CopySelection()
    {
        var text = ExtractSelection();
        if (!string.IsNullOrEmpty(text))
        {
            try { Clipboard.SetText(text); } catch { /* ignore */ }
        }
    }

    private string ExtractSelection()
    {
        if (!_hasSelection || _session is null)
            return string.Empty;

        var (a, c1, b, c2) = NormalizedSelection();
        return ExtractTextAbs(_session.Model, a, c1, b, c2, _cols);
    }

    /// <summary>复制缓冲区全部内容（回看 + 当前屏幕）。</summary>
    public string GetAllText() => _session is null ? string.Empty : BuildAllText(_session.Model, _cols);

    /// <summary>把全部终端内容写入剪贴板；无内容时保持剪贴板不变。</summary>
    public void CopyAll()
    {
        var text = GetAllText();
        if (string.IsNullOrEmpty(text))
            return;
        try { Clipboard.SetText(text); } catch { /* 剪贴板被占用时忽略 */ }
    }

    /// <summary>视图行签名保留给现有调用方；内部统一换算为绝对行。</summary>
    internal static string ExtractText(TerminalModel model, int r1, int c1, int r2, int c2, int scrollOffset, int cols)
        => ExtractTextAbs(model, model.ScrollbackCount + r1 - scrollOffset, c1,
            model.ScrollbackCount + r2 - scrollOffset, c2, cols);

    /// <summary>构造终端全部文本（回看从最旧到最新，再接当前屏幕）。</summary>
    internal static string BuildAllText(TerminalModel model, int cols)
        => ExtractTextAbs(model, 0, 0, Math.Max(0, model.ScrollbackCount + model.Rows - 1), Math.Max(0, cols - 1), cols)
            .TrimEnd('\r', '\n');

    /// <summary>
    /// 按逻辑行提取指定绝对行范围的文本：终端宽度造成的软换行不插入换行符，只有真实行尾才换行，
    /// 这样复制一条被回绕的长命令/路径时仍然是一整行。
    /// </summary>
    internal static string ExtractTextAbs(TerminalModel model, int startAbs, int startCol, int endAbs, int endCol, int cols)
    {
        var max = Math.Max(0, model.ScrollbackCount + model.Rows - 1);
        var a = Math.Clamp(startAbs, 0, max);
        var b = Math.Clamp(endAbs, 0, max);
        if (a > b)
        {
            (a, b) = (b, a);
            (startCol, endCol) = (endCol, startCol);
        }

        var sb = new System.Text.StringBuilder();
        for (var abs = a; abs <= b; abs++)
        {
            var fromScrollback = abs < model.ScrollbackCount;
            var indexFromEnd = model.ScrollbackCount - abs;
            var line = fromScrollback ? model.ScrollbackLine(indexFromEnd) : null;

            var start = abs == a ? startCol : 0;
            var end = abs == b ? endCol : cols - 1;
            var rowText = new System.Text.StringBuilder();
            for (var col = start; col <= end && col < cols; col++)
            {
                var cell = line is not null ? line[col] : model.CellAt(col, abs - model.ScrollbackCount);
                if (cell.WideContinuation)
                    continue;
                rowText.Append(cell.Text);
            }

            var wrapped = fromScrollback
                ? model.IsScrollbackRowWrapped(indexFromEnd)
                : model.IsScreenRowWrapped(abs - model.ScrollbackCount);
            var isLastRow = abs == b;
            // 软换行的行末空格属于原内容，保留；真实行尾仍按长按习惯去掉尾部空白。
            var text = wrapped && !isLastRow ? rowText.ToString() : rowText.ToString().TrimEnd();
            sb.Append(text);
            if (!isLastRow && !wrapped)
                sb.Append('\n');
        }
        return sb.ToString();
    }

    // ---- 搜索 ----

    private void ShowFind()
    {
        _findBar.Visibility = Visibility.Visible;
        _findBox.Focus();
        _findBox.SelectAll();
    }

    private void HideFind()
    {
        _findDebounce.Stop();
        _findBar.Visibility = Visibility.Collapsed;
        _findMatches.Clear();
        _findIndex = -1;
        UpdateFindCount();
        InvalidateVisual();
        FocusIme();
    }

    private void OnFindBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            FindStep(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            HideFind();
            e.Handled = true;
        }
    }

    private void UpdateFind()
    {
        _findMatches.Clear();
        _findIndex = -1;
        var query = _findBox.Text;
        if (_session is null || string.IsNullOrEmpty(query))
        {
            UpdateFindCount();
            InvalidateVisual();
            return;
        }

        var model = _session.Model;
        var total = model.ScrollbackCount + model.Rows;
        for (var line = 0; line < total; line++)
        {
            var text = GetLineText(model, line);
            var offset = 0;
            while (offset <= text.Length - query.Length)
            {
                var col = text.IndexOf(query, offset, StringComparison.Ordinal);
                if (col < 0)
                    break;
                _findMatches.Add((line, col));
                offset = col + Math.Max(1, query.Length);
            }
        }

        if (_findMatches.Count > 0)
            FindStep(1);
        else
        {
            UpdateFindCount();
            InvalidateVisual();
        }
    }

    private string GetLineText(TerminalModel model, int line)
    {
        if (_lineTextCache.TryGetValue(line, out var cached))
            return cached;

        var sb = new System.Text.StringBuilder(model.Cols);
        if (line < model.ScrollbackCount)
        {
            var cells = model.ScrollbackLine(model.ScrollbackCount - line);
            for (var c = 0; c < model.Cols; c++)
                sb.Append(cells[c].Text);
        }
        else
        {
            var screenRow = line - model.ScrollbackCount;
            for (var c = 0; c < model.Cols; c++)
                sb.Append(model.CellAt(c, screenRow).Text);
        }

        var text = sb.ToString();
        _lineTextCache[line] = text;
        return text;
    }

    private void UpdateFindCount()
    {
        _findCount.Text = _findMatches.Count == 0
            ? (_findBox.Text.Length == 0 ? string.Empty : "无结果")
            : $"{_findIndex + 1}/{_findMatches.Count}";
    }

    private void FindStep(int direction)
    {
        if (_findMatches.Count == 0)
            return;
        _findIndex = (_findIndex + direction + _findMatches.Count) % _findMatches.Count;
        var target = _findMatches[_findIndex].Line;
        // 让匹配行进入视图
        var model = _session?.Model;
        if (model is null)
            return;
        UpdateFindCount();
        if (target < model.ScrollbackCount)
        {
            var desiredRow = Math.Max(0, _rows / 2);
            _scrollOffset = Math.Clamp(model.ScrollbackCount - target + (_rows - 1 - desiredRow), 0, model.ScrollbackCount);
        }
        else
        {
            _scrollOffset = 0;
        }
        InvalidateVisual();
    }

    // ---- 输入 ----

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            ZoomFont(e.Delta > 0 ? 1 : -1);
            e.Handled = true;
            return;
        }
        if (_session is null)
            return;
        if (ShouldForwardMouse)
        {
            var (row, col) = PointToCell(e.GetPosition(this));
            SendMouse(e.Delta > 0 ? 64 : 65, press: true, row, col);
            e.Handled = true;
            return;
        }
        if (_session.Model.IsAltScreen)
        {
            e.Handled = true;
            return;
        }
        var max = _session.Model.ScrollbackCount;
        var next = Math.Clamp(_scrollOffset + (e.Delta > 0 ? 3 : -3), 0, max);
        if (next != _scrollOffset && _selecting)
        {
            // 按住左键滚轮扩展选区：终点仍是鼠标所在的屏幕位置，换算成滚动后的绝对行。
            var pos = e.GetPosition(this);
            _lastMousePoint = pos;
            var (row, col) = PointToCell(pos);
            _scrollOffset = next;
            _selEndAbs = AbsLineForViewRow(row);
            _selEndCol = col;
            _hasSelection = true;
        }
        else
        {
            _scrollOffset = next;
        }
        InvalidateVisual();
        e.Handled = true;
    }

    private void ZoomFont(double delta)
    {
        var next = Math.Clamp(_fontSize + delta, 8, 32);
        if (Math.Abs(next - _fontSize) < 0.01)
            return;
        _fontSize = next;
        PersistZoom(_fontSize);
        ApplyZoom();
    }

    private void ResetZoom()
    {
        _fontSize = TerminalSettings.FontSize;
        PersistZoom(0);
        ApplyZoom();
    }

    private void ApplyZoom()
    {
        _textCache.Clear();
        _lineTextCache.Clear();
        RecalcCellSize();
        RecalcGrid();
        InvalidateVisual();
    }

    private string? ZoomPreferenceKey
    {
        get
        {
            var layoutKey = (_session as TerminalSessionViewModel)?.LayoutKey;
            return string.IsNullOrWhiteSpace(layoutKey) ? null : "terminal.zoom." + layoutKey;
        }
    }

    private double? GetSavedZoom()
    {
        var key = ZoomPreferenceKey;
        if (key is null)
            return null;
        var value = UiPrefs.GetDouble(key, 0);
        return value is >= 8 and <= 32 ? value : null;
    }

    private void PersistZoom(double value)
    {
        var key = ZoomPreferenceKey;
        if (key is not null)
            UiPrefs.SetDouble(key, value);
    }

    private void OnImePreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 应用锁窗口存在期间，禁止把任何键盘输入转发到 SSH / 本地终端。
        if (AppLockGate.IsLocked)
        {
            e.Handled = true;
            return;
        }
        if (_scrollOffset != 0)
        {
            _scrollOffset = 0;
            InvalidateVisual();
        }

        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);

        if (ctrl && (e.Key == Key.D0 || e.Key == Key.NumPad0)) { ResetZoom(); e.Handled = true; return; }
        if (ctrl && shift && e.Key == Key.C) { CopySelection(); e.Handled = true; return; }
        if (ctrl && shift && e.Key == Key.V) { Paste(); e.Handled = true; return; }
        if (ctrl && shift && e.Key == Key.K) { ClearScreen(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.F) { ShowFind(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.Insert) { CopySelection(); e.Handled = true; return; }
        if (shift && e.Key == Key.Insert) { Paste(); e.Handled = true; return; }

        // 普通空格：英文输入法下 TextInput 常收不到空格。输入宿主中无正在组合的文本 → 视为真实空格直接补发；
        // 有组合文本（中文输入法预编辑）时交给输入法处理（用于确认候选）。
        if (e.Key == Key.Space
            && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == 0
            && string.IsNullOrEmpty(_ime.Text))
        {
            _session?.SendUserInput(" ");
            e.Handled = true;
            return;
        }

        var seq = MapKey(e);
        if (seq is not null)
        {
            _session?.SendUserInput(seq);
            e.Handled = true;
        }
    }

    private void Paste()
    {
        if (AppLockGate.IsLocked)
            return;
        try
        {
            if (!Clipboard.ContainsText())
                return;
            var text = Clipboard.GetText();
            if (string.IsNullOrEmpty(text))
                return;

            if (text.Contains('\n') || text.Contains('\r'))
            {
                var preview = text.Length <= 600 ? text : text[..600] + "…";
                if (!Dialogs.Confirm("粘贴内容包含换行，可能会一次执行多条命令。是否继续？\n\n" + preview, "确认粘贴"))
                    return;
            }

            if (_session?.Model.BracketedPasteEnabled == true)
                text = "\u001b[200~" + text + "\u001b[201~";
            _session?.SendUserInput(text);
        }
        catch
        {
            // 剪贴板访问失败忽略
        }
    }

    private void ClearScreen()
    {
        if (AppLockGate.IsLocked)
            return;
        _session?.Model.ClearMainBuffer();
        _scrollOffset = 0;
        InvalidateVisual();
        _session?.SendInput("\u000c"); // 同时让远端重绘
    }

    private void OnImeTextInput(object sender, TextCompositionEventArgs e)
    {
        if (AppLockGate.IsLocked)
        {
            _ime.Text = string.Empty;
            e.Handled = true;
            return;
        }
        var text = FilterInput(e.Text);
        if (string.IsNullOrEmpty(text))
            return;

        _session?.SendUserInput(text);
        _ime.Text = string.Empty;
    }

    private static string FilterInput(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (var c in text)
            if (c >= ' ' || c == '\t')
                sb.Append(c);
        return sb.ToString();
    }

    internal static string CursorSequence(char final, int modifier, bool applicationCursorKeys) =>
        modifier == 1
            ? (applicationCursorKeys ? $"\u001bO{final}" : $"\u001b[{final}")
            : $"\u001b[1;{modifier}{final}";

    private string? MapKey(KeyEventArgs e)
    {
        var mods = e.KeyboardDevice.Modifiers;
        var ctrl = mods.HasFlag(ModifierKeys.Control);
        var shift = mods.HasFlag(ModifierKeys.Shift);
        var alt = mods.HasFlag(ModifierKeys.Alt);
        var m = 1 + (shift ? 1 : 0) + (alt ? 2 : 0) + (ctrl ? 4 : 0);

        string Cursor(char final) =>
            CursorSequence(final, m, _session?.Model.ApplicationCursorKeys == true);
        string Tilde(int code) => m == 1 ? $"\u001b[{code}~" : $"\u001b[{code};{m}~";

        if (ctrl && !alt)
        {
            if (e.Key >= Key.A && e.Key <= Key.Z)
                return ((char)('A' + (e.Key - Key.A) - 'A' + 1)).ToString();
            switch (e.Key)
            {
                case Key.Space: return "\0";
                case Key.OemOpenBrackets: return "\u001b";
                case Key.OemBackslash: return "\u001c";
                case Key.OemCloseBrackets: return "\u001d";
                case Key.OemMinus: return "\u001f";
            }
        }

        switch (e.Key)
        {
            case Key.Enter: return "\r";
            case Key.Back: return "\u007f";
            case Key.Tab: return shift ? "\u001b[Z" : "\t";
            case Key.Escape: return "\u001b";
            case Key.Up: return Cursor('A');
            case Key.Down: return Cursor('B');
            case Key.Right: return Cursor('C');
            case Key.Left: return Cursor('D');
            case Key.Home: return Cursor('H');
            case Key.End: return Cursor('F');
            case Key.Insert: return Tilde(2);
            case Key.Delete: return Tilde(3);
            case Key.PageUp: return Tilde(5);
            case Key.PageDown: return Tilde(6);
            case Key.F1: return "\u001bOP";
            case Key.F2: return "\u001bOQ";
            case Key.F3: return "\u001bOR";
            case Key.F4: return "\u001bOS";
            case Key.F5: return Tilde(15);
            case Key.F6: return Tilde(17);
            case Key.F7: return Tilde(18);
            case Key.F8: return Tilde(19);
            case Key.F9: return Tilde(20);
            case Key.F10: return Tilde(21);
            case Key.F11: return Tilde(23);
            case Key.F12: return Tilde(24);
            default: return null;
        }
    }
}
