using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Ether.Models;
using Ether.Services;

namespace Ether.Views;

public partial class PopupOverlayWindow : Window
{
    private readonly OfflineDictionaryService _dict;
    internal SourceLanguage CurrentSource=>_session.Source;
    internal ChineseTargetLanguage CurrentTarget=>_session.Target;
    internal Func<TokenSegment?,bool>? Saved;
    internal Action? Interrupted;
    private string? _fallback;
    private bool _lookup;

    internal void CancelRefinement(bool notify=true)
    {
        _debounceTimer.Stop();
        _session.CancelRefinement();
        _session.Context.Clear();
        if(_lookup)
        {
            _lookup=false;
            if(notify)Interrupted?.Invoke();
            DirectionText.Content="重试 ▾";
            DirectionText.IsEnabled=!string.IsNullOrWhiteSpace(SourceInputBox.Text);
            TranslationStatus.Text="已取消";
            TranslationOutputText.Text="已停止查词，可重新选择模型或编辑原文";
        }
        else if(_fallback is {} display)
        {
            TranslationStatus.Text="词典预览";
            TranslationOutputText.Text=display;
            SetUsableTranslation(display);
        }
        _fallback=null;
    }

    private void RefreshCaptureAction()
    {
        ReOcrBtn.IsEnabled=!_ocrPending;
        ReOcrBtn.Content=_monitorMode?"翻译当前字幕":_ocrPending?"识别中…":"重新识别";
        ReOcrBtn.ToolTip=_monitorMode?"翻译当前字幕原文":"重新截取同一屏幕区域并识别文字";
    }

    private void ResetResult()
    {
        _fallback=null;
        RefreshCaptureAction();
        TranslationStatus.ToolTip=null;
        _lookup=false;
        _debounceTimer.Stop();
        if(_reading.Mode is 1 or 2)SpeechService.StopAllAudio();
        DirectionText.IsEnabled=false;
        SetUsableTranslation();
        _chipPairs.Clear();
        TokensPanel.Children.Clear();
        _chips.Reset();
        _lockedToken=null;
        InspectToken(null);
        TokensScroll.Visibility=DetailCard.Visibility=Visibility.Collapsed;
    }

    internal void RefreshStar()
    {
        bool saved=Saved?.Invoke(_selectedToken)==true;
        if(saved)SaveStarPath.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,"IosAmberBrush");
        else SaveStarPath.Fill=Brushes.Transparent;
        SaveWordBtn.ToolTip=saved?"已收藏":"加入生词本";
    }
    internal string? SourceApp { get; set; }
    internal Action<string,TranslationResult,string,bool,string?>? CaptureResult;
    internal TranslationPicker? PickModel;
    private SourceLanguage _popupLanguage;
    private void QuickPick(object sender,RoutedEventArgs e)
    {
        e.Handled=true;
        var text=SourceInputBox.Text;
        PickModel?.Invoke(DirectionText,ScenePolicy.ForTranslation(ActiveScene,text),_popupLanguage,text,
            ()=>RenderTranslation(SourceInputBox.Text,false,force:true),_session.Target,
            target=>{_session.Target=target;RenderTranslation(SourceInputBox.Text,false);},SubtitleInput);
    }
    internal Action? CancelPendingCapture;
    private bool _ocrPending;
    internal bool IsRecognizing=>_ocrPending;
    internal Action? StopMonitor;
    private void DismissPopup()
    {
        StopPendingCapture();
        CancelRefinement();
        PinToggle.IsChecked=false;
        if(_monitorMode){StopMonitor?.Invoke();return;}
        AnimateHide();
    }
    private string _usableTranslation="";
    private void SetUsableTranslation(string value="")
    {
        _usableTranslation=value;
        PopupReadTransBtn.IsEnabled=CopyBtn.IsEnabled=!string.IsNullOrWhiteSpace(value);
        PopupReadSourceBtn.IsEnabled=!string.IsNullOrWhiteSpace(SourceInputBox.Text);
        _copyResetTimer.Stop();
        CopyIconPath.Visibility=Visibility.Visible;
        CopyBtnText.Visibility=Visibility.Collapsed;
    }
    private void StopPendingCapture()
    {
        if(_ocrPending)CancelPendingCapture?.Invoke();
        _ocrPending=false;
        RefreshCaptureAction();
    }
    internal void ShowCaptureError(string message)
    {
        _ocrPending=false;
        RefreshCaptureAction();
        SetUsableTranslation();
        CaptureSection.Visibility=Visibility.Visible;
        DirectionText.Content=CapturedPreviewImage.Source==null?"未取得画面":"未取得原文";
        DirectionText.IsEnabled=false;
        TranslationStatus.Text=message.StartsWith("已取消")?"已取消":"识别失败";
        TranslationOutputText.Text=message;
    }

    internal Scene ActiveScene { get; set; }
    private readonly AppSettings _settings;
    private readonly Action<VocabItem> _onSaveVocab;
    private readonly Action _onRequestResnip;
    private readonly Action _onRequestReOcr;
    private readonly Action<string, string, string> _onHistoryRecord;
    private readonly DispatcherTimer _copyResetTimer;
    private readonly DispatcherTimer _debounceTimer;
    private readonly List<(TokenSegment Token, Border Chip)> _chipPairs = [];

    private bool _suppressTextEvent;
    private bool _showLlmPreview;
    private TokenSegment? _selectedToken;
    private TokenSegment? _lockedToken;
    private readonly TokenChipController _chips = new();
    private string _currentModeTag = "划词";
    private readonly TranslationSessionController _session = new();
    private readonly ReadingSessionController _reading = new();

    private int _visibilityGeneration;
    private long _lastShownTick;

    public bool IsPinned => PinToggle.IsChecked == true;

    public PopupOverlayWindow(
        OfflineDictionaryService dict,
        AppSettings settings,
        Action<VocabItem> onSaveVocab,
        Action onRequestResnip,
        Action onRequestReOcr,
        Action<string, string, string> onHistoryRecord)
    {
        InitializeComponent();
        SpeechHighlighter.Attach(this, SourceInputBox, TranslationOutputText);
        _dict = dict;
        _settings = settings;
        ApplyZoom();
        _session.Target = settings.DefaultZhTarget;
        _onSaveVocab = onSaveVocab;
        _onRequestResnip = onRequestResnip;
        _onRequestReOcr = onRequestReOcr;
        _onHistoryRecord = onHistoryRecord;

        _copyResetTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _copyResetTimer.Tick += (_, _) =>
        {
            _copyResetTimer.Stop();
            CopyIconPath.Visibility = Visibility.Visible;
            CopyBtnText.Visibility = Visibility.Collapsed;
        };

        _debounceTimer = new DispatcherTimer { Interval = UiTiming.InputDelay };
        _debounceTimer.Tick += (_, _) =>
        {
            _debounceTimer.Stop();
            RenderTranslation(SourceInputBox.Text, recordHistory: false);
        };

        DragHeader.MouseLeftButtonDown += (_, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                _anchor=null;
                DragMove();
                RefreshWorkHeight();
            }
        };

        DpiChanged+=(_,_)=>Dispatcher.InvokeAsync(RefreshWorkHeight,DispatcherPriority.Loaded);
        bool CanAutoHide()=>!_monitorMode && IsEnabled && !IsPinned && IsVisible && DirectionText.ContextMenu?.IsOpen!=true;
        Deactivated += async (_, _) =>
        {
            if(!CanAutoHide())return;
            var generation=_visibilityGeneration;
            var remaining=350-(Environment.TickCount64-_lastShownTick);
            if(remaining>0)await Task.Delay((int)Math.Min(350,remaining)+1);
            if(generation==_visibilityGeneration && !IsActive && CanAutoHide())AnimateHide();
        };

        PreviewKeyDown += OnPopupPreviewKeyDown;
        TokensPanel.MouseLeave += (_, _) =>
        {
            if (_lockedToken is not null && _selectedToken != _lockedToken)
                InspectToken(_lockedToken);
        };

        SpeechService.SpeakingStateChanged += OnSpeakingStateChanged;
        Closed += (_, _) =>
        {
            StopPendingCapture();
            CancelRefinement();
            _copyResetTimer.Stop();
            _session.Dispose();
        };
        Closed += (_, _) => SpeechService.SpeakingStateChanged -= OnSpeakingStateChanged;
    }

    private void OnSpeakingStateChanged(bool isSpeaking)
    {
        Dispatcher.BeginInvoke(() =>
        {

            bool srcActive = isSpeaking && _reading.Mode == 1;
            bool transActive = isSpeaking && _reading.Mode == 2;

            PopupReadSourceLabel.Text = srcActive ? "停止" : "读原文";
            PopupReadSourceIcon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,srcActive ? "IosGreenBrush" : "TextSecondaryBrush");

            PopupReadTransLabel.Text = transActive ? "停止" : "读译文";
            PopupReadTransIcon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,transActive ? "IosGreenBrush" : "TextSecondaryBrush");
        });
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        var source = HwndSource.FromHwnd(handle);
        if (source?.CompositionTarget is not null)
            source.CompositionTarget.BackgroundColor = Colors.Transparent;
        Win32Interop.EnableWin11AcrylicGlass(handle);
    }

    private void OnPopupPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if(e.Key==Key.ImeProcessed)return;
        if (EtherShortcuts.Hit(_settings,EtherShortcuts.HidePopup,e))
        {
            DismissPopup();
            e.Handled = true;
            return;
        }

        bool forward=EtherShortcuts.Hit(_settings,EtherShortcuts.NextWord,e);
        if ((forward || EtherShortcuts.Hit(_settings,EtherShortcuts.PrevWord,e)) && !SourceInputBox.IsKeyboardFocusWithin && _chipPairs.Count > 0)
        {
            int curIdx = _chipPairs.FindIndex(p => p.Token == _selectedToken);
            int nextIdx = forward
                ? (curIdx + 1) % _chipPairs.Count
                : (curIdx <= 0 ? _chipPairs.Count - 1 : curIdx - 1);
            var (tok, chip) = _chipPairs[nextIdx];
            LockToken(tok, chip);
            chip.BringIntoView();
            e.Handled = true;
        }
    }

    internal bool SubtitleInput;
    internal Action<string>? CaptionStatus;
    private bool _monitorMode;
    internal void SwitchingLanguage()
    {
        if(!_monitorMode)return;
        _suppressTextEvent=true;
        SourceInputBox.Clear();
        _suppressTextEvent=false;
        CancelRefinement(false);
        ResetResult();
        DirectionText.Content=SubtitleDirection.Label(_settings)+" ▾";
        DirectionText.IsEnabled=true;
        TranslationStatus.Text="识别中";
        TranslationOutputText.Text="正在识别字幕…";
    }

    internal void MoveWithCapture(PhysicalRect area)
    {
        if(!_monitorMode || !IsVisible || IsPinned || _anchor==null)return;
        _anchor=new Point(area.X+area.Width-1,area.Y);
        Win32Interop.PlaceNear(new WindowInteropHelper(this).Handle,_anchor.Value.X,_anchor.Value.Y);
    }

    internal void EndMonitor()
    {
        if(!_monitorMode)return;
        _monitorMode=false;
        Captions=null;
        _debounceTimer.Stop();
        CancelRefinement();
        Hide();
    }

    public void ShowOcrPending(
        BitmapSource capturedImage,
        string modeTag,
        double? anchorPixelX,
        double? anchorPixelY,
        OcrLayoutMode? ocrLayout,
        string statusText = "正在离线 OCR 识别中…")
    {
        _monitorMode=false;
        _ocrPending=true;
        TranslationStatus.Text="识别中";
        BeginResult(anchorPixelX,anchorPixelY);
        bool alreadyVisible = IsVisible && PopoverRoot.Opacity > 0.85;
        _visibilityGeneration++;
        _lastShownTick = Environment.TickCount64;
        _session.CancelRefinement();
        _debounceTimer.Stop();
        _currentModeTag = modeTag;
        BadgeText.Text = (ActiveScene == Scene.Auto ? modeTag : ScenePolicy.Get(ScenePolicy.Mode(ActiveScene)).Name) + (ocrLayout == OcrLayoutMode.VerticalManga ? " · 竖排" : "");
        DirectionText.Content = _settings.OcrLanguage == OcrLanguageMode.JapaneseEnglish ? "日/英 OCR" : "中/英 OCR";

        CaptureSection.Visibility = Visibility.Visible;
        CapturedPreviewImage.Source = capturedImage;

        _suppressTextEvent = true;
        SourceInputBox.Text = string.Empty;
        _suppressTextEvent = false;

        ResetResult();
        TranslationOutputText.Text = statusText;

        ShowWithSmoothReuse(alreadyVisible, anchorPixelX, anchorPixelY);
    }

    private Point? _anchor;
    private double? _workHeight;
    private void BeginResult(double? x,double? y)
    {
        _anchor=x.HasValue && y.HasValue?new Point(x.Value,y.Value):null;
        _workHeight=IsPinned && IsVisible ? Win32Interop.DisplayOf(new WindowInteropHelper(this).Handle).HeightDip
            :x.HasValue && y.HasValue?Win32Interop.WorkHeightAt(x.Value,y.Value):null;
        ApplyZoom();
        PopupBody.ScrollToHome();
        OutputScroll.ScrollToHome();
        TokensScroll.ScrollToHome();
        DetailScroll.ScrollToHome();
        SourceInputBox.ScrollToHome();
    }

    private void RefreshWorkHeight()
    {
        var hwnd=new WindowInteropHelper(this).Handle;
        if(!IsVisible || hwnd==IntPtr.Zero)return;
        _workHeight=Win32Interop.DisplayOf(hwnd).HeightDip;
        ApplyZoom();
    }

    internal void ApplyZoom()
    {
        var line=Math.Clamp(_settings.ReadingSize,13,21)*1.55;
        OutputScroll.MaxHeight=Math.Round(line*6);
        SourceInputBox.MaxHeight=Math.Ceiling(line*3)+16;
        double factor=InterfaceScale.Clamp(_settings.InterfacePercent)/100d;
        PopupBody.MaxHeight=Math.Max(135,(_workHeight??SystemParameters.WorkArea.Height)-32)/factor-60;
        if(PopoverRoot.LayoutTransform is ScaleTransform existing && existing.ScaleX==factor)return;
        TextOptions.SetTextFormattingMode(PopoverRoot,factor==1?TextFormattingMode.Display:TextFormattingMode.Ideal);
        PopoverRoot.LayoutTransform=new ScaleTransform(factor,factor);
        Width=356*factor;
    }

    internal void ShowTextResult(
        string text,
        string modeTag,
        bool showLlmPreview,
        double? anchorPixelX = null,
        double? anchorPixelY = null,
        BitmapSource? capturedImage = null,
        OcrLayoutMode? ocrLayout = null,bool monitor=false,bool messageOnly=false,bool lookupOnly=false,bool requested=false,DisplayedTranslation? existing=null)
    {
        // Completion belongs to the existing popup. Do not reopen, activate
        // or move it if the user has already switched away or moved it.
        bool completing=_ocrPending && capturedImage!=null && !monitor;
        bool moved=completing && _anchor==null;
        _ocrPending=false;
        _monitorMode=monitor;
        RefreshCaptureAction();
        ResnipButton.Visibility=monitor?Visibility.Collapsed:Visibility.Visible;
        ClosePopupButton.ToolTip=monitor?"停止字幕监控":"关闭浮窗";
        if(!completing)BeginResult(anchorPixelX,anchorPixelY);
        else if(moved)RefreshWorkHeight();
        bool alreadyVisible = IsVisible && PopoverRoot.Opacity > 0.85;
        if(!completing)
        {
            _visibilityGeneration++;
            _lastShownTick = Environment.TickCount64;
        }
        _session.CancelRefinement();
        _debounceTimer.Stop();
        _currentModeTag = modeTag;
        _showLlmPreview = showLlmPreview;
        BadgeText.Text = (ActiveScene == Scene.Auto ? modeTag : ScenePolicy.Get(ScenePolicy.Mode(ActiveScene)).Name) + (ocrLayout == OcrLayoutMode.VerticalManga ? " · 竖排" : "");

        if (capturedImage is not null)
        {
            CaptureSection.Visibility = Visibility.Visible;
            CapturedPreviewImage.Source = capturedImage;
        }
        else
        {
            CaptureSection.Visibility = Visibility.Collapsed;
            CapturedPreviewImage.Source = null;
        }

        _suppressTextEvent = true;
        SourceInputBox.Text = text;
        _suppressTextEvent = false;

        if(existing is {} shown)
        {
            PresentExisting(shown);
        }
        else if(messageOnly)
        {
            ResetResult();
            PopupReadSourceBtn.IsEnabled=false;
            _selectedToken=_lockedToken=null;
            DirectionText.Content="未取得原文";
            TranslationStatus.Text="提示";
            TranslationOutputText.Text="请先选中文字再取词";
            TokensScroll.Visibility=DetailCard.Visibility=Visibility.Collapsed;
            _chipPairs.Clear();
        }
        else RenderTranslation(text,recordHistory:true,lookupOnly:lookupOnly,requested:requested,force:requested);

        if(!completing)ShowWithSmoothReuse(alreadyVisible, anchorPixelX, anchorPixelY);
    }

    internal void PresentExisting(DisplayedTranslation shown)
    {
        ResetResult();
        _session.Context.Clear();
        _session.Accept(shown.Lookup);
        PresentDictionary(shown.Lookup,shown.Output);
        DirectionText.Content=shown.Direction;
        DirectionText.IsEnabled=true;
        TranslationStatus.Text="当前译文";
        SetUsableTranslation(shown.Output);
    }

    internal void RenderPreview(string path,Scene scene,string text)
    {
        ActiveScene=scene;
        BeginResult(null,null);
        BadgeText.Text=ScenePolicy.Get(scene).Name;
        _suppressTextEvent=true;
        SourceInputBox.Text=text;
        _suppressTextEvent=false;
        RenderTranslation(text,false,previewOnly:true);
        PopoverRoot.Opacity=1;
        Size size=default;
        for(int i=0;i<4;i++)
        {
            PopoverRoot.InvalidateMeasure();
            PopoverRoot.Measure(new Size(Width,double.PositiveInfinity));
            size=new Size(Width,Math.Ceiling(PopoverRoot.DesiredSize.Height));
            PopoverRoot.Arrange(new Rect(size));
            PopoverRoot.UpdateLayout();
        }
        var label=DirectionText.Content;
        double header=DragHeader.ActualHeight;
        DirectionText.Content="日 → 中 · Custom-very-long-translation-model ▾";
        PopoverRoot.Measure(size);
        PopoverRoot.Arrange(new Rect(size));
        PopoverRoot.UpdateLayout();
        if(Math.Abs(DragHeader.ActualHeight-header)>1)
            throw new InvalidOperationException("浮窗标题栏随模型名称换行");
        DirectionText.Content=label;
        PopoverRoot.Measure(size);
        PopoverRoot.Arrange(new Rect(size));
        PopoverRoot.UpdateLayout();
        var frame=new RenderTargetBitmap((int)Math.Ceiling(Width),(int)size.Height,96,96,PixelFormats.Pbgra32);
        frame.Render(PopoverRoot);
        var png=new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(frame));
        using var stream=System.IO.File.Create(path);
        png.Save(stream);
    }

    private void ShowWithSmoothReuse(bool alreadyVisible, double? anchorPixelX, double? anchorPixelY)
    {
        bool activate=!_monitorMode && _currentModeTag!="剪贴板" && !(ActiveScene==Scene.Game && _ocrPending);
        ShowActivated=activate;
        // Cancel any outgoing fade on reuse. Keep text at its final coordinates
        // even when another selection arrives before the window has closed.
        PopoverRoot.BeginAnimation(OpacityProperty,null);
        PopoverRoot.Opacity=1;
        Topmost=true;
        if(!IsVisible)Show();
        if(!alreadyVisible || (!_monitorMode && !IsPinned && anchorPixelX.HasValue && anchorPixelY.HasValue))
        {
            UpdateLayout();
            if(!IsPinned && anchorPixelX.HasValue && anchorPixelY.HasValue)
                Win32Interop.PlaceNear(new WindowInteropHelper(this).Handle,anchorPixelX.Value,anchorPixelY.Value);
        }
        Win32Interop.BringWindowTopmost(new WindowInteropHelper(this).Handle, activate:activate);
        if(activate)Activate();
        if(!_monitorMode && Appearance.MotionEnabled)
            PopupBrand.BeginAnimation(OpacityProperty,new DoubleAnimation(.4,1,Appearance.Motion(MotionTime.Overlay))
                {FillBehavior=FillBehavior.Stop});
    }

    internal void RestoreAfterCapture()
    {
        ShowActivated=false;
        Show();
    }

    internal void HideForCapture()
    {
        ++_visibilityGeneration;
        PopoverRoot.BeginAnimation(OpacityProperty,null);
        Hide();
    }

    private void AnimateHide()
    {
        int gen = ++_visibilityGeneration;
        var dur = Appearance.Motion(MotionTime.Exit);

        var fade = new DoubleAnimation(PopoverRoot.Opacity, 0, dur) { EasingFunction = UiMotionResources.QuickEaseIn };
        fade.Completed += (_, _) =>
        {
            if (gen == _visibilityGeneration)
                Hide();
        };
        PopoverRoot.BeginAnimation(OpacityProperty, fade);
    }

    internal SubtitleSession? Captions { get; set; }

    internal void TranslateDisplayedCaption()
    {
        if(!_monitorMode || !ReOcrBtn.IsEnabled || string.IsNullOrWhiteSpace(SourceInputBox.Text))return;
        RenderTranslation(SourceInputBox.Text,true,force:true,requested:true);
    }

    private async void RenderTranslation(string text,bool recordHistory,bool previewOnly=false,bool force=false,
        bool requested=false,bool lookupOnly=false)
    {
        OutputScroll.ScrollToHome();
        TokensScroll.ScrollToHome();
        ResetResult();
        if(string.IsNullOrWhiteSpace(text))
        {
            _session.CancelRefinement();
            _session.Context.Clear();
            DirectionText.Content="待输入";
            TranslationStatus.Text="译文";
            TranslationOutputText.Text="输入或选中文字即可查词";
            return;
        }
        _lookup=true;
        var token=_session.StartRefinement();
        var scene=ScenePolicy.ForTranslation(ActiveScene,text);
        CaptionRequest? caption=null;
        if(_monitorMode)
        {
            if(Captions==null)return;
            if(requested)Captions.CancelLine();
            token=Captions.NextLine(token);
            caption=new(Captions,text,_settings,scene,requested);
        }
        if(requested)ReOcrBtn.IsEnabled=false;
        var target=caption?.Target??(SubtitleInput?SubtitleDirection.Target(_settings):_session.Target);
        var hint=caption?.Hint??(SubtitleInput?SubtitleDirection.Source(_settings,text):SourceLanguage.Auto);
        var captureLanguage=_settings.OcrLanguage;
        if(ActiveScene==Scene.Quick)BadgeText.Text=scene==Scene.Quick?"划词":"划句";
        var mode=_currentModeTag;
        bool mirror=(recordHistory || force) && !_monitorMode && mode!="查词";
        bool refine=!lookupOnly && !(mode=="剪贴板" && CloudGateway.Active(_settings)) && !previewOnly && _settings.LocalLlmEnabled && !string.IsNullOrWhiteSpace(text);
        TranslationStatus.Text="查词中";
        TranslationOutputText.Text="";
        DirectionText.Content="正在分析";
        try
        {
            if(caption!=null)
            {
                DirectionText.Content=SubtitleDirection.Label(_settings)+" ▾";
                DirectionText.IsEnabled=true;
                if(!caption.CanRun)
                {
                    _lookup=false;
                    CaptionStatus?.Invoke("待翻译");
                    TranslationStatus.Text="待翻译";
                    TranslationOutputText.Text="点击「翻译当前字幕」后翻译";
                    return;
                }
                if(caption.Waiting)
                {
                    CaptionStatus?.Invoke("等待稳定");
                    TranslationStatus.Text="等待稳定";
                    TranslationOutputText.Text="文字停稳后自动翻译…";
                    await caption.WaitAsync(token);
                    if(token.IsCancellationRequested)return;
                }
                CaptionStatus?.Invoke("翻译中");
                if(recordHistory && _settings.AutoReadAloudEnabled && !_settings.AutoReadTranslated)
                    _=SpeechService.SpeakContinuousAsync(text,"auto",externalCt:token);
            }
            if(!SubtitleInput && mode=="截图 OCR" && text.Length<=12)
                hint=await Task.Run(()=>_dict.ScreenshotHint(text,captureLanguage),token);
            if(token.IsCancellationRequested)return;
            var result=caption!=null?await caption.LookupAsync(_dict,token):previewOnly?_dict.Translate(text,target,scene,hint):
                await Task.Run(()=>_dict.Translate(text,target,scene,hint,token),token);
            if(token.IsCancellationRequested)return;
            _lookup=false;
            DirectionText.IsEnabled=true;
            _session.Accept(result);
            var display=(_showLlmPreview && !string.IsNullOrWhiteSpace(result.LocalLlmPreview)
                ?result.LocalLlmPreview:result.LiteralPreview)??"";
            PresentDictionary(result,display);
            if(mirror)CaptureResult?.Invoke(text,result,display,false,null);
            if(!_monitorMode && !IsPinned && IsVisible && recordHistory && _anchor is Point anchor)
            {
                UpdateLayout();
                Win32Interop.PlaceNear(new WindowInteropHelper(this).Handle,anchor.X,anchor.Y);
            }
            bool example=!string.IsNullOrWhiteSpace(result.LocalLlmPreview) && display==result.LocalLlmPreview;
            TranslationStatus.Text=example?"示例译文":result.IsTruncated?"词典节选":"词典";
            var output=display;
            string? model=null;
            if(refine && (caption!=null ? caption.AllowsModel : force || (!ScenePolicy.IsWord(result) && !result.ExactChineseToJapanese)))
            {
                _fallback=display;
                TranslationStatus.Text="翻译中";
                TranslationOutputText.Text="正在翻译整段文字…";
                var finished=false;
                var last=Environment.TickCount64;
                var progress=new Progress<string>(part=>{
                    if(finished || token.IsCancellationRequested || part.Length<3 || Environment.TickCount64-last<100)return;
                    last=Environment.TickCount64;
                    TranslationOutputText.Text=part;
                });
                TranslationOutcome outcome;
                try
                {
                    var stage=new Progress<string>(label=>{
                        if(finished || token.IsCancellationRequested)return;
                        TranslationStatus.Text=label;
                        if(caption!=null)CaptionStatus?.Invoke(label);
                    });
                    outcome=caption!=null?await caption.TranslateAsync(result,progress,token,stage):
                        await LocalLlmService.TranslateAsync(text,result.DetectedLanguage,target,
                            _settings,token,scene,progress,_session.Context,force:force,stage:stage);
                }
                finally { finished=true; }
                var final=outcome.Text;
                model=outcome.ModelLabel;
                if(token.IsCancellationRequested)return;
                if(string.IsNullOrWhiteSpace(final))
                {
                    model=null;
                    TranslationStatus.Text=example?"示例译文":result.IsTruncated?"词典节选":"词典预览";
                    TranslationOutputText.Text=(outcome.Message??"未获得完整译文，请检查模型设置")+"\n\n"+display;
                }
                else
                {
                    output=final;
                    string note=outcome.Review??ScenePolicy.ReviewNote(result.DetectedLanguage,text,output);
                    TranslationStatus.ToolTip=note.Length==0?outcome.Message:note;
                    TranslationStatus.Text=note.Length==0?"译文":"待核对";
                    TranslationOutputText.Text=output;
                    model ??= "本地翻译";
                    DirectionText.Content=ScenePolicy.ModelDirection(result.DetectedLanguage,target,model);
                }
            }
            _fallback=null;
            SetUsableTranslation(output);
            if(_monitorMode)
            {
                CaptionStatus?.Invoke("监控中");
                if(recordHistory && _settings.AutoReadAloudEnabled && _settings.AutoReadTranslated)
                {
                    var speech=SpeechService.CleanForTranslatedSpeech(output);
                    string language=result.DetectedLanguage==SourceLanguage.Chinese?
                        (target==ChineseTargetLanguage.English?"en":"jp"):"zh";
                    if(speech.Length>0)_=SpeechService.SpeakContinuousAsync(speech,language,externalCt:token);
                }
            }
            if(mirror)CaptureResult?.Invoke(text,result,output,true,model);
            if((recordHistory || force) && !string.IsNullOrWhiteSpace(text))_onHistoryRecord(mode,text,output);
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested) { }
        catch(Exception ex)
        {
            if(token.IsCancellationRequested)return;
            ReOcrBtn.IsEnabled=true;
            if(_monitorMode)CaptionStatus?.Invoke("翻译失败");
            if(_lookup && mirror)Interrupted?.Invoke();
            _lookup=false;
            _session.CancelRefinement();
            DirectionText.IsEnabled=true;
            if(_fallback is {} rough)
            {
                _fallback=null;
                TranslationStatus.Text="词典预览";
                TranslationOutputText.Text=ex.Message+"\n\n"+rough;
                SetUsableTranslation(rough);
                return;
            }
            DirectionText.Content="重试 ▾";
            TranslationStatus.Text="翻译失败";
            TranslationOutputText.Text=ex.Message;
        }
        finally
        {
            if(requested && !token.IsCancellationRequested)ReOcrBtn.IsEnabled=true;
        }
    }

    private void PresentDictionary(TranslationResult result,string display)
    {
        _popupLanguage=result.DetectedLanguage;
        DirectionText.Content = result.DirectionLabel+" ▾";

        TranslationOutputText.Text = string.IsNullOrWhiteSpace(display)
            ? "输入或选中文字即可查词"
            : display;

        TokensPanel.Children.Clear();
        _chipPairs.Clear();
        _chips.Reset();
        _lockedToken = null;
        TokenSegment? firstKnown = null;
        Border? firstChip = null;

        foreach (var tok in result.Tokens)
        {
            if (tok.IsPunctuationOrSpace)
            {
                TokensPanel.Children.Add(TokenChipController.Punctuation(tok.Surface,true));
                continue;
            }

            var chip = _chips.Build(this, tok, InspectToken, LockToken, compact: true);
            _chipPairs.Add((tok, chip));
            if (firstKnown is null && tok.IsKnown)
            {
                firstKnown = tok;
                firstChip = chip;
            }
            TokensPanel.Children.Add(chip);
        }

        if (result.IsTruncated)
        {
            TokensPanel.Children.Add(TokenChipController.Truncated(true));
        }

        TokensScroll.Visibility=TokensPanel.Children.Count>0?Visibility.Visible:Visibility.Collapsed;
        if (firstKnown is not null && firstChip is not null)
            LockToken(firstKnown, firstChip);
        else
            InspectToken(result.Tokens.FirstOrDefault(t => !t.IsPunctuationOrSpace));

    }

    private void LockToken(TokenSegment tok, Border chip)
    {
        _chips.Lock(chip);
        _lockedToken = tok;
        InspectToken(tok);
    }

    private void InspectToken(TokenSegment? tok)
    {
        DetailScroll.ScrollToHome();
        DetailCard.Visibility=tok==null?Visibility.Collapsed:Visibility.Visible;
        _selectedToken = tok;
        RefreshStar();
        SaveStarPath.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,"IosAmberBrush");

        if (tok is null)
        {
            DetailWordText.Text = "—";
            DetailReadingText.Text = string.Empty;
            DetailMetaText.Text = string.Empty;
            DetailMeaningText.Text = "悬停词块查看读音和释义 · 切词 "+EtherShortcuts.Get(_settings,EtherShortcuts.PrevWord)+" / "+EtherShortcuts.Get(_settings,EtherShortcuts.NextWord);
            SaveWordBtn.IsEnabled = false;
            SpeakWordBtn.IsEnabled = false;
            CopyWordBtn.IsEnabled = false;
            return;
        }

        DetailWordText.Text = tok.Entry?.Headword ?? tok.Surface;
        DetailReadingText.Text = tok.Entry is not null && !string.IsNullOrWhiteSpace(tok.Entry.Reading)
            ? $"[{tok.DisplayReading}]"
            : string.Empty;
        var deinf = string.IsNullOrWhiteSpace(tok.DeinflectionNote) ? "" : $" · 还原: {tok.DeinflectionNote}";
        var tags = tok.Entry is not null && !string.IsNullOrWhiteSpace(tok.Entry.DomainTag) && tok.Entry.Language == "en"
            ? $" ({tok.Entry.DomainTag})"
            : string.Empty;
        DetailMetaText.Text = tok.Entry is not null ? $"{tok.Entry.Pos}{tags}{deinf}" : "未收录";
        DetailMeaningText.Text = tok.DisplayMeaning;
        SaveWordBtn.IsEnabled = tok.Entry is not null;
        SpeakWordBtn.IsEnabled = true;
        CopyWordBtn.IsEnabled = true;
    }

    private void SourceInputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressTextEvent) return;
        StopPendingCapture();
        if(_lookup)Interrupted?.Invoke();
        _session.CancelRefinement();
        ResetResult();
        if(string.IsNullOrWhiteSpace(SourceInputBox.Text)){RenderTranslation("",false);return;}
        DirectionText.Content="正在分析";
        TranslationStatus.Text="查词中";
        TranslationOutputText.Text="";
        _lookup=true;
        _debounceTimer.Start();
    }

    private async void SpeakWordBtn_Click(object sender, RoutedEventArgs e)
    {
        var entry = _selectedToken?.Entry;
        var label = entry?.Headword ?? _selectedToken?.Surface ?? SourceInputBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(label)) return;

        var lang = entry?.Language ?? "auto";
        var textToSpeak = lang == "jp" && !string.IsNullOrWhiteSpace(entry?.Reading)
            ? entry.Reading
            : label;

        var selected=_selectedToken;
        var prevMeta = DetailMetaText.Text;
        DetailMetaText.Text = " · 正在发音…";
        ReadingSessionController.Reset();
        var outcome = await SpeechService.SpeakAsync(textToSpeak, lang);
        if(!ReferenceEquals(selected,_selectedToken))return;
        DetailMetaText.Text = !string.IsNullOrEmpty(outcome.Hint) ? $" · {outcome.Hint}" : prevMeta;
    }

    private void CopyWordBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var word = _selectedToken?.Entry?.Headword ?? _selectedToken?.Surface ?? string.Empty;
            var reading = _selectedToken?.Entry?.Reading;
            var payload = !string.IsNullOrWhiteSpace(reading) && reading != word
                ? $"{word} [{reading}]"
                : word;
            if (!string.IsNullOrWhiteSpace(payload))
            {
                DetailMetaText.Text=MainWindow.TrySetClipboardText(payload)?"已复制原词":"剪贴板忙，请重试";
            }
        }
        catch { }
    }

    private void SaveWordBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedToken?.Entry is null) return;
        var entry = _selectedToken.Entry;
        _onSaveVocab(new VocabItem
        {
            Headword = entry.Headword,
            Reading = entry.Reading,
            Romaji = entry.Romaji,
            Pos = entry.Pos,
            MeaningZh = entry.MeaningZh,
            ExampleContext = SourceInputBox.Text.Trim(),
            Language = entry.Language,
            SavedAt = DateTime.Now
        });
        RefreshStar();
        if(Saved?.Invoke(_selectedToken)==false)TranslationStatus.Text="收藏失败，请检查存储位置";
    }

    private async void PopupReadSourceBtn_Click(object sender, RoutedEventArgs e)
    {
        if (SpeechService.IsSpeaking && _reading.Mode == 1)
        {
            SpeechService.StopAllAudio();
            return;
        }

        var text = SourceInputBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(text))
            return;

        _reading.Begin(1);
        var selected=_selectedToken;
        var prevMeta = DetailMetaText.Text;
        var outcome = await SpeechService.SpeakContinuousAsync(text, "auto", (cur, total) =>
        {
            Dispatcher.BeginInvoke(() => {if(_reading.Mode==1 && ReferenceEquals(selected,_selectedToken))DetailMetaText.Text = total > 1 ? $" · 读原文 {cur}/{total}" : " · 读原文中…";});
        });
        if(!ReferenceEquals(selected,_selectedToken))return;
        DetailMetaText.Text = !string.IsNullOrEmpty(outcome.Hint) ? $" · {outcome.Hint}" : prevMeta;
    }

    private async void PopupReadTransBtn_Click(object sender, RoutedEventArgs e)
    {
        if (SpeechService.IsSpeaking && _reading.Mode == 2)
        {
            SpeechService.StopAllAudio();
            return;
        }

        var cleaned = SpeechService.CleanForTranslatedSpeech(_usableTranslation);
        if (string.IsNullOrWhiteSpace(cleaned))
            return;

        string targetLang = _session.SpeechLanguage;

        _reading.Begin(2);
        var selected=_selectedToken;
        var prevMeta = DetailMetaText.Text;
        var outcome = await SpeechService.SpeakContinuousAsync(cleaned, targetLang, (cur, total) =>
        {
            Dispatcher.BeginInvoke(() => {if(_reading.Mode==2 && ReferenceEquals(selected,_selectedToken))DetailMetaText.Text = total > 1 ? $" · 读译文 {cur}/{total}" : " · 读译文中…";});
        });
        if(!ReferenceEquals(selected,_selectedToken))return;
        DetailMetaText.Text = !string.IsNullOrEmpty(outcome.Hint) ? $" · {outcome.Hint}" : prevMeta;
    }

    private void CopyTranslation_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if(_usableTranslation.Length==0)return;
            if(!MainWindow.TrySetClipboardText(_usableTranslation)){TranslationStatus.Text="复制失败，请重试";return;}
            CopyIconPath.Visibility = Visibility.Collapsed;
            CopyBtnText.Visibility = Visibility.Visible;
            _copyResetTimer.Stop();
            _copyResetTimer.Start();
        }
        catch { TranslationStatus.Text="复制失败，请重试"; }
    }

    private void ReOcr_Click(object sender, RoutedEventArgs e) => _onRequestReOcr();

    private void Resnip_Click(object sender, RoutedEventArgs e)
    {
        _onRequestResnip();
    }

    private void PinToggle_Changed(object sender, RoutedEventArgs e) { }

    private void CloseBtn_Click(object sender, RoutedEventArgs e)
    {
        DismissPopup();
    }
    private void Study_Click(object sender,RoutedEventArgs e)
    {
        var selected = _selectedToken;
        var window=new StudyWindow(_dict,selected?.Entry?.Headword ?? selected?.Surface ?? "",selected?.Entry?.Language,_settings) { Owner=this };
        window.ShowDialog();
    }
}
