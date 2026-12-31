using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using QuickCut.App.Infrastructure;
using QuickCut.App.Services;
using QuickCut.Core.Services;

namespace QuickCut.App.Views;

/// <summary>
/// 自绘时间轴：标尺刻度、关键帧刻度、I/O 区间高亮、可拖动的入点/出点握柄、可拖动播放头。
/// 所有绘制都基于绑定属性，鼠标交互只负责把位置换算成毫秒并抛出事件，由 ViewModel 决定如何修改状态。
/// </summary>
public sealed class TimelineControl : FrameworkElement
{
    private enum DragMode { None, Scrub, In, Out }

    private const double PadX = 14;
    private const double TrackTop = 44;
    private const double TrackHeight = 26;
    private const double TrackBottom = TrackTop + TrackHeight;
    private const double RulerBottom = 20;
    private const double MarkerTop = 22;
    private const double MarkerBottom = 88;
    private const double MarkerHitHalfWidth = 9;

    private DragMode _drag = DragMode.None;
    private bool _captured;
    private long _pendingMs;
    private long _dragMs;
    private double _hoverX = double.NaN;

    public TimelineControl()
    {
        Focusable = false;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        MouseLeave += (_, _) => { _hoverX = double.NaN; InvalidateVisual(); };
        ThemeManager.Changed += (_, _) => InvalidateVisual();
        Loaded += (_, _) => InvalidateVisual();
    }

    // ===== 依赖属性 =====
    public static readonly DependencyProperty DurationMsProperty = DependencyProperty.Register(
        nameof(DurationMs), typeof(long), typeof(TimelineControl),
        new FrameworkPropertyMetadata(0L, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CurrentMsProperty = DependencyProperty.Register(
        nameof(CurrentMs), typeof(long), typeof(TimelineControl),
        new FrameworkPropertyMetadata(0L, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty InPointMsProperty = DependencyProperty.Register(
        nameof(InPointMs), typeof(long?), typeof(TimelineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty OutPointMsProperty = DependencyProperty.Register(
        nameof(OutPointMs), typeof(long?), typeof(TimelineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty KeyframesMsProperty = DependencyProperty.Register(
        nameof(KeyframesMs), typeof(IReadOnlyList<long>), typeof(TimelineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty WaveformProperty = DependencyProperty.Register(
        nameof(Waveform), typeof(ImageSource), typeof(TimelineControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public long DurationMs { get => (long)GetValue(DurationMsProperty); set => SetValue(DurationMsProperty, value); }
    public long CurrentMs { get => (long)GetValue(CurrentMsProperty); set => SetValue(CurrentMsProperty, value); }
    public long? InPointMs { get => (long?)GetValue(InPointMsProperty); set => SetValue(InPointMsProperty, value); }
    public long? OutPointMs { get => (long?)GetValue(OutPointMsProperty); set => SetValue(OutPointMsProperty, value); }
    public IReadOnlyList<long>? KeyframesMs { get => (IReadOnlyList<long>?)GetValue(KeyframesMsProperty); set => SetValue(KeyframesMsProperty, value); }
    /// <summary>音频波形图（由 FFmpeg showwavespic 生成的透明 PNG），铺在进度条轨道内部。</summary>
    public ImageSource? Waveform { get => (ImageSource?)GetValue(WaveformProperty); set => SetValue(WaveformProperty, value); }

    // ===== 事件 =====
    public event Action? ScrubStarted;
    public event Action<long>? ScrubMoved;
    public event Action<long>? ScrubCompleted;
    public event Action<long>? InDragged;
    public event Action<long>? OutDragged;
    public event Action<long>? MarkerDragEnded;
    public event Action<int>? WheelSeekRequested;

    // ===== 坐标换算 =====
    private double TrackX0 => PadX;
    private double TrackX1 => Math.Max(PadX + 1, ActualWidth - PadX);
    private double TrackWidth => TrackX1 - TrackX0;

    private double XOf(long ms)
    {
        long d = DurationMs;
        if (d <= 0) return TrackX0;
        double ratio = Math.Clamp((double)ms / d, 0, 1);
        return TrackX0 + ratio * TrackWidth;
    }

    private long TimeAt(double x)
    {
        long d = DurationMs;
        if (d <= 0) return 0;
        double ratio = Math.Clamp((x - TrackX0) / TrackWidth, 0, 1);
        return (long)Math.Round(ratio * d);
    }

    // ===== 鼠标 =====
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (DurationMs <= 0) return;
        var p = e.GetPosition(this);
        _drag = DragMode.None;

        if (InPointMs.HasValue && Math.Abs(p.X - XOf(InPointMs.Value)) <= MarkerHitHalfWidth)
            _drag = DragMode.In;
        else if (OutPointMs.HasValue && Math.Abs(p.X - XOf(OutPointMs.Value)) <= MarkerHitHalfWidth)
            _drag = DragMode.Out;
        else
            _drag = DragMode.Scrub;

        CaptureMouse();
        _captured = true;
        e.Handled = true;

        switch (_drag)
        {
            case DragMode.Scrub:
                _pendingMs = TimeAt(p.X);
                ScrubStarted?.Invoke();
                ScrubMoved?.Invoke(_pendingMs);
                break;
            case DragMode.In:
                _dragMs = TimeAt(p.X);
                InDragged?.Invoke(_dragMs);
                break;
            case DragMode.Out:
                _dragMs = TimeAt(p.X);
                OutDragged?.Invoke(_dragMs);
                break;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var p = e.GetPosition(this);
        _hoverX = p.X;

        if (_drag == DragMode.None)
        {
            UpdateCursor(p.X);
            InvalidateVisual();
            return;
        }

        if (DurationMs <= 0) return;
        switch (_drag)
        {
            case DragMode.Scrub:
                _pendingMs = TimeAt(p.X);
                ScrubMoved?.Invoke(_pendingMs);
                break;
            case DragMode.In:
                _dragMs = TimeAt(p.X);
                InDragged?.Invoke(_dragMs);
                break;
            case DragMode.Out:
                _dragMs = TimeAt(p.X);
                OutDragged?.Invoke(_dragMs);
                break;
        }
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_drag == DragMode.None) return;
        var p = e.GetPosition(this);
        var mode = _drag;
        _drag = DragMode.None;
        if (_captured)
        {
            _captured = false;
            ReleaseMouseCapture();
        }
        e.Handled = true;
        long t = TimeAt(p.X);
        switch (mode)
        {
            case DragMode.Scrub:
                _pendingMs = t;
                ScrubCompleted?.Invoke(t);
                break;
            case DragMode.In:
                _dragMs = t;
                InDragged?.Invoke(t);
                MarkerDragEnded?.Invoke(t);
                break;
            case DragMode.Out:
                _dragMs = t;
                OutDragged?.Invoke(t);
                MarkerDragEnded?.Invoke(t);
                break;
        }
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_drag == DragMode.Scrub)
        {
            var mode = _drag;
            _drag = DragMode.None;
            _captured = false;
            if (mode == DragMode.Scrub) ScrubCompleted?.Invoke(_pendingMs);
        }
        else if (_drag != DragMode.None)
        {
            var mode = _drag;
            _drag = DragMode.None;
            _captured = false;
            MarkerDragEnded?.Invoke(_dragMs);
        }
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (DurationMs <= 0) return;
        WheelSeekRequested?.Invoke(e.Delta > 0 ? 1 : -1);
        e.Handled = true;
    }

    private void UpdateCursor(double x)
    {
        bool overMarker = (InPointMs.HasValue && Math.Abs(x - XOf(InPointMs.Value)) <= MarkerHitHalfWidth) ||
                          (OutPointMs.HasValue && Math.Abs(x - XOf(OutPointMs.Value)) <= MarkerHitHalfWidth);
        Cursor = overMarker ? Cursors.SizeWE : (DurationMs > 0 ? Cursors.Hand : Cursors.Arrow);
    }

    // ===== 绘制 =====
    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 4 || h <= 4) return;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // 透明底 → 可命中测试
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));

        var textPrimary = BrushHelper.Resource("TextPrimaryBrush", "#F5F3FA");
        var textSecondary = BrushHelper.Resource("TextSecondaryBrush", "#ADA9C2");
        var textMuted = BrushHelper.Resource("TextMutedBrush", "#7A768F");
        var trackBrush = BrushHelper.Resource("TimelineTrackBrush", "#26263A");
        var accent = BrushHelper.Resource("AccentBrush", "#8B5CF6");
        var inBrush = BrushHelper.Resource("InPointBrush", "#38BDF8");
        var outBrush = BrushHelper.Resource("OutPointBrush", "#FB7185");

        // 轨道底
        dc.DrawRoundedRectangle(trackBrush, null, new Rect(TrackX0, TrackTop, TrackWidth, TrackHeight), 9, 9);

        if (DurationMs <= 0)
        {
            DrawText(dc, "未加载视频", new Point(TrackX0 + TrackWidth / 2, TrackTop + 5), 12, textMuted, dpi, center: true);
            return;
        }

        // 音频波形：铺在轨道内部（裁剪到圆角轨道范围，不遮挡 I/O 与播放头）
        var waveform = Waveform;
        if (waveform is not null)
        {
            var trackRect = new Rect(TrackX0 + 1, TrackTop + 1, Math.Max(1, TrackWidth - 2), TrackHeight - 2);
            dc.PushClip(new RectangleGeometry(trackRect, 8, 8));
            dc.PushOpacity(0.9);
            dc.DrawImage(waveform, new Rect(TrackX0 + 3, TrackTop + 3, Math.Max(1, TrackWidth - 6), TrackHeight - 6));
            dc.Pop();
            dc.Pop();
        }

        // 已播放部分（很淡的进度）
        double playX = XOf(CurrentMs);
        if (playX > TrackX0 + 0.5)
        {
            double pw = Math.Min(playX - TrackX0, TrackWidth);
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(34, 255, 255, 255)), null, new Rect(TrackX0, TrackTop, pw, TrackHeight), 9, 9);
        }

        // 关键帧刻度（轨道内底部的小竖线）
        var keyframes = KeyframesMs;
        if (keyframes is { Count: > 0 } && keyframes.Count <= 900)
        {
            var keyPen = new Pen(new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)), 1.2);
            keyPen.Freeze();
            foreach (var k in keyframes)
            {
                if (k < 0 || k > DurationMs) continue;
                double kx = XOf(k);
                dc.DrawLine(keyPen, new Point(Math.Round(kx) + 0.5, TrackBottom - 5), new Point(Math.Round(kx) + 0.5, TrackBottom - 1));
            }
        }

        // 标尺
        long step = ChooseRulerStep(DurationMs, TrackWidth);
        var tickPen = new Pen(textMuted, 1.0);
        tickPen.Freeze();
        for (long t = 0; t <= DurationMs + 1; t += step)
        {
            double tx = XOf(Math.Min(t, DurationMs));
            dc.DrawLine(tickPen, new Point(Math.Round(tx) + 0.5, RulerBottom - 5), new Point(Math.Round(tx) + 0.5, RulerBottom));
            string label = FormatRuler(t, step);
            double labelX = tx;
            if (t == 0) labelX = tx; // 左对齐起点
            DrawText(dc, label, new Point(labelX, 2), 10, textMuted, dpi, center: t != 0 && t != DurationMs);
            if (t > DurationMs) break;
            if (t > long.MaxValue - step) break;
        }

        // I/O 区间高亮
        bool hasIn = InPointMs.HasValue, hasOut = OutPointMs.HasValue;
        if (hasIn && hasOut && OutPointMs!.Value > InPointMs!.Value)
        {
            double x1 = XOf(InPointMs.Value), x2 = XOf(OutPointMs.Value);
            var fill = accent.Clone();
            fill.Opacity = 0.9;
            fill.Freeze();
            double rr = Math.Min(7, Math.Max(0, (x2 - x1) / 2));
            dc.DrawRoundedRectangle(fill, null, new Rect(x1, TrackTop - 3, Math.Max(1, x2 - x1), TrackHeight + 6), rr, rr);
        }
        else if (hasIn && !hasOut)
        {
            double x1 = XOf(InPointMs!.Value);
            var fill = inBrush.Clone();
            fill.Opacity = 0.35;
            fill.Freeze();
            dc.DrawRoundedRectangle(fill, null, new Rect(x1, TrackTop, Math.Min(4, TrackX1 - x1), TrackHeight), 2, 2);
        }

        // 悬停时间提示（在标尺上方）
        if (double.IsNaN(_hoverX) == false && _drag == DragMode.None && _hoverX >= TrackX0 - 4 && _hoverX <= TrackX1 + 4)
        {
            long hoverMs = TimeAt(_hoverX);
            string text = TimeFormatter.FormatCompact(hoverMs);
            var ft = MakeText(text, 10.5, textPrimary, dpi);
            double bw = ft.Width + 12;
            double bx = Math.Clamp(_hoverX - bw / 2, 0, Math.Max(0, w - bw));
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(235, 37, 37, 54)), new Pen(new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), 1), new Rect(bx, 0, bw, 17), 5, 5);
            dc.DrawText(ft, new Point(bx + 6, 2));
        }

        // 入点 / 出点握柄
        if (hasIn) DrawMarker(dc, XOf(InPointMs!.Value), "I", inBrush, dpi, h);
        if (hasOut) DrawMarker(dc, XOf(OutPointMs!.Value), "O", outBrush, dpi, h);

        // 播放头
        double px = playX;
        var whitePen = new Pen(textPrimary, 1.6) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        whitePen.Freeze();
        dc.DrawLine(whitePen, new Point(px, 24), new Point(px, MarkerBottom));
        var tri = new StreamGeometry();
        using (var g = tri.Open())
        {
            g.BeginFigure(new Point(px - 5.5, 22), true, true);
            g.LineTo(new Point(px + 5.5, 22), true, false);
            g.LineTo(new Point(px, 30), true, false);
        }
        tri.Freeze();
        dc.DrawGeometry(textPrimary, null, tri);
    }

    private void DrawMarker(DrawingContext dc, double x, string label, Brush brush, double dpi, double h)
    {
        var pen = new Pen(brush, 2.0) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        dc.DrawLine(pen, new Point(x, MarkerTop), new Point(x, MarkerBottom));

        // 顶部旗标（圆角方块 + 字母）
        var rect = new Rect(x - 9, 2, 18, 18);
        dc.DrawRoundedRectangle(brush, null, rect, 5, 5);
        var ft = MakeText(label, 10.5, new SolidColorBrush(Color.FromRgb(0x0E, 0x0E, 0x14)), dpi, bold: true);
        dc.DrawText(ft, new Point(x - ft.Width / 2, 2 + (18 - ft.Height) / 2));
    }

    private static FormattedText MakeText(string text, double size, Brush brush, double dpi, bool bold = false)
    {
        return new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal),
            size,
            brush,
            dpi);
    }

    private static void DrawText(DrawingContext dc, string text, Point origin, double size, Brush brush, double dpi, bool center = false)
    {
        var ft = MakeText(text, size, brush, dpi);
        dc.DrawText(ft, new Point(center ? origin.X - ft.Width / 2 : origin.X, origin.Y));
    }

    private static long ChooseRulerStep(long durationMs, double trackWidth)
    {
        long[] candidates =
        {
            100, 200, 500, 1000, 2000, 5000, 10000, 15000, 30000, 60000, 120000, 300000, 600000,
            900000, 1800000, 3600000
        };
        const double minSpacing = 78;
        if (durationMs <= 0 || trackWidth <= 0) return 1000;
        foreach (var step in candidates)
        {
            double px = (double)step / durationMs * trackWidth;
            if (px >= minSpacing) return step;
        }
        return candidates[^1];
    }

    private static string FormatRuler(long ms, long step)
    {
        if (ms < 0) ms = 0;
        long hours = ms / 3_600_000;
        long minutes = ms % 3_600_000 / 60_000;
        long seconds = ms % 60_000 / 1000;
        if (step < 1000)
        {
            int msPart = (int)(ms % 1000 / 100);
            return hours > 0 ? $"{hours}:{minutes:00}:{seconds:00}.{msPart}" : $"{minutes:00}:{seconds:00}.{msPart}";
        }
        return hours > 0 ? $"{hours}:{minutes:00}:{seconds:00}" : $"{minutes:00}:{seconds:00}";
    }
}
