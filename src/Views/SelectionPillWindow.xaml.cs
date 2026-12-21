using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Ether.Services;

namespace Ether.Views;

/// <summary>
/// Non-focus-stealing iOS floating "E" badge shown near cursor right after mouse text selection.
/// </summary>
public partial class SelectionPillWindow : Window
{
    private readonly DispatcherTimer _autoHideTimer;
    private string _capturedText = string.Empty;
    private double _anchorPixelX;
    private double _anchorPixelY;
    private Action<string, double, double>? _onTranslateClick;

    public SelectionPillWindow()
    {
        InitializeComponent();
        _autoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(4200) };
        Closed+=(_,_)=>_autoHideTimer.Stop();
        _autoHideTimer.Tick += (_, _) =>
        {
            _autoHideTimer.Stop();
            Hide();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        Win32Interop.MakeNoActivate(handle);
    }

    public void ShowNear(
        double pixelX,
        double pixelY,
        string capturedText,
        Action<string, double, double> onTranslateClick)
    {
        _capturedText = capturedText;
        _anchorPixelX = pixelX;
        _anchorPixelY = pixelY;
        _onTranslateClick = onTranslateClick;

        Show();
        var handle = new WindowInteropHelper(this).Handle;
        Win32Interop.PlaceNear(handle,pixelX,pixelY);
        Win32Interop.BringWindowTopmost(handle, activate: false);

        PillRoot.BeginAnimation(OpacityProperty, null);
        PillScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        PillScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);

        var spring = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 };
        PillRoot.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, Appearance.Motion(MotionTime.Reveal)));
        PillScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.78, 1.0, Appearance.Motion(MotionTime.Jump)) { EasingFunction = spring });
        PillScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.78, 1.0, Appearance.Motion(MotionTime.Jump)) { EasingFunction = spring });

        _autoHideTimer.Stop();
        _autoHideTimer.Start();
    }

    public void Dismiss()
    {
        _autoHideTimer.Stop();
        if (IsVisible)
            Hide();
    }

    private void PillRoot_MouseEnter(object sender, MouseEventArgs e)
    {
        _autoHideTimer.Stop();
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        PillScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.08, Appearance.Motion(MotionTime.Press)) { EasingFunction = ease });
        PillScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.08, Appearance.Motion(MotionTime.Press)) { EasingFunction = ease });
    }

    private void PillRoot_MouseLeave(object sender, MouseEventArgs e)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        PillScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, Appearance.Motion(MotionTime.Feedback)) { EasingFunction = ease });
        PillScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, Appearance.Motion(MotionTime.Feedback)) { EasingFunction = ease });
        _autoHideTimer.Stop();
        _autoHideTimer.Start();
    }

    private void PillRoot_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _autoHideTimer.Stop();
        var text = _capturedText;
        var x = _anchorPixelX;
        var y = _anchorPixelY;
        var cb = _onTranslateClick;
        Hide();
        cb?.Invoke(text, x, y);
    }
}
