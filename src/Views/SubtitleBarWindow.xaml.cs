using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Ether.Models;
using Ether.Services;

namespace Ether.Views;

/// <summary>
/// Non-focus-stealing immersive borderless subtitle strip for games and manga reading.
/// Positioned cleanly outside the monitored capture rect so it never occludes or re-captures itself.
/// </summary>
public partial class SubtitleBarWindow : Window
{
    private readonly Action _onReOcr;
    private readonly Action _onExpandPopup;
    private readonly Action _onStopMonitor;
    private string _currentSourceText = string.Empty;
    private string _currentTranslatedText = string.Empty;
    private string _currentTargetLang = "zh";
    private readonly ReadingSessionController _reading = new();
    private bool _userRepositioned;
    private bool _dragging;
    internal void MoveWithCapture(PhysicalRect area)
    {
        _lastArea=area;
        if(IsVisible && !_userRepositioned && !_dragging)PositionOutsideMonitoredRect(area);
    }

    internal void ResetPosition()
    {
        _userRepositioned=false;
        if(IsVisible && _lastArea!=null)PositionOutsideMonitoredRect(_lastArea);
    }

    private void FitDraggedPosition()
    {
        var handle=new WindowInteropHelper(this).Handle;
        if(!Win32Interop.GetWindowRect(handle,out var r))return;
        var screen=Win32Interop.DisplayOf(handle);
        var point=screen.Fit(r.Left,r.Top,r.Right-r.Left,r.Bottom-r.Top);
        Win32Interop.SetPixelBounds(handle,point.X,point.Y);
    }

    public SubtitleBarWindow(Action onReOcr, Action onExpandPopup, Action onStopMonitor)
    {
        InitializeComponent();
        SpeechHighlighter.Attach(this, SourceText, TranslatedText);
        SizeChanged+=(_,_)=>{
            if(IsVisible && _userRepositioned && !_dragging)FitDraggedPosition();
        };
        DpiChanged+=(_,e)=>SetLineMetrics(e.NewDpi);
        _onReOcr = onReOcr;
        _onExpandPopup = onExpandPopup;
        _onStopMonitor = onStopMonitor;
        SpeechService.SpeakingStateChanged += OnSpeakingStateChanged;
        Closed += (_, _) => SpeechService.SpeakingStateChanged -= OnSpeakingStateChanged;
    }

    private void OnSpeakingStateChanged(bool isSpeaking)
    {
        Dispatcher.BeginInvoke(() =>
        {
            SubtitleReadSourceBtn.Header = (isSpeaking && _reading.Mode == 1) ? "停止" : "读原文";
            SubtitleReadTransBtn.Header = (isSpeaking && _reading.Mode == 2) ? "停止" : "读译文";
        });
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        Win32Interop.MakeNoActivate(handle);
        if(ClickThrough)SetClickThrough(true);
        SetLineMetrics(VisualTreeHelper.GetDpi(this));
    }

    internal static SolidColorBrush SubtitleSurface(double opacity)
    {
        // Maintain a readable floor even above a white game or browser window.
        byte alpha=(byte)Math.Round(255*Math.Clamp(opacity,.75,1));
        return new SolidColorBrush(Color.FromArgb(alpha,18,20,28));
    }

    private PhysicalRect? _lastArea;
    internal void ShowPrevious(string text)
    {
        if(!IsVisible)return;
        PreviousText.Text="前文  "+text;
        PreviousText.Visibility=Visibility.Visible;
        if(!_userRepositioned && !IsMouseOver && _lastArea!=null) PositionOutsideMonitoredRect(_lastArea);
    }

    internal void ClearPrevious()
    {
        PreviousText.Text="";
        PreviousText.Visibility=Visibility.Collapsed;
    }

    internal void SwitchingLanguage(string direction)
    {
        SubtitleOptions.Content=direction+" · 识别中 ▾";
        SubtitleOptions.ToolTip="翻译方向、模型和字幕显示";
        _currentSourceText=_currentTranslatedText="";
        SourceText.Visibility=Visibility.Collapsed;
        SubtitleReadTransBtn.IsEnabled=false;
        TranslatedText.Text="正在识别字幕…";
    }

    internal void ShowPartial(string part)
    {
        if(IsVisible && !IsMouseOver) TranslatedText.Text=part;
    }

    private void SetLineMetrics(DpiScale dpi)
    {
        TranslatedText.LineHeight=Appearance.PixelHeight(TranslatedText.FontSize*1.45,dpi.DpiScaleY);
        SourceText.FontSize=Math.Max(14,Math.Round(TranslatedText.FontSize*.95));
        SourceText.LineHeight=Appearance.PixelHeight(SourceText.FontSize*1.5,dpi.DpiScaleY);
        PreviousText.FontSize=Math.Max(14,Math.Round(TranslatedText.FontSize*.9));
    }

    internal void ApplyView(int mode,int size)
    {
        SubtitleReadTransBtn.IsEnabled=mode!=2 && !string.IsNullOrWhiteSpace(_currentTranslatedText);
        TranslatedText.FontSize=size;
        SetLineMetrics(VisualTreeHelper.GetDpi(this));
        if (mode==0 && !string.IsNullOrWhiteSpace(_currentSourceText) && !string.Equals(_currentSourceText, TranslatedText.Text, StringComparison.Ordinal))
        {
            SourceText.Text = _currentSourceText;
            SourceText.Visibility = Visibility.Visible;
        }
        else
        {
            SourceText.Visibility = Visibility.Collapsed;
        }

    }

    public void UpdateSubtitle(
        string sourceText,
        string translatedText,
        PhysicalRect monitoredPixels,
        double backgroundOpacity,
        string targetLang = "zh",int mode=0,int size=16,bool notice=false)
    {
        _lastArea=monitoredPixels;
        bool sameLine=IsVisible && _currentSourceText==sourceText;
        if(!sameLine) TextScroller.ScrollToTop();
        _currentSourceText = (sourceText ?? string.Empty).Trim();
        _currentTranslatedText = notice || mode==2 ? "" : SpeechService.CleanForTranslatedSpeech(translatedText);
        _currentTargetLang = targetLang;

        BarBorder.Background = SubtitleSurface(backgroundOpacity);

        TranslatedText.Text = mode==2 ? sourceText :
            !string.IsNullOrWhiteSpace(translatedText) ? translatedText :
            mode==1 ? "正在翻译…" : sourceText;
        ApplyView(mode,size);

        if(!IsVisible)
        {
            if(!_userRepositioned) PositionOutsideMonitoredRect(monitoredPixels);
            Show();
        }
        if(!_dragging && !_userRepositioned && !IsMouseOver) PositionOutsideMonitoredRect(monitoredPixels);
        // Topmost is set on the window. Raising it for every caption would
        // place it over newer screenshot tools and other topmost windows.
    }

    private void PositionOutsideMonitoredRect(PhysicalRect area)
    {
        var screen=Win32Interop.DisplayFor(area);
        MaxWidth=Math.Max(MinWidth,Math.Min(720,screen.WidthDip-16));
        var handle=new WindowInteropHelper(this).Handle;
        if(handle==IntPtr.Zero)
        {
            // WPF creates the HWND in system coordinates. Correct it in physical pixels after Show.
            var initial=screen.Subtitle(area,screen.Pixels(540),screen.Pixels(90));
            double system=Win32Interop.GetSystemDpiScale();
            Left=initial.X/system;
            Top=initial.Y/system;
            return;
        }
        for(int pass=0;pass<2;pass++)
        {
            UpdateLayout();
            if(!Win32Interop.GetWindowRect(handle,out var r))return;
            var point=screen.Subtitle(area,r.Right-r.Left,r.Bottom-r.Top);
            if(r.Left==point.X && r.Top==point.Y)break;
            Win32Interop.SetPixelBounds(handle,point.X,point.Y);
        }
    }

    private void BarBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if(e.LeftButton!=MouseButtonState.Pressed || _dragging)return;
        e.Handled=true;
        if(e.ClickCount==2){ResetPosition();return;}
        var handle=new WindowInteropHelper(this).Handle;
        if(!Win32Interop.GetWindowRect(handle,out var start))return;
        _dragging=true;
        try{DragMove();}
        finally{_dragging=false;}
        if(!IsVisible || !Win32Interop.GetWindowRect(handle,out var end))return;
        if(start.Left==end.Left && start.Top==end.Top)return;
        _userRepositioned=true;
        FitDraggedPosition();
    }

    internal bool ClickThrough {get;private set;}
    internal void SetClickThrough(bool enabled)
    {
        var hwnd=new WindowInteropHelper(this).Handle;
        ClickThrough=hwnd==0?enabled:Win32Interop.SetClickThrough(hwnd,enabled);
        RefreshActions(BarBorder.IsMouseOver);
    }

    private bool _keepActions;
    internal void KeepActionsVisible(bool value)
    {
        _keepActions=value;
        RefreshActions(BarBorder.IsMouseOver);
    }

    private void RefreshActions(bool hovering)
    {
        bool show=_keepActions || hovering || MoreButton.ContextMenu.IsOpen ||
            TriggerButton.ContextMenu?.IsOpen==true || SubtitleOptions.ContextMenu?.IsOpen==true;
        HoverControls.Visibility=ClickThrough?Visibility.Collapsed:show?Visibility.Visible:Visibility.Hidden;
    }

    private void BarBorder_MouseEnter(object sender, MouseEventArgs e)=>RefreshActions(true);
    private void BarBorder_MouseLeave(object sender, MouseEventArgs e)=>RefreshActions(false);

    private void ReadSubtitleSource_Click(object sender, RoutedEventArgs e)
    {
        if (SpeechService.IsSpeaking && _reading.Mode == 1)
        {
            SpeechService.StopAllAudio();
            return;
        }
        if (!string.IsNullOrWhiteSpace(_currentSourceText))
        {
            _reading.Begin(1);
            _ = SpeechService.SpeakContinuousAsync(_currentSourceText, "auto");
        }
    }

    private void ReadSubtitleTrans_Click(object sender, RoutedEventArgs e)
    {
        if (SpeechService.IsSpeaking && _reading.Mode == 2)
        {
            SpeechService.StopAllAudio();
            return;
        }
        if (!string.IsNullOrWhiteSpace(_currentTranslatedText))
        {
            _reading.Begin(2);
            _ = SpeechService.SpeakContinuousAsync(_currentTranslatedText, _currentTargetLang);
        }
    }

    private void More_Click(object sender,RoutedEventArgs e)
    {
        MoreButton.ContextMenu.PlacementTarget=MoreButton;
        MoreButton.ContextMenu.IsOpen=true;
    }

    internal void ActionMenuClosed(object sender,RoutedEventArgs e)=>RefreshActions(BarBorder.IsMouseOver);

    private void ReOcr_Click(object sender, RoutedEventArgs e) => _onReOcr();
    private void ExpandPopup_Click(object sender, RoutedEventArgs e) => _onExpandPopup();
    private void StopMonitor_Click(object sender, RoutedEventArgs e) => _onStopMonitor();
}
