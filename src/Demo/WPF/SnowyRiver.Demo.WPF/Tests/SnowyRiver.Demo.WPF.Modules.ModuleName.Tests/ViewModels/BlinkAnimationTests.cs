using SnowyRiver.WPF.Animation;
using Xunit;

namespace SnowyRiver.Demo.WPF.ViewModels;

public sealed class BlinkAnimationTests
{
    [WpfFact]
    public void CloneAndFreezeLeaveTheOriginalAnimationRunning()
    {
        var source = new BlinkAnimation { BlinkOpacity = 0.375 };

        var clone = Assert.IsType<BlinkAnimation>(source.Clone());
        var frozen = Assert.IsType<BlinkAnimation>(source.GetAsFrozen());

        Assert.NotSame(source, clone);
        Assert.NotSame(BlinkAnimation.Instance, clone);
        Assert.NotSame(clone, frozen);
        Assert.NotSame(BlinkAnimation.Instance, frozen);
        Assert.Equal(0.375, clone.BlinkOpacity);
        Assert.Equal(0.375, frozen.BlinkOpacity);
        Assert.True(frozen.IsFrozen);
        Assert.False(clone.HasAnimatedProperties);

        clone.BlinkOpacity = 0.75;
        Assert.Equal(0.375, Assert.IsType<double>(source.GetAnimationBaseValue(BlinkAnimation.BlinkOpacityProperty)));
        Assert.True(source.HasAnimatedProperties);
    }
}
