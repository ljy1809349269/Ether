namespace Ether.Services;

internal static class InterfaceScale
{
    internal const int Min=100, Max=150, Default=115, Step=5;
    internal static int Clamp(int percent)=>Math.Clamp(percent,Min,Max);
}

internal static class UiTiming
{
    internal static readonly TimeSpan InputDelay=TimeSpan.FromMilliseconds(100);
}

internal static class MotionTime
{
    internal const int Press=70;
    internal const int Exit=95;
    internal const int Feedback=100;
    internal const int Reveal=120;
    internal const int Overlay=130;
    internal const int FadeIn=120;
    internal const int Jump=150;
    internal const int Navigation=180;
}
