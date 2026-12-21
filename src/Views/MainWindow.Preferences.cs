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
    private void ApplySettingsToUi()
    {
        _isInitializingUi = true;
        ContextCheck.IsChecked = _settings.UseContext;
        PrivateCheck.IsChecked = _settings.PrivacyMode;
        TranslateCacheCheck.IsChecked = _settings.CacheTranslations;
        SaveHistoryCheck.IsChecked = _settings.SaveHistory;
        HistoryDays.Value = _settings.HistoryDays;
        CacheSize.Value = _settings.CacheLimitMb;
        CloseToTrayCheck.IsChecked = _settings.CloseToTray;
        ClosePreference_Changed(this,new RoutedEventArgs());
        MouseSelectCheck.IsChecked = _settings.MouseSelectionEnabled;
        MouseSelectDirectCheck.IsChecked = _settings.MouseSelectionDirectPopup;
        ImmersiveSubtitleCheck.IsChecked = _settings.UseImmersiveSubtitleBar;
        RefreshSubtitleOptions();
        ( _settings.Theme switch { "Light" => LightTheme, "System" => SystemTheme, _ => DarkTheme }).IsChecked = true;
        ( _settings.Accent switch { "Mint" => MintAccent, "Violet" => VioletAccent, _ => BlueAccent }).IsChecked = true;
        ReduceMotionCheck.IsChecked = _settings.ReduceMotion;
        ApplyInterfaceZoom(_settings.InterfacePercent);
        ReadingSizeSlider.Value = _settings.ReadingSize;
        GlassSlider.Value = _settings.GlassOpacity;
        var voices=new ViewModels.VoiceSettingsViewModel(_settings.JapaneseSpeaker,LearningVoice.Available);
        VoiceChoices.DataContext=voices;
        SpeechService.Speaker=voices.ActiveId;
        RateSlider.Value=SpeechService.Rate=Math.Clamp(_settings.SpeechRate,.5,1.5);
        RepeatLine.Value=SpeechService.SentenceRepeats=Math.Clamp(_settings.SentenceRepeats,1,5);
        RepeatPassage.Value=SpeechService.PassageRepeats=Math.Clamp(_settings.PassageRepeats,1,5);
        ShadowDelay.Value=SpeechService.ShadowSeconds=Math.Clamp(_settings.ShadowSeconds,0,10);
        VoiceVolume.Value = SpeechService.Volume = Math.Clamp(_settings.SpeechVolume,0,100);
        AutoReadAloudCheck.IsChecked = _settings.AutoReadAloudEnabled;
        AutoReadSourceRadio.IsChecked = !_settings.AutoReadTranslated;
        AutoReadTransRadio.IsChecked = _settings.AutoReadTranslated;
        ClipboardWatchCheck.IsChecked = _settings.ClipboardWatchEnabled;
        LlmPreviewCheck.IsChecked = _settings.LocalLlmPreviewEnabled;
        SetHorizRadio.IsChecked = _settings.LastOcrLayout == OcrLayoutMode.Horizontal;
        SetVertRadio.IsChecked = _settings.LastOcrLayout == OcrLayoutMode.VerticalManga;
        ContrastCheck.IsChecked = _settings.EnhanceOcrContrast;
        RubyCheck.IsChecked = _settings.FilterMangaRuby;
        OcrJpEnRadio.IsChecked = _settings.OcrLanguage == OcrLanguageMode.JapaneseEnglish;
        OcrZhEnRadio.IsChecked = _settings.OcrLanguage == OcrLanguageMode.ChineseEnglish;
        PopupOpacitySlider.Value = _settings.PopupOpacity;

        _customDirty=false;
        CustomAddress.Text=_settings.CustomApiEndpoint;
        CustomModels.Text=_settings.CustomApiModels;
        if(!CloudGateway.Active(_settings) || !Configured(CloudGateway.Selected(_settings)))
            _settings.CustomApiEnabled=_settings.GeminiEnabled=_settings.GlmEnabled=false;
        (_settings.GeminiTier switch {"carbon"=>GeminiCarbon,"lite"=>GeminiLite,_=>GeminiHydrogen}).IsChecked=true;
        (CloudGateway.DailyLimit(_settings) switch {500=>Limit500,2000=>Limit2000,_=>Limit100}).IsChecked=true;
        SelectedEngine().IsChecked=true;
        ShowCloudStatus();
        (_settings.Device == "GPU" ? DeviceGpu : _settings.Device == "CPU" ? DeviceCpu : DeviceAuto).IsChecked = true;
        CpuThreads.Maximum = Environment.ProcessorCount;
        CpuThreads.Value = _settings.Threads;
        IdleTime.Value = _settings.IdleMinutes;
        LocalLlmCheck.IsChecked = _settings.LocalLlmEnabled;
        CustomPrompt.Text=_settings.TranslationInstruction;
        TemperatureBox.Text=_settings.SamplingTemperature.ToString();
        TopPBox.Text=_settings.SamplingTopP.ToString();
        ListModels();
        LlmEndpointBox.Text = _settings.LocalLlmEndpoint;
        LlmModelBox.Text = _settings.LocalLlmModel;
        UpdateLocalLlmBoxVisualState();
        UpdateSelectionTileVisualState();
        _isInitializingUi = false;
    }

    private void MouseSelect_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializingUi) return;
        _settings.MouseSelectionEnabled = MouseSelectCheck.IsChecked == true;
        _settingsStorage.Save(_settings);
        SyncMouseHookState();
        StatusBarLeftText.Text = _settings.MouseSelectionEnabled
            ? (_settings.MouseSelectionDirectPopup?"自动划词已开启，选中文字直接显示译文":"自动划词已开启，选中文字显示浮标")
            : "已关闭自动划词，手动取词仍可用";
    }

    private void MouseSelectDirect_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializingUi) return;
        _settings.MouseSelectionDirectPopup = MouseSelectDirectCheck.IsChecked == true;
        UpdateSelectionTileVisualState();
        _settingsStorage.Save(_settings);
        StatusBarLeftText.Text = _settings.MouseSelectionDirectPopup
            ? "已切换为：划词直接弹出完整译文浮窗"
            : "已切换为：划词先出悬浮球，点击展开译文";
    }

    private readonly Dictionary<(string?,double,double,Scene),SnipResult> _areas=new();
    private void RefreshSubtitleOptions()
    {
        _settings.SubtitleMode=Math.Clamp(_settings.SubtitleMode,0,2);
        _settings.SubtitleSize=Math.Clamp(_settings.SubtitleSize,12,32);
        RefreshTriggerControls();
        SubDirection.Content="字幕方向 · "+SubtitleDirection.Label(_settings)+" ▾";
        SubMode.Content=SubtitleModes[_settings.SubtitleMode]+" ▾";
        SubSize.Content=$"字号 {_settings.SubtitleSize} ▾";
        SubBalance.Content="游戏 · "+SubtitleSpeeds[SpeedIndex]+" ▾";
        RefreshGamePanel();
        SubReuse.Content=_settings.ReuseSubtitleArea?"复用本次区域":"每次框选";
    }

    private static readonly string[] SubtitleModes=["双语字幕","只看译文","只看原文"];
    private static readonly string[] SubtitleSpeeds=["质量优先","均衡","仅最新句"];
    private int SpeedIndex=>!_settings.BalancedSubtitles?2:_settings.QualitySubtitles?0:1;

    private void AddViewOptions(ItemsControl host,Button button)
    {
        var selected=button==SubSize?_settings.SubtitleSize:button==SubMode?_settings.SubtitleMode:SpeedIndex;
        var values=button==SubSize?Enumerable.Range(6,11).Select(n=>2*n).Append(selected).Distinct().Order().ToArray():[0,1,2];
        foreach(var value in values)
        {
            string label=button==SubSize?$"字号 {value}":button==SubMode?SubtitleModes[value]:SubtitleSpeeds[value];
            var item=new MenuItem{Header=label,IsChecked=selected==value};
            item.Click+=(_,_)=>{
                if(selected==value)return;
                bool refresh=false;
                if(button==SubSize)_settings.SubtitleSize=value;
                else if(button==SubMode)
                {
                    refresh=value==2 || _settings.SubtitleMode==2;
                    _settings.SubtitleMode=value;
                }
                else
                {
                    _settings.BalancedSubtitles=value!=2;
                    _settings.QualitySubtitles=value==0;
                }
                RefreshSubtitleOptions();
                _settingsStorage.Save(_settings);
                if(refresh)RefreshActiveSubtitle();
                else if(button!=SubBalance)_subtitleBar?.ApplyView(_settings.SubtitleMode,_settings.SubtitleSize);
                StatusBarLeftText.Text="字幕设置已更新";
            };
            host.Items.Add(item);
        }
    }

    private void SubtitleOptions_Click(object sender,RoutedEventArgs e)
    {
        if(sender==SubReuse)
        {
            _areas.Clear();
            _settings.ReuseSubtitleArea=!_settings.ReuseSubtitleArea;
            RefreshSubtitleOptions();
            _settingsStorage.Save(_settings);
            return;
        }
        var button=(Button)sender;
        var menu=NewMenu(button);
        AddViewOptions(menu,button);
        ShowChoices(button,menu);
    }

    private void ImmersiveSubtitle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializingUi) return;
        _settings.UseImmersiveSubtitleBar = ImmersiveSubtitleCheck.IsChecked == true;
        RefreshTriggerControls();
        _settingsStorage.Save(_settings);
        RefreshActiveSubtitle();
        StatusBarLeftText.Text = _settings.UseImmersiveSubtitleBar
            ? "字幕监控将使用沉浸式无框字幕条"
            : "字幕监控将使用完整拆词浮窗";
    }

    private void AutoReadAloud_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializingUi) return;
        _settings.AutoReadAloudEnabled = AutoReadAloudCheck.IsChecked == true;
        _settingsStorage.Save(_settings);
        StatusBarLeftText.Text = _settings.AutoReadAloudEnabled
            ? $"已开启自动连读（目标：{(_settings.AutoReadTranslated ? "译文" : "原文")}）"
            : "已关闭自动连读";
    }

    private async void ClipboardWatch_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializingUi) return;
        _settings.ClipboardWatchEnabled = ClipboardWatchCheck.IsChecked == true;
        _settingsStorage.Save(_settings);
        if (_settings.ClipboardWatchEnabled)
        {
            StatusBarLeftText.Text = "剪贴板自动翻译已开启（原生事件监听 · 零轮询）";
            uint sequence=Win32Interop.GetClipboardSequenceNumber();
            var current=await TryGetClipboardTextAsync(sequence);
            if(_settings.ClipboardWatchEnabled && !_isExplicitExit && sequence==Win32Interop.GetClipboardSequenceNumber())
                _lastClipboardText=current?.Trim()??"";
        }
        else
        {
            StatusBarLeftText.Text = "剪贴板自动翻译已关闭";
        }
    }

    private void LlmPreviewCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializingUi || MainInputBox is null) return;
        _settings.LocalLlmPreviewEnabled = LlmPreviewCheck.IsChecked == true;
        _settingsStorage.Save(_settings);
        RenderMainTranslation(MainInputBox.Text);
    }

    private void DefaultLayout_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializingUi || SetVertRadio is null) return;
        _settings.LastOcrLayout = SetVertRadio.IsChecked == true ? OcrLayoutMode.VerticalManga : OcrLayoutMode.Horizontal;
        _settingsStorage.Save(_settings);
    }

    private void OcrOptions_Click(object sender, RoutedEventArgs e)
    {
        _settings.EnhanceOcrContrast = ContrastCheck.IsChecked == true;
        _settings.FilterMangaRuby = RubyCheck.IsChecked == true;
        _settingsStorage.Save(_settings);
        if(_monitorWindow?.DirectText==false)RefreshActiveSubtitle();
    }

    private void OcrLanguage_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializingUi || OcrZhEnRadio is null) return;
        var old=SubtitleDirection.Ocr(_settings);
        _settings.OcrLanguage = OcrZhEnRadio.IsChecked == true
            ? OcrLanguageMode.ChineseEnglish
            : OcrLanguageMode.JapaneseEnglish;
        if(old!=SubtitleDirection.Ocr(_settings))SwitchMonitorLanguage(false);
        _=_settingsStorage.SaveSoonAsync(_settings);
        StatusBarLeftText.Text = _settings.OcrLanguage == OcrLanguageMode.ChineseEnglish
            ? "OCR 已切换为：中 / 英识别"
            : "OCR 已切换为：日 / 英识别";
    }

    private void PopupOpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializingUi) return;
        _settings.PopupOpacity = e.NewValue;
        Appearance.UpdatePopup(e.NewValue);
        _=_settingsStorage.SaveSoonAsync(_settings);
    }

    private void LocalLlmCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializingUi) return;
        _settings.LocalLlmEnabled = LocalLlmCheck.IsChecked == true;
        if (!_settings.LocalLlmEnabled)
        {
            if(_settings.OnlineEnabled)LeaveCloud();
            _=ReleaseWorkerAsync();
        }
        RefreshHomeControls();
        RefreshActiveSubtitle();
        UpdateLocalLlmBoxVisualState();
        _settingsStorage.Save(_settings);
        if (MainInputBox is not null)
            RenderMainTranslation(MainInputBox.Text);
    }

    private void LocalConfigChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isInitializingUi && ApplyLocalConfig != null) RefreshLocalDraft();
    }

    private void RefreshLocalDraft()
    {
        string endpoint = LlmEndpointBox.Text.Trim();
        string model = LlmModelBox.Text.Trim();
        bool changed = endpoint != _settings.LocalLlmEndpoint || model != _settings.LocalLlmModel;
        string? issue = !LocalLlmService.IsLocalEndpoint(endpoint) ? "请填写本机地址，例如 http://127.0.0.1:11434/v1/chat/completions" :
            model.Length == 0 ? "请填写本机服务中的模型 ID" : null;
        ApplyLocalConfig.IsEnabled = changed && issue == null;
        RevertLocalConfig.Visibility = changed ? Visibility.Visible : Visibility.Collapsed;
        LocalConfigHint.SetResourceReference(ForegroundProperty, issue == null ? "TextSecondaryBrush" : "IosRedBrush");
        LocalConfigHint.Text = issue ?? (changed ? "尚未应用，仍使用上次保存的配置" : "仅连接本机的 OpenAI 兼容服务");
    }

    private void RevertLocalConfig_Click(object sender, RoutedEventArgs e)
    {
        LlmEndpointBox.Text = _settings.LocalLlmEndpoint;
        LlmModelBox.Text = _settings.LocalLlmModel;
        RefreshLocalDraft();
    }

    private void ApplyLocalConfig_Click(object sender, RoutedEventArgs e)
    {
        RefreshLocalDraft();
        if (!ApplyLocalConfig.IsEnabled || _settings.PrivacyMode || _settings.UseBundledModel) return;
        var previous = (_settings.LocalLlmEndpoint, _settings.LocalLlmModel);
        _settings.LocalLlmEndpoint = LlmEndpointBox.Text.Trim();
        _settings.LocalLlmModel = LlmModelBox.Text.Trim();
        if (!_settingsStorage.TrySave(_settings))
        {
            (_settings.LocalLlmEndpoint, _settings.LocalLlmModel) = previous;
            LocalConfigHint.Text = "未能保存，已保留原配置。请检查存储位置。";
            return;
        }
        SaveEngineOptions();
        LocalConfigHint.Text = "已应用，新请求将使用这组配置";
        StatusBarLeftText.Text = "已更新本机接口";
    }

    private void OpenUserDictDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            AppPaths.EnsureDirectoriesExist();
            Process.Start(new ProcessStartInfo("explorer.exe", AppPaths.UserDictsDir) { UseShellExecute = true });
        }
        catch { }
    }

    private void ReloadUserDicts_Click(object sender, RoutedEventArgs e)
    {
        int count = _dict.ReloadUserDictionaries();
        RefreshDictStatsDisplay();
        RenderMainTranslation(MainInputBox.Text);
        StatusBarLeftText.Text = $"已热重载用户词库（当前 {count} 条自定义词条）";
    }
}
