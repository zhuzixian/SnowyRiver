using System.Windows;
using System.Windows.Media.Animation;

namespace SnowyRiver.WPF.Animation;

public class BlinkAnimation : Animatable
{
    public static readonly DependencyProperty BlinkOpacityProperty =
        DependencyProperty.Register(nameof(BlinkOpacity), typeof(double), typeof(BlinkAnimation), new PropertyMetadata(0.0));

    /// <summary>
    /// 单例，保持所有闪烁的动画同步
    /// </summary>
    public static readonly BlinkAnimation Instance = new();

    public double BlinkOpacity
    {
        get => (double)GetValue(BlinkOpacityProperty);
        set => SetValue(BlinkOpacityProperty, value);
    }

    public BlinkAnimation() : this(startAnimation: true)
    {
    }

    private BlinkAnimation(bool startAnimation)
    {
        if (!startAnimation) return;

        var animation = new DoubleAnimationUsingKeyFrames
        {
            RepeatBehavior = RepeatBehavior.Forever,
            Duration = TimeSpan.FromSeconds(1.5)
        };
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.75))));
        BeginAnimation(BlinkOpacityProperty, animation);
    }

    // Freezable copies values into the new instance and leaves animation clocks on the original.
    protected override Freezable CreateInstanceCore() => new BlinkAnimation(startAnimation: false);
}
