using System.Windows;
using Ether.Models;
using Ether.Services;

namespace Ether.Views;

public partial class MainWindow
{
    private bool _customDirty,_customTesting;

    private void ShowCustomStatus()
    {
        var configured=!_customDirty && CustomApi.Configured(_settings);
        CustomDelete.IsEnabled = !string.IsNullOrWhiteSpace(_settings.CustomApiEndpoint) || System.IO.File.Exists(CustomApi.KeyPath);
        CustomTest.IsEnabled=!_customDirty && !_customTesting && !_settings.PrivacyMode && configured;
        CustomStatus.Text=_settings.PrivacyMode?"隐私模式 · 仅离线":_customDirty?"有未保存的修改":
            !configured?"尚未配置":(_settings.CustomApiEnabled?"在线 · ":"已保存 · ")+_settings.CustomApiModel;
    }

    private void CustomDraftChanged(object sender,RoutedEventArgs e)
    {
        if(_isInitializingUi)return;
        _customDirty=CustomSecret.Password.Length!=0 || CustomAddress.Text!=_settings.CustomApiEndpoint ||
            CustomModels.Text!=_settings.CustomApiModels;
        CustomResult.Text="";
        ShowCustomStatus();
    }

    private void CustomSave_Click(object sender,RoutedEventArgs e)
    {
        var address=CustomApi.Normalize(CustomAddress.Text);
        var models=CustomApi.Models(CustomModels.Text);
        if(address==null){CustomResult.Text="请填写 HTTPS 地址，不要包含账户、密钥、查询参数或锚点。本机服务请用本机兼容接口。";return;}
        if(models.Length==0){CustomResult.Text="请填入有效的模型 ID，多个 ID 用逗号分隔。";return;}
        var key=CustomApi.Key(address);
        string secret=CustomSecret.Password.Trim();
        bool same=address.AbsoluteUri==_settings.CustomApiEndpoint;
        try
        {
            if(secret.Length==0 && (!same || !CustomApi.Configured(_settings)))
            {
                CustomResult.Text="首次配置或更换地址时请填写该服务的 API Key。";
                return;
            }
            if(secret.Length!=0)key.Save(secret);
            CloudGateway.Custom.Cancel(true);
            bool wasActive=_settings.CustomApiEnabled;
            if(wasActive && (!same || secret.Length!=0))LeaveCloud();
            _settings.CustomApiEndpoint=address.AbsoluteUri;
            _settings.CustomApiModels=string.Join(", ",models);
            if(!same || !models.Contains(_settings.CustomApiModel))_settings.CustomApiModel=models[0];
            CustomAddress.Text=_settings.CustomApiEndpoint;
            CustomModels.Text=_settings.CustomApiModels;
            CustomSecret.Clear();
            _customDirty=false;
            if(!_settingsStorage.TrySave(_settings))throw new System.IO.IOException();
            if(wasActive)SaveEngineOptions();
            else RefreshHomeControls();
            ShowCustomStatus();
            CustomResult.Text="已保存 "+models.Length+" 个模型。测试时使用 "+_settings.CustomApiModel+"。";
        }
        catch(ArgumentException){CustomResult.Text="密钥格式有误，请直接粘贴密钥，不要添加 Bearer 前缀。";}
        catch(Exception){CustomResult.Text="保存失败，请检查当前账户权限。";}
    }

    private void CustomDelete_Click(object sender,RoutedEventArgs e)
    {
        if (!Confirm("删除自定义 API？", "将删除本机保存的接口、模型名和加密密钥。此操作无法撤销。",
            "删除配置", destructive: true)) return;
        CloudGateway.Custom.Cancel(true);
        bool wasActive=_settings.CustomApiEnabled;
        if(wasActive)LeaveCloud();
        try
        {
            new CloudKey(CustomApi.KeyPath).Remove();
            _settings.CustomApiModel=_settings.CustomApiModels=_settings.CustomApiEndpoint="";
            CustomAddress.Clear();CustomModels.Clear();CustomSecret.Clear();
            _customDirty=false;
            if(!_settingsStorage.TrySave(_settings))throw new System.IO.IOException();
            ShowCustomStatus();
            CustomResult.Text="配置已删除";
        }
        catch(Exception){CustomResult.Text="删除失败，请检查当前账户权限。";}
        finally{if(wasActive)SaveEngineOptions();}
    }

    private async void CustomTest_Click(object sender,RoutedEventArgs e)
    {
        if(_customTesting || _customDirty || _settings.PrivacyMode || !CustomApi.Configured(_settings))return;
        var gateway=CloudGateway.Custom;
        var token=gateway.Session;
        var options=new AppSettings{LocalLlmEnabled=true,UseBundledModel=true,CustomApiEnabled=true,
            CustomApiEndpoint=_settings.CustomApiEndpoint,CustomApiModel=_settings.CustomApiModel,
            CustomApiModels=_settings.CustomApiModels,CacheTranslations=false};
        const string sample="明日の朝、駅で会いましょう。";
        _customTesting=true;
        CustomTest.IsEnabled=false;
        CustomResult.Text="正在测试…";
        var timer=System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var response=await LocalLlmService.TranslateAsync(sample,SourceLanguage.Japanese,ChineseTargetLanguage.Japanese,
                options,token,Scene.Game,force:true,gateway:gateway,fallback:false);
            if(!token.IsCancellationRequested && !_customDirty)
                CustomResult.Text=string.IsNullOrEmpty(response.Text)?response.Message??"没有收到有效译文":
                    $"{options.CustomApiModel} · {timer.Elapsed.TotalSeconds:F2} 秒\n{sample} → {response.Text}";
        }
        catch(OperationCanceledException){CustomResult.Text="";}
        catch(Exception){CustomResult.Text="测试失败，请检查接口地址、模型名、密钥和网络。";}
        finally{_customTesting=false;ShowCustomStatus();}
    }
}
