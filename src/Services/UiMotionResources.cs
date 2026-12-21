using System.Windows.Media.Animation;

namespace Ether.Services;

public static class UiMotionResources
{
    public static readonly BackEase SpringPillEase = FreezeEase(new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.20 });
    public static readonly CubicEase SnappyEaseOut = FreezeEase(new CubicEase { EasingMode = EasingMode.EaseOut });
    public static readonly CubicEase QuickEaseIn = FreezeEase(new CubicEase { EasingMode = EasingMode.EaseIn });

    private static T FreezeEase<T>(T ease) where T : System.Windows.Freezable
    {
        ease.Freeze();
        return ease;
    }
}
