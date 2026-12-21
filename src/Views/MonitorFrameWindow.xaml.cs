using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Ether.Models;
using Ether.Services;

namespace Ether.Views;

public partial class MonitorFrameWindow : Window
{
    private PhysicalRect _physicalRect;
    internal Action<PhysicalRect>? AreaChanged;
    private long _movingUntil;
    private readonly OcrLayoutMode _layoutMode;
    private readonly Action<CapturedScreenFrame, PhysicalRect, OcrLayoutMode, bool> _onFrameCaptured;
    private readonly Action _onStopped;
    private readonly DispatcherTimer _timer;

    private byte[]? _lastSignature, _lastSample;
    // The compositor can return the last image from before a game was paused/minimized.
    // Keep only its small fingerprint and recheck an identical first frame on the next tick.
    private byte[]? _beforeSuspend;
    // Only an unsubmitted frame may be reused. OCR owns every submitted frame.
    private byte[]? _idlePixels;
    private ScreenCaptureService.MonitorTarget? _target;
    private WindowFeed? _feed;
    private CoverState _cover=new();
    private byte[]? _desktopBeforeCover;
    private void ReleaseFeed()
    {
        _feed?.Dispose();
        _feed=null;
        _cover=new();
        _desktopBeforeCover=null;
        _idlePixels=null;
    }
    private bool _sampling,_forceNext,_stopped,_manualPending;
    internal bool Obscured {get;private set;}
    internal bool HasWindow=>_target!=null;
    internal bool Paused {get;private set;}
    internal bool Blocked=>Paused || Obscured;
    internal Action? StatusChanged;
    private string _blockedReason="窗口被遮挡";
    private void Pause_Click(object sender,RoutedEventArgs e)=>SetPaused(!Paused);
    internal void SetPaused(bool paused)
    {
        if(_stopped || Paused==paused)return;
        if(paused)_beforeSuspend=_lastSignature;
        Paused=paused;
        ++_generation;
        _timer.Stop();
        ReleaseFeed();
        _lastSample=_lastSignature=null;
        _lastWindowFrame=_retryAt=0;
        _forceNext=_manualPending=false;
        _refreshPending=true;
        PauseCapture.Content=paused?"继续":"暂停";
        InputChoice.IsEnabled=!paused;
        if(paused)
        {
            Suspended?.Invoke();
            SetStatus("已暂停");
        }
        else
        {
            Obscured=false;
            SetStatus(NativeText?"等引擎原文":DirectText?"等剪贴板原文":"监控中");
            if(!DirectText || ProtectWindow)_timer.Start();
            SampleOnce(false);
        }
        StatusChanged?.Invoke();
    }
    internal bool ProtectWindow {get;private set;}=true;
    internal Action? Suspended;
    internal void SetProtection(bool enabled)
    {
        if(_stopped || Paused || DirectText || _target==null || enabled==ProtectWindow)return;
        ProtectWindow=enabled;
        StatusChanged?.Invoke();
        _generation++;
        ReleaseFeed();
        _lastWindowFrame=0;
        _refreshPending=true;
        _manualPending=_forceNext=false;
        Suspended?.Invoke();
        SampleOnce(false);
    }

    private void SetObscured(bool blocked,string reason="窗口被遮挡")
    {
        if(blocked)_blockedReason=reason;
        if(Obscured==blocked)
        {
            if(blocked && StatusText.Text!=reason)SetStatus(reason);
            return;
        }
        if(blocked)_beforeSuspend=_lastSignature;
        Obscured=blocked;
        _lastSample=_lastSignature=null;
        _lastWindowFrame=_retryAt=0;
        _manualPending=_forceNext=false;
        ReleaseFeed();
        SetStatus(blocked?reason:"监控中");
        if(blocked)Suspended?.Invoke();
    }
    private long _lastWindowFrame;
    private long _lastScan,_retryAt;
    internal void RetryAfterFailure()=>_retryAt=Environment.TickCount64+1500;
    internal const int IntervalMs=250;
    internal void RetryFrame()=>_lastSignature=null;
    internal void SetStatus(string status)
    {
        if(_stopped)return;
        if(Paused)status="已暂停";
        else if(Obscured)status=_blockedReason;
        string label=status.StartsWith("加载 ")?"加载模型":status;
        var detail=StatusHint(label)??status;
        if(StatusText.Text==label && Equals(StatusText.ToolTip,detail))return;
        StatusText.Text=label;
        StatusText.ToolTip=detail;
        CaptureButton.IsEnabled=!Blocked;
        StatusChanged?.Invoke();
    }

    internal static string? StatusHint(string text)=>text switch
    {
        "窗口被遮挡"=>"移开遮挡后自动继续，不会读取其他窗口的内容。",
        "窗口最小化" or "窗口已隐藏"=>"恢复原窗口后将自动继续。",
        "窗口已关闭"=>"原窗口已关闭，请重新框选游戏区域。",
        "区域已失效"=>"恢复原窗口大小或重新框选区域。",
        "等待截图结束"=>"截图遮挡了字幕，退出截图后自动恢复。",
        "窗口监控"=>"正在读取原窗口，不采集覆盖层。",
        "等待窗口"=>"暂时读不到原画面，恢复后自动继续。",
        "已暂停"=>"已停止采样和翻译，点「继续」恢复。",
        "捕获失败" or "识别失败"=>"正在重试。若持续失败，请重新框选清晰的文字区域。",
        "翻译失败"=>"可重试当前句，或检查翻译服务设置。",
        "待翻译"=>"已识别原文，点「翻译当前句」获取译文。",
        "原文不可用"=>"请在原文来源中切回屏幕截图。",
        _=>null
    };

    public MonitorFrameWindow(
        SnipResult snip,
        Action<CapturedScreenFrame, PhysicalRect, OcrLayoutMode, bool> onFrameCaptured,
        Action onStopped)
    {
        InitializeComponent();

        _physicalRect = snip.PhysicalRect;
        _target=snip.Anchor;
        _layoutMode = snip.LayoutMode;
        _onFrameCaptured = onFrameCaptured;
        _onStopped = onStopped;

        var frame=LayoutFrame(true);
        SourceInitialized+=(_,_)=>{
            Win32Interop.MakeNoActivate(new System.Windows.Interop.WindowInteropHelper(this).Handle);
            PlaceFrame(frame);
        };
        Loaded+=(_,_)=>PlaceFrame(frame);

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(IntervalMs) };
        _timer.Tick += (_, _) => SampleOnce(forceTrigger: false);
    }

    private PhysicalRect LayoutFrame(bool initial)
    {
        var screen=Win32Interop.DisplayFor(_physicalRect);
        var frame=FrameBounds(_physicalRect,screen);
        double system=Win32Interop.GetSystemDpiScale();
        if(initial)
        {
            Left=frame.X/system;
            Top=frame.Y/system;
        }
        Width=frame.Width/screen.Scale;
        Toolbar.Margin=new Thickness(Math.Max(0,screen.Work.Left-frame.X)/screen.Scale,0,0,0);
        Height=frame.Height/screen.Scale;
        CaptureOutline.Margin=new Thickness((_physicalRect.X-screen.Pixels(2)-frame.X)/screen.Scale,0,0,0);
        CaptureOutline.Width=(_physicalRect.Width+2*screen.Pixels(2))/screen.Scale;
        bool below=frame.Y==_physicalRect.Y-screen.Pixels(2);
        if(below)
        {
            TopTools.Height=new GridLength(0);
            BottomTools.Height=new GridLength(34);
            Grid.SetRow(Toolbar,2);
            Toolbar.CornerRadius=new CornerRadius(0,0,9,9);
        }
        else
        {
            TopTools.Height=new GridLength(34);
            BottomTools.Height=new GridLength(0);
            Grid.SetRow(Toolbar,0);
            Toolbar.CornerRadius=new CornerRadius(9,9,0,0);
        }
        return frame;
    }

    // Track on the dispatcher, then capture a fixed snapshot on the worker.
    // During a continuous drag only move the UI. Re-read once it settles.
    private bool FollowClient()
    {
        if(!ProtectWindow || _target==null)return true;
        var area=_target.Locate(out var updated);
        if(area==null){SetObscured(true,_target.BlockedReason());return false;}
        if(area==_physicalRect && updated==_target)return true;
        _target=updated;
        _physicalRect=area;
        _movingUntil=Environment.TickCount64+95;
        ReleaseFeed();
        _lastWindowFrame=0;
        _lastSample=_lastSignature=null;
        PlaceFrame(LayoutFrame(false));
        AreaChanged?.Invoke(area);
        return true;
    }

    private void PlaceFrame(PhysicalRect frame) =>
        Win32Interop.SetPixelBounds(new System.Windows.Interop.WindowInteropHelper(this).Handle,
            frame.X,frame.Y,frame.Width,frame.Height);

    internal static PhysicalRect FrameBounds(PhysicalRect area,DisplayBounds screen)
    {
        int edge=screen.Pixels(2),tools=screen.Pixels(34);
        int width=area.Width+2*edge,toolbar=screen.Pixels(574);
        int x=area.X-edge;
        if(width<toolbar)x=Math.Min(x,Math.Max(screen.Work.Left,screen.Work.Right-toolbar));
        bool below=area.Y-screen.Work.Top<tools+edge;
        int reserve=toolbar+Math.Max(0,screen.Work.Left-x);
        return new PhysicalRect(x,area.Y-edge-(below?0:tools),Math.Max(width,reserve),area.Height+2*edge+tools);
    }

    internal bool NativeText { get; private set; }
    internal bool DirectText { get; private set; }
    internal PhysicalRect CaptionArea => _physicalRect;
    private Action? _resetSource;
    private int _generation;

    private bool _nativeAvailable,_clipboardAvailable;
    internal Action? TranslateRequested;

    internal void EnableDirectText(Action reset,bool native=false,bool clipboard=true)
    {
        _resetSource=reset;
        _nativeAvailable=native;
        _clipboardAvailable=clipboard;
        AllowDirectText(true);
    }

    internal void AllowDirectText(bool allowed)
    {
        InputChoice.Visibility=allowed && (_nativeAvailable || _clipboardAvailable)?Visibility.Visible:Visibility.Collapsed;
        if(!allowed && DirectText)SelectSource(false,false);
    }

    private void InputChoice_Click(object sender,RoutedEventArgs e)=>ShowSourceMenu(InputChoice);
    internal void ShowSourceMenu(Button anchor)
    {
        if(Paused || _stopped)return;
        var menu=new ContextMenu{PlacementTarget=anchor,Placement=PlacementMode.Bottom,MinWidth=176};
        void Option(string label,bool direct,bool native,string hint)
        {
            var item=new MenuItem{Header=label,IsChecked=DirectText==direct && NativeText==native,ToolTip=hint};
            item.Click+=(_,_)=>{if(!item.IsChecked && InputChoice.IsVisible && !Paused)SelectSource(direct,native);};
            menu.Items.Add(item);
        }
        Option("屏幕截图",false,false,"使用本地 OCR 识别框选区域");
        if(_nativeAvailable)Option("原文 Hook",true,true,"读取当前游戏进程提供的原文，暂停截图。仅限本地模型。");
        if(_clipboardAvailable)Option("剪贴板",true,false,"读取当前游戏的新剪贴板文字，暂停截图。仅限本地模型。");
        menu.IsOpen=true;
    }

    internal void SelectSource(bool direct,bool native)
    {
        if(_stopped)return;
        _generation++;
        SetObscured(false);
        _refreshPending=_manualPending=_forceNext=false;
        _lastWindowFrame=0;
        ReleaseFeed();
        DirectText=direct;
        NativeText=native && direct;
        InputChoice.Content=NativeText?"Hook ▾":DirectText?"剪贴板 ▾":"截图 ▾";
        if(DirectText)
        {
            if(ProtectWindow)_timer.Start();
            else _timer.Stop();
            SetStatus(NativeText?"等引擎原文":"等剪贴板原文");
        }
        else
        {
            RetryFrame();
            SetStatus("监控中");
            _timer.Start();
        }
        if(Paused)_timer.Stop();
        _resetSource?.Invoke();
        StatusChanged?.Invoke();
        if(!DirectText && IsVisible)SampleOnce(forceTrigger:false);
    }

    public void StartMonitoring()
    {
        _target??=ScreenCaptureService.TargetAt(_physicalRect);
        ProtectWindow=_target!=null;
        Show();
        // A first sample is automatic. A manual refresh cancels queued dialogue.
        RetryFrame();
        SampleOnce(forceTrigger:false);
        _timer.Start();
    }

    protected override void OnClosed(EventArgs e)
    {
        if(!_stopped)
        {
            _stopped=true;
            _timer.Stop();
            ReleaseFeed();
            _onStopped();
        }
        base.OnClosed(e);
    }

    public void StopMonitoring()
    {
        if(_stopped)return;
        _stopped=true;
        ReleaseFeed();
        _timer.Stop();
        Close();
    }

    private void RetainUnusedFrame(CapturedScreenFrame frame, CapturedScreenFrame? desktop)
    {
        if (ReferenceEquals(frame, desktop))
        {
            if (frame.BgraPixels.Length <= 8 * 1024 * 1024) _idlePixels = frame.BgraPixels;
        }
        else _feed?.ReturnUnused(frame);
    }

    private async void SampleOnce(bool forceTrigger)
    {
        if(_stopped || Paused || !IsVisible)return;
        int generation=_generation;
        if(_sampling){_forceNext|=forceTrigger;return;}
        if(!FollowClient())return;
        if(DirectText)
        {
            if(Obscured){SetObscured(false);SetStatus(NativeText?"等引擎原文":"等剪贴板原文");}
            return;
        }
        _manualPending|=forceTrigger;
        if(!_manualPending && Environment.TickCount64<_movingUntil)return;
        _sampling=true;
        try
        {
            var spare=_idlePixels;
            _idlePixels=null;
            var area=_physicalRect;
            var target=_target;
            bool protect=ProtectWindow;
            var sample=await Task.Run(()=>{
                var state=ScreenCaptureService.CheckRegion(area,target,protect);
                var desktop=state==ScreenCaptureService.RegionState.Desktop?
                    ScreenCaptureService.CaptureSample(area,spare):null;
                // A switch can happen during BitBlt. Never submit a frame crossing that transition.
                if(desktop!=null && protect)state=ScreenCaptureService.CheckRegion(area,target,true);
                return (state,desktop);
            });
            if(_stopped || generation!=_generation)return;
            if(sample.state==ScreenCaptureService.RegionState.Obscured && protect &&
                target?.Locate(out _) is {} moved && moved!=area)return;
            SetObscured(sample.state==ScreenCaptureService.RegionState.Obscured);
            if(Obscured)return;
            var frame=sample.desktop;
            var reference=_desktopBeforeCover??_lastSignature;
            bool mask=frame!=null && ScreenCaptureService.IsDimmedCopy(reference,frame.Signature);
            bool changed=frame!=null && ScreenCaptureService.SubtitleChanged(reference,frame.Signature);
            bool previous=_cover.Active;
            // If the desktop surface cannot be read, use only the already
            // selected client. Never redirect a failed grab to the foreground.
            bool needWindow=sample.state==ScreenCaptureService.RegionState.CaptureTool ||
                mask || (frame==null && protect);
            if(_cover.Update(needWindow,changed,Environment.TickCount64)){
                if(!previous)_desktopBeforeCover=_lastSignature;
                if(sample.desktop is {} unused && unused.BgraPixels.Length<=8*1024*1024)
                    _idlePixels=unused.BgraPixels;
                // With window protection disabled, coordinates may now
                // belong to a different app. Never revive the previous client.
                frame=!protect || target==null?null:await (_feed??=new WindowFeed(area,target)).Sample();
                if(_stopped || generation!=_generation)return;
                if(frame==null){
                    if(_lastWindowFrame==0 || Environment.TickCount64-_lastWindowFrame>1000)
                        SetStatus(needWindow && (mask || sample.state==ScreenCaptureService.RegionState.CaptureTool)?"等待截图结束":"等待窗口");
                    return;
                }
                _lastWindowFrame=Environment.TickCount64;
                if(StatusText.Text is "等待窗口" or "等待截图结束" or "捕获失败" or "监控中")SetStatus("窗口监控");
            }else{
                if(previous){
                    ReleaseFeed();RetryFrame();_lastWindowFrame=0;
                    if(StatusText.Text is "窗口监控" or "等待窗口" or "等待截图结束")SetStatus("监控中");
                }
                if(frame==null){RetryFrame();SetStatus("捕获失败");return;}
                if(StatusText.Text=="捕获失败"){SetStatus("监控中");StatusText.ToolTip=null;}
            }
            if(_beforeSuspend is {} previousFrame)
            {
                _beforeSuspend=null;
                if(!_manualPending && previousFrame.AsSpan().SequenceEqual(frame.Signature))
                {
                    _refreshPending=true;
                    RetainUnusedFrame(frame, sample.desktop);
                    return;
                }
            }
            long now=Environment.TickCount64;
            // Catch small glyph changes once they settle, without repeated OCR on a static image.
            bool settled=_lastSample!=null && !ScreenCaptureService.SubtitleChanged(_lastSample,frame.Signature);
            _lastSample=frame.Signature;
            if(_refreshPending || _manualPending || (_retryAt!=0 && now>=_retryAt) || ScreenCaptureService.SubtitleChanged(_lastSignature,frame.Signature) ||
               (now-_lastScan>=(settled?500:1250) && !_lastSignature!.AsSpan().SequenceEqual(frame.Signature)))
            {
                if(ReferenceEquals(frame,sample.desktop))
                {
                    await Task.Run(()=>ScreenCaptureService.MakeOpaque(frame.BgraPixels));
                    if(_stopped || generation!=_generation)return;
                }
                if(protect && target!=null && !ScreenCaptureService.StillSelected(area,target))return;
                _retryAt=0;
                _lastSignature=frame.Signature;
                _lastScan=now;
                var manual=_manualPending;
                _refreshPending=_manualPending=false;
                _onFrameCaptured(frame,area,_layoutMode,manual);
            }
            else RetainUnusedFrame(frame, sample.desktop);
        }
        catch(Exception ex)
        {
            if(!_stopped && generation==_generation){RetryFrame();SetStatus("捕获失败");StatusText.ToolTip=ex.Message;}
        }
        finally
        {
            _sampling=false;
            if(_forceNext && !_stopped){_forceNext=false;SampleOnce(true);}
        }
    }

    // The next sample must be processed even when the pixels have not changed.
    // Keep the signature for overlay detection and keep live translation limits.
    private bool _refreshPending;
    internal bool CanReuseCaption=>!Blocked && !_sampling && !_refreshPending && !_manualPending && _retryAt==0;
    internal void RefreshLanguage()
    {
        _manualPending=_forceNext=false;
        if(Obscured)SetStatus("等待原窗口");
        _refreshPending=true;
        SampleOnce(forceTrigger:false);
    }

    public void CaptureNow()
    {
        SampleOnce(forceTrigger: true);
    }

    private void CaptureNow_Click(object sender, RoutedEventArgs e)=>TranslateRequested?.Invoke();

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        _onStopped();
    }
}
