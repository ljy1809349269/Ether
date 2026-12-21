using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Ether.Models;
using Ether.Services;

namespace Ether.Views;

public partial class MainWindow
{
    private int _guidePage;
    private enum GuideRoute { Offline, Online, Dictionary }
    private GuideRoute _guideRoute;
    private Scene _guideScene;
    private string? _snipApp, _monitorApp;
    private ScenePolicy SnipPolicy => ScenePolicy.Resolve(_settings,InputKind.Screenshot,_snipApp);
    // Reading or looking up a word must not change the active capture pipeline.
    private ScenePolicy? _activeMonitorPolicy;
    private ScenePolicy MonitorPolicy => _activeMonitorPolicy ?? ScenePolicy.Resolve(_settings,InputKind.Subtitle,_monitorApp);

    private RadioButton SceneButton(ScenePolicy policy, Scene selected, Action<Scene> onSelect)
    {
        var button = new RadioButton {
            Content = policy.Id switch{Scene.Auto=>"翻译",Scene.Manga=>"阅读",_=>policy.Name},
            ToolTip = policy.Id switch{Scene.Game=>"选择和管理字幕区域",Scene.Manga=>"阅读小说和漫画",_=>"输入、截图或划词"}, Tag = policy.Id,
            Style = (Style)FindResource("IosSegmentedRadioStyle"),
            Padding = new Thickness(4,5,4,5), IsChecked = policy.Id == selected
        };
        button.Checked += (_,_) => onSelect(policy.Id);
        return button;
    }

    private void SceneBar_SizeChanged(object sender,SizeChangedEventArgs e)=>PositionScene(false);

    private void PositionScene(bool animate)
    {
        int count=SceneBar.Children.Count;
        if(count==0 || SceneBar.ActualWidth<=0)return;
        int index=SceneBar.Children.OfType<RadioButton>().ToList().FindIndex(b=>b.IsChecked==true);
        if(index<0)return;
        double width=SceneBar.ActualWidth/count;
        MoveIndicator(SceneThumb,SceneSlide,index*width,width,animate);
    }

    private void InitScenes()
    {
        _settings.Scene = ScenePolicy.Mode(_settings.Scene);
        _settings.AppScenes ??= new();
        foreach (var policy in ScenePolicy.Modes)
        {
            var scene=SceneButton(policy,_settings.Scene,SelectScene);
            scene.Style=(Style)FindResource("SceneChoice");
            scene.Checked+=(_,_)=>PositionScene(true);
            SceneBar.Children.Add(scene);
        }
        DisplayRules();
        UpdateTask();
        string[] styles = ["自然","直译","游戏","小说","口语"];
        foreach (var style in Enum.GetValues<TranslationStyle>())
        {
            var button = new RadioButton { Content = styles[(int)style], IsChecked = _settings.TranslationStyle==style,
                Style = (Style)FindResource("IosSegmentedRadioStyle"), Padding = new Thickness(3,7,3,7) };
            button.Checked += (_,_) =>
            {
                _settings.TranslationStyle=style;
                ResetContext();
                _settingsStorage.Save(_settings);
                if (!string.IsNullOrWhiteSpace(MainInputBox.Text)) _inputDebounceTimer.Start();
                StatusBarLeftText.Text = "已切换翻译风格 · "+styles[(int)style];
            };
            StyleOptions.Children.Add(button);
        }
        GlossaryBox.Text=_settings.Glossary;
        UpdateMotion();
    }

    private void ResetContext()
    {
        CaptureInterrupted();
        CancelMainRequest();
        _session.Context.Clear();
        _monitorSession?.Captions.Context.Clear();
        _popupWindow?.CancelRefinement();
        _monitorPopup?.CancelRefinement();
    }

    private void ClearContext_Click(object sender,RoutedEventArgs e)
    {
        ResetContext();
        StatusBarLeftText.Text="已清空本次翻译上下文";
    }

    private void ContextChanged(object sender,RoutedEventArgs e)
    {
        if (_isInitializingUi) return;
        _settings.UseContext = ContextCheck.IsChecked==true;
        ResetContext();
        ScheduleMonitorRefresh();
        _settingsStorage.Save(_settings);
    }

    private void SaveGlossary_Click(object sender,RoutedEventArgs e)
    {
        var lines=GlossaryBox.Text.Split('\n',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
        if (lines.Any(row => !new[]{"zh","ja","en"}.Any(lang => TranslationText.ParseTerms(row,lang).Count>0)))
        {
            StatusBarLeftText.Text="请检查译名格式 · 每项最多 128 字";
            return;
        }
        _settings.Glossary=GlossaryBox.Text;
        _settingsStorage.Save(_settings);
        ResetContext();
        ScheduleMonitorRefresh();
        StatusBarLeftText.Text=$"已保存 {lines.Length} 条固定译名";
    }

    private void UpdateMotion()
    {
        foreach (Window window in Application.Current.Windows)
            Appearance.ApplyMotion(window);
    }

    private void ShowTask(Scene scene)
    {
        SceneBar.Children.OfType<RadioButton>().Single(b=>Equals(b.Tag,ScenePolicy.Mode(scene))).IsChecked=true;
    }

    private void SelectScene(Scene scene)
    {
        if(_settings.Scene==scene)return;
        // Changing pages is navigation only. Keep drafts, ongoing requests and subtitle context intact.
        HideNotice();
        _settings.Scene=scene;
        UpdateTask();
        if(!_preview)_=_settingsStorage.SaveSoonAsync(_settings);
        UpdateMotion();
    }

    private string TaskStatus=>_settings.Scene switch
    {
        Scene.Game=>_monitorWindow==null?"选择游戏字幕区域":"字幕监控中",
        Scene.Manga=>"支持拖入文本或图片",
        _=>_homeStatus
    };
    private void UpdateTask()
    {
        var scene=_settings.Scene;
        TranslationWorkspace.Visibility=scene==Scene.Auto?Visibility.Visible:Visibility.Collapsed;
        GameWorkspace.Visibility=scene==Scene.Game?Visibility.Visible:Visibility.Collapsed;
        BooksWorkspace.Visibility=scene==Scene.Manga?Visibility.Visible:Visibility.Collapsed;
        _readingFocus=false;
        RefreshHomeControls();
        if(scene==Scene.Manga)RefreshBooks();
        if(scene==Scene.Game)RefreshGamePanel();
        if(_currentTab==0)StatusBarLeftText.Text=TaskStatus;
    }

    private void DisplayRules()
    {
        AppRules.Children.Clear();
        foreach (var key in _settings.AppScenes.Keys.Order().ToArray())
        {
            var panel = new DockPanel { Margin = new Thickness(0,3,0,8) };
            var name = new TextBlock { Text = key, Width = 94, TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = key + ".exe", VerticalAlignment = VerticalAlignment.Center };
            name.SetResourceReference(TextBlock.ForegroundProperty,"TextPrimaryBrush");
            panel.Children.Add(name);
            var remove = new Button { Content = "移除", Style = (Style)FindResource("IosMicroChipButtonStyle") };
            remove.Click += (_,_) => {
                _settings.AppScenes.Remove(key);
                _settingsStorage.Save(_settings);
                DisplayRules();
            };
            DockPanel.SetDock(remove,Dock.Right);
            panel.Children.Add(remove);
            var choices = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1 };
            foreach (var policy in ScenePolicy.Modes)
                choices.Children.Add(SceneButton(policy,ScenePolicy.Mode(_settings.AppScenes[key]),id => {
                    _settings.AppScenes[key] = id;
                    _settingsStorage.Save(_settings);
                }));
            panel.Children.Add(choices);
            AppRules.Children.Add(panel);
        }
    }

    private void AddRule_Click(object sender,RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "应用程序|*.exe",Title = "选择用于自动切换场景的程序" };
        if (dialog.ShowDialog(this) != true) return;
        var key = Path.GetFileNameWithoutExtension(dialog.FileName).ToLowerInvariant();
        _settings.AppScenes.TryAdd(key,Scene.Auto);
        _settingsStorage.Save(_settings);
        DisplayRules();
    }

    private bool HasLocalSentences => File.Exists(LocalEngine.Executable) && File.Exists(LocalEngine.ResolveModel(_settings,Scene.Auto));

    private void Guide_Click(object sender,RoutedEventArgs e)
    {
        _guidePage=0;
        _guideScene=_settings.Scene;
        _guideRoute=_settings.OnlineEnabled && !_settings.PrivacyMode ? GuideRoute.Online :
            _settings.LocalLlmEnabled && (HasLocalSentences || ModelRouter.Installed) ? GuideRoute.Offline : GuideRoute.Dictionary;
        GuideLayer.Visibility=Visibility.Visible;
        ShowGuidePage();
    }

    private void ShowGuidePage()
    {
        GuideStep.Text=$"以太 Ether   ·   第 {_guidePage+1} 步，共 3 步";
        GuideChoices.Children.Clear();
        GuideChoices.Columns=3;
        GuideOptions.Visibility=_guidePage==2?Visibility.Collapsed:Visibility.Visible;
        GuideBack.Visibility=_guidePage==0?Visibility.Collapsed:Visibility.Visible;
        GuideNext.Content="下一步";
        GuideNext.Focus();
        GuideScroll.ScrollToTop();
        if(_guidePage==0)
        {
            GuideTitle.Text="想先做什么？";
            GuideDetail.Text="翻译文字或截图，跟随游戏字幕，或打开小说和漫画。随时可以在首页切换。";
            foreach(var policy in ScenePolicy.Modes)
                GuideChoices.Children.Add(SceneButton(policy,_guideScene,id=>_guideScene=id));
            return;
        }
        bool local=HasLocalSentences || ModelRouter.Installed;
        if(_guidePage==1)
        {
            GuideTitle.Text="选择翻译方式";
            string offline=HasLocalSentences?"本地离线 · 已就绪，无需联网。":
                ModelRouter.Installed?"本地离线 · 已安装日译中专用模型。":"本地离线 · 需要先导入配套模型包。";
            string online=_settings.PrivacyMode?"隐私模式下在线服务已停用。":"在线服务 · 使用自己的 API Key，原文与必要上下文会发给服务商，可能产生费用。";
            GuideDetail.Text=$"{offline}\n轻量查词 · 使用本机词典，不加载大模型。\n\n{online}";
            foreach(var (label,mode) in new[]{("本地离线",GuideRoute.Offline),("轻量查词",GuideRoute.Dictionary),("在线服务",GuideRoute.Online)})
            {
                var option=new RadioButton{Content=label,Style=(Style)FindResource("IosSegmentedRadioStyle"),
                    IsChecked=mode==_guideRoute,IsEnabled=mode!=GuideRoute.Online || !_settings.PrivacyMode,Padding=new Thickness(4,7,4,7)};
                option.Checked+=(_,_)=>_guideRoute=mode;
                GuideChoices.Children.Add(option);
            }
            return;
        }
        if(_guideRoute==GuideRoute.Online)
        {
            GuideTitle.Text="连接在线服务";
            GuideDetail.Text="选择 Google、智谱或自定义接口，保存密钥并测试连接。确认启用后才会切换到在线服务。";
            GuideNext.Content="打开服务设置";
        }
        else if(_guideRoute==GuideRoute.Offline && !local)
        {
            GuideTitle.Text="导入离线模型";
            GuideDetail.Text="选择 Ether-Qwen.zip 可使用通用翻译，选择 Ether-JManga.zip 可使用日译中。安装完成后点「立即使用」。\n\n还没有模型包？返回上一步选择轻量查词。";
            GuideNext.Content="前往导入";
        }
        else
        {
            bool dictionary=_guideRoute==GuideRoute.Dictionary;
            GuideTitle.Text=dictionary?"轻量查词已准备好":"离线翻译已准备好";
            static bool Bound(string value)=>value is not ("" or "冲突" or "未设置");
            string help=_guideScene switch
            {
                Scene.Game=>Bound(MonitorKeyLabel.Text)?$"在游戏中按 {MonitorKeyLabel.Text} 框选字幕。再次按下可停止监控。":
                    "在游戏字幕页点击「框选字幕区域」。要在游戏中直接启动，请在设置中配置字幕快捷键。",
                Scene.Manga=>"打开或拖入小说、漫画图片。"+(_settings.PrivacyMode?"隐私模式下不保存阅读进度。":"重新打开文本时会恢复阅读进度。"),
                _=>(Bound(_selectionHotkeyLabel)?$"选中文字后按 {_selectionHotkeyLabel} 取词。":"将文字粘贴到翻译页。")+
                    (Bound(SnipKeyLabel.Text)?$"按 {SnipKeyLabel.Text} 截图。":"点击「截图翻译」框选文字。")+"点击词块查看读音和释义。"
            };
            GuideDetail.Text=(dictionary?"当前仅显示词典结果。需要整句翻译时可在设置中添加服务。\n\n":"")+help+
                (_settings.CloseToTray && _trayService?.Available!=false?"\n\n关闭主窗口后可从右下角托盘找回。":"");
            GuideNext.Content=_guideScene!=Scene.Auto || !string.IsNullOrWhiteSpace(MainInputBox.Text)?"开始使用":dictionary?"查一个词":"试译一句";
        }
    }

    private void GuideBack_Click(object sender,RoutedEventArgs e)
    {
        if(_guidePage>0){_guidePage--;ShowGuidePage();}
    }

    private void NextGuide_Click(object sender,RoutedEventArgs e)
    {
        if(++_guidePage<3){ShowGuidePage();return;}
        SkipGuide_Click(sender,e);
        ShowTask(_guideScene);
        bool import=_guideRoute==GuideRoute.Offline && !HasLocalSentences && !ModelRouter.Installed;
        if(_guideRoute==GuideRoute.Online || import)
        {
            NavSettings_Click(sender,e);
            SelectSettingsGroup("model");
            if(import)
            {
                SetOfflineService(false);
                ShowResourceCenter();
            }
            return;
        }
        bool dictionary=_guideRoute==GuideRoute.Dictionary;
        SetOfflineService(!dictionary);
        NavHome_Click(sender,e);
        if(_guideScene!=Scene.Auto)return;
        if(string.IsNullOrWhiteSpace(MainInputBox.Text))
        {
            _homeSource=SourceLanguage.Auto;
            _homeChinese=false;
            _replaySource=null;
            MainInputBox.Text=dictionary?"ありがとう":"雨が止んだら、駅まで歩こう。";
        }
        MainInputBox.Focus();
    }

    private void SetOfflineService(bool enabled)
    {
        LeaveCloud();
        _homeModel="";
        _settings.UseBundledModel=true;
        _settings.LocalLlmEnabled=enabled;
        _isInitializingUi=true;
        try
        {
            BuiltInEngine.IsChecked=true;
            LocalLlmCheck.IsChecked=enabled;
        }
        finally{_isInitializingUi=false;}
        SaveEngineOptions();
        RefreshHomeControls();
    }

    private void SkipGuide_Click(object sender,RoutedEventArgs e)
    {
        GuideLayer.Visibility=Visibility.Collapsed;
        _settings.GuideCompleted=true;
        _settingsStorage.Save(_settings);
    }
}
