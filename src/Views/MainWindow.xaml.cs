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

public partial class MainWindow : Window
{

    private readonly OfflineDictionaryService _dict = new();
    private readonly OfflineOcrService _ocr = new();
    private readonly OfflineOcrService _monitorOcr = new();
    private readonly VocabStorageService _vocabStorage;
    private readonly SettingsStorageService _settingsStorage;
    private readonly ObservableCollection<VocabItem> _vocabItems = [];
    private readonly ObservableCollection<HistoryItem> _historyItems = [];
    private readonly ICollectionView _vocabView,_historyView;
    private readonly AppSettings _settings;

    private readonly DispatcherTimer _inputDebounceTimer;
    private readonly DispatcherTimer _copyResetTimer;
    private PopupOverlayWindow? _popupWindow;
    private SubtitleBarWindow? _subtitleBar;
    private SelectionPillWindow? _selectionPill;
    private MonitorFrameWindow? _monitorWindow;
    private MouseSelectionHookService? _mouseHook;
    private TrayService? _trayService;
    private HwndSource? _hwndSource;
    private string _selectionHotkeyLabel = "Alt+Q";
    private SnipResult? _lastSnipResult;
    private Rect _lastMonitorPixels;
    private OcrLayoutMode _lastMonitorLayout = OcrLayoutMode.Horizontal;
    private bool _hasShownTrayBalloon;

    private string _lastClipboardText = string.Empty;
    private string _lastMonitorOcrText = string.Empty;
    private bool _suppressClipboardEvent;
    private bool _clipboardListenerAdded;
    private bool _isCapturingSelection;
    private bool _isSnipDialogOpen;
    private bool _isExplicitExit;
    private bool _isInitializingUi = true;
    private readonly TranslationSessionController _session = new();
    private readonly ReadingSessionController _reading = new();
    private CancellationTokenSource? _snipOcrCts;
    private TokenSegment? _selectedMainToken;
    private TokenSegment? _lockedMainToken;
    private readonly TokenChipController _chips = new();

    private readonly bool _preview;
    public MainWindow(bool preview = false)
    {
        _preview=preview;
        _vocabStorage = preview ? new VocabStorageService(Path.Combine(AppPaths.LocalAppDataDir,"vocab.json")) : new();
        _settingsStorage = new SettingsStorageService();
        InitializeComponent();
        InitNotices();
        CacheSize.Maximum=StorageManager.MaxCacheMb;
        CacheSize.Minimum=StorageManager.MinCacheMb;
        SpeechHighlighter.Attach(this, MainInputBox, MainTranslationText);

        _settings = preview ? new AppSettings { ReduceMotion = true } : _settingsStorage.Load();
        if ((preview || (_settingsStorage.LoadIssue==null && !File.Exists(AppPaths.SettingsPath))) && File.Exists(LocalEngine.Executable))
        {
            _settings.UseBundledModel = true;
            _settings.LocalLlmEnabled = !preview && File.Exists(LocalEngine.ResolveModel(_settings,Scene.Auto));
        }
        Appearance.Apply(_settings);
        SystemEvents.UserPreferenceChanged += OnPreferenceChanged;
        Closed += (_,_) => { _expansion?.Cancel(); _resourceCheck?.Cancel(); SystemEvents.UserPreferenceChanged -= OnPreferenceChanged; };
        _session.Target = _settings.DefaultZhTarget;

        VocabListBox.SelectionChanged+=(_,_)=>SpeakSelected.IsEnabled=RemoveSelected.IsEnabled=VocabListBox.SelectedItem is VocabItem;
        VocabListBox.ItemsSource = _vocabItems;
        if (!preview) foreach (var item in _vocabStorage.Load())
            _vocabItems.Add(item);
        _vocabView = CollectionViewSource.GetDefaultView(_vocabItems);
        _vocabView.Filter = FilterVocabItem;
        VocabListBox.ItemsSource = _vocabView;
        _historyView=CollectionViewSource.GetDefaultView(_historyItems);
        _historyView.Filter=FilterHistoryItem;
        HistoryListBox.ItemsSource=_historyView;
        _historyView.CollectionChanged+=(_,_)=>RefreshLibraryState();
        _vocabView.CollectionChanged+=(_,_)=>RefreshLibraryState();
        _vocabUndoTimer.Tick+=(_,_)=>ForgetRemovedWord();
        RefreshVocabHeader();

        // Optimization #4: 100ms input debounce so long paragraphs never stall UI typing/pasting
        _clearUndoTimer.Tick+=(_,_)=>ForgetClearedText();
        _inputDebounceTimer = new DispatcherTimer { Interval = UiTiming.InputDelay };
        _inputDebounceTimer.Tick += (_, _) =>
        {
            _inputDebounceTimer.Stop();
            RenderMainTranslation(MainInputBox.Text);
        };

        _copyResetTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _copyResetTimer.Tick += (_, _) =>
        {
            _copyResetTimer.Stop();
            MainCopyIcon.Visibility = Visibility.Visible;
            MainCopyFeedback.Visibility = Visibility.Collapsed;
        };

        // Optimization #1: Pure Win32 Shell_NotifyIcon tray host (0 WinForms RAM)
        if (!preview) _trayService = new TrayService(
            onShowMain: () => Dispatcher.Invoke(RestoreFromTray),
            onSnipOcr: () => Dispatcher.Invoke(StartSnipFlow),
            onToggleMonitor: () => Dispatcher.Invoke(ToggleMonitorFlow),
            onExit: () => Dispatcher.Invoke(ExitApplication),
            togglePause: () => Dispatcher.Invoke(()=>GamePause_Click(this,new RoutedEventArgs())));

        ApplySettingsToUi();
        InitShortcuts();
        FilterSettings();
        InitScenes();
        HomeView.SizeChanged+=(_,_)=>RefreshReadingLayout();
        RefreshHomeControls();
        if(!preview)
        {
            var runtime=new DispatcherTimer{Interval=TimeSpan.FromSeconds(1)};
            runtime.Tick+=(_,_)=>RefreshRuntime();
            void SyncRuntime()
            {
                runtime.IsEnabled=HomeView.IsVisible && WindowState!=WindowState.Minimized;
                if(runtime.IsEnabled)RefreshRuntime();
            }
            HomeView.IsVisibleChanged+=(_,_)=>SyncRuntime();
            StateChanged+=(_,_)=>SyncRuntime();
            Closed+=(_,_)=>runtime.Stop();
        }
        InitDocuments();
        InitStorage(preview);
        RefreshDictStatsDisplay();

        SpeechService.SpeakingStateChanged += OnSpeakingStateChanged;

        PreviewKeyDown += (_, e) =>
        {
            if(e.Key==Key.ImeProcessed)return;
            if(GuideLayer.Visibility==Visibility.Visible)
            {
                if(e.Key==Key.Escape){e.Handled=true;SkipGuide_Click(this,e);}
                return;
            }
            if(_recording!=null){RecordShortcut(e);return;}
            if(_currentTab is 1 or 2)
            {
                var query=_currentTab==1?HistorySearchBox:VocabSearchBox;
                var list=_currentTab==1?HistoryListBox:VocabListBox;
                if(e.Key==Key.Escape && query.Text.Length>0)
                {
                    e.Handled=true;
                    query.Clear();
                    query.Focus();
                    return;
                }
                if((list.IsKeyboardFocusWithin || query.IsKeyboardFocusWithin) && EtherShortcuts.Hit(_settings,EtherShortcuts.Submit,e))
                {
                    e.Handled=true;
                    if(!e.IsRepeat && list.HasItems)OpenLibraryItem(list.SelectedItem??list.Items[0]);
                    return;
                }
            }
            if(e.Key==Key.Escape && SettingsView.IsVisible && PreferenceQuery.Text.Length>0)
            {
                e.Handled=true;PreferenceQuery.Clear();return;
            }
            if(e.Key==Key.Escape && _readingFocus && TranslationWorkspace.IsVisible)
            {
                e.Handled=true;FocusReading_Click(this,e);return;
            }
            if(HomeView.IsVisible && EtherShortcuts.Get(_settings,EtherShortcuts.Read).Matches(e))
            {
                e.Handled=true;
                if(!e.IsRepeat)ReadCurrent_Click(this,e);
                return;
            }
            if(EtherShortcuts.Get(_settings,EtherShortcuts.Retry).Matches(e) && TranslationWorkspace.IsVisible)
            {
                e.Handled=true;
                if(!e.IsRepeat)RetryHome_Click(this,e);
                return;
            }
            bool Hit(string id)=>EtherShortcuts.Hit(_settings,id,e);
            if(HomeView.IsVisible && (Hit(EtherShortcuts.OpenFile) || Hit(EtherShortcuts.PastePicture)))
            {
                e.Handled=true;
                if(!e.IsRepeat)
                {
                    if(Hit(EtherShortcuts.OpenFile))OpenDocument_Click(this,e);
                    else PasteImage_Click(this,e);
                }
                return;
            }
            int? zoom=Hit(EtherShortcuts.ZoomIn)?_settings.InterfacePercent+InterfaceScale.Step:
                Hit(EtherShortcuts.ZoomOut)?_settings.InterfacePercent-InterfaceScale.Step:
                Hit(EtherShortcuts.ZoomReset)?InterfaceScale.Default:null;
            if(zoom.HasValue){ChangeZoom(zoom.Value);e.Handled=true;return;}
            if (Hit(EtherShortcuts.Minimize) && !_isSnipDialogOpen &&
                !LlmEndpointBox.IsKeyboardFocusWithin && !LlmModelBox.IsKeyboardFocusWithin)
            {
                e.Handled = true;
                MinimizeToTray();
            }
        };

        MainInputBox.PreviewKeyDown += (_, e) =>
        {
            if(e.Key==Key.ImeProcessed || GuideLayer.Visibility==Visibility.Visible)return;
            if (EtherShortcuts.Hit(_settings,EtherShortcuts.Submit,e))
            {
                e.Handled = true;
                _inputDebounceTimer.Stop();
                if(!e.IsRepeat)RenderMainTranslation(MainInputBox.Text,submit:true);
            }
        };

        MainTokensPanel.MouseLeave += (_, _) =>
        {
            if (_lockedMainToken is not null && _selectedMainToken != _lockedMainToken)
                InspectMainToken(_lockedMainToken);
        };

        if (preview) return;
        DpiChanged+=(_,_)=>Dispatcher.InvokeAsync(FitMainToDisplay,DispatcherPriority.Loaded);
        Loaded += (_, _) =>
        {
            FitMainToDisplay();
            if((_settingsStorage.LoadIssue??_vocabStorage.LoadIssue) is {} issue)StatusBarLeftText.Text=issue;
            if (!_settings.GuideCompleted) Guide_Click(this,new RoutedEventArgs());
            _inputDebounceTimer.Stop();
            RenderMainTranslation(MainInputBox.Text);
            AnimateWindowEntry();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        _hwndSource = HwndSource.FromHwnd(handle);
        if (_hwndSource?.CompositionTarget is not null)
            _hwndSource.CompositionTarget.BackgroundColor = Colors.Transparent;
        Win32Interop.EnableWin11AcrylicGlass(handle);

        // Off-screen frame checks must never register real shortcuts or listen
        // to the desktop clipboard and mouse.
        if(_preview)return;
        _hwndSource?.AddHook(WndProc);
        RegisterGlobalHotkeys(handle);

        // Optimization #2: Native Win32 AddClipboardFormatListener (0% idle polling CPU)
        _clipboardListenerAdded = Win32Interop.AddClipboardFormatListener(handle);

        _mouseHook = new MouseSelectionHookService(Dispatcher, () => _isSnipDialogOpen || _isCapturingSelection);
        _mouseHook.SelectionGestureDetected += (px, py) => _ = HandleMouseSelectionGestureAsync(px, py);
        _mouseHook.OutsideInteractionDetected += () => _selectionPill?.Dismiss();
        SyncMouseHookState();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_preview && !_isExplicitExit)
        {
            e.Cancel = true;
            // Complete shutdown outside the native WM_CLOSE callback.
            if (_settings.CloseToTray) MinimizeToTray();
            else Dispatcher.BeginInvoke(ExitApplication, DispatcherPriority.Normal);
            return;
        }
        base.OnClosing(e);
    }

    // A post-update relaunch may start in the background. The first-run guide, a
    // damaged profile or an unavailable notification area must stay recoverable.
    internal bool StartInTray()
    {
        if(_trayService?.Available!=true || !_settings.GuideCompleted || _settingsStorage.LoadIssue!=null)return false;
        new WindowInteropHelper(this).EnsureHandle();
        _hasShownTrayBalloon=true;
        return true;
    }

    public void WakeFromSingleInstance() => RestoreFromTray();

    private void SyncMouseHookState()
    {
        UpdateSelectionTileVisualState();
        if (_mouseHook is null) return;
        if (_settings.MouseSelectionEnabled)
            _mouseHook.Start();
        else
        {
            _mouseHook.Stop();
            _selectionPill?.Dismiss();
        }
    }

    private void UpdateSelectionTileVisualState()
    {
        SelectionHotkeyLabel.Text = _selectionHotkeyLabel switch
        {
            "冲突" => "手动划词快捷键冲突，请在设置中修改",
            "未设置" => "可在设置中绑定手动划词快捷键",
            _ => $"选中文字后按 {_selectionHotkeyLabel} 立即翻译"
        };
        AutoSelection.ToolTip = _settings.MouseSelectionDirectPopup ? "选中文字后直接显示译文" : "选中文字时显示划词浮标";
    }

    private void UpdateLocalLlmBoxVisualState()
    {
        ShowEngineSummary();
        ModelCenter.Visibility = _settings.UseBundledModel ? Visibility.Visible : Visibility.Collapsed;
        LocalLlmConfigGrid.Visibility = _settings.UseBundledModel ? Visibility.Collapsed : Visibility.Visible;
        bool enabled = _settings.LocalLlmEnabled && !_settings.PrivacyMode;
        LocalLlmConfigGrid.IsEnabled = enabled;
        LocalLlmConfigGrid.Opacity = enabled ? 1.0 : 0.65;
        if (!_settings.UseBundledModel) RefreshLocalDraft();
    }

    private void RefreshDictStatsDisplay()
    {
        var s = _dict.Stats;
        if (s.HasSqliteDb)
        {
            DictStatsText.Text = $"日 {s.JpCount / 10000.0:F1}万 · 英 {s.EnCount / 10000.0:F1}万 · 中 {s.ZhCount / 10000.0:F1}万 · 自定义 {s.UserCount}";
        }
        else
        {
            DictStatsText.Text = $"核心内置 {s.JpCount} 词 · 自定义 {s.UserCount}（未构建完整库）";
        }
    }

    private void AnimateWindowEntry()
    {
        if(Appearance.MotionEnabled)
            BrandMark.BeginAnimation(OpacityProperty,new DoubleAnimation(0,1,Appearance.Motion(MotionTime.FadeIn))
                {FillBehavior=FillBehavior.Stop});
    }

    private void TriggerSnip_Click(object sender, RoutedEventArgs e) => StartSnipFlow();
    private void TriggerMonitor_Click(object sender, RoutedEventArgs e) => ToggleMonitorFlow();

    private void PopOutCurrent_Click(object sender, RoutedEventArgs e)
    {
        if(CurrentTranslation() is not {} snapshot)return;
        // The screenshot/selection popup may still own an in-flight request.
        if(_mirrorActive && _popupWindow is {IsVisible:true}){_popupWindow.Activate();return;}
        var anchor = PointToScreen(new Point(ActualWidth - 1,30));
        EnsurePopup().ShowTextResult(MainInputBox.Text,"查词",_settings.LocalLlmPreviewEnabled,
            anchor.X,anchor.Y,existing:snapshot);
    }

    private void CopyMainOutput_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string output=MainTranslationText.Text;
            if(!MainCopyBtn.IsEnabled || string.IsNullOrWhiteSpace(output))return;
            if(!TrySetClipboardText(output))
            {
                NotifyUser("剪贴板正忙，请重试","重新复制",()=>
                {
                    if(MainCopyBtn.IsEnabled && MainTranslationText.Text==output)CopyMainOutput_Click(this,new RoutedEventArgs());
                    else NotifyUser("译文已更新，请重新选择要复制的内容。");
                });
                return;
            }
            MainCopyIcon.Visibility = Visibility.Collapsed;
            MainCopyFeedback.Visibility = Visibility.Visible;
            _copyResetTimer.Stop();
            _copyResetTimer.Start();
            NotifyUser("已复制译文");
        }
        catch { }
    }

    private readonly DispatcherTimer _clearUndoTimer=new(){Interval=TimeSpan.FromSeconds(8)};
    private (string Text,DisplayedTranslation? Result,int Start,int Length,Scene? Scene,SourceLanguage? ReplaySource)? _cleared;
    private void ForgetClearedText()
    {
        _clearUndoTimer.Stop();
        _cleared=null;
        ClearHome.Content="清空";
        ClearHome.IsEnabled=MainInputBox.Text.Length>0;
    }

    private void ClearInput_Click(object sender,RoutedEventArgs e)
    {
        if(_cleared is {} old && MainInputBox.Text.Length==0 && !_settings.PrivacyMode)
        {
            MainInputBox.Text=old.Text;
            MainInputBox.Select(old.Start,old.Length);
            _capturedScene=old.Scene;
            _replaySource=old.ReplaySource;
            if(old.Result is {} shown)
            {
                _session.Accept(shown.Lookup);
                RenderMainTranslation(old.Text,(shown.Lookup,shown.Output));
                MainDirectionText.Content=shown.Direction;
                HomeStatus="已恢复原文和译文";
            }
            else RenderMainTranslation(old.Text,dictionaryOnly:true);
        }
        else
        {
            var prior=(MainInputBox.Text,CurrentTranslation(),MainInputBox.SelectionStart,MainInputBox.SelectionLength,_capturedScene,_replaySource);
            MainInputBox.Clear();
            if(!_settings.PrivacyMode && !string.IsNullOrWhiteSpace(prior.Text))
            {
                _cleared=prior;
                ClearHome.Content="撤销清空";
                ClearHome.IsEnabled=true;
                _clearUndoTimer.Start();
            }
        }
        MainInputBox.Focus();
    }

    private void DemoRpg_Click(object sender, RoutedEventArgs e) => MainInputBox.Text = "勇者が魔王を倒した！経験値を獲得した。";
    private void DemoManga_Click(object sender, RoutedEventArgs e) => MainInputBox.Text = "そんな無茶な……お前、本気で言ってるのか！？";
    private void DemoEn_Click(object sender, RoutedEventArgs e) => MainInputBox.Text = "The adventurers were running toward the ancient castle!";
    private void DemoZh2Jp_Click(object sender, RoutedEventArgs e) => MainInputBox.Text = "冒险";

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private WindowState _restoreState = WindowState.Normal;
    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if(WindowState!=WindowState.Minimized)_restoreState=WindowState;
    }
    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) => WindowState=WindowState.Minimized;

    private void ClosePreference_Changed(object sender, RoutedEventArgs e)
    {
        CloseWindow.ToolTip=CloseToTrayCheck.IsChecked==true?"收进托盘，后台继续运行":"退出以太并停止字幕";
        if(_isInitializingUi)return;
        _settings.CloseToTray=CloseToTrayCheck.IsChecked==true;
        _settingsStorage.Save(_settings);
        StatusBarLeftText.Text=_settings.CloseToTray?"关闭后可从托盘找回窗口":"关闭主窗口将退出以太";
    }

    private void MinimizeToTray()
    {
        if(!IsVisible)return;
        if(_trayService is {Available:false})
        {
            StatusBarLeftText.Text="托盘暂不可用，已最小化到任务栏";
            WindowState=WindowState.Minimized;
            return;
        }
        // Active OCR and readers share this process. Trimming it here evicts
        // their working pages and forces them back in during the next caption.
        Hide();
        if (!_hasShownTrayBalloon)
        {
            _hasShownTrayBalloon = true;
            _trayService?.ShowBalloon("以太 Ether 已收进右下角托盘", HotkeyStatusText.Text);
        }
    }

    private void RestoreFromTray()
    {
        if(_isExplicitExit || _isSnipDialogOpen)return;
        bool returning=!IsVisible || WindowState==WindowState.Minimized;
        if(!IsVisible)Show();
        if(WindowState==WindowState.Minimized)WindowState=_restoreState;
        Activate();
        if(returning){FitMainToDisplay();AnimateWindowEntry();}
    }

    private void CloseApp_Click(object sender, RoutedEventArgs e)
    {
        if(_settings.CloseToTray)MinimizeToTray();
        else ExitApplication();
    }

    private void ExplicitExit_Click(object sender, RoutedEventArgs e) => ExitApplication();

    private void ExitApplication()
    {
        if(_isExplicitExit)return;
        if(_installation!=null || _expansion!=null)
        {
            _expansion?.Cancel();
            _installation?.Cancel();
            StatusBarLeftText.Text="正在取消安装并清理临时文件…";
            _exitAfterInstall=true;
            return;
        }
        ForgetClearedText();
        ForgetRemovedWord();
        FlushHistory();
        _isExplicitExit = true;
        _settingsStorage.Save(_settings);

        _inputDebounceTimer.Stop();
        _copyResetTimer.Stop();
        _snipOcrCts?.Cancel();
        _snipOcrCts?.Dispose();
        _snipOcrCts=null;
        _session.Dispose();

        _mouseHook?.Dispose();
        _mouseHook = null;
        _selectionPill?.Close();
        _subtitleBar?.Close();
        StopMonitorSession();
        _popupWindow?.Close();
        _monitorPopup?.Close();

        if (_hwndSource is not null)
        {
            var handle = _hwndSource.Handle;
            if (_clipboardListenerAdded)
                Win32Interop.RemoveClipboardFormatListener(handle);
            foreach(var id in _registered.Values)Win32Interop.UnregisterHotKey(handle,id);
            _hwndSource.RemoveHook(WndProc);
        }

        SpeechService.SpeakingStateChanged -= OnSpeakingStateChanged;
        SpeechService.StopAllAudio();
        _monitorOcr.Dispose();
        _ocr.Dispose();
        _trayService?.Dispose();
        _trayService = null;
        System.Windows.Application.Current.Shutdown();
    }
    private void Study_Click(object sender,RoutedEventArgs e)
    {
        var selected = _selectedMainToken;
        var window=new StudyWindow(_dict,selected?.Entry?.Headword ?? selected?.Surface ?? "",selected?.Entry?.Language,_settings) { Owner=this };
        window.ShowDialog();
    }
}
