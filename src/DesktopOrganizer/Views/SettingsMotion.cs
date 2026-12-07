using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace DesktopOrganizer.Views;

/// <summary>设置页的短动效，只改变渲染属性，不触发布局重排。</summary>
public static class SettingsMotion
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(SettingsMotion),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.Inherits, OnEnabledChanged));
    public static readonly DependencyProperty XProperty = RegisterTarget("X", 0d);
    public static readonly DependencyProperty YProperty = RegisterTarget("Y", 0d);
    public static readonly DependencyProperty ScaleProperty = RegisterTarget("Scale", 1d);
    public static readonly DependencyProperty FadeProperty = RegisterTarget("Fade", 1d);
    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State", typeof(MotionState), typeof(SettingsMotion));

    public static bool GetEnabled(DependencyObject target) => (bool)target.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject target, bool value) => target.SetValue(EnabledProperty, value);
    public static double GetX(DependencyObject target) => (double)target.GetValue(XProperty);
    public static void SetX(DependencyObject target, double value) => target.SetValue(XProperty, value);
    public static double GetY(DependencyObject target) => (double)target.GetValue(YProperty);
    public static void SetY(DependencyObject target, double value) => target.SetValue(YProperty, value);
    public static double GetScale(DependencyObject target) => (double)target.GetValue(ScaleProperty);
    public static void SetScale(DependencyObject target, double value) => target.SetValue(ScaleProperty, value);
    public static double GetFade(DependencyObject target) => (double)target.GetValue(FadeProperty);
    public static void SetFade(DependencyObject target, double value) => target.SetValue(FadeProperty, value);

    private static DependencyProperty RegisterTarget(string name, double value) =>
        DependencyProperty.RegisterAttached(name, typeof(double), typeof(SettingsMotion),
            new PropertyMetadata(value, OnTargetChanged));

    private sealed class MotionState
    {
        public ScaleTransform Scale { get; } = new();
        public TranslateTransform Offset { get; } = new();
    }

    private static MotionState GetState(FrameworkElement element)
    {
        if (element.GetValue(StateProperty) is MotionState existing) return existing;
        var state = new MotionState();
        var transforms = new TransformGroup();
        transforms.Children.Add(state.Scale);
        transforms.Children.Add(state.Offset);
        element.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
        element.RenderTransform = transforms;
        element.SetValue(StateProperty, state);
        return state;
    }

    private static void OnTargetChanged(DependencyObject target, DependencyPropertyChangedEventArgs e)
    {
        if (target is not FrameworkElement element) return;
        var state = GetState(element);
        var animate = element.IsLoaded && element.IsVisible && GetEnabled(element)
            && SystemParameters.ClientAreaAnimation;
        var value = (double)e.NewValue;
        if (e.Property == XProperty) Move(state.Offset, TranslateTransform.XProperty, value, animate);
        else if (e.Property == YProperty) Move(state.Offset, TranslateTransform.YProperty, value, animate);
        else if (e.Property == ScaleProperty)
        {
            var duration = value < 1 ? 90 : 160;
            Move(state.Scale, ScaleTransform.ScaleXProperty, value, animate, duration);
            Move(state.Scale, ScaleTransform.ScaleYProperty, value, animate, duration);
        }
        else if (e.Property == FadeProperty)
        {
            var from = element.Opacity;
            element.SetCurrentValue(UIElement.OpacityProperty, value);
            element.BeginAnimation(UIElement.OpacityProperty, animate ? Tween(from, value, 150) : null,
                HandoffBehavior.SnapshotAndReplace);
        }
    }

    private static void OnEnabledChanged(DependencyObject target, DependencyPropertyChangedEventArgs e)
    {
        if (!(bool)e.NewValue && target is FrameworkElement element) Stop(element);
    }

    public static void Stop(FrameworkElement element)
    {
        if (element.GetValue(StateProperty) is not MotionState state) return;
        Move(state.Offset, TranslateTransform.XProperty, GetX(element), false);
        Move(state.Offset, TranslateTransform.YProperty, GetY(element), false);
        Move(state.Scale, ScaleTransform.ScaleXProperty, GetScale(element), false);
        Move(state.Scale, ScaleTransform.ScaleYProperty, GetScale(element), false);
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.SetCurrentValue(UIElement.OpacityProperty, GetFade(element));
    }

    public static void Reveal(FrameworkElement element, double offset)
    {
        var state = GetState(element);
        Stop(element);
        if (!element.IsLoaded || !GetEnabled(element) || !SystemParameters.ClientAreaAnimation) return;
        state.Offset.BeginAnimation(TranslateTransform.YProperty, Tween(offset, GetY(element), 190),
            HandoffBehavior.SnapshotAndReplace);
        element.BeginAnimation(UIElement.OpacityProperty, Tween(0.78, GetFade(element), 170),
            HandoffBehavior.SnapshotAndReplace);
    }

    private static void Move(Animatable target, DependencyProperty property, double value, bool animate, int milliseconds = 150)
    {
        var from = (double)target.GetValue(property);
        target.SetValue(property, value);
        target.BeginAnimation(property, animate ? Tween(from, value, milliseconds) : null,
            HandoffBehavior.SnapshotAndReplace);
    }

    private static DoubleAnimation Tween(double from, double to, int milliseconds) => new(
        from, to, TimeSpan.FromMilliseconds(milliseconds))
    {
        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        // 基础值始终是最终状态，完成后不让动画时钟覆盖后续样式。
        FillBehavior = FillBehavior.Stop
    };
}
