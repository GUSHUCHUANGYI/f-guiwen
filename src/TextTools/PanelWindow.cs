using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace IllustratorTextTools;

internal sealed class PanelWindow : Window
{
    private readonly TextBlock _status;
    private readonly Button _translate, _extract, _merge, _restore;
    private readonly Canvas _surface, _frame, _primaryPage, _extraPage;
    private readonly Border _maskTarget;
    private readonly Image _glow;
    private readonly LocalEngines _engines = new();
    private readonly TextActions _actions;
    private readonly DispatcherTimer _idle;
    private readonly DispatcherTimer _foreground;
    private readonly DispatcherTimer _saveSize;
    private readonly DispatcherTimer _statusClear = new() { Interval = TimeSpan.FromSeconds(8) };
    private Shortcut? _shortcut;
    private ContextMenu? _menu;
    private CancellationTokenSource? _operation;
    private const double DefaultWidth = 284 * OperationGlow.FrameScale, PanelAspect = PanelArtwork.Height / PanelArtwork.Width;
    private readonly bool _preview;
    private bool _statusCanLocate;
    private volatile bool _busy, _lockSelection, _panelVisible;
    private PanelEdge _resizeEdge;
    private Rect _resizeStart, _resizeWork;
    private Point _resizePointer;
    private DpiScale _resizeDpi;
    private Rect? _queuedBounds;
    private bool _renderQueued, _glowActive, _hiddenForFocus;

    public PanelWindow(bool preview = false)
    {
        _preview = preview;
        Title = "AI文字助手";
        WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
        // Keep per-pixel alpha for smooth rounded edges. A native window region
        // has binary coverage and visibly stair-steps at non-integer scales.
        // Resize is coalesced below; the outer halo uses a pre-rendered blur.
        AllowsTransparency = true; Background = Brushes.Transparent;
        UseLayoutRounding = true;
        ShowInTaskbar = false; ShowActivated = false; Topmost = true;
        Width = DefaultWidth; Height = Width * PanelAspect;
        if (!preview) LoadPanelSize();
        _saveSize = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(450) };
        _saveSize.Tick += (_, _) => { _saveSize.Stop(); SavePanelSize(); };
        _actions = new TextActions(_engines);
        _surface = new Canvas { Width = PanelArtwork.Width, Height = PanelArtwork.Height, Background = Brushes.Transparent };
        // Fill and stroke share one inset vector path. Clipping the same outer
        // edge again multiplies alpha coverage and can leave tiny corner gaps.
        var inset = PanelArtwork.EdgeWidth / 2;
        var outline = new RectangleGeometry(new Rect(inset, inset, PanelArtwork.Width - 2 * inset,
            PanelArtwork.Height - 2 * inset), PanelArtwork.EdgeRadius, PanelArtwork.EdgeRadius);
        outline.Freeze();
        _surface.Children.Add(new System.Windows.Shapes.Path { Data = outline, Fill = PanelArtwork.Fill,
            Stroke = PanelArtwork.Green, StrokeThickness = PanelArtwork.EdgeWidth,
            SnapsToDevicePixels = false, IsHitTestVisible = false });
        _primaryPage = AddPage(1);
        _extraPage = AddPage(2);
        _extraPage.Visibility = Visibility.Collapsed;
        var labels = PanelArtwork.LoadLabels();
        _translate = HitButton(_primaryPage, PanelArtwork.UpperButton, labels[0], "翻译文字",
            "选中需要翻译的文字，数量不限，依次翻译并原位替换", "translate");
        _extract = HitButton(_primaryPage, PanelArtwork.LowerButton, labels[1], "提取文字",
            "选择 1 至 7 张图片，按可见内容依次提取、分段分组", "ocr");
        _merge = HitButton(_extraPage, PanelArtwork.UpperButton, labels[2], "合并文字",
            "选中多个文字框或文字组，保留换行，合到一个文字框", "merge");
        _restore = HitButton(_extraPage, PanelArtwork.LowerButton, labels[3], "化曲还文",
            "选中普通转曲文字，原位恢复为可编辑文字", "restoreOutline");
        _maskTarget = new Border { Background = Brushes.Transparent, Cursor = Cursors.Hand,
            ToolTip = "双击切换功能" };
        AutomationProperties.SetName(_maskTarget, "双击面具切换功能");
        AddAt(_surface, _maskTarget, PanelArtwork.MaskTarget);
        _frame = new Canvas { Width = OperationGlow.FrameWidth, Height = OperationGlow.FrameHeight };
        _glow = new Image { Width = OperationGlow.FrameWidth, Height = OperationGlow.FrameHeight,
            Source = OperationGlow.CreateBitmap(), Opacity = 0, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        RenderOptions.SetBitmapScalingMode(_glow, BitmapScalingMode.HighQuality);
        _frame.Children.Add(_glow);
        Canvas.SetLeft(_surface, OperationGlow.Padding); Canvas.SetTop(_surface, OperationGlow.PaddingY);
        // The opaque artwork hides the inner half; only a soft outside halo
        // remains. It must be outside the rounded artwork's clipping region.
        _frame.Children.Add(_surface);
        _status = new TextBlock { Width = 516, TextAlignment = TextAlignment.Center,
            FontSize = 20, Foreground = new SolidColorBrush(Color.FromRgb(105, 202, 89)),
            TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false };
        Canvas.SetLeft(_status, 25); Canvas.SetTop(_status, 592); _surface.Children.Add(_status);
        _status.MouseLeftButtonUp += (_, e) => { if (_statusCanLocate && !_busy) { e.Handled = true; _ = LocateAsync(); } };
        _statusClear.Tick += (_, _) => ClearFeedback();
        Content = new Viewbox { Child = _frame, Stretch = Stretch.Uniform };
        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            SetWindowLongPtr(handle, -20, (IntPtr)(GetWindowLongPtr(handle, -20).ToInt64() | 0x08000000 | 0x00000080));
            HwndSource.FromHwnd(handle)?.AddHook((IntPtr hwnd, int msg, IntPtr wp, IntPtr lp, ref bool handled) =>
            {
                if (msg == 0x21) { handled = true; return (IntPtr)3; }
                if (msg == 0x84 && !IsMouseCaptured)
                {
                    var packed = lp.ToInt64();
                    var point = PointFromScreen(new System.Windows.Point((short)(packed & 0xffff), (short)((packed >> 16) & 0xffff)));
                    if (!VisiblePanelBounds().Contains(point)) { handled = true; return (IntPtr)(-1); }
                }
                return IntPtr.Zero;
            });
            if (!preview) InstallShortcut();
        };
        IsVisibleChanged += (_, _) =>
        {
            _panelVisible = IsVisible;
            ShowBusy(_busy || _actions.HasPendingNative);
            if (!IsVisible) { EndResize(); FlushBounds(); ClearFeedback(); if (_menu != null) _menu.IsOpen = false; }
        };
        PreviewMouseLeftButtonDown += (_, e) =>
        {
            var edge = ResizeEdgeAt(e.GetPosition(this));
            if (edge != PanelEdge.None && BeginResize(edge)) { e.Handled = true; return; }
            if (PanelArtwork.MaskTarget.Contains(e.GetPosition(_surface)))
            {
                e.Handled = true;
                if (e.ClickCount == 2) SwitchPage();
            }
        };
        PreviewMouseMove += (_, e) =>
        {
            if (_resizeEdge != PanelEdge.None)
            {
                if (e.LeftButton != MouseButtonState.Pressed) { EndResize(); return; }
                GetCursorPos(out var point);
                QueueResize(point.X - _resizePointer.X, point.Y - _resizePointer.Y);
            }
            else Cursor = EdgeCursor(ResizeEdgeAt(e.GetPosition(this)));
        };
        PreviewMouseLeftButtonUp += (_, e) => { if (_resizeEdge != PanelEdge.None) { EndResize(); e.Handled = true; } };
        LostMouseCapture += (_, _) => EndResize();
        MouseLeave += (_, _) => { if (_resizeEdge == PanelEdge.None) Cursor = Cursors.Arrow; };
        MouseLeftButtonDown += (_, e) =>
        {
            var point = e.GetPosition(_surface);
            if (point.Y < PanelArtwork.UpperButton.Top && !PanelArtwork.MaskTarget.Contains(point))
            { FlushBounds(); try { DragMove(); } catch { } }
        };
        PreviewMouseWheel += (_, e) =>
        {
            // Handle the wheel over this window only; never zoom the artwork
            // underneath a non-activating panel.
            ZoomPanel(e.Delta);
            e.Handled = true;
        };
        MouseRightButtonUp += (_, _) =>
        {
            if (_menu != null) _menu.IsOpen = false;
            var menu = _menu = new ContextMenu { PlacementTarget = this, StaysOpen = false };
            var close = new MenuItem { Header = _busy ? "结束任务并退出文字助手" : "隐藏面板" }; close.Click += (_, _) => ClosePanel();
            var exit = new MenuItem { Header = "退出文字助手" }; exit.Click += (_, _) => ExitPlugin();
            var locate = new MenuItem { Header = "定位上次提取结果", IsEnabled = !_busy && _actions.HasOcrResult };
            locate.Click += (_, _) => _ = LocateAsync();
            var larger = new MenuItem { Header = "放大面板" }; larger.Click += (_, _) => ResizePanel(Width * 1.1);
            var smaller = new MenuItem { Header = "缩小面板" }; smaller.Click += (_, _) => ResizePanel(Width / 1.1);
            var reset = new MenuItem { Header = "恢复默认大小" }; reset.Click += (_, _) => ResizePanel(DefaultWidth);
            var outline = new MenuItem { Header = "转曲并保留还文记录", IsEnabled = !_busy && !_actions.HasPendingNative };
            outline.Click += (_, _) => _ = ExecuteAsync("outlineRecord");
            menu.Items.Add(larger); menu.Items.Add(smaller); menu.Items.Add(reset); menu.Items.Add(new Separator());
            menu.Items.Add(outline); menu.Items.Add(locate);
            menu.Items.Add(close); menu.Items.Add(exit); menu.IsOpen = true;
        };
        Closing += (_, e) => { if (!EmergencyShutdown.IsExiting) { e.Cancel = true; ClosePanel(); } };
        Closed += (_, _) => { ShowBusy(false); EndResize(); FlushBounds(); _idle?.Stop(); _foreground?.Stop(); _saveSize.Stop(); _statusClear.Stop(); SavePanelSize(); _shortcut?.Dispose(); _engines.Dispose(); Application.Current.Shutdown(); };
        _foreground = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(80) };
        _foreground.Tick += (_, _) => UpdateForegroundVisibility();
        _idle = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        var elapsed = 0;
        _idle.Tick += (_, _) =>
        {
            ShowBusy(_busy || _actions.HasPendingNative);
            UpdateActionState();
            if (++elapsed % 30 == 0 && !_busy) _ = Task.Run(_engines.ReleaseIdle);
            if (!preview && elapsed % 10 == 0)
            {
                if (_shortcut?.HasIllustrator == false) ExitPlugin();
            }
            if (!preview && elapsed % 5 == 0 && _shortcut is { IsHealthy: false })
            { Diagnostics.Write("input listener unhealthy; restarting plugin"); EmergencyShutdown.Exit(false); }
        };
        if (!preview) { _idle.Start(); _foreground.Start(); }
    }

    private Canvas AddPage(int number)
    {
        var page = new Canvas { Width = PanelArtwork.Width, Height = PanelArtwork.Height };
        var mask = new Image { Source = PanelArtwork.LoadMask(number), Stretch = Stretch.Fill, IsHitTestVisible = false };
        RenderOptions.SetBitmapScalingMode(mask, BitmapScalingMode.HighQuality);
        AddAt(page, mask, PanelArtwork.Mask);
        _surface.Children.Add(page);
        return page;
    }

    private Button HitButton(Canvas page, Rect bounds, Geometry labelShape, string label, string tip, string action)
    {
        var edge = bounds;
        edge.Inflate(-PanelArtwork.ButtonStroke / 2, -PanelArtwork.ButtonStroke / 2);
        page.Children.Add(new System.Windows.Shapes.Path {
            Data = new RectangleGeometry(edge, PanelArtwork.ButtonRadius, PanelArtwork.ButtonRadius),
            Stroke = PanelArtwork.Green, StrokeThickness = PanelArtwork.ButtonStroke, IsHitTestVisible = false
        });
        page.Children.Add(new System.Windows.Shapes.Path { Data = labelShape, Fill = PanelArtwork.Green, IsHitTestVisible = false });
        var button = new Button { Focusable = false, IsTabStop = false, Background = Brushes.Transparent,
            BorderThickness = new Thickness(0), Cursor = Cursors.Hand, ToolTip = tip };
        var template = new ControlTemplate(typeof(Button));
        AutomationProperties.SetName(button, label);
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(PanelArtwork.ButtonRadius));
        template.VisualTree = border; button.Template = template;
        button.Click += (_, _) => _ = ExecuteAsync(action);
        AddAt(page, button, bounds);
        return button;
    }

    private static void AddAt(Canvas canvas, FrameworkElement element, Rect bounds)
    {
        element.Width = bounds.Width;
        element.Height = bounds.Height;
        Canvas.SetLeft(element, bounds.X);
        Canvas.SetTop(element, bounds.Y);
        canvas.Children.Add(element);
    }

    private void SwitchPage()
    {
        if (_busy || _actions.HasPendingNative) return;
        SetPage(_extraPage.Visibility != Visibility.Visible);
        ClearFeedback();
    }

    internal void SetPage(bool extra)
    {
        _primaryPage.Visibility = extra ? Visibility.Collapsed : Visibility.Visible;
        _extraPage.Visibility = extra ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateActionState()
    {
        var ready = !_busy && !_actions.HasPendingNative;
        _translate.IsEnabled = _extract.IsEnabled = _merge.IsEnabled = _restore.IsEnabled = ready;
        _maskTarget.Cursor = ready ? Cursors.Hand : Cursors.Arrow;
    }

    internal void UpdateForegroundVisibility()
    {
        if (_preview || _shortcut == null || EmergencyShutdown.IsExiting) return;
        ApplyForegroundVisibility(_shortcut.IsIllustratorForeground());
    }

    internal void ApplyForegroundVisibility(bool foreground)
    {
        if (IsVisible && !foreground)
        {
            _hiddenForFocus = true;
            Hide();
            Diagnostics.Write("panel hidden after leaving Illustrator");
        }
        else if (_hiddenForFocus && foreground)
        {
            _hiddenForFocus = false;
            Show();
            Diagnostics.Write("panel restored after returning to Illustrator");
        }
    }

    public void OpenPanel()
    {
        _hiddenForFocus = false;
        if (!IsVisible)
        {
            ClearFeedback();
            GetCursorPos(out var cursor);
            var monitor = MonitorFromPoint(cursor, 2);
            var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
            GetMonitorInfo(monitor, ref info);
            var dpi = VisualTreeHelper.GetDpi(this);
            var scaleX = dpi.DpiScaleX; var scaleY = dpi.DpiScaleY;
            if (GetDpiForMonitor(monitor, 0, out var monitorX, out var monitorY) == 0) { scaleX = monitorX / 96.0; scaleY = monitorY / 96.0; }
            var width = (int)Math.Ceiling(Width * scaleX); var height = (int)Math.Ceiling(Height * scaleY);
            var x = Math.Clamp(cursor.X + 20, info.Work.Left, Math.Max(info.Work.Left, info.Work.Right - width));
            var y = Math.Clamp(cursor.Y - height / 3, info.Work.Top, Math.Max(info.Work.Top, info.Work.Bottom - height));
            SetWindowPos(new WindowInteropHelper(this).Handle, IntPtr.Zero, x, y, 0, 0, 0x15);
            Show();
            ResizePanel(Width);
            Diagnostics.Write("panel opened");
        }
    }
    private void InstallShortcut() => _shortcut = new Shortcut(() => _panelVisible, () => _busy || _actions.HasPendingNative, () => _lockSelection, OpenPanel, ClosePanel, ExitPlugin,
        ZoomPanel, () => _ = ExecuteAsync("outlineRecord"));

    private void ZoomPanel(int delta)
    {
        if (_resizeEdge != PanelEdge.None || delta == 0) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        SetPanelWidth((_queuedBounds?.Width / dpi.DpiScaleX ?? Width) * Math.Pow(1.1, delta / 120.0), true);
    }

    private void ResizePanel(double width) => SetPanelWidth(width, false);
    private void SetPanelWidth(double width, bool defer)
    {
        if (!double.IsFinite(width)) return;
        var handle = new WindowInteropHelper(this).Handle;
        var dpi = VisualTreeHelper.GetDpi(this);
        if (handle == IntPtr.Zero || !GetWindowRect(handle, out var bounds)) return;
        var work = MonitorWork(bounds, dpi);
        var maxWidth = Math.Min(568 * OperationGlow.FrameScale, Math.Min(work.Width / dpi.DpiScaleX, work.Height / dpi.DpiScaleY / PanelAspect));
        width = Math.Clamp(width, Math.Min(160 * OperationGlow.FrameScale, maxWidth), maxWidth);
        var w = width * dpi.DpiScaleX; var h = width * PanelAspect * dpi.DpiScaleY;
        var next = new Rect(Math.Clamp(bounds.Left, work.Left, Math.Max(work.Left, work.Right - w)),
            Math.Clamp(bounds.Top, work.Top, Math.Max(work.Top, work.Bottom - h)), w, h);
        if (defer) QueueBounds(next); else { FlushBounds(); ApplyBounds(next); }
    }
    private Rect MonitorWork(RectI bounds, DpiScale dpi)
    {
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (GetMonitorInfo(MonitorFromPoint(new Point { X = bounds.Left + (bounds.Right - bounds.Left) / 2, Y = bounds.Top + (bounds.Bottom - bounds.Top) / 2 }, 2), ref info))
            return new Rect(info.Work.Left, info.Work.Top, info.Work.Right - info.Work.Left, info.Work.Bottom - info.Work.Top);
        var work = SystemParameters.WorkArea;
        return new Rect(work.X * dpi.DpiScaleX, work.Y * dpi.DpiScaleY, work.Width * dpi.DpiScaleX, work.Height * dpi.DpiScaleY);
    }
    private bool BeginResize(PanelEdge edge)
    {
        FlushBounds();
        if (!GetWindowRect(new WindowInteropHelper(this).Handle, out var bounds) || !GetCursorPos(out _resizePointer)) return false;
        if (_menu != null) _menu.IsOpen = false;
        _resizeDpi = VisualTreeHelper.GetDpi(this);
        var width = (bounds.Right - bounds.Left) / OperationGlow.FrameScale;
        var height = (bounds.Bottom - bounds.Top) / OperationGlow.FrameScale;
        _resizeStart = new Rect(bounds.Left + width * OperationGlow.Padding / 566,
            bounds.Top + height * OperationGlow.PaddingY / 638, width, height);
        _resizeWork = MonitorWork(bounds, _resizeDpi);
        _resizeEdge = edge;
        if (!CaptureMouse()) { _resizeEdge = PanelEdge.None; return false; }
        Mouse.OverrideCursor = EdgeCursor(edge);
        return true;
    }
    private void QueueResize(double dx, double dy)
    {
        var panel = PanelSizing.Resize(_resizeStart, _resizeWork, _resizeEdge,
            new Vector(dx, dy), 160 * _resizeDpi.DpiScaleX, 568 * _resizeDpi.DpiScaleX,
            PanelAspect * _resizeDpi.DpiScaleY / _resizeDpi.DpiScaleX, OperationGlow.Padding / 566);
        QueueBounds(new Rect(panel.Left - panel.Width * OperationGlow.Padding / 566,
            panel.Top - panel.Height * OperationGlow.PaddingY / 638,
            panel.Width * OperationGlow.FrameScale, panel.Height * OperationGlow.FrameScale));
    }
    private Rect VisiblePanelBounds()
    {
        var scale = Math.Min(ActualWidth / OperationGlow.FrameWidth, ActualHeight / OperationGlow.FrameHeight);
        return new Rect((ActualWidth - 566 * scale) / 2, (ActualHeight - 638 * scale) / 2, 566 * scale, 638 * scale);
    }
    private PanelEdge ResizeEdgeAt(System.Windows.Point point)
    {
        var bounds = VisiblePanelBounds();
        if (!bounds.Contains(point)) return PanelEdge.None;
        return PanelSizing.HitTest(new System.Windows.Point(point.X - bounds.Left, point.Y - bounds.Top), bounds.Size);
    }
    private void EndResize()
    {
        if (_resizeEdge == PanelEdge.None) return;
        _resizeEdge = PanelEdge.None; FlushBounds();
        Mouse.OverrideCursor = null; Cursor = Cursors.Arrow;
        if (IsMouseCaptured) ReleaseMouseCapture();
    }
    private static Cursor EdgeCursor(PanelEdge edge) => edge switch
    {
        PanelEdge.Left or PanelEdge.Right => Cursors.SizeWE,
        PanelEdge.Top or PanelEdge.Bottom => Cursors.SizeNS,
        PanelEdge.Left | PanelEdge.Top or PanelEdge.Right | PanelEdge.Bottom => Cursors.SizeNWSE,
        PanelEdge.Right | PanelEdge.Top or PanelEdge.Left | PanelEdge.Bottom => Cursors.SizeNESW,
        _ => Cursors.Arrow
    };
    private void QueueBounds(Rect bounds)
    {
        _queuedBounds = bounds;
        if (_renderQueued) return;
        _renderQueued = true; CompositionTarget.Rendering += RenderBounds;
    }
    private void RenderBounds(object? sender, EventArgs e) => FlushBounds();
    private void FlushBounds()
    {
        if (_renderQueued) { CompositionTarget.Rendering -= RenderBounds; _renderQueued = false; }
        if (_queuedBounds is not Rect bounds) return;
        _queuedBounds = null; ApplyBounds(bounds);
    }
    private void ApplyBounds(Rect bounds)
    {
        // One native rectangle update per frame, rather than separate Width,
        // Height and position changes that expose intermediate stretched frames.
        var handle = new WindowInteropHelper(this).Handle;
        SetWindowPos(handle, IntPtr.Zero, (int)Math.Round(bounds.X), (int)Math.Round(bounds.Y),
            (int)Math.Round(bounds.Width), (int)Math.Round(bounds.Height), 0x14);
        if (!_preview) { _saveSize.Stop(); _saveSize.Start(); }
    }
    private void SavePanelSize()
    {
        if (!_preview)
            try { Directory.CreateDirectory(SettingsFolder); File.WriteAllText(Path.Combine(SettingsFolder, "panel-width.txt"), (Width / OperationGlow.FrameScale).ToString(System.Globalization.CultureInfo.InvariantCulture)); } catch { }
    }
    private static string SettingsFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IllustratorTextTools");
    private void LoadPanelSize()
    {
        try
        {
            var value = File.ReadAllText(Path.Combine(SettingsFolder, "panel-width.txt"));
            if (double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var width) && double.IsFinite(width))
            { Width = Math.Clamp(width, 160, 568) * OperationGlow.FrameScale; Height = Width * PanelAspect; }
        }
        catch { }
    }
    public void ClosePanel() { _hiddenForFocus = false; if (_busy || _actions.HasPendingNative) { ExitPlugin(); return; } if (IsVisible) Diagnostics.Write("panel hidden"); Hide(); }
    public bool IsHealthy => _shortcut?.IsHealthy == true && !EmergencyShutdown.IsExiting;
    public void ExitPlugin() => EmergencyShutdown.Exit();
    private void ShowBusy(bool busy)
    {
        var active = busy && IsVisible;
        if (_glowActive == active) return;
        _glowActive = active;
        _glow.BeginAnimation(OpacityProperty, null);
        _glow.Opacity = 0;
        _glow.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        if (active) _glow.BeginAnimation(OpacityProperty, new DoubleAnimation(.40, 1, TimeSpan.FromSeconds(1.15))
        { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
    }
    private void StatusCanLocate(bool value)
    {
        _statusCanLocate = value;
        _status.IsHitTestVisible = value;
        _status.Cursor = value ? Cursors.Hand : Cursors.Arrow;
        _status.TextDecorations = value ? TextDecorations.Underline : null;
        _status.ToolTip = value ? "点击定位并选中本次提取结果" : null;
    }
    private void ClearFeedback()
    {
        _statusClear.Stop();
        _status.Text = "";
        ToolTip = null;
        StatusCanLocate(false);
    }
    private async Task LocateAsync()
    {
        if (_busy || _actions.HasPendingNative) return;
        _busy = true;
        UpdateActionState();
        try
        {
            using var cancellation = new CancellationTokenSource();
            EmergencyShutdown.SetOperation(cancellation);
            await _actions.LocateAsync(cancellation.Token);
            Diagnostics.Write("ocr output located");
            Hide();
        }
        catch (Exception error)
        {
            StatusCanLocate(false);
            _status.Text = error.Message; _status.Foreground = Brushes.Orange; ToolTip = error.Message;
            _statusClear.Start();
            Diagnostics.Write("locate failed: " + error.Message);
        }
        finally { EmergencyShutdown.SetOperation(null); _busy = false; UpdateActionState(); }
    }
    private async Task ExecuteAsync(string action)
    {
        if (_busy || _actions.HasPendingNative) { Diagnostics.Write("duplicate action ignored while busy: " + action); return; }
        _ = Task.Run(() => Diagnostics.Write("button clicked: " + action));
        _busy = true;
        UpdateActionState();
        _lockSelection = action is "translate" or "merge" or "outlineRecord";
        ShowBusy(true);
        _operation = new CancellationTokenSource();
        var operation = _operation;
        try
        {
            ClearFeedback();
            _status.Foreground = new SolidColorBrush(Color.FromRgb(105, 202, 89));
            // Process creation, pipe I/O, leases and file work must never run
            // on the dispatcher. The halo is the only normal progress feedback.
            await Dispatcher.Yield(DispatcherPriority.Render);
            await Task.Run(() => _actions.RunAsync(action, _ => { }, operation.Token), operation.Token);
            StatusCanLocate(false);
            Diagnostics.Write("action completed: " + action);
        }
        catch (OperationCanceledException) { ClearFeedback(); }
        catch (Exception error)
        {
            var message = error.Message;
            _status.Text = message; _status.Foreground = Brushes.Orange;
            // Long errors remain readable without altering the supplied design.
            ToolTip = message;
            _statusClear.Start();
            Diagnostics.Write("ui action failed: " + action + ", " + error.GetType().Name + ", " + message);
        }
        finally
        {
            _operation?.Dispose(); _operation = null;
            _lockSelection = _busy = false; ShowBusy(_actions.HasPendingNative);
            UpdateActionState();
        }
    }

    public void CapturePreview(string path)
    {
        _frame.UpdateLayout();
        var image = new RenderTargetBitmap((int)Math.Ceiling(OperationGlow.FrameWidth), (int)Math.Ceiling(OperationGlow.FrameHeight), 96, 96, PixelFormats.Pbgra32); image.Render(_frame);
        var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(image));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path); png.Save(stream);
    }
    public void SetPreviewBusy() { ShowBusy(true); _glow.BeginAnimation(OpacityProperty, null); _glow.Opacity = .95; }
    public void SetPreviewResult() { _status.Text = ""; StatusCanLocate(false); }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RectI { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public uint Size; public RectI Monitor, Work; public uint Flags; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out RectI bounds);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Point point, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
}
