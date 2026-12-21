using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Ether.Models;
using Ether.Services;
using Microsoft.Win32;

namespace Ether.Views;

public partial class MainWindow
{
    private async Task<bool> SelectAreaAsync(SnipOverlayWindow window)
    {
        window.SetCancelShortcut(_settings);
        var foreground=Win32Interop.GetForegroundWindow();
        await window.PrepareDesktopAsync();
        if(_isExplicitExit || (foreground!=0 && foreground!=Win32Interop.GetForegroundWindow()))
        {
            window.Close();
            return false;
        }
        return window.ShowDialog()==true;
    }

    private async Task<PopupOverlayWindow?> HideCaptureTools()
    {
        var popup=_popupWindow?.IsVisible==true?_popupWindow:null;
        if(_isExplicitExit)return null;
        _snipOcrCts?.Cancel();
        if(popup?.IsRecognizing==true)
        {
            popup.ShowCaptureError("已取消识别，点击「重新识别」可重试");
            StatusBarLeftText.Text="已取消截图识别";
        }
        bool wait=popup!=null || _selectionPill?.IsVisible==true;
        popup?.HideForCapture();
        _selectionPill?.Dismiss();
        if(wait)
        {
            await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.Render);
            await Task.Delay(35);
        }
        return popup;
    }

    // Wait for DWM to remove our window before freezing the desktop. Keep other
    // foreground applications and a previously minimized window untouched.
    private async Task<bool> StepOutOfCapture()
    {
        if(!IsVisible || !IsActive || WindowState==WindowState.Minimized)return false;
        WindowState=WindowState.Minimized;
        await Dispatcher.Yield(DispatcherPriority.Render);
        await Task.Delay(SystemParameters.MinimizeAnimation?220:45);
        return true;
    }

    private async void StartSnipFlow()
    {
        if (_isSnipDialogOpen) return;
        _isSnipDialogOpen=true;
        bool restore=false;
        PopupOverlayWindow? hidden=null;
        try
        {
            restore=await StepOutOfCapture();
            hidden=await HideCaptureTools();
            if(_isExplicitExit)return;
            var app = ScenePolicy.Foreground();
            var policy = ScenePolicy.Resolve(_settings,InputKind.Screenshot,app);
            var snip = new SnipOverlayWindow(policy.Layout(_settings),startInAutoMode:policy.Id is not (Scene.Manga or Scene.Game)){KeepSelection=true};
            if (!await SelectAreaAsync(snip) || snip.Result is null) return;

            var res = snip.Result;
            _snipApp = app;
            _lastSnipResult = res;
            if (policy.Id is not (Scene.Manga or Scene.Game))
            {
                _settings.LastOcrLayout = res.LayoutMode;
                _settingsStorage.Save(_settings);
                if (res.LayoutMode == OcrLayoutMode.VerticalManga) SetVertRadio.IsChecked = true; else SetHorizRadio.IsChecked = true;
            }

            _popupWindow?.CancelRefinement();
            hidden=null;
            restore=false;
            ExecuteSnipCapture(res,snip.SelectionFrame);
        }
        catch(Exception ex) when(ex is InvalidOperationException or System.ComponentModel.Win32Exception or
             IOException or ArgumentException or System.Runtime.InteropServices.ExternalException)
        {
            NotifyUser("暂时无法打开截图，请切回原窗口重试。");
        }
        finally
        {
            _isSnipDialogOpen=false;
            if(restore && !_isExplicitExit)RestoreFromTray();
            if(!_isExplicitExit && hidden!=null && hidden==_popupWindow && !hidden.IsVisible)hidden.RestoreAfterCapture();
        }
    }

    private async void ReOcrLastSnipFlow()
    {
        if(_isSnipDialogOpen)return;
        if (_lastSnipResult is null)
        {
            StartSnipFlow();
            return;
        }

        _isSnipDialogOpen=true;
        try
        {
            await HideCaptureTools();
            if(!_isExplicitExit){_popupWindow?.CancelRefinement();ExecuteSnipCapture(_lastSnipResult);}
        }
        finally{_isSnipDialogOpen=false;}
    }

    private async void ExecuteSnipCapture(SnipResult res,Task<CapturedScreenFrame?>? selection=null)
    {
        _snipOcrCts?.Cancel();
        _snipOcrCts?.Dispose();
        _snipOcrCts = new CancellationTokenSource();
        var ct=_snipOcrCts.Token;
        var policy=SnipPolicy;
        var language=_settings.OcrLanguage;
        bool enhance=policy.Enhance(_settings), ruby=policy.FilterRuby(_settings);
        try
        {
            var frame=selection==null ? await Task.Run(()=>ScreenCaptureService.CaptureRegion(res.PhysicalRect),ct)
                                      : await selection;
            // A failed frozen crop must not be replaced by another window's live pixels.
            if(ct.IsCancellationRequested)return;
            if(frame==null)throw new InvalidOperationException("未取得屏幕画面，请重新框选");
            var previewBmp=await Task.Run(frame.CreatePreviewBitmapSource,ct);
            if(ct.IsCancellationRequested)return;
            var popup=EnsurePopup(InputKind.Screenshot,_snipApp);
            popup.ShowOcrPending(previewBmp,"截图 OCR",res.PhysicalRect.X+res.PhysicalRect.Width-1,res.PhysicalRect.Y,res.LayoutMode);
            StatusBarLeftText.Text=$"正在识别 {frame.Width}×{frame.Height} px...";
            var outcome=await Task.Run(async ()=>{
                using var skBmp=frame.CreateSkBitmap();
                bool whole=OfflineOcrService.IsMangaPage(skBmp.Width,skBmp.Height,res.LayoutMode,policy.Id==Scene.Manga);
                return await _ocr.RecognizeAsync(skBmp,res.LayoutMode,language,ct,enhance,ruby,policy.Id==Scene.Manga && !whole,whole);
            },ct);
            if(ct.IsCancellationRequested)return;
            FinishSnip(outcome,previewBmp,res);
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested) { }
        catch(Exception ex)
        {
            if(ct.IsCancellationRequested)return;
            StatusBarLeftText.Text="截图识别失败 · "+ex.Message;
            if(_popupWindow?.IsRecognizing==true)_popupWindow.ShowCaptureError("截图识别失败，请重新框选");
            else if(!_isExplicitExit)
            {
                var popup=EnsurePopup(InputKind.Screenshot,_snipApp);
                popup.ShowTextResult("","截图 OCR",false,res.PhysicalRect.X,res.PhysicalRect.Y,messageOnly:true);
                popup.ShowCaptureError("截图失败，请重新框选");
            }
        }
        finally { _=_ocr.ReleaseWhenIdleAsync(30000); }
    }

    private void FinishSnip(OcrRecognitionOutcome outcome,System.Windows.Media.Imaging.BitmapSource previewBmp,SnipResult res)
    {
        if (!outcome.Success || string.IsNullOrWhiteSpace(outcome.Text))
        {
            var message=outcome.ErrorMessage ?? "未识别到清晰文字，请调整选区或识别语言";
            _popupWindow?.ShowCaptureError(message);
            StatusBarLeftText.Text=message;
            return;
        }

        SetCapturedText(outcome.Text,SnipPolicy);
        EnsurePopup(InputKind.Screenshot,_snipApp).ShowTextResult(
            outcome.Text,
            "截图 OCR",
            _settings.LocalLlmPreviewEnabled,
            res.PhysicalRect.X + res.PhysicalRect.Width - 1,
            res.PhysicalRect.Y,
            previewBmp,
            res.LayoutMode);
        StatusBarLeftText.Text = $"OCR 识别完成 ({outcome.Text.Length} 字)";
        if(!_settings.AutoReadTranslated)TriggerAutoReadIfEnabled(outcome.Text);
    }

    private void ToggleMonitorFlow()
    {
        if (_monitorWindow is not null)
        {
            StopMonitorSession();
            return;
        }

        SelectMonitorArea(reselect:false);
    }

    private async void SelectMonitorArea(bool reselect)
    {
        if(_isSnipDialogOpen)return;
        _isSnipDialogOpen=true;
        var previous=_monitorWindow;
        bool wasPaused=previous?.Paused==true, restore=false;
        uint candidatePid=0;
        SnipResult? res = null;
        var pipeline=new SubtitlePipeline<CapturedScreenFrame>();
        Task? preparing=null;
        bool warmingModel=false;
        PopupOverlayWindow? hidden=null;
        try
        {
            if(previous!=null)
            {
                previous.SetPaused(true);
                previous.Hide();
            }
            restore=await StepOutOfCapture();
            hidden=await HideCaptureTools();
            if(_isExplicitExit)return;
            var app = ScenePolicy.Foreground();
            Win32Interop.GetWindowThreadProcessId(Win32Interop.GetForegroundWindow(),out candidatePid);
            var policy = ScenePolicy.Resolve(_settings,InputKind.Subtitle,app);
            if (_settings.PrivacyMode) _areas.Clear();
            var key=(app,SystemParameters.VirtualScreenWidth,SystemParameters.VirtualScreenHeight,policy.Id);
            bool reuse=_settings.ReuseSubtitleArea && !_settings.PrivacyMode && !string.IsNullOrEmpty(app);
            if(!reselect && reuse && _areas.TryGetValue(key,out var last) && last.Anchor is {} anchor &&
                anchor.Process==candidatePid && anchor.Handle==Win32Interop.GetForegroundWindow() &&
                anchor.Locate(out var updated) is {} restored &&
                ScreenCaptureService.CheckRegion(restored,updated,true)==ScreenCaptureService.RegionState.Desktop)
                res=last with{PhysicalRect=restored,Anchor=updated};
            if(res==null)
            {
                var snip = new SnipOverlayWindow(policy.Layout(_settings), "框选字幕 · "+SubtitleTriggerPolicy.Label(_settings.CaptionTrigger),policy.Id is not (Scene.Manga or Scene.Game));
                // Start only after the overlay has painted. No capture or translation is
                // performed until the user confirms a region. Leave an existing worker alone.
                snip.ContentRendered+=(_,_)=>{
                    if(preparing!=null || !snip.IsVisible || _isExplicitExit)return;
                    warmingModel=!LocalEngine.BusyOrRunning;
                    preparing=PrepareMonitorAsync(policy.Id,warmingModel,pipeline.Session);
                };
                if (await SelectAreaAsync(snip) && snip.Result is {} selected)
                {
                    var bound=ScreenCaptureService.TargetAt(selected.PhysicalRect);
                    res=selected with{Anchor=bound};
                    if(reuse && bound?.Process==candidatePid)_areas[key]=res;
                }
            }
            if(_isExplicitExit || previous!=_monitorWindow)res=null;
            if(res!=null)
            {
                if(previous!=null)StopMonitorSession();
                _monitorPid=res.Anchor?.Process??0;
                _monitorApp=_monitorPid==candidatePid?app:null;
                _activeMonitorPolicy=policy;
            }
        }
        catch(Exception ex) when(ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or System.Runtime.InteropServices.ExternalException)
        {
            res=null;
            StatusBarLeftText.Text="暂时无法捕获，请返回游戏后重试";
        }
        finally
        {
            _isSnipDialogOpen = false;
            if(res==null)
            {
                pipeline.Dispose();
                if(!_isExplicitExit && previous!=null && previous==_monitorWindow)
                {
                    previous.Show();
                    previous.SetPaused(wasPaused);
                }
                if(restore && !_isExplicitExit)RestoreFromTray();
                if(preparing!=null && previous==null)
                {
                    _=_monitorOcr.ReleaseWhenIdleAsync();
                    if(warmingModel)_=LocalEngine.ReleaseAfterMonitorAsync();
                }
                if(!_isExplicitExit && hidden!=null && hidden==_popupWindow && !hidden.IsVisible)hidden.RestoreAfterCapture();
            }
        }

        if (res is null) return;

        if(preparing==null)_=PrepareMonitorAsync(MonitorPolicy.Id,true,pipeline.Session);
        else if(!warmingModel)_=WarmMonitorAsync(MonitorPolicy.Id,pipeline.Session);
        BeginRegion(res,pipeline);
    }

    private uint _monitorPid;
    private GameTextSource? _gameText;

    private void BeginRegion(SnipResult res,SubtitlePipeline<CapturedScreenFrame> pipeline)
    {
        _lastMonitorPixels = new Rect(res.PhysicalRect.X,res.PhysicalRect.Y,res.PhysicalRect.Width,res.PhysicalRect.Height);
        _lastMonitorLayout = res.LayoutMode;
        _previousCaption=null;
        _lastMonitorOcrText = string.Empty;
        _monitorSession=pipeline;
        _blankFrames=0;
        _confirmCaption=null;
        _monitorWindow = new MonitorFrameWindow(
            res,
            onFrameCaptured: (frame, pixels, layout, isInitial) =>
            {
                _ = pipeline.OfferAsync(frame,isInitial,(next,manual,ct)=>
                    ProcessMonitorFrameAsync(next,pixels,layout,manual,ct));
            },
            onStopped: StopMonitorSession);

        if((_clipboardListenerAdded || (_monitorPid!=0 && _monitorPid!=Environment.ProcessId)) && !string.IsNullOrEmpty(_monitorApp))
            _monitorWindow.EnableDirectText(()=>
            {
                _gameText?.Dispose();
                _gameText=null;
                _directionGeneration++;
                _recentCaptions.Clear();
                RefreshTriggerControls();
                pipeline.Dispose();
                pipeline=_monitorSession=new SubtitlePipeline<CapturedScreenFrame>();
                _blankFrames=0;
                _confirmCaption=null;
                _previousCaption=null;
                _lastMonitorOcrText="";
                _subtitleBar?.ClearPrevious();
                _subtitleBar?.Hide();
                if(_monitorWindow.NativeText)
                {
                    var selected=pipeline;
                    try
                    {
                        _gameText=new GameTextSource(_monitorPid,_monitorWindow.CaptionArea,raw=>
                            Dispatcher.InvokeAsync(()=>
                            {
                                if(selected!=_monitorSession || _monitorWindow?.NativeText!=true)return;
                                Win32Interop.GetWindowThreadProcessId(Win32Interop.GetForegroundWindow(),out var foreground);
                                if(foreground==_monitorPid)AcceptGameText(raw);
                            }));
                    }
                    catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        _monitorWindow.SetStatus("原文不可用");
                        StatusBarLeftText.Text="原文通路未连接，请恢复截图 · "+ex.Message;
                    }
                }
            },_monitorPid!=0 && _monitorPid!=Environment.ProcessId,_clipboardListenerAdded);
        SyncMonitorInput();
        _monitorWindow.StatusChanged=RefreshGamePanel;
        _monitorWindow.LanguageButton.Content=SubtitleDirection.Label(_settings)+" ▾";
        _monitorWindow.LanguageButton.Click+=SubtitleLanguage_Click;
        _monitorWindow.TriggerButton.Click+=ShowTriggerMenu;
        _monitorWindow.AreaChanged=area=>{
            _lastMonitorPixels=new Rect(area.X,area.Y,area.Width,area.Height);
            _gameText?.MoveArea(area);
            _subtitleBar?.MoveWithCapture(area);
            _monitorPopup?.MoveWithCapture(area);
            RefreshGamePanel();
        };
        _monitorWindow.TranslateRequested=RequestCurrentCaption;
        _monitorWindow.Suspended=()=>{
            _directionGeneration++;
            _blankGeneration++;
            pipeline.ResetInput();
            if(_monitorWindow?.Obscured==true)_=_monitorOcr.ReleaseWhenIdleAsync(30000);
            _lastMonitorOcrText="";
            _previousCaption=_confirmCaption=null;
            _blankFrames=0;
            _subtitleBar?.ClearPrevious();
            _subtitleBar?.Hide();
            _monitorPopup?.EndMonitor();
            RefreshTriggerControls();
        };
        _lastCaptionClick=0;
        SyncCaptionHotkey();
        RefreshTriggerControls();
        if(_trayService!=null)_trayService.Monitoring=true;
        MonitorBtnLabel.Text = "停止";
        MonitorStatusDot.Visibility = Visibility.Visible;
        UpdateMotion();
        _monitorWindow.StartMonitoring();
        RefreshGamePanel();
        StatusBarLeftText.Text = $"监控中 ({res.PhysicalRect.Width}×{res.PhysicalRect.Height} px)";
    }

    private int _directionGeneration;
    private void SubtitleLanguage_Click(object sender,RoutedEventArgs e)
    {
        var button=(Button)sender;
        var menu=NewMenu(button);
        AddSubtitleOptions(menu);
        if(button!=SubDirection && button!=GameLanguage && _monitorWindow!=null && _lastMonitorOcrText.Length>0 && _settings.SubtitleMode!=2)
        {
            var source=SubtitleDirection.Source(_settings,_lastMonitorOcrText);
            if(source==SourceLanguage.Auto)source=_subtitleSource;
            menu.Items.Add(new Separator());
            OpenChoices(button,ModelRouter.Slot(MonitorPolicy.Id,source,_lastMonitorOcrText),RefreshActiveSubtitle,menu,RequestCurrentCaption);
        }
        else ShowChoices(button,menu);
    }

    private SourceLanguage _subtitleSource=SourceLanguage.Auto;

    private void AddSubtitleOptions(ContextMenu menu)
    {
        Section(menu,"字幕方向");

        foreach(var (key,label) in SubtitleDirection.Options)
        {
            var item=new MenuItem{Header=label,IsChecked=key==_settings.SubtitleDirection};
            item.Click+=(_,_)=>SetSubtitleDirection(key);
            menu.Items.Add(item);
        }
        if(_settings.UseImmersiveSubtitleBar)
        {
            menu.Items.Add(new Separator());
            var display=new MenuItem{Header="显示 · "+SubtitleModes[_settings.SubtitleMode]+" · "+_settings.SubtitleSize+" 号"};
            AddViewOptions(display,SubMode);
            display.Items.Add(new Separator());
            AddViewOptions(display,SubSize);
            menu.Items.Add(display);
        }
    }

    private void SetSubtitleDirection(string key)
    {
        if(key==_settings.SubtitleDirection)return;
        bool targetOnly=(_settings.SubtitleDirection is "zh-ja" or "zh-en") && (key is "zh-ja" or "zh-en");
        _settings.SubtitleDirection=key;
        RefreshSubtitleOptions();
        SwitchMonitorLanguage(targetOnly);
        _=_settingsStorage.SaveSoonAsync(_settings);
    }

    private void RefreshActiveSubtitle()
    {
        SyncMonitorInput();
        RefreshMonitor(manual:_settings.CaptionTrigger==SubtitleTrigger.Realtime,targetOnly:false);
    }

    private void SwitchMonitorLanguage(bool targetOnly)=>RefreshMonitor(manual:false,targetOnly);

    private void RefreshMonitor(bool manual,bool targetOnly)
    {
        if(_monitorWindow is not {} window || _monitorSession is not {} session)return;
        var label=SubtitleDirection.Label(_settings);
        window.LanguageButton.Content=label+" ▾";
        if(window.Blocked){RefreshGamePanel();return;}
        _recentCaptions.Clear();
        int request=++_directionGeneration;
        bool reuse=window.DirectText || (targetOnly && _settings.UseImmersiveSubtitleBar && window.CanReuseCaption &&
            !session.Recognizing && _blankFrames==0 && _confirmCaption==null && _lastMonitorOcrText.Length>0);
        _blankGeneration++;
        _blankFrames=0;
        _previousCaption=_confirmCaption=null;
        if(reuse || manual)
        {
            session.CancelLine();
            session.Captions.Context.Clear();
        }
        else session.ResetInput();
        _subtitleBar?.ClearPrevious();
        _subtitleSource=SourceLanguage.Auto;
        if(manual)
        {
            _subtitleBar?.Hide();
            _monitorPopup?.EndMonitor();
            if(window.DirectText)
            {
                if(_lastMonitorOcrText.Length>0)AcceptGameText(_lastMonitorOcrText,true);
                return;
            }
        }
        if(reuse)
        {
            var text=_lastMonitorOcrText;
            if(text.Length>0)
                _=TranslateSubtitleAsync(text,window.CaptionArea,MonitorPolicy,Stopwatch.StartNew(),session.NextLine(),false,confirmed:true);
            return;
        }

        _lastMonitorOcrText="";
        window.SetStatus("识别中");
        if(!manual)
        {
            if(_settings.UseImmersiveSubtitleBar)_subtitleBar?.SwitchingLanguage(label);
            else _monitorPopup?.SwitchingLanguage();
        }
        // Close the menu before sampling. The last selection wins even when
        // multiple options are applied within a single dispatcher turn.
        Dispatcher.InvokeAsync(()=>{
            if(request!=_directionGeneration || session!=_monitorSession || window!=_monitorWindow || window.DirectText)return;
            if(manual)window.CaptureNow();
            else window.RefreshLanguage();
        },DispatcherPriority.Background);
    }

    private void SyncMonitorInput()
    {
        if(_monitorWindow is not {} window)return;
        bool allow=_settings.UseImmersiveSubtitleBar && MonitorPolicy.Id==Scene.Game &&
            _settings.UseBundledModel && !CloudGateway.Active(_settings);
        window.AllowDirectText(allow);
        RefreshGamePanel();
    }

    private SubtitlePipeline<CapturedScreenFrame>? _monitorSession;
    private int _blankFrames;
    private string? _confirmCaption;
    private async Task PrepareMonitorAsync(Scene scene,bool warmModel,CancellationToken ct)
    {
        bool game=scene==Scene.Game && _settings.QualitySubtitles && _settings.BalancedSubtitles;
        var language=SubtitleDirection.Ocr(_settings);
        var load=warmModel?WarmMonitorAsync(scene,ct):Task.CompletedTask;
        try {await _monitorOcr.PrepareMonitorAsync(language,game,ct);}
        catch(OperationCanceledException) when(ct.IsCancellationRequested){}
        catch(Exception ex){Debug.WriteLine($"OCR warm-up: {ex.GetType().Name}");}
        await load;
    }

    private async Task WarmMonitorAsync(Scene scene,CancellationToken ct)
    {
        if(_settings.CaptionTrigger==SubtitleTrigger.Manual || (CloudGateway.Active(_settings) && CloudGateway.Selected(_settings).Remaining==0) || !_settings.LocalLlmEnabled || !_settings.UseBundledModel || scene==Scene.Quick ||
            (_settings.UseImmersiveSubtitleBar && _settings.SubtitleMode==2))return;
        try
        {
            var choice=ModelRouter.Choose(_settings,SubtitleDirection.Ocr(_settings)==OcrLanguageMode.JapaneseEnglish && _settings.SubtitleDirection!="en" ? ModelRouter.Slot(scene,SourceLanguage.Japanese,""):"other");
            if(choice==ModelRouter.Manga)
            {
                await Task.Run(()=>LocalEngine.UseMangaAsync(_settings,"",ct,true),ct);
                return;
            }
            var model=ModelRouter.Resolve(choice,scene);
            if(!File.Exists(model))return;
            await Task.Run(()=>LocalEngine.UseAsync(_settings,scene,model,
                (_,_,_)=>Task.FromResult(true),ct,monitoring:true),ct);
        }
        catch(OperationCanceledException) {}
        catch(Exception ex){if(!ct.IsCancellationRequested)StatusBarLeftText.Text="模型预载失败 · "+ex.Message;}
    }

    private void StopMonitorSession()
    {
        _monitorPopup?.EndMonitor();
        _monitorPopup?.Hide();
        _gameText?.Dispose();
        _gameText=null;
        _monitorSession?.Dispose();
        _monitorSession=null;
        if(_monitorWindow!=null)
        {
            _=_monitorOcr.ReleaseWhenIdleAsync();
            if(_settings.LocalLlmEnabled && _settings.UseBundledModel && _settings.SubtitleMode!=2)
                _=LocalEngine.ReleaseAfterMonitorAsync();
        }
        _monitorWindow?.StopMonitoring();
        _monitorWindow = null;
        _activeMonitorPolicy=null;
        SyncCaptionHotkey();
        UpdateMotion();
        _subtitleBar?.ClearPrevious();
        _subtitleBar?.Hide();
        _lastMonitorOcrText = string.Empty;
        _previousCaption=null;
        _recentCaptions.Clear();
        _subtitleBar?.SetClickThrough(false);
        _subtitleBar?.ResetPosition();
        if(_trayService!=null)_trayService.Monitoring=false;
        MonitorBtnLabel.Text = "框选字幕区域";
        RefreshGamePanel();
        StatusBarLeftText.Text = "已停止字幕监控";
    }

    private void AcceptGameText(string raw,bool manual=false)
    {
        if(CloudGateway.Active(_settings) || _monitorWindow is not {DirectText:true,Blocked:false} window || _monitorSession is not {} pipeline ||
            !_settings.UseImmersiveSubtitleBar || !_settings.UseBundledModel || MonitorPolicy.Id!=Scene.Game)return;
        string text=SubtitleText.FromClipboard(raw);
        if(text.Length==0 || (!manual && text==_lastMonitorOcrText))return;
        _previousCaption=manual?null:_lastMonitorOcrText;
        _lastMonitorOcrText=text;
        _subtitleBar?.ClearPrevious();
        pipeline.Translations.Advance(text,manual,_settings.QualitySubtitles);
        _=TranslateSubtitleAsync(text,window.CaptionArea,MonitorPolicy,Stopwatch.StartNew(),pipeline.NextLine(),manual);
    }

    private async Task ProcessMonitorFrameAsync(CapturedScreenFrame frame,PhysicalRect area,
        OcrLayoutMode layout,bool manual,CancellationToken session)
    {
        try
        {
            var watch=Stopwatch.StartNew();
            var policy=MonitorPolicy;
            var generation=_directionGeneration;
            // A capture initiated before a mode change must not authorize a manual translation.
            manual &= _settings.CaptionTrigger==SubtitleTrigger.Realtime;
            var language=SubtitleDirection.Ocr(_settings);
            bool enhance=policy.Enhance(_settings),ruby=policy.FilterRuby(_settings);
            bool qualityGame=policy.Id==Scene.Game && _settings.QualitySubtitles && _settings.BalancedSubtitles;
            var result=await Task.Run(async ()=>
            {
                using var bitmap=frame.CreateSkBitmap();
                return await _monitorOcr.RecognizeAsync(bitmap,layout,language,session,enhance,ruby,policy.Id==Scene.Manga,
                    gameCaption:qualityGame);
            },session);
            if(session.IsCancellationRequested || _monitorWindow==null || _monitorSession==null)return;
            if(generation!=_directionGeneration || language!=SubtitleDirection.Ocr(_settings))return;
            if(_monitorWindow.CaptionArea is {} current && (current.Width!=frame.Width || current.Height!=frame.Height))
            {
                _monitorWindow.RetryFrame();
                return;
            }
            if(!result.Success)
            {
                if(_lastMonitorOcrText.Length==0)
                {
                    _subtitleBar?.Hide();
                    _monitorPopup?.EndMonitor();
                }
                _monitorWindow.SetStatus("识别失败");
                _monitorWindow.RetryAfterFailure();
                StatusBarLeftText.Text=result.ErrorMessage??"字幕识别失败";
                return;
            }
            _monitorOcr.MaintainMonitor(language,layout,qualityGame,session);
            var text=SubtitleText.Normalize(result.Text,language);
            if(!manual && qualityGame && text.Length>0)text=SubtitleText.FilterGameRows(text);
            if(layout==OcrLayoutMode.Horizontal && text.Contains('\n') && text.Any(c=>c is >= 'ぁ' and <= 'ヺ'))
                text=System.Text.RegularExpressions.Regex.Replace(text,@"(?<=[ぁ-ヺ一-鿿、])\r?\n(?=[ぁ-ヺ一-鿿])","");
            if(text.Length==0)
            {
                _confirmCaption=null;
                if(_settings.CaptionTrigger==SubtitleTrigger.Stable)
                {
                    _monitorSession.CancelLine();
                    _lastMonitorOcrText="";
                    _monitorPopup?.EndMonitor();
                    _subtitleBar?.Hide();
                    _monitorWindow.SetStatus("等待字幕");
                    _blankFrames=1;
                    return;
                }
                if(++_blankFrames==1){_monitorWindow.RetryFrame();return;}
                if(_blankFrames==2 && _settings.BalancedSubtitles && _settings.UseImmersiveSubtitleBar && policy.Id==Scene.Game && _lastMonitorOcrText.Length>0)
                {
                    _=ExpireSubtitleAsync(_monitorSession);
                    return;
                }
                if(_blankFrames>2)return;
                _monitorSession.CancelLine();
                _subtitleBar?.ClearPrevious();
                _subtitleBar?.Hide();
                _monitorPopup?.EndMonitor();
                _lastMonitorOcrText="";
                _monitorWindow.SetStatus("等待字幕");
                return;
            }
            var decision=SubtitleText.Classify(text,_lastMonitorOcrText,_confirmCaption,_blankFrames,manual,
                policy.Id==Scene.Game && _settings.QualitySubtitles,_settings.BalancedSubtitles,
                _settings.CaptionTrigger==SubtitleTrigger.Realtime);
            _blankFrames=0;
            _confirmCaption=null;
            if(decision==CaptionDecision.Ignore)return;
            if(decision==CaptionDecision.Confirm)
            {
                _confirmCaption=text;
                _monitorWindow.RetryFrame();
                return;
            }
            if(manual || !CaptionQueue.IsRevision(_lastMonitorOcrText,text))
                _subtitleBar?.ClearPrevious();
            _previousCaption=manual ? null : _lastMonitorOcrText;
            _lastMonitorOcrText=text;
            _monitorSession.Translations.Advance(text,manual,policy.Id==Scene.Game && _settings.QualitySubtitles);
            var line=_monitorSession.NextLine();
            if(_settings.UseImmersiveSubtitleBar)
                _=TranslateSubtitleAsync(text,_monitorWindow.CaptionArea,policy,watch,line,manual,confirmed:decision==CaptionDecision.Confirmed);
            else
            {
                var preview=await Task.Run(frame.CreatePreviewBitmapSource,session);
                if(line.IsCancellationRequested)return;
                EnsureMonitorPopup().ShowTextResult(text,"字幕 OCR",
                    _settings.LocalLlmPreviewEnabled,_lastMonitorPixels.Right-1,_lastMonitorPixels.Top,
                    preview,layout,monitor:true,requested:manual);
            }
        }
        catch(OperationCanceledException) when(session.IsCancellationRequested) {}
        catch(Exception ex)
        {
            if(session.IsCancellationRequested)return;
            _lastMonitorOcrText="";
            _monitorWindow?.RetryAfterFailure();
            _monitorWindow?.SetStatus("识别失败");
            StatusBarLeftText.Text="字幕识别失败 · "+ex.Message;
        }
    }

    private async Task ExpireSubtitleAsync(SubtitlePipeline<CapturedScreenFrame> pipeline)
    {
        int generation=++_blankGeneration;
        try { await Task.Delay(_settings.QualitySubtitles?4000:1800,pipeline.Session); }
        catch(OperationCanceledException){return;}
        if(_monitorSession!=pipeline || generation!=_blankGeneration || _blankFrames<2)return;
        pipeline.CancelLine();
        _lastMonitorOcrText="";
        _subtitleBar?.ClearPrevious();
        _subtitleBar?.Hide();
        _monitorWindow?.SetStatus("等待字幕");
    }
    private int _blankGeneration;
    private string? _previousCaption;
    private long _captionNumber;

    private async Task TranslateSubtitleAsync(string text,PhysicalRect area,ScenePolicy policy,
        Stopwatch watch,CancellationToken ct,bool manual,bool confirmed=false)
    {
        try
        {
            bool valid()=>!ct.IsCancellationRequested && _monitorWindow!=null && _settings.UseImmersiveSubtitleBar;
            void Show(string value,string lang,bool notice=false)=>EnsureSubtitleBar().UpdateSubtitle(text,value,_monitorWindow?.CaptionArea??area,
                _settings.PopupOpacity,lang,_settings.SubtitleMode,_settings.SubtitleSize,notice);
            var session=_monitorSession;
            if(session==null || !valid())return;
            SetGamePreview(text);
            var request=new CaptionRequest(session.Captions,text,_settings,policy.Id,manual,
                confirmed || _monitorWindow?.NativeText==true);
            var target=request.Target;
            long number=++_captionNumber;
            var generation=_directionGeneration;
            bool sourceOnly=_settings.SubtitleMode==2;
            bool ai=!sourceOnly && request.AllowsModel;
            var bar=EnsureSubtitleBar();
            bar.SubtitleOptions.ToolTip="翻译方向、模型和字幕显示";
            bar.SubtitleOptions.Content=SubtitleDirection.Label(_settings)+(sourceOnly?" · 原文 ▾":" · 识别中 ▾");
            bool waiting=!sourceOnly && request.Waiting;
            if(waiting)
            {
                bool passive=!request.CanRun;
                var status=passive?"待翻译":"等待稳定";
                _monitorWindow?.SetStatus(status);
                bar.SubtitleOptions.Content=SubtitleDirection.Label(_settings)+" · "+status+" ▾";
                bar.UpdateSubtitle(text,_settings.SubtitleMode==1?status+"…":"",area,_settings.PopupOpacity,
                    mode:_settings.SubtitleMode==1?1:2,size:_settings.SubtitleSize,notice:true);
                if(passive)return;
                await request.WaitAsync(ct);
                if(!valid())return;
            }
            Show("","zh");
            if(_settings.AutoReadAloudEnabled && !_settings.AutoReadTranslated)
                _=SpeechService.SpeakContinuousAsync(text,"auto",externalCt:ct);
            if(sourceOnly)
            {
                _monitorWindow?.SetStatus("仅原文");
                RecordHistory("字幕",text,"");
                return;
            }
            var trans=await request.LookupAsync(_dict,ct);
            if(!valid())return;
            _subtitleSource=trans.DetectedLanguage;
            var outcome=TranslationOutcome.Empty;
            bar.SubtitleOptions.Content=ScenePolicy.ModelDirection(trans.DetectedLanguage,target,ai?"翻译中":"词典");
            string lang=trans.DetectedLanguage==SourceLanguage.Chinese?
                (target==ChineseTargetLanguage.English?"en":"jp"):"zh";
            var preview=_settings.LocalLlmPreviewEnabled && !string.IsNullOrWhiteSpace(trans.LocalLlmPreview)?
                trans.LocalLlmPreview:trans.LiteralPreview;
            if(ai && lang=="zh" && policy.Id==Scene.Game && _settings.BalancedSubtitles && _settings.QualitySubtitles &&
               System.Text.RegularExpressions.Regex.IsMatch(preview,@"(?i)\b(noun|adverb|honorific\w*|adjective|pronoun|conjunction|auxiliary)\b"))
                preview="等待完整译文…";
            bool example=_settings.LocalLlmPreviewEnabled && !string.IsNullOrWhiteSpace(trans.LocalLlmPreview);
            if(!ai || example)
                Show(preview,lang);
            if(ai)_monitorWindow?.SetStatus("准备翻译");
            long first=watch.ElapsedMilliseconds;
            string? final=null;
            if(ai)
            {
                _monitorWindow?.SetStatus("翻译中");
                StatusBarLeftText.Text=$"原文识别 {first} ms · 翻译中";
                bool finished=false;
                long shown=0;
                var progress=new Progress<string>(part=>
                {
                    if(finished || !valid() || part.Length<5 || watch.ElapsedMilliseconds-shown<140)return;
                    shown=watch.ElapsedMilliseconds;
                    _subtitleBar?.ShowPartial(part);
                });
                try
                {
                    var stage=new Progress<string>(label=>{
                        if(finished || !valid() || session!=_monitorSession || number!=_captionNumber)return;
                        _monitorWindow?.SetStatus(label);
                        bar.SubtitleOptions.Content=ScenePolicy.ModelDirection(trans.DetectedLanguage,target,label);
                        StatusBarLeftText.Text="字幕 · "+(label.StartsWith("加载")?"正在"+label:label+"中");
                    });
                    outcome=await request.TranslateAsync(trans,progress,ct,stage);
                    final=outcome.Text;
                }
                finally { finished=true; }
                if(!valid())
                {
                    if(generation==_directionGeneration && session==_monitorSession && _settings.UseImmersiveSubtitleBar && _settings.SubtitleMode!=2 &&
                       !string.IsNullOrWhiteSpace(final) && _lastMonitorOcrText.Length>0 &&
                       !CaptionQueue.IsRevision(text,_lastMonitorOcrText))
                    {
                        if(number+1==_captionNumber && text==_previousCaption)
                        {
                            _subtitleBar?.ShowPrevious(final);
                        }
                        RecordHistory("字幕",text,final,trans.DetectedLanguage,target);
                    }
                    return;
                }
                if(string.IsNullOrWhiteSpace(final) && preview=="等待完整译文…")
                {
                    bar.SubtitleOptions.Content=ScenePolicy.ModelDirection(trans.DetectedLanguage,target,"待重译");
                    Show("未取得可靠译文，请重译",lang,true);
                    _monitorWindow?.SetStatus("等待字幕");
                    StatusBarLeftText.Text=outcome.Message??"未取得可靠译文，请重译";
                    return;
                }
                Show(string.IsNullOrWhiteSpace(final)?preview:final,lang);
            }
            string note=outcome.Review??ScenePolicy.ReviewNote(trans.DetectedLanguage,text,final??"");
            bar.SubtitleOptions.Content=ScenePolicy.ModelDirection(trans.DetectedLanguage,target,
                string.IsNullOrWhiteSpace(final)?(example?"示例译文":trans.IsTruncated?"词典节选":"词典"):note.Length>0?"待核对":outcome.ModelLabel??"AI 译文");
            bar.SubtitleOptions.ToolTip=note.Length==0?outcome.Message??"翻译方向、模型和字幕显示":note;
            string value=string.IsNullOrWhiteSpace(final)?preview:final;
            SetGamePreview(text,value);
            _monitorWindow?.SetStatus(ai && string.IsNullOrWhiteSpace(final)?"词典模式":"监控中");
            if(!_settings.PrivacyMode && !string.IsNullOrWhiteSpace(value))
            {
                if(_recentCaptions.Count>0 && CaptionQueue.IsRevision(_recentCaptions[0].Lookup.SourceText,text))
                    _recentCaptions.RemoveAt(0);
                _recentCaptions.Insert(0,new(trans,value,bar.SubtitleOptions.Content.ToString()??trans.DirectionLabel));
                if(_recentCaptions.Count>5)_recentCaptions.RemoveAt(5);
            }
            RecordHistory("字幕",text,value,trans.DetectedLanguage,target,note);
            StatusBarLeftText.Text=ai && string.IsNullOrWhiteSpace(final)?
                outcome.Message??"字幕已使用词典结果":note.Length>0?note:$"原文识别 {first} ms · 完成 {watch.ElapsedMilliseconds} ms";
            if(_settings.AutoReadAloudEnabled && _settings.AutoReadTranslated)
            {
                var clean=SpeechService.CleanForTranslatedSpeech(value);
                if(clean.Length>0)_=SpeechService.SpeakContinuousAsync(clean,lang,externalCt:ct);
            }
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested) {}
        catch(Exception ex)
        {
            if(ct.IsCancellationRequested)return;
            _monitorWindow?.RetryAfterFailure();
            _monitorWindow?.SetStatus("翻译失败");
            StatusBarLeftText.Text="字幕翻译失败 · "+ex.Message;
        }
    }

    private readonly List<DisplayedTranslation> _recentCaptions=[];
    private void OpenCaption(DisplayedTranslation entry)
    {
        if(_monitorWindow==null)return;
        var text=entry.Lookup.SourceText;
        CaptionDetailWindow().ShowTextResult(text,"字幕详情",false,
            _lastMonitorPixels.Left+_lastMonitorPixels.Width*.5,_lastMonitorPixels.Top,existing:entry);
    }

    // The regular popup may still own a screenshot or a pinned selection.
    private PopupOverlayWindow CaptionDetailWindow()=>
        _popupWindow is {IsVisible:true,IsPinned:true} or {IsRecognizing:true}
            ?EnsureMonitorPopup():EnsurePopup(InputKind.Subtitle,_monitorApp);

    private SubtitleBarWindow EnsureSubtitleBar()
    {
        if(_subtitleBar!=null)return _subtitleBar;
        _subtitleBar = new SubtitleBarWindow(
            onReOcr: RequestCurrentCaption,
            onExpandPopup: () =>
            {
                if (string.IsNullOrWhiteSpace(_lastMonitorOcrText)) return;
                if(_recentCaptions.FirstOrDefault() is {} ready && ready.Lookup.SourceText==_lastMonitorOcrText)
                {
                    OpenCaption(ready);
                    return;
                }
                CaptionDetailWindow().ShowTextResult(
                    _lastMonitorOcrText,
                    "字幕详情",
                    _settings.LocalLlmPreviewEnabled,
                    _lastMonitorPixels.Left + _lastMonitorPixels.Width * 0.5,
                    _lastMonitorPixels.Top,
                    null,
                    _lastMonitorLayout,lookupOnly:true);
            },
            onStopMonitor: StopMonitorSession);
        _subtitleBar.Closed+=(sender,_)=>{
            if(!ReferenceEquals(sender,_subtitleBar))return;
            _subtitleBar=null;
            if(_monitorWindow!=null)StopMonitorSession();
        };
        _subtitleBar.SubtitleOptions.Click+=SubtitleLanguage_Click;
        _subtitleBar.TriggerButton.Click+=ShowTriggerMenu;
        RefreshTriggerControls();
        return _subtitleBar;
    }

    // Automatic subtitle frames must never replace a selection, a pinned translation or a pending screenshot.
    private PopupOverlayWindow? _monitorPopup;
    private PopupOverlayWindow EnsureMonitorPopup()
    {
        if(_monitorPopup==null)
        {
            var popup=new PopupOverlayWindow(_dict,_settings,SaveVocabItem,StartSnipFlow,
                RequestCurrentCaption,
                (mode,text,display)=>RecordHistory(mode,text,display,_monitorPopup!.CurrentSource,_monitorPopup.CurrentTarget))
                {Saved=IsSaved,PickModel=PickModel,SubtitleInput=true,StopMonitor=StopMonitorSession,
                 CaptionStatus=status=>{
                     if(_monitorWindow==null || _settings.UseImmersiveSubtitleBar)return;
                     _monitorWindow.SetStatus(status);
                     if(!_monitorWindow.Blocked)SetGamePreview(_lastMonitorOcrText,status=="监控中"?_monitorPopup?.TranslationOutputText.Text??"":"");
                 }};
            popup.Closed+=(_,_)=>{
                _monitorPopup=null;
                if(_monitorWindow!=null && !_settings.UseImmersiveSubtitleBar)StopMonitorSession();
            };
            _monitorPopup=popup;
        }
        _monitorPopup.Captions=_monitorSession?.Captions;
        _monitorPopup.SourceApp=_monitorApp;
        _monitorPopup.ActiveScene=MonitorPolicy.Id;
        return _monitorPopup;
    }

    private PopupOverlayWindow EnsurePopup(InputKind kind = InputKind.Typed,string? app = null)
    {
        if(kind!=InputKind.Screenshot)_snipOcrCts?.Cancel();
        if (_popupWindow is null)
        {
            _popupWindow = new PopupOverlayWindow(
                _dict,
                _settings,
                onSaveVocab: SaveVocabItem,
                onRequestResnip: StartSnipFlow,
                onRequestReOcr: ReOcrLastSnipFlow,
                onHistoryRecord: (mode,text,display)=>RecordHistory(mode,text,display,_popupWindow!.CurrentSource,_popupWindow.CurrentTarget));
            _popupWindow.Saved=IsSaved;
            _popupWindow.Interrupted=CaptureInterrupted;
            _popupWindow.Closed+=(sender,_)=>{if(ReferenceEquals(sender,_popupWindow))_popupWindow=null;};
            _popupWindow.CaptureResult=MirrorCapture;
            _popupWindow.PickModel=PickModel;
            _popupWindow.CancelPendingCapture=()=>{
                _snipOcrCts?.Cancel();
                StatusBarLeftText.Text="已取消截图识别";
            };
        }
        if (_popupWindow.SourceApp != app)
        {
            _popupWindow.CancelRefinement(notify:false);
            _session.Context.Clear();
            _popupWindow.SourceApp=app;
        }

        _popupWindow.SubtitleInput=kind==InputKind.Subtitle;
        _popupWindow.ActiveScene = ScenePolicy.Resolve(_settings,kind,app).Id;
        return _popupWindow;
    }

    private SelectionPillWindow EnsureSelectionPill()
    {
        if(_selectionPill==null)
        {
            _selectionPill=new SelectionPillWindow();
            _selectionPill.Closed+=(sender,_)=>{if(ReferenceEquals(sender,_selectionPill))_selectionPill=null;};
        }
        return _selectionPill;
    }

    private Point GetCursorPixels()
    {
        Win32Interop.GetCursorPos(out var nativePt);
        return new Point(nativePt.X, nativePt.Y);
    }
}
