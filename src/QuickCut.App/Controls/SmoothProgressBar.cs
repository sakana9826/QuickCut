using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Animation;

namespace QuickCut.App.Controls;

/// <summary>
/// 带平滑过渡的进度条：Value 变化时用缓动动画过渡指示条宽度，避免进度条生硬跳变。
/// 模板需包含 PART_Track 与 PART_Indicator 两个元素。
/// </summary>
public sealed class SmoothProgressBar : RangeBase
{
    public static readonly DependencyProperty CornerRadiusProperty =
        DependencyProperty.Register(nameof(CornerRadius), typeof(CornerRadius), typeof(SmoothProgressBar), new PropertyMetadata(new CornerRadius(4)));

    public static readonly DependencyProperty AnimationDurationProperty =
        DependencyProperty.Register(nameof(AnimationDuration), typeof(Duration), typeof(SmoothProgressBar), new PropertyMetadata(new Duration(TimeSpan.FromMilliseconds(260))));

    public CornerRadius CornerRadius
    {
        get => (CornerRadius)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public Duration AnimationDuration
    {
        get => (Duration)GetValue(AnimationDurationProperty);
        set => SetValue(AnimationDurationProperty, value);
    }

    private FrameworkElement? _track;
    private FrameworkElement? _indicator;

    public SmoothProgressBar()
    {
        Focusable = false;
        IsTabStop = false;
        Loaded += (_, _) => UpdateIndicator(animate: false);
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (_track is not null) _track.SizeChanged -= OnTrackSizeChanged;
        _track = GetTemplateChild("PART_Track") as FrameworkElement;
        _indicator = GetTemplateChild("PART_Indicator") as FrameworkElement;
        if (_track is not null) _track.SizeChanged += OnTrackSizeChanged;
        UpdateIndicator(animate: false);
    }

    private void OnTrackSizeChanged(object sender, SizeChangedEventArgs e) => UpdateIndicator(animate: false);

    protected override void OnValueChanged(double oldValue, double newValue)
    {
        base.OnValueChanged(oldValue, newValue);
        UpdateIndicator(animate: true);
    }

    protected override void OnMaximumChanged(double oldValue, double newValue)
    {
        base.OnMaximumChanged(oldValue, newValue);
        UpdateIndicator(animate: true);
    }

    protected override void OnMinimumChanged(double oldValue, double newValue)
    {
        base.OnMinimumChanged(oldValue, newValue);
        UpdateIndicator(animate: true);
    }

    private double TargetRatio
    {
        get
        {
            double min = Minimum, max = Maximum, val = Value;
            if (double.IsNaN(min) || double.IsNaN(max) || double.IsNaN(val) || max <= min) return 0;
            var ratio = (val - min) / (max - min);
            return double.IsNaN(ratio) ? 0 : Math.Clamp(ratio, 0, 1);
        }
    }

    private void UpdateIndicator(bool animate)
    {
        if (_track is null || _indicator is null) return;
        double trackWidth = _track.ActualWidth;
        if (trackWidth <= 0 || double.IsInfinity(trackWidth))
        {
            _indicator.BeginAnimation(WidthProperty, null);
            _indicator.Width = 0;
            return;
        }

        double target = TargetRatio * trackWidth;
        double from = _indicator.Width;
        if (double.IsNaN(from) || double.IsInfinity(from)) from = 0;

        // 先写基值：动画结束或清除后停在正确宽度
        _indicator.Width = target;

        if (!animate || !IsLoaded || Math.Abs(from - target) < 0.5)
        {
            _indicator.BeginAnimation(WidthProperty, null);
            _indicator.Width = target;
            return;
        }

        var anim = new DoubleAnimation
        {
            From = from,
            To = target,
            Duration = AnimationDuration,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd
        };
        _indicator.BeginAnimation(WidthProperty, anim);
    }
}
