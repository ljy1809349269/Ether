using System.Windows;
using System.Windows.Controls;
using Ether.Services;
using Ether.Models;

namespace Ether.Views;
public partial class MainWindow
{
    private CancellationTokenSource? _glmTestCancel;
    private RadioButton SelectedEngine()=>_settings.CustomApiEnabled?CustomEngine:_settings.GeminiEnabled?GeminiEngine:_settings.GlmEnabled?GlmEngine:
        _settings.UseBundledModel?BuiltInEngine:ExternalEngine;

    private void ShowCloudStatus()
    {
        ShowEngineSummary();
        CustomEngine.IsEnabled=GeminiEngine.IsEnabled=GlmEngine.IsEnabled=!_settings.PrivacyMode;
        ShowCustomStatus();
        GeminiDelete.IsEnabled = CloudKey.Gemini.Exists;
        GlmDelete.IsEnabled = CloudKey.Glm.Exists;
        GlmTest.IsEnabled=!_settings.PrivacyMode && CloudKey.Glm.Exists;
        GeminiTest.IsEnabled=!_geminiTesting && !_settings.PrivacyMode && CloudKey.Gemini.Exists;
        GlmStatus.Text=_settings.PrivacyMode?"隐私模式 · 仅离线":
            !CloudKey.Glm.Exists?"未配置 · 密钥仅加密保存在此 Windows 账户":
            (CloudGateway.Glm.Matches(_settings)?"在线优先 · ":"未启用 · ")+"已保存密钥，点击「对比实测」验证";
        GeminiPrice.Text=CloudGateway.Gemini.NameFor(_settings)+" · "+(_settings.GeminiTier switch {
            "carbon"=>"仅付费，响应可能较慢", "lite"=>"用量较大时可选，按项目配额计费",
            _=>"默认推荐 · 阅读使用中等推理强度，实时字幕使用低推理强度"});
        string usage;
        try {usage=$"今日 {CloudGateway.Daily.Today} / {CloudGateway.DailyLimit(_settings)} 次";}
        catch(Exception){usage="本机计数不可用";}
        GeminiStatus.Text=_settings.PrivacyMode?"隐私模式 · 仅离线":
            !CloudKey.Gemini.Exists?"未配置 · 密钥仅加密保存在此 Windows 账户":
            (CloudGateway.Gemini.Matches(_settings)?"在线优先 · ":"已保存，未启用 · ")+usage;
    }

    private void LeaveCloud()
    {
        if(!_settings.OnlineEnabled)return;
        _glmTestCancel?.Cancel();
        _settings.CustomApiEnabled=_settings.GeminiEnabled=_settings.GlmEnabled=false;
        CloudGateway.CancelAll();
        _isInitializingUi=true;
        try{BuiltInEngine.IsChecked=true;}
        finally{_isInitializingUi=false;}
        ShowCloudStatus();
    }

    private bool Configured(CloudGateway provider)=>provider.IsCustom?CustomApi.Configured(_settings):
        (provider.Google?CloudKey.Gemini:CloudKey.Glm).Exists;

    private void ConfigureCloud(CloudGateway gateway)
    {
        if(!IsEnabled || _inReader)return;
        if(!IsVisible || WindowState==WindowState.Minimized)RestoreFromTray();
        NavSettings_Click(this,new RoutedEventArgs());
        SelectSettingsGroup("model");
        ShowProviderPanel(gateway);
        SettingsView.UpdateLayout();
        FrameworkElement control=gateway.IsCustom?CustomAddress:gateway.Google?GeminiSecret:GlmSecret;
        if(gateway.IsCustom)CustomCard.BringIntoView();
        else control.BringIntoView();
        control.Focus();
    }

    private void ShowProviderPanel(CloudGateway gateway)
    {
        var panel=gateway.IsCustom?CustomPanel:gateway.Google?GooglePanel:GlmPanel;
        panel.IsExpanded=true;
    }

    private bool EnableCloud(CloudGateway gateway,string? selection=null)
    {
        bool google=gateway.Google,custom=gateway.IsCustom;
        var status=custom?CustomStatus:google?GeminiStatus:GlmStatus;
        bool configured=Configured(gateway);
        _isInitializingUi=true;
        try
        {
            SelectedEngine().IsChecked=true;
            if(!configured || _settings.PrivacyMode || _monitorWindow?.DirectText==true || (custom && _customDirty))
            {
                status.Text=_settings.PrivacyMode?"请先退出隐私模式":custom && _customDirty?"请先保存接口配置":
                    !configured?"请先配置 "+gateway.Provider:"请先停止剪贴板或原文监控";
                ShowProviderPanel(gateway);
                SettingsView.UpdateLayout();
                status.BringIntoView();
                return false;
            }
            string tier=google && selection!=null?selection:_settings.GeminiTier;
            string model=custom && selection!=null?selection:_settings.CustomApiModel;
            if(custom && !CustomApi.Models(_settings.CustomApiModels).Contains(model))return false;
            bool changed=!gateway.Matches(_settings);
            if(changed || (google && tier=="carbon" && _settings.GeminiTier!=tier))
            {
                string provider=custom?gateway.EndpointFor(_settings).AbsoluteUri:gateway.Provider;
                string selected=google?gateway.NameFor(new AppSettings{GeminiTier=tier}):custom?model:gateway.NameFor(_settings);
                string warning=google?"Google 可能按用量收费，每日请求上限不能保证费用不超出余额。":
                    custom?"仅使用你信任的接口，费用按服务商规则结算。":"";
                var owner=Application.Current.Windows.OfType<Window>().FirstOrDefault(w=>w.IsActive)??this;
                if (!Confirm("启用在线翻译？",
                    $"全局启用 {selected} 后，原文、相关上下文和翻译要求将发送给 {provider}。截图仍在本机识别。{warning}",
                    "启用在线翻译", owner: owner)) return false;
            }
            _glmTestCancel?.Cancel();
            CloudGateway.CancelAll();
            _settings.GlmEnabled=!google && !custom;
            _settings.GeminiEnabled=google;
            _settings.CustomApiEnabled=custom;
            if(google)
            {
                _settings.GeminiTier=tier;
                (tier switch {"carbon"=>GeminiCarbon,"lite"=>GeminiLite,_=>GeminiHydrogen}).IsChecked=true;
                GeminiResult.Text="";
            }
            if(custom){_settings.CustomApiModel=model;CustomResult.Text="";}
            _settings.UseBundledModel=_settings.LocalLlmEnabled=true;
            SelectedEngine().IsChecked=LocalLlmCheck.IsChecked=true;
        }
        finally{_isInitializingUi=false;}
        _homeModel="";
        SaveEngineOptions();
        ShowCloudStatus();
        return true;
    }

    private void GlmModeChanged(object sender,RoutedEventArgs e)
    {
        if(!_isInitializingUi)EnableCloud(sender==CustomEngine?CloudGateway.Custom:
            sender==GeminiEngine?CloudGateway.Gemini:CloudGateway.Glm);
    }

    private void AddOnlineChoices(ContextMenu menu,Action retry)
    {
        bool available=!_settings.PrivacyMode && _monitorWindow?.DirectText!=true;
        void Add(CloudGateway provider,string title,bool configured,string? id=null,bool current=true)
        {
            bool needsSetup=!configured || (provider.IsCustom && _customDirty);
            if(needsSetup)title+="  ·  去设置";
            var item=new MenuItem{Header=provider.IsCustom?new TextBlock{Text=title,MaxWidth=345,TextTrimming=TextTrimming.CharacterEllipsis}:title,IsEnabled=available && (!needsSetup || (IsEnabled && !_inReader)),
                IsChecked=provider.Matches(_settings) && current,
                ToolTip=!available?"请先退出隐私模式或原文监控":needsSetup?(_inReader?"请先关闭阅读器，在设置中配置接口":"前往设置保存接口配置"):
                    title+" · 全局切换并重译当前内容。限流或超时回退本地。"};
            ToolTipService.SetShowOnDisabled(item,true);
            item.Click+=(_,_)=>{
                if(needsSetup){ConfigureCloud(provider);return;}
                if(EnableCloud(provider,id))retry();
            };
            menu.Items.Add(item);
        }
        Section(menu,"Google 在线 · 全局");
        foreach(var (tier,label) in new[]{("hydrogen","Gemini 4 Hydrogen"),("carbon","Gemini 4 Carbon · 付费"),("lite","Gemini 3.1 Flash-Lite")})
            Add(CloudGateway.Gemini,label,CloudKey.Gemini.Exists,tier,tier==_settings.GeminiTier);
        Section(menu,"智谱在线 · 全局");
        Add(CloudGateway.Glm,"GLM-4.7-Flash",CloudKey.Glm.Exists);
        Section(menu,"自定义 API · 全局");
        if(CustomApi.Configured(_settings))
            foreach(var id in CustomApi.Models(_settings.CustomApiModels))
                Add(CloudGateway.Custom,id,true,id,id==_settings.CustomApiModel);
        var edit=new MenuItem{Header="配置自定义 API…",IsEnabled=IsEnabled && !_inReader,ToolTip=_inReader?"请先关闭阅读器，在设置中配置接口":"前往设置"};
        ToolTipService.SetShowOnDisabled(edit,true);
        edit.Click+=(_,_)=>ConfigureCloud(CloudGateway.Custom);
        menu.Items.Add(edit);
        menu.Items.Add(new Separator());
    }

    private void GeminiTierChanged(object sender,RoutedEventArgs e)
    {
        if(_isInitializingUi || sender is not RadioButton {Tag:string tier} || tier==_settings.GeminiTier)return;
        CloudGateway.Gemini.Cancel(true);
        GeminiResult.Text="";
        _settings.GeminiTier=tier;
        if(_settings.GeminiEnabled)SaveEngineOptions();
        else _settingsStorage.Save(_settings);
        ShowCloudStatus();
    }

    private void GeminiLimitChanged(object sender,RoutedEventArgs e)
    {
        if(_isInitializingUi || sender is not RadioButton radio || !int.TryParse(radio.Tag?.ToString(),out int limit))return;
        _settings.GeminiDailyLimit=limit;
        _settingsStorage.Save(_settings);
        ShowCloudStatus();
    }

    private void GeminiKeyPage_Click(object sender,RoutedEventArgs e)
    {
        try {System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://aistudio.google.com/apikey"){UseShellExecute=true});}
        catch(Exception){GeminiResult.Text="请在浏览器打开 https://aistudio.google.com/apikey";}
    }

    private void GeminiSave_Click(object sender,RoutedEventArgs e)
    {
        try
        {
            CloudKey.Gemini.Save(GeminiSecret.Password.Trim());
            CloudGateway.Gemini.Cancel(true);
            GeminiResult.Text="";
            ShowCloudStatus();
        }
        catch(ArgumentException){GeminiResult.Text="请粘贴完整的 Google AI Studio API Key";}
        catch(Exception){GeminiResult.Text="无法加密保存密钥，请检查账户和磁盘权限";}
        finally{GeminiSecret.Clear();}
    }

    private void GeminiDelete_Click(object sender,RoutedEventArgs e)
    {
        if (!ConfirmKeyRemoval("Google", _settings.GeminiEnabled)) return;
        GeminiSecret.Clear();
        GeminiResult.Text="";
        if(_settings.GeminiEnabled){LeaveCloud();SaveEngineOptions();}
        CloudGateway.Gemini.Cancel(true);
        try{CloudKey.Gemini.Remove();ShowCloudStatus();GeminiResult.Text="已删除本机密钥";}
        catch(Exception){GeminiResult.Text="删除失败，请检查账户权限";}
    }

    private bool _geminiTesting;
    private async void GeminiTest_Click(object sender,RoutedEventArgs e)
    {
        if(_geminiTesting || _settings.PrivacyMode || !CloudKey.Gemini.Exists)return;
        const string sample="明日の朝、駅で会いましょう。";
        var gateway=CloudGateway.Gemini;
        var timer=System.Diagnostics.Stopwatch.StartNew();
        var token=gateway.Session;
        var s=new AppSettings{GeminiEnabled=true,UseBundledModel=true,LocalLlmEnabled=true,
            CacheTranslations=false,GeminiTier=_settings.GeminiTier,GeminiDailyLimit=CloudGateway.DailyLimit(_settings)};
        _geminiTesting=true;
        GeminiTest.IsEnabled=false;
        GeminiResult.Text="正在测试…";
        try
        {
            var response=await LocalLlmService.TranslateAsync(sample,SourceLanguage.Japanese,ChineseTargetLanguage.Japanese,s,
                token,Scene.Game,force:true,gateway:gateway,fallback:false);
            GeminiResult.Text=token.IsCancellationRequested?"":string.IsNullOrEmpty(response.Text)?
                response.Message??"未返回有效译文":$"{gateway.NameFor(s)} · {timer.Elapsed.TotalSeconds:F2} 秒\n{sample} → {response.Text}";
        }
        catch(OperationCanceledException){GeminiResult.Text="";}
        catch(Exception){GeminiResult.Text="测试失败，请检查 Google 密钥、网络和项目权限";}
        finally{_geminiTesting=false;ShowCloudStatus();}
    }

    private void GlmSave_Click(object sender,RoutedEventArgs e)
    {
        try
        {
            CloudKey.Glm.Save(GlmSecret.Password.Trim());
            _glmTestCancel?.Cancel();
            CloudGateway.Glm.Cancel(true);
            ShowCloudStatus();
        }
        catch(ArgumentException){GlmStatus.Text="请粘贴完整的 API Key";}
        catch(Exception){GlmStatus.Text="无法加密保存密钥，请检查账户和磁盘权限";}
        finally{GlmSecret.Clear();}
    }

    private bool ConfirmKeyRemoval(string name, bool active) =>
        Confirm($"删除 {name} 密钥？", "将删除此 Windows 账户保存的密钥，不会在服务商处撤销密钥。" +
            (active ? "当前服务将关闭，切回内置引擎。" : ""), "删除密钥", destructive: true);

    private void GlmDelete_Click(object sender,RoutedEventArgs e)
    {
        if (!ConfirmKeyRemoval("智谱", _settings.GlmEnabled)) return;
        _glmTestCancel?.Cancel();
        GlmSecret.Clear();
        if(_settings.GlmEnabled){LeaveCloud();SaveEngineOptions();}
        CloudGateway.Glm.Cancel(true);
        try{CloudKey.Glm.Remove();ShowCloudStatus();GlmStatus.Text="已删除本机密钥";}
        catch(Exception){GlmStatus.Text="密钥删除失败，请检查账户权限";}
    }

    private async void GlmTest_Click(object sender,RoutedEventArgs e)
    {
        if(_glmTestCancel!=null){_glmTestCancel.Cancel();return;}
        if(_settings.PrivacyMode || !CloudKey.Glm.Exists)return;
        using var cancel=new CancellationTokenSource();
        _glmTestCancel=cancel;
        GlmTest.Content="停止测试";
        GlmReport.Visibility=Visibility.Visible;
        GlmReport.Clear();
        try{
            await GlmBench.Run(true,line=>Dispatcher.InvokeAsync(()=>{GlmReport.AppendText(line+"\n");GlmReport.ScrollToEnd();}),cancel.Token);
        }
        catch(OperationCanceledException){GlmStatus.Text="测试已停止";}
        catch(Exception){GlmStatus.Text="测试未完成，请检查网络、密钥和本地模型";}
        finally{_glmTestCancel=null;GlmTest.Content="对比实测";}
    }
}
