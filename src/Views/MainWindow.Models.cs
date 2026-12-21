using System.IO;
using System.Windows;
using System.Windows.Controls;
using Ether.Models;
using Ether.Services;
using Microsoft.Win32;

namespace Ether.Views;

public partial class MainWindow
{
    private void ListModels()
    {
        ModelOptions.Children.Clear();
        var options = new List<string> { "" };
        options.AddRange(LocalEngine.Library.Discover());
        options.AddRange(_settings.ExtraModels.Where(f=>File.Exists(f) && !options.Contains(f)));
        if (!options.Contains(_settings.ModelPath) && !string.IsNullOrEmpty(_settings.ModelPath))
            options.Add(_settings.ModelPath);
        foreach (string file in options)
        {
            var path = LocalEngine.Library.Resolve(file);
            var label = file=="" ? "自动选择 · 按语言和场景分配" :
                (ModelLibrary.IsManaged(file)?"已安装 · ":"")+Path.GetFileNameWithoutExtension(file) + (File.Exists(path) ? $"    {new FileInfo(path).Length/1073741824d:0.00} GiB" : "    文件缺失");
            var radio = new RadioButton { Content = label, ToolTip = file=="" ? label : path,
                Style = (Style)FindResource("IosSegmentedRadioStyle"), IsChecked = _settings.ModelPath==file,
                HorizontalAlignment = HorizontalAlignment.Left };
            radio.Checked += (_,_) =>
            {
                if (_isInitializingUi || _settings.ModelPath == file) return;
                _homeModel="";
                _settings.ModelRoutes.Clear();
                _settings.ModelPath = file;
                SaveEngineOptions();
            };
            ModelOptions.Children.Add(radio);
        }
        RefreshModelStatus();
    }

    private void RefreshModelStatus()
    {
        RemoveModel.IsEnabled=ModelLibrary.IsManaged(_settings.ModelPath);
        ModelState.Text = File.Exists(LocalEngine.Executable) ? LocalEngine.State : "推理引擎未安装";
        ModelInfo.Text="点按场景可单独指定模型。在线翻译不可用时，按这里的设置回退。";
        BuildRoutes();
        RefreshHomeControls();
    }

    private void EngineChanged(object sender,RoutedEventArgs e)
    {
        if (_isInitializingUi) return;
        if(sender==CpuThreads || sender==IdleTime)
        {
            // Both engines include thread count in their worker identity and
            // arm the idle timer when a request finishes. Leave active work alone.
            _settings.Threads=(int)CpuThreads.Value;
            _settings.IdleMinutes=(int)IdleTime.Value;
            _=_settingsStorage.SaveSoonAsync(_settings);
            StatusBarLeftText.Text="已调整资源设置，下次使用本地模型时生效";
            return;
        }
        if(sender==BuiltInEngine || sender==ExternalEngine)
        {
            _glmTestCancel?.Cancel();
            _settings.CustomApiEnabled=_settings.GeminiEnabled=_settings.GlmEnabled=false;
            _homeModel="";
            CloudGateway.CancelAll();
            ShowCloudStatus();
        }
        _settings.UseBundledModel = ExternalEngine.IsChecked != true;
        _settings.Device = DeviceCpu.IsChecked == true ? "CPU" : DeviceGpu.IsChecked == true ? "GPU" : "Auto";
        SaveEngineOptions();
    }

    private void SaveEngineOptions(bool release=false)
    {
        bool reuse=!release && _settings.UseBundledModel && _settings.LocalLlmEnabled && !_settings.OnlineEnabled;
        _=ReleaseWorkerAsync(reuseIdle:reuse);
        _=_settingsStorage.SaveSoonAsync(_settings);
        UpdateLocalLlmBoxVisualState();
        RefreshModelStatus();
        SyncMonitorInput();
        ScheduleMonitorRefresh();
        StatusBarLeftText.Text = "已更新模型配置";
    }

    private int _modelChange;
    private async void ScheduleMonitorRefresh()
    {
        if(_monitorWindow is not {} window)return;
        int version=++_modelChange;
        int direction=_directionGeneration;
        await Task.Delay(320);
        if(version==_modelChange && direction==_directionGeneration && window==_monitorWindow)
            SwitchMonitorLanguage(targetOnly:true);
    }

    private int _releaseSerial;
    private async Task ReleaseWorkerAsync(Func<Task>? maintenance=null,bool reuseIdle=false)
    {
        int release=++_releaseSerial;
        _modelChange++;
        CaptureInterrupted();
        CancelMainRequest();
        _session.Context.Clear();
        _monitorSession?.CancelLine();
        _subtitleBar?.ClearPrevious();
        _monitorSession?.Captions.Context.Clear();
        _popupWindow?.CancelRefinement();
        _monitorPopup?.CancelRefinement();
        await (reuseIdle && maintenance==null ? LocalEngine.ReconfigureAsync() : LocalEngine.StopAsync(maintenance));
        if(maintenance==null && release==_releaseSerial && !_isExplicitExit)
        {
            ModelState.Text=File.Exists(LocalEngine.Executable)?LocalEngine.State:"推理引擎未安装";
            RefreshRuntime();
        }
    }

    private async void UnloadModel_Click(object sender,RoutedEventArgs e)
    {
        var release=ReleaseWorkerAsync();
        int version=_modelChange;
        StatusBarLeftText.Text="正在释放内置模型…";
        await release;
        if(version!=_modelChange || _isExplicitExit)return;
        RefreshModelStatus();
        StatusBarLeftText.Text = "已释放内置模型";
    }

    private bool _exitAfterInstall;
    private CancellationTokenSource? _installation;
    private async void InstallModel_Click(object sender,RoutedEventArgs e)
    {
        if(_installation!=null){ _installation.Cancel();return; }
        var picker=new OpenFileDialog{Title="安装离线模型副本",Filter="GGUF 模型|*.gguf"};
        if(picker.ShowDialog(this)!=true)return;
        var file=picker.FileName;
        if(ResourceCatalog.FindModel(Path.GetFileName(file))==null)
        { ModelInfo.Text="清单中没有这个模型，请使用引用功能。";return; }
        long length;
        try { length=new FileInfo(file).Length; }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {ModelInfo.Text=ex.Message;return;}
        if (!Confirm("安装模型？", $"复制并校验 {Path.GetFileName(file)}，预计占用 {length/1073741824d:F2} GiB。原文件保留。", "安装副本")) return;
        using var cancel=new CancellationTokenSource();
        _installation=cancel;
        InstallExpansion.IsEnabled=VerifyResources.IsEnabled=MangaPack.IsEnabled=false;
        InstallModel.Content="取消安装";
        ModelInfo.Text="正在复制和校验，完成后可在列表选择。";
        try
        {
            await LocalEngine.Library.InstallAsync(file,cancel.Token);
            ListModels();
            ModelInfo.Text="安装成功。选择带有「已安装」标记的模型即可使用。";
        }
        catch(OperationCanceledException){ ModelInfo.Text="安装已取消"; }
        catch(Exception ex){ ModelInfo.Text="安装失败 · "+ex.Message; }
        finally
        {
            InstallModel.Content="安装副本…";
            _installation=null;
            InstallExpansion.IsEnabled=VerifyResources.IsEnabled=MangaPack.IsEnabled=true;
            if(_exitAfterInstall) ExitApplication();
        }
    }

    private async void RemoveModel_Click(object sender,RoutedEventArgs e)
    {
        string name=_settings.ModelPath;
        if(!ModelLibrary.IsManaged(name))return;
        if(_installation!=null || _resourceCheck!=null || _expansion!=null){ModelInfo.Text="请等待正在进行的安装或校验完成。";return;}
        if (!Confirm("移除模型副本？", $"将 {name} 移入回收站。只移除安装副本，保留原文件。",
            "移除副本", destructive: true)) return;
        RemoveModel.IsEnabled=false;
        try
        {
            await ReleaseWorkerAsync(()=>LocalEngine.Library.RecycleAsync(name));
            if(_settings.ModelPath==name) ResetModel_Click(sender,e);
            else ListModels();
        }
        catch(Exception ex){RefreshModelStatus();ModelInfo.Text="未移除 · "+ex.Message;}
    }

    private void ResetModel_Click(object sender,RoutedEventArgs e)
    {
        _settings.ModelRoutes.Clear();
        _settings.ModelPath=string.Empty;
        SaveEngineOptions(release:true);
        ListModels();
    }

    private void SelectModel_Click(object sender,RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Title = "引用已有模型", Filter = "GGUF 模型|*.gguf" };
        if (picker.ShowDialog(this) != true) return;
        try
        {
            if (!LocalEngine.LooksLikeModel(picker.FileName)) throw new IOException("GGUF 文件头无效或不受支持");
            _settings.ModelRoutes.Clear();
            if(!_settings.ExtraModels.Contains(picker.FileName) && Path.GetDirectoryName(picker.FileName)!=LocalEngine.ModelDir)
                _settings.ExtraModels.Add(picker.FileName);
            _settings.ModelPath = string.Equals(Path.GetDirectoryName(picker.FileName),LocalEngine.ModelDir,StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileName(picker.FileName) : picker.FileName;
            SaveEngineOptions();
            ListModels();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ModelInfo.Text=ex.Message; }
    }

    private async void VerifyModel_Click(object sender,RoutedEventArgs e)
    {
        var file = LocalEngine.ResolveModel(_settings,_settings.Scene);
        if (!File.Exists(file)) { ModelInfo.Text="未找到当前模型"; return; }
        var button = (Button)sender;
        button.IsEnabled=false;
        ModelInfo.Text="正在校验…";
        try
        {
            var hash=await ModelLibrary.HashAsync(file);
            string? expected=ResourceCatalog.FindModel(Path.GetFileName(file))?.Sha256;
            ModelInfo.Text=Path.GetFileName(file)+"\n"+(expected==null ? "请核对来源提供的 SHA-256\n"+hash :
                expected==hash ? "SHA-256 校验通过" : "校验失败，请检查模型版本或重新导入");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ModelInfo.Text=ex.Message; }
        finally { button.IsEnabled=true; }
    }
}
