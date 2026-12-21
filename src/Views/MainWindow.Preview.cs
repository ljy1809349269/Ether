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
    internal void RenderPreview(string directory)
    {
        if (!SceneBar.Children.OfType<RadioButton>().Select(b => (Scene)b.Tag)
                .SequenceEqual(new[] { Scene.Auto, Scene.Game, Scene.Manga }))
            throw new InvalidOperationException("首页模式异常");
        _homeSource=SourceLanguage.Japanese;
        RenderMainTranslation("東京");
        if(_mainLanguage!=SourceLanguage.Japanese)throw new InvalidOperationException("手动指定日语失败");
        _homeSource=SourceLanguage.Auto;
        _homeChinese=true;
        if(HomeHint("明日")!=SourceLanguage.Japanese || HomeHint("Water")!=SourceLanguage.English)
            throw new InvalidOperationException("翻译到中文失败");
        _homeChinese=false;
        var online=NewMenu(HomeModel);
        AddOnlineChoices(online,()=>{});
        var entries=online.Items.OfType<MenuItem>().Select(i=>i.Header.ToString()).ToList();
        if(entries.Count(x=>x?.StartsWith("Gemini ")==true)!=3 ||
           !entries.Any(x=>x?.StartsWith("GLM-4.7-Flash")==true) || !entries.Contains("配置自定义 API…"))
            throw new InvalidOperationException("翻译页模型分组异常");
        var prior=(_settings.GeminiEnabled,_settings.GeminiTier,_settings.LocalLlmEnabled,_settings.UseBundledModel);
        _settings.GeminiEnabled=_settings.LocalLlmEnabled=_settings.UseBundledModel=true;
        foreach(var (tier,title) in new[]{("carbon","Gemini 4 Carbon"),("hydrogen","Gemini 4 Hydrogen"),("lite","Gemini 3.1 Flash-Lite")})
        {
            _settings.GeminiTier=tier;
            var menu=NewMenu(HomeModel);
            AddOnlineChoices(menu,()=>{});
            var selected=menu.Items.OfType<MenuItem>().Single(x=>x.IsChecked);
            if(selected.Header?.ToString()?.StartsWith(title)!=true)throw new InvalidOperationException("Gemini 选中项不一致");
        }
        (_settings.GeminiEnabled,_settings.GeminiTier,_settings.LocalLlmEnabled,_settings.UseBundledModel)=prior;
        var options=NewMenu(SubDirection);
        AddSubtitleOptions(options);
        if(options.Items.OfType<MenuItem>().Count(x=>x.IsChecked)!=1)
            throw new InvalidOperationException("字幕方向选中状态异常");
        foreach(var button in new[]{SubMode,SubSize,SubBalance})
        {
            var choices=NewMenu(button);
            AddViewOptions(choices,button);
            if(choices.Items.Count<3 || choices.Items.OfType<MenuItem>().Count(x=>x.IsChecked)!=1)
                throw new InvalidOperationException("字幕选项异常");
        }
        SpaceText.Text="语音 0 MB    翻译 0 MB    历史 0 MB\n可清理 0 MB";
        ProfilePath.Text="便携 · userdata";
        MainInputBox.Text = "勇者が魔王を倒した！経験値を獲得した。";
        _inputDebounceTimer.Stop();
        RenderMainTranslation(MainInputBox.Text);
        var popup=new PopupOverlayWindow(_dict,_settings,_=>{},()=>{},()=>{},(_,_,_)=>{});
        foreach (var theme in new[] { "Dark", "Light" })
        {
            _settings.InterfacePercent=theme=="Light"?InterfaceScale.Max:InterfaceScale.Min;
            _settings.Theme = theme;
            _settings.Accent=theme=="Light"?"Mint":"Blue";
            ApplySettingsToUi();
            Appearance.Apply(_settings);
            foreach (var tab in new[] { "home-empty", "home", "home-long", "keys", "keys-main", "keys-reader", "keys-other", "settings", "subtitle", "storage", "models", "resources", "custom-api", "style", "speech", "guide", "hardware", "tutorial" })
            {
                if(tab=="subtitle")_settings.CaptionTrigger=theme=="Dark"?SubtitleTrigger.Stable:SubtitleTrigger.Manual;
                else _settings.CaptionTrigger=SubtitleTrigger.Realtime;
                RefreshTriggerControls();
                if(tab=="home-empty")
                {
                    MainInputBox.Clear();
                    _inputDebounceTimer.Stop();
                    _settings.LocalLlmEnabled=true;
                    RenderMainTranslation("");
                    if(!HomeModel.IsEnabled || !HomeSource.IsEnabled || !HomeTarget.IsEnabled ||
                        RetryHome.Visibility!=Visibility.Collapsed)throw new InvalidOperationException("空白首页控件异常");
                    _settings.LocalLlmEnabled=false;
                }
                if (tab is "home" or "home-long")
                {
                    _session.Target = ChineseTargetLanguage.English;
                    MainInputBox.Text = tab == "home" ? "勇者が魔王を倒した！経験値を獲得した。" :
                        string.Concat(Enumerable.Repeat("你这个养成总结界面建议使用方案一。人物和背景的颜色需要更加自然，文字应该保持清晰，方便用户阅读。请检查每一个按钮的位置和大小。", 3));
                    _inputDebounceTimer.Stop();
                    RenderMainTranslation(MainInputBox.Text);
                }
                if (tab is "guide" or "hardware" or "tutorial")
                {
                    Guide_Click(this,new RoutedEventArgs());
                    _guidePage = tab == "guide" ? 0 : tab == "hardware" ? 1 : 2;
                    ShowGuidePage();
                }
                else GuideLayer.Visibility = Visibility.Collapsed;
                if(tab.StartsWith("keys"))
                {
                    var group=tab switch{"keys-main"=>"主窗口","keys-reader"=>"阅读器","keys-other"=>"其他窗口",_=>"常用"};
                    KeyGroups.Children.OfType<RadioButton>().Single(t=>Equals(t.Content,group)).IsChecked=true;
                }
                bool settingsTab = tab.StartsWith("keys") || tab is "settings" or "subtitle" or "models" or "resources" or "custom-api" or "storage" or "style" or "speech";
                HomeView.Visibility = !settingsTab ? Visibility.Visible : Visibility.Collapsed;
                SettingsView.Visibility = settingsTab ? Visibility.Visible : Visibility.Collapsed;
                _currentTab=settingsTab ? 3 : 0;
                StatusBarLeftText.Text=settingsTab?"搜索设置或选择分类":_homeStatus;
                if(settingsTab)
                {
                    SelectSettingsGroup(tab.StartsWith("keys")?"keys":tab switch
                    {
                        "models" or "resources" or "custom-api"=>"model","storage"=>"storage","speech"=>"voice",
                        "style"=>"terms","subtitle"=>"caption",_=>"top"
                    });
                    ResourcePanel.Visibility=tab=="resources"?Visibility.Visible:Visibility.Collapsed;
                    if(tab=="resources")RenderResources(OfflineModules.InspectAsync(AppPaths.DataDir,false,default,includeModels:true).GetAwaiter().GetResult());
                    CheckStaticContent(SettingsView);
                    CheckStaticContent(SettingsScroll);
                    CustomPanel.IsExpanded=tab=="custom-api";
                }
                RootChrome.Measure(new Size(Width,Height));
                RootChrome.Arrange(new Rect(0,0,Width,Height));
                RootChrome.UpdateLayout();
                PositionNav(false);
                PositionScene(false);
                RootChrome.UpdateLayout();
                if (settingsTab)
                {
                    FrameworkElement anchor = tab.StartsWith("keys")?KeysHeading:tab=="subtitle"?ImmersiveSubtitleCheck:tab=="resources"?ResourceHeader:tab == "models" ? EngineGroup : tab=="custom-api"?CustomCard: tab=="speech" ? SpeechHeading : tab=="style" ? LanguageStyleHeading : StorageHeading;
                    var y = anchor.TranslatePoint(new Point(0,0),SettingsScroll).Y + SettingsScroll.VerticalOffset;
                    SettingsScroll.ScrollToVerticalOffset(tab == "settings" ? 0 : y-8);
                    RootChrome.UpdateLayout();
                }
                var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Width,(int)Height,96,96,PixelFormats.Pbgra32);
                bmp.Render(RootChrome);
                var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
                png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                using var file = File.Create(Path.Combine(directory,$"{theme}-{tab}.png"));
                png.Save(file);
                if (tab == "home-long")
                {
                    int CountChips() => MainTokensPanel.Children.OfType<Border>().Count(b => b.Tag is bool);
                    if (TokenToggle.Visibility != Visibility.Visible || CountChips() != CollapsedWordCount)
                        throw new InvalidOperationException("初始词块折叠失败");
                    if(MainTokensScroll.Visibility!=Visibility.Collapsed)
                        throw new InvalidOperationException("长文拆词应默认收起");
                    FocusReading.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if(QuickTools.Visibility!=Visibility.Collapsed || StudyHeader.Visibility!=Visibility.Collapsed)
                        throw new InvalidOperationException("专注阅读仍显示工具栏");
                    CaptureLayout("focus",Width,Height);
                    FocusReading.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    StudyToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if(QuickTools.Visibility!=Visibility.Visible || MainTokensScroll.Visibility!=Visibility.Visible)
                        throw new InvalidOperationException("拆词未能恢复");
                    var font=_settings.ReadingSize;
                    _settings.ReadingSize=21;
                    Appearance.Apply(_settings);
                    var factor=_settings.InterfacePercent/100d;
                    CaptureLayout("compact",500*factor,470*factor);
                    if(MainCopyBtn.ActualWidth<20 || MainReadTransBtn.ActualWidth<50 || MainDirectionText.ActualWidth<40)
                        throw new InvalidOperationException("紧凑布局译文操作栏被截断");
                    if(MainTokensScroll.ActualHeight<24 || MainTranslationScroll.ActualHeight<30 ||
                        HomeInspector.TranslatePoint(new Point(0,HomeInspector.ActualHeight),InterfaceRoot).Y>
                        StatusBarLeftText.TranslatePoint(new Point(),InterfaceRoot).Y+1)
                        throw new InvalidOperationException($"紧凑布局遮挡 {MainTokensScroll.ActualHeight} / {MainTranslationScroll.ActualHeight}");
                    _settings.ReadingSize=font;
                    Appearance.Apply(_settings);
                    CaptureLayout("expanded",Width,Height);
                    var first = MainTokensPanel.Children.OfType<Border>().First();
                    var locked = _lockedMainToken;
                    var hover = MainTokensPanel.Children.OfType<Border>().First(b => b.Tag is bool && b != first);
                    hover.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = MouseEnterEvent });
                    if (!hover.RenderTransform.Value.IsIdentity || hover.BorderBrush != FindResource("IosBlueBrush"))
                        throw new InvalidOperationException("词块悬停样式错误");
                    hover.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = MouseLeaveEvent });
                    TokenToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    RootChrome.UpdateLayout();
                    if (CountChips() != _tokenResult!.Tokens.Count(t => !t.IsPunctuationOrSpace) ||
                        !ReferenceEquals(locked, _lockedMainToken) || !first.RenderTransform.Value.IsIdentity)
                        throw new InvalidOperationException("展开词块失败");
                    TokenToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    RootChrome.UpdateLayout();
                    if (CountChips() != CollapsedWordCount || !ReferenceEquals(locked, _lockedMainToken))
                        throw new InvalidOperationException("收起词块失败");
                }
            }
            GuideLayer.Visibility=Visibility.Collapsed;
            // A page animation can disappear before the static preview gets saved.
            // Check page transforms and animation clocks immediately after switching.
            static void CheckStaticContent(FrameworkElement page)
            {
                if(page.Opacity!=1 || page.HasAnimatedProperties ||
                    !page.RenderTransform.Value.IsIdentity || page.RenderTransform.HasAnimatedProperties)
                    throw new InvalidOperationException("页签切换不应动画化正文 "+page.Name);
            }
            NavHistory_Click(this,new RoutedEventArgs());
            CheckStaticContent(HistoryView);
            CaptureLayout("history",Width,Height);
            _historyItems.Add(new HistoryItem{SourceText="日本",PreviewText="Japan",Source=SourceLanguage.Chinese,Target=ChineseTargetLanguage.English});
            _historyItems.Add(new HistoryItem{SourceText="日本",PreviewText="日本（にほん）",Source=SourceLanguage.Chinese,Target=ChineseTargetLanguage.Japanese});
            _historyItems.Add(new HistoryItem{SourceText="風が吹いている。",PreviewText="风正吹着。",SourceMode="截图",Source=SourceLanguage.Japanese});
            HistorySearchBox.Text="日本";
            HistoryListBox.SelectedIndex=0;
            CaptureLayout("history-results",Width,Height);
            if(_currentTab!=1 || HistoryListBox.Items.Count!=2)throw new InvalidOperationException("历史列表选择与搜索失败");
            HistorySearchBox.Text="japan";
            if(HistoryListBox.Items.Count!=1)throw new InvalidOperationException("译文搜索失败");
            HistorySearchBox.Text="截图";
            if(HistoryListBox.Items.Count!=1)throw new InvalidOperationException("来源搜索失败");
            static void ClearSearch(TextBox box)
            {
                var clear=(Button)box.Template.FindName("ClearQuery",box);
                clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if(box.Text.Length!=0)throw new InvalidOperationException("清除搜索失败");
            }
            ClearSearch(HistorySearchBox);
            _historyItems.Clear();
            NavVocab_Click(this,new RoutedEventArgs());
            CheckStaticContent(VocabView);
            CaptureLayout("vocab",Width,Height);
            _vocabItems.Add(new VocabItem{Headword="青空",Reading="あおぞら",Romaji="aozora",MeaningZh="蓝天，晴空"});
            _vocabItems.Add(new VocabItem{Headword="夜空",Reading="よぞら",Romaji="yozora",MeaningZh="夜空"});
            _vocabItems.Add(new VocabItem{Headword="風",Reading="かぜ",Romaji="kaze",MeaningZh="风"});
            RefreshVocabHeader();
            VocabSearchBox.Text="空";
            CaptureLayout("vocab-results",Width,Height);
            if(VisibleWords().Count!=2 || !VocabReadAllBtn.IsEnabled)throw new InvalidOperationException("生词筛选失败");
            VocabSearchBox.Text="AOZORA";
            if(VisibleWords().Single().Headword!="青空")throw new InvalidOperationException("罗马音筛选失败");
            VocabSearchBox.Text="none";
            if(VisibleWords().Count!=0 || VocabReadAllBtn.IsEnabled)throw new InvalidOperationException("生词空状态失败");
            ClearSearch(VocabSearchBox);
            _vocabItems.Clear();
            RefreshVocabHeader();
            NavHome_Click(this,new RoutedEventArgs());
            CheckStaticContent(HomeView);
            void CaptureLayout(string label,double w,double h)
            {
                RootChrome.Measure(new Size(w,h));
                RootChrome.Arrange(new Rect(0,0,w,h));
                RootChrome.UpdateLayout();
                RefreshReadingLayout();
                RootChrome.Measure(new Size(w,h));
                RootChrome.Arrange(new Rect(0,0,w,h));
                RootChrome.UpdateLayout();
                PositionNav(false);
                RootChrome.UpdateLayout();
                var image=new System.Windows.Media.Imaging.RenderTargetBitmap((int)w,(int)h,96,96,PixelFormats.Pbgra32);
                image.Render(RootChrome);
                var encoder=new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
                using var output=File.Create(Path.Combine(directory,$"{theme}-{label}.png"));
                encoder.Save(output);
            }
            var original=MainInputBox.Text;
            ShowTask(Scene.Game);
            PositionScene(false);
            CheckStaticContent(GameWorkspace);
            CaptureLayout("game",Width,Height);
            if(GameWorkspace.Visibility!=Visibility.Visible || TranslationWorkspace.Visibility!=Visibility.Collapsed)
                throw new InvalidOperationException("游戏面板切换失败");
            ShowTask(Scene.Manga);
            PositionScene(false);
            CheckStaticContent(BooksWorkspace);
            CaptureLayout("reader",Width,Height);
            if(BooksWorkspace.Visibility!=Visibility.Visible || GameWorkspace.Visibility!=Visibility.Collapsed)
                throw new InvalidOperationException("阅读面板切换失败");
            ShowTask(Scene.Auto);
            PositionScene(false);
            var glyphs=SceneBar.Children.OfType<RadioButton>().Select(b=>
                (b.Template.FindName("WorkspaceGlyph",b) as System.Windows.Shapes.Path)?.Data?.ToString()).ToArray();
            if(glyphs.Any(string.IsNullOrEmpty) || glyphs.Distinct().Count()!=3 || MainInputBox.Text!=original)
                throw new InvalidOperationException("工作区图标或原文保留异常");
            PreferenceQuery.Text="字幕 监控";
            if(CaptionGroup.Visibility!=Visibility.Visible || InputGroup.Visibility!=Visibility.Collapsed)
                throw new InvalidOperationException("字幕选项未独立显示");
            PreferenceQuery.Text="OCR";
            if(OcrGroup.Visibility!=Visibility.Visible || VoiceGroup.Visibility!=Visibility.Collapsed)
                throw new InvalidOperationException("设置搜索组错误");
            PreferenceQuery.Text="NoMatchingOption";
            if(SettingsNoMatch.Visibility!=Visibility.Visible)throw new InvalidOperationException("设置空搜索结果");
            SelectSettingsGroup("top");
            PreviewCapture(directory,theme);
            _settings.Accent="Mint";
            _settings.PopupOpacity=.55;
            Appearance.Apply(_settings);
            foreach(var (scene,sample) in new[]{
                (Scene.Web,""),(Scene.Game,"勇者が魔王を倒した！"),(Scene.Quick,"日本語"),
                (Scene.Manga,"ちょっと待って！"),(Scene.Technical,"请保留模型名称和文件路径。"),
                (Scene.Novel,string.Concat(Enumerable.Repeat("雨が止んだら、駅まで行こう。",30)))})
                popup.RenderPreview(Path.Combine(directory,$"{theme}-popup-{scene}.png"),scene,sample);
            _settings.Accent="Blue";
        }
        // Check real, hidden HWNDs after rendering both themes. These windows
        // must not acquire global shortcuts, activate or monitor the desktop.
        Win32Interop.CheckCustomFrame(new WindowInteropHelper(this).EnsureHandle(),resizable:true);
        Win32Interop.CheckCustomFrame(new WindowInteropHelper(popup).EnsureHandle(),resizable:false);
        Console.WriteLine("Native frames OK: custom captions, resizable main, fixed popup");
        popup.Close();
    }

    private static void PreviewCapture(string directory,string theme)
    {
        var sub=new SubtitleBarWindow(()=>{},()=>{},()=>{});
        var monitor=new MonitorFrameWindow(new SnipResult(new PhysicalRect(0,0,360,72),OcrLayoutMode.Horizontal),(_,_,_,_)=>{},()=>{});
        monitor.EnableDirectText(()=>{},true,true);
        monitor.SetStatus("待翻译");
        monitor.TriggerButton.Content=sub.TriggerButton.Content="手动 ▾";
        monitor.TriggerButton.Foreground=sub.TriggerButton.Foreground=monitor.StateDot.Fill=Brushes.NavajoWhite;
        sub.BarBorder.Background=SubtitleBarWindow.SubtitleSurface(.55);
        sub.KeepActionsVisible(false);
        if(sub.HoverControls.Visibility!=Visibility.Hidden)
            throw new InvalidOperationException("悬停工具栏应隐藏并保留占位");
        sub.KeepActionsVisible(true);
        if(sub.HoverControls.Visibility!=Visibility.Visible || sub.HoverControls.Opacity!=1)
            throw new InvalidOperationException("手动翻译按钮应立即可见");
        var surface=(FrameworkElement)sub.Content;
        (Size,double) MeasureStrip(string engine,string action)
        {
            sub.SubtitleOptions.Content=engine;
            sub.TranslateButton.Content=action;
            surface.Measure(new Size(720,480));
            surface.Arrange(new Rect(surface.DesiredSize));
            surface.UpdateLayout();
            return (surface.RenderSize,sub.TranslateButton.TranslatePoint(new Point(),surface).X);
        }
        if(MeasureStrip("日 → 中 · 自定义模型 very-long-model-name ▾","翻译中")!=
            MeasureStrip("日 → 中 · 词典 ▾","翻译"))
            throw new InvalidOperationException("字幕模型切换导致工具栏跳动");
        sub.SubtitleOptions.Content="日 → 中 · JManga ▾";
        sub.TranslatedText.Text="等雨停了，我们再去车站吧。";
        sub.SourceText.FontSize=13.6;
        sub.SourceText.Text="雨が止んだら、駅まで行きましょう。";
        sub.SourceText.Visibility=Visibility.Visible;
        var canvas=new DrawingVisual();
        using(var dc=canvas.RenderOpen())
        {
            dc.DrawRectangle(Brushes.Black,null,new Rect(0,0,340,188));
            dc.DrawRectangle(Brushes.White,null,new Rect(340,0,300,188));
            foreach(var (element,rect) in new (FrameworkElement,Rect)[]{
                ((FrameworkElement)monitor.Content,new Rect(20,10,550,58)),
                (sub.BarBorder,new Rect(16,60,608,120))})
            {
                element.Measure(rect.Size);
                element.Arrange(new Rect(rect.Size));
                element.UpdateLayout();
                dc.DrawRectangle(new VisualBrush(element){ViewboxUnits=BrushMappingMode.Absolute,Viewbox=new Rect(rect.Size)},null,rect);
            }
        }
        var bmp=new System.Windows.Media.Imaging.RenderTargetBitmap(640,188,96,96,PixelFormats.Pbgra32);
        bmp.Render(canvas);
        var png=new System.Windows.Media.Imaging.PngBitmapEncoder();
        png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var file=File.Create(Path.Combine(directory,$"{theme}-capture.png"));
        png.Save(file);
        monitor.Close();
        sub.Close();
    }
}
