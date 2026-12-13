using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ClassManager.App.Services;

public static class UiMotion
{
    public static bool Enabled => SystemParameters.ClientAreaAnimation;

    public static void Reveal(FrameworkElement element, bool lively = false)
    {
        if (!Enabled || !element.IsVisible) return;
        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(.5, 1, TimeSpan.FromMilliseconds(180)));
        var scale = new ScaleTransform(1, 1);
        element.RenderTransformOrigin = new Point(.5, .5);
        element.RenderTransform = scale;
        var animation = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(lively ? 300 : 210) };
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(lively ? .9 : .97, KeyTime.FromPercent(0)));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(lively ? 1.04 : 1, KeyTime.FromPercent(.65), new CubicEase { EasingMode = EasingMode.EaseOut }));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromPercent(1)));
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, animation);
    }
}
