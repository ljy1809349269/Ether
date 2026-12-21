using System.IO;
using System.Windows;
using System.Windows.Controls;
using Ether.Services;
using Ether.Models;

namespace Ether.Views;

internal delegate void TranslationPicker(FrameworkElement anchor,Scene scene,SourceLanguage lang,string text,
    Action retry,ChineseTargetLanguage target,Action<ChineseTargetLanguage>? switchTarget,bool subtitle=false);

public partial class MainWindow
{
    private SourceLanguage _mainLanguage;
    private void QuickPick(object sender,RoutedEventArgs e)
    {
        e.Handled=true;
        var text=MainInputBox.Text;
        PickModel(MainDirectionText,ScenePolicy.ForTranslation(_capturedScene??Scene.Auto,text),
            _mainLanguage,text,()=>{_homeModel="";RenderMainTranslation(MainInputBox.Text,force:true);},_session.Target,SetMainTarget);
    }

    private void PickModel(FrameworkElement anchor,Scene scene,SourceLanguage lang,string text,Action retry,
        ChineseTargetLanguage target,Action<ChineseTargetLanguage>? switchTarget,bool subtitle=false)
    {
        if(string.IsNullOrWhiteSpace(text))return;
        var menu=NewMenu(anchor);
        if(subtitle){AddSubtitleOptions(menu);menu.Items.Add(new Separator());}
        else if(lang==SourceLanguage.Chinese && switchTarget!=null)
        {
            Section(menu,"翻译方向");
            foreach(var (id,title) in new[]{(ChineseTargetLanguage.Japanese,"中文 → 日语"),(ChineseTargetLanguage.English,"中文 → 英语")})
            {
                var item=new MenuItem{Header=title,IsChecked=target==id};
                item.Click+=(_,_)=>{if(target!=id)switchTarget(id);};
                menu.Items.Add(item);
            }
            menu.Items.Add(new Separator());
        }
        OpenChoices(anchor,ModelRouter.Slot(scene,lang,text),retry,menu,subtitle?RequestCurrentCaption:null);
    }

    private static ContextMenu NewMenu(FrameworkElement anchor)=>new()
    {
        PlacementTarget=anchor,Placement=System.Windows.Controls.Primitives.PlacementMode.Bottom,
        MinWidth=215,MaxWidth=420,FontFamily=TextBlock.GetFontFamily(anchor),FontSize=13
    };

    private static void Section(ContextMenu menu,string label)=>
        menu.Items.Add(new MenuItem{Header=label,IsEnabled=false,FontWeight=FontWeights.SemiBold});

    private static void ShowChoices(FrameworkElement anchor,ContextMenu menu)
    {
        anchor.ContextMenu=menu;
        menu.Closed+=(_,_)=>{if(anchor.ContextMenu==menu)anchor.ContextMenu=null;};
        if(Window.GetWindow(anchor) is SubtitleBarWindow bar)menu.Closed+=bar.ActionMenuClosed;
        menu.IsOpen=true;
    }

    private void AddLocalApi(ContextMenu menu,Action retry)
    {
        var dictionary=new MenuItem{Header="仅词典 · 全局",IsChecked=!_settings.LocalLlmEnabled,ToolTip="关闭整句翻译，保留本地查词和识别"};
        dictionary.Click+=(_,_)=>
        {
            if(!_settings.LocalLlmEnabled)return;
            SetOfflineService(false);
            retry();
            NotifyUser("已切换为仅词典，整句翻译已关闭");
        };
        menu.Items.Add(dictionary);
        if(!_settings.PrivacyMode && LocalLlmService.IsLocalEndpoint(_settings.LocalLlmEndpoint))
        {
            var api=new MenuItem{Header="本机接口 · 全局",IsChecked=!_settings.UseBundledModel && _settings.LocalLlmEnabled};
            api.Click+=(_,_)=>{
                _settings.LocalLlmEnabled=true;
                LeaveCloud();
                _homeModel="";
                _settings.UseBundledModel=false;
                _isInitializingUi=true;
                try {ExternalEngine.IsChecked=true;LocalLlmCheck.IsChecked=true;}
                finally {_isInitializingUi=false;}
                SaveEngineOptions();
                retry();
            };
            menu.Items.Add(api);
        }
    }

    private void OpenChoices(FrameworkElement anchor,string slot,Action? retry,ContextMenu? existing=null,Action? explicitRetry=null,bool canRetry=true)
    {
        var menu=existing??NewMenu(anchor);
        var group=ModelRouter.Slots.First(s=>s.Id==slot).Label;
        var manual=anchor==MainDirectionText?HomeRoute(_mainLanguage):null;
        var selected=manual??ModelRouter.Choose(_settings,slot);
        if(selected==ModelRouter.General && LocalEngine.Library.Best(Scene.Novel) is {Length:>0} resolved)selected=resolved;
        if(retry!=null)AddOnlineChoices(menu,retry);
        if(CloudGateway.Active(_settings))group+=retry==null?" · 回退":" · 切至离线";
        Section(menu,"本地 · "+group+" · "+(_settings.UseBundledModel?ModelRouter.Label(selected):"本机接口"));
        if(retry!=null)AddLocalApi(menu,retry);
        var active=manual??_settings.ModelRoutes.GetValueOrDefault(slot,"");
        var options=new List<string>{""};
        if(!string.IsNullOrEmpty(_settings.ModelPath))options.Add("@auto");
        if(active==ModelRouter.General || LocalEngine.Library.Discover().Count(m=>!ModelRouter.JapaneseOnly(m))>1)options.Add(ModelRouter.General);
        if(slot!="other" && ModelRouter.Installed)options.Add(ModelRouter.Manga);
        options.AddRange(LocalEngine.Library.Discover().Concat(_settings.ExtraModels.Where(File.Exists))
            .Distinct().Where(m=>slot!="other" || !ModelRouter.JapaneseOnly(m)));
        foreach(var option in options)
        {
            string label=option switch{""=>string.IsNullOrEmpty(_settings.ModelPath)?"自动分配":"跟随全局 · "+ModelRouter.Label(_settings.ModelPath),"@auto"=>"自动分配",ModelRouter.General=>"首选通用模型 · "+ModelRouter.Label(LocalEngine.Library.Best(Scene.Novel)),ModelRouter.Manga=>"JManga · 日译中",_=>Path.GetFileNameWithoutExtension(option)};
            var item=new MenuItem{Header=label,IsChecked=(active==option || (option=="" && active=="@auto" && string.IsNullOrEmpty(_settings.ModelPath))) && _settings.UseBundledModel && (retry==null || (!_settings.OnlineEnabled && _settings.LocalLlmEnabled)),ToolTip=option.StartsWith("@") || option.Length==0?label:option};
            item.Click+=(_,_)=>{
                if(retry==null)_homeModel="";
                if(option=="")_settings.ModelRoutes.Remove(slot);else _settings.ModelRoutes[slot]=option;
                if(retry!=null)
                {
                    LeaveCloud();
                    _settings.LocalLlmEnabled=true;
                    _settings.UseBundledModel=true;
                    _isInitializingUi=true;
                    try { BuiltInEngine.IsChecked=true;LocalLlmCheck.IsChecked=true; }
                    finally { _isInitializingUi=false; }
                }
                SaveEngineOptions();
                retry?.Invoke();
            };
            menu.Items.Add(item);
        }
        if(canRetry && retry!=null && _settings.LocalLlmEnabled)
        {
            menu.Items.Add(new Separator());
            var refresh=new MenuItem{Header="重新翻译"};
            refresh.Click+=(_,_)=>(explicitRetry??retry)();
            menu.Items.Add(refresh);
        }
        ShowChoices(anchor,menu);
    }

    private void BuildRoutes()
    {
        Preferences.Children.Clear();
        foreach(var (key,title) in new[]{("Quality","质量优先"),("Balanced","均衡"),("Speed","速度优先")})
        {
            var radio=new RadioButton{Padding=new Thickness(2,6,2,6),Content=title,Style=(Style)FindResource("IosSegmentedRadioStyle"),IsChecked=_settings.InferencePreference==key};
            radio.Checked+=(_,_)=>{if(key==_settings.InferencePreference)return;_settings.InferencePreference=key;SaveEngineOptions();};
            Preferences.Children.Add(radio);
        }
        RouteOptions.Children.Clear();
        foreach(var (id,title) in ModelRouter.Slots)
        {
            var choice=ModelRouter.Choose(_settings,id);
            if(choice==ModelRouter.General && LocalEngine.Library.Best(Scene.Novel) is {Length:>0} resolved)choice=resolved;
            AddDivider(RouteOptions);
            var label=ModelRouter.Label(choice);
            var row=new DockPanel();
            RightText(row,"›","TextSecondaryBrush",16);
            RightText(row,label,"IosBlueBrush",12.5,9);
            row.Children.Add(new TextBlock{Text=title,VerticalAlignment=VerticalAlignment.Center});
            var button=new Button{Content=row,Style=(Style)FindResource("SettingsRow"),
                ToolTip=_settings.ModelRoutes.GetValueOrDefault(id,"跟随全局")+" · "+label};
            System.Windows.Automation.AutomationProperties.SetName(button,title+" · "+label);
            button.Click+=(_,_)=>OpenChoices(button,id,null);
            RouteOptions.Children.Add(button);
        }
        MangaPack.Content=ModelRouter.Installed?"移除 JManga":"安装 JManga…";
        MangaPack.Visibility=ModelRouter.Installed?Visibility.Visible:Visibility.Collapsed;
    }

    private void ApplyParams(object sender,RoutedEventArgs e)
    {
        bool temperatureValid = double.TryParse(TemperatureBox.Text, out var t) && t is >= 0 and <= 1;
        bool topPValid = double.TryParse(TopPBox.Text, out var p) && p is >= 0.05 and <= 1;
        if (!temperatureValid || !topPValid)
        {
            var field = !temperatureValid ? TemperatureBox : TopPBox;
            field.Focus();
            field.SelectAll();
            NotifyUser(!temperatureValid ? "温度请输入 0 至 1 之间的数" : "Top P 请输入 0.05 至 1 之间的数");
            return;
        }
        _settings.SamplingTemperature=t;
        _settings.SamplingTopP=p;
        _settings.TranslationInstruction=CustomPrompt.Text.Trim();
        SaveEngineOptions();
    }

    private async void ShowUsage(object sender,RoutedEventArgs e)
    {
        var (pid,bytes)=await Task.Run(LocalEngine.Usage);
        if(pid==0){ModelState.Text="内置模型未运行";return;}
        long? gpu=LocalEngine.State.StartsWith("JManga")?0:await LocalEngine.FreeGpuMbAsync(default,pid);
        if((await Task.Run(LocalEngine.Usage)).Pid==pid)
            ModelState.Text=$"{LocalEngine.State} · 进程内存 {bytes/1048576d:F0} MiB · 显存 "+(gpu==null?"不可读":gpu+" MiB");
    }

    private async void ChangePack(object sender,RoutedEventArgs e)
    {
        ModelRouter.Invalidate();
        bool remove=ModelRouter.Installed;
        var picker=new Microsoft.Win32.OpenFileDialog{Title="选择包含 JManga v1 的以太发行包",Filter="ZIP|*.zip"};
        if (remove ? !Confirm("移除 JManga？", "将 JManga 权重移入回收站。可用日译中扩展包或完整发行包恢复。",
                "移除模型", destructive: true) : picker.ShowDialog(this) != true) return;
        var path=picker.FileName;
        _resourceCheck?.Cancel();
        InstallExpansion.IsEnabled=MangaPack.IsEnabled=VerifyResources.IsEnabled=false;
        ModelState.Text="正在处理模型包…";
        try {await ReleaseWorkerAsync(()=>Task.Run(()=>ModelRouter.ChangePack(remove,path)));RefreshModelStatus();}
        catch(Exception ex){ResourceHint.Text=ModelState.Text=ex.Message;return;}
        finally {InstallExpansion.IsEnabled=MangaPack.IsEnabled=VerifyResources.IsEnabled=true;}
        if(ResourcePanel.IsVisible)await InspectResources(false);
    }
}
