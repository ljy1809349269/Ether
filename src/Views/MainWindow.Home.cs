using System.IO;
using System.Windows;
using System.Windows.Controls;
using Ether.Models;
using Ether.Services;

namespace Ether.Views;

public partial class MainWindow
{
    private SourceLanguage _homeSource=SourceLanguage.Auto;
    private bool _homeChinese;
    // Keep the recorded source for retries of this entry only, including ambiguous Han text.
    private SourceLanguage? _replaySource;
    private string _homeModel="";
    private SourceLanguage HomeHint(string text)
    {
        if(_replaySource is {} recorded)return recorded;
        if(!_homeChinese || _homeSource!=SourceLanguage.Auto)return _homeSource;
        return OfflineDictionaryService.DetectLanguage(text)==SourceLanguage.English?
            SourceLanguage.English:SourceLanguage.Japanese;
    }

    private string? HomeRoute(SourceLanguage source)
    {
        if(!_settings.UseBundledModel || _homeModel.Length==0)return null;
        if(_homeModel==ModelRouter.Manga)return source==SourceLanguage.Japanese && ModelRouter.Installed ? _homeModel : null;
        if(source!=SourceLanguage.Japanese && ModelRouter.JapaneseOnly(_homeModel))return null;
        return File.Exists(LocalEngine.Library.Resolve(_homeModel))?_homeModel:null;
    }

    private static string LanguageName(SourceLanguage source)=>source switch
    {
        SourceLanguage.Japanese=>"日语",SourceLanguage.English=>"英语",SourceLanguage.Chinese=>"中文",_=>"自动识别"
    };

    private void HomeExample_Click(object sender,RoutedEventArgs e)
    {
        _homeSource=SourceLanguage.Auto;
        _homeChinese=false;
        _replaySource=null;
        MainInputBox.Text=(string)((Button)sender).Tag;
        RefreshHomeText(true);
    }

    private void RefreshHomeControls()
    {
        if(HomeSource==null || MainInputBox==null)return;
        var text=MainInputBox.Text;
        bool empty=string.IsNullOrWhiteSpace(text);
        HomeExamples.Visibility=empty?Visibility.Visible:Visibility.Collapsed;
        ReadHome.IsEnabled=!empty;
        ReadHome.ToolTip=empty?"请先在翻译页输入文字，再到这里阅读":"阅读翻译页中的原文";
        RefreshReadingLayout();
        var source=empty?_homeSource:_mainLanguage;
        var sourceHint=empty?"":_replaySource!=null?"记录 · ":_homeSource==SourceLanguage.Auto?"自动 · ":"";
        HomeSource.Content=sourceHint+LanguageName(source)+" ▾";
        var target=source==SourceLanguage.Chinese?(_session.Target==ChineseTargetLanguage.Japanese?"日语":"英语"):
            source==SourceLanguage.Auto && !_homeChinese?(_session.Target==ChineseTargetLanguage.Japanese?"中文 / 日语":"中文 / 英语"):"中文";
        HomeTarget.ToolTip=source==SourceLanguage.Auto && !_homeChinese
            ? $"日语、英语译成中文，中文译成{(_session.Target==ChineseTargetLanguage.Japanese?"日语":"英语")}" : "译成"+target;
        HomeTarget.Content=target+" ▾";
        RefreshModelButton(source,empty);
        RefreshRuntime();
    }

    private string? _previousSubtitleSlot;
    private void RefreshModelButton(SourceLanguage source=SourceLanguage.Auto,bool empty=true)
    {
        if(HomeModel==null)return;
        var text=MainInputBox.Text;
        bool game=_settings.Scene==Scene.Game,reading=_settings.Scene==Scene.Manga;
        if(game)_previousSubtitleSlot=SubtitleModelSlot();
        string label;
        if(CloudGateway.Active(_settings))label=CloudGateway.Selected(_settings).NameFor(_settings);
        else if(!_settings.LocalLlmEnabled)label="仅词典";
        else if(!_settings.UseBundledModel)label="本机接口";
        else if(game)
        {
            var slot=_previousSubtitleSlot!;
            var chosen=ModelRouter.Choose(_settings,slot);
            if(chosen==ModelRouter.General)chosen=LocalEngine.Library.Best(Scene.Game);
            label=chosen.Length==0?"未安装":ModelRouter.Label(chosen);
        }
        else if(reading)label="按内容选择";
        else if(empty && source==SourceLanguage.Auto)label=_homeModel.Length==0?"按场景":ModelRouter.Label(_homeModel);
        else
        {
            var slot=ModelRouter.Slot(ScenePolicy.ForTranslation(_capturedScene??Scene.Auto,text),source,text);
            var choice=HomeRoute(source)??ModelRouter.Choose(_settings,slot);
            if(choice==ModelRouter.General)choice=LocalEngine.Library.Best(Scene.Novel);
            label=choice.Length==0?"未安装":ModelRouter.Label(choice);
        }
        HomeModelLabel.Text=label.Length>14?label:"模型 · "+label;
        HomeModel.ToolTip=game?"字幕模型 · 按当前原文语言选择，在线服务全局生效":
            reading?"管理翻译服务。打开书籍后可在译文栏选择模型。":
            CloudGateway.Active(_settings)?label+" · 在线优先，切换本地模型将全局离线。":
            "仅本次主窗口使用，其他窗口沿用原设置。日译中专用模型遇到其他语言时自动回退。";
    }

    private string SubtitleModelSlot()
    {
        var text=_lastMonitorOcrText;
        var source=text.Length==0 && _settings.SubtitleDirection=="auto"?SourceLanguage.Japanese:SubtitleDirection.Source(_settings,text);
        return ModelRouter.Slot(MonitorPolicy.Id,source,text);
    }

    private void RefreshRuntime()
    {
        string state=LocalEngine.State;
        string status=!_settings.LocalLlmEnabled?"离线 · 词典模式":!_settings.UseBundledModel?
            (_settings.PrivacyMode?"隐私模式 · 仅词典":"本机接口"):
            state=="未加载"?"离线 · 模型待命":state.Contains("加载")?"离线 · 加载中":
            "离线 · "+(state.StartsWith("JManga")?"JManga · CPU":state.Split('·')[0].Trim()+" · 已加载");
        if(CloudGateway.Active(_settings))
            status=CloudGateway.Selected(_settings).Remaining>0?"本地回退 · "+CloudGateway.Selected(_settings).Status:"在线 · "+CloudGateway.Selected(_settings).NameFor(_settings);
        if(CloudGateway.Gemini.Matches(_settings))
        {
            try
            {
                int sent=CloudGateway.Daily.Today,limit=CloudGateway.DailyLimit(_settings);
                status=sent>=limit?"本地回退 · Google 今日已达上限":status+$" · {sent}/{limit}";
            }
            catch(Exception){status="本地回退 · Google 计数不可用";}
        }
        if(HomeRuntime.Text!=status)HomeRuntime.Text=status;
        HomeRuntime.ToolTip=state+" · "+HotkeyStatusText.Text;
    }

    private void SourceMenu_Click(object sender,RoutedEventArgs e)
    {
        var menu=NewMenu(SourceMenu);
        foreach(var button in new[]{SnipAction,HomeFile,HomePaste,PopOutHome,ClearHome})
        {
            var item=new MenuItem {Header=button==SnipAction?"截图翻译":button.Content,IsEnabled=button.IsEnabled};
            item.Click+=(_,_)=>button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            menu.Items.Add(item);
        }
        ShowChoices(SourceMenu,menu);
    }

    private void HomeLanguage_Click(object sender,RoutedEventArgs e)
    {
        var anchor=(Button)sender;
        var menu=NewMenu(anchor);
        bool input=anchor==HomeSource;
        var current=_replaySource??_homeSource;
        Section(menu,input?"原文语言":"译文语言");
        foreach(var lang in new[]{SourceLanguage.Auto,SourceLanguage.Japanese,SourceLanguage.English,SourceLanguage.Chinese})
        {
            string title=lang==SourceLanguage.Auto && !input?"自动匹配":LanguageName(lang);
            var item=new MenuItem{Header=title,IsChecked=input?lang==current:
                current==SourceLanguage.Auto&&!_homeChinese?lang==SourceLanguage.Auto:
                current!=SourceLanguage.Chinese?lang==SourceLanguage.Chinese:
                lang==(_session.Target==ChineseTargetLanguage.Japanese?SourceLanguage.Japanese:SourceLanguage.English)};
            item.Click+=(_,_)=>{
                ForgetClearedText();
                _replaySource=null;
                _homeChinese=false;
                if(input)_homeSource=lang;
                else if(lang==SourceLanguage.Auto)_homeSource=SourceLanguage.Auto;
                else if(lang==SourceLanguage.Chinese)
                {
                    if(_homeSource==SourceLanguage.Chinese)_homeSource=SourceLanguage.Auto;
                    _homeChinese=true;
                }
                else
                {
                    _homeSource=SourceLanguage.Chinese;
                    _session.Target=lang==SourceLanguage.Japanese?ChineseTargetLanguage.Japanese:ChineseTargetLanguage.English;
                }
                RefreshHomeText(false);
            };
            menu.Items.Add(item);
        }
        ShowChoices(anchor,menu);
    }

    private void HomeModel_Click(object sender,RoutedEventArgs e)
    {
        if(_settings.Scene==Scene.Manga)
        {
            SwitchNavTab(3);
            SelectSettingsGroup("model");
            return;
        }
        if(_settings.Scene==Scene.Game)
        {
            void Apply(){ RefreshModelButton(); if(_monitorWindow!=null)RefreshActiveSubtitle(); }
            OpenChoices(HomeModel,SubtitleModelSlot(),Apply,canRetry:_monitorWindow!=null && !SourceOnly && _lastMonitorOcrText.Length>0,
                explicitRetry:RequestCurrentCaption);
            return;
        }
        var menu=NewMenu(HomeModel);
        AddOnlineChoices(menu,()=>RefreshHomeText(true));
        bool global=_settings.OnlineEnabled || !_settings.UseBundledModel || !_settings.LocalLlmEnabled;
        AddLocalApi(menu,()=>RefreshHomeText(true));
        Section(menu,global?"切回离线 · 以下选择仅本页":"本地模型 · 仅翻译页");
        var choices=new List<string>{""};
        if(ModelRouter.Installed)choices.Add(ModelRouter.Manga);
        choices.AddRange(LocalEngine.Library.Discover().Concat(_settings.ExtraModels.Where(File.Exists)).Distinct());
        foreach(var choice in choices)
        {
            var item=new MenuItem{Header=choice==""?"按场景分配":choice==ModelRouter.Manga?"JManga · 日译中":Path.GetFileNameWithoutExtension(choice),
                IsChecked=!_settings.OnlineEnabled && choice==_homeModel && _settings.UseBundledModel && _settings.LocalLlmEnabled};
            item.Click+=(_,_)=>{
                if(_settings.OnlineEnabled){LeaveCloud();SaveEngineOptions();}
                if(!_settings.LocalLlmEnabled || !_settings.UseBundledModel)
                {
                    _isInitializingUi=true;
                    try{LocalLlmCheck.IsChecked=BuiltInEngine.IsChecked=true;}
                    finally{_isInitializingUi=false;}
                    _settings.LocalLlmEnabled=_settings.UseBundledModel=true;
                    SaveEngineOptions();
                }
                _homeModel=choice;
                RefreshHomeText(true);
                if(global)NotifyUser("已全局切换至离线，选定模型仅用于此页");
            };
            menu.Items.Add(item);
        }
        ShowChoices(HomeModel,menu);
    }

    private void RefreshHomeText(bool force)
    {
        _inputDebounceTimer.Stop();
        _capturedScene=null;
        _session.Context.Clear();
        RenderMainTranslation(MainInputBox.Text,force:force);
    }
    private void RetryHome_Click(object sender,RoutedEventArgs e)
    {
        if(_mainFallback!=null || _dictionaryPending)
        {
            CancelMainRequest();
            return;
        }
        if(!string.IsNullOrWhiteSpace(MainInputBox.Text))RefreshHomeText(true);
    }
}
