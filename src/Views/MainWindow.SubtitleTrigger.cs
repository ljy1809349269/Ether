using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ether.Models;
using Ether.Services;

namespace Ether.Views;

public partial class MainWindow
{
    private string _captionKeyLabel="";
    private bool _updatingTrigger;
    private long _lastCaptionClick;
    private CancellationToken _explicitLine=new(true);
    private bool SourceOnly=>_settings.UseImmersiveSubtitleBar && _settings.SubtitleMode==2;
    private string CaptionKeyHint=>_captionKeyLabel switch
    {
        "冲突"=>"快捷键被占用，可在设置中修改",
        "未设置" or ""=>"可在设置中绑定快捷键",
        _=>_captionKeyLabel
    };

    private void Trigger_Checked(object sender,RoutedEventArgs e)
    {
        if(_isInitializingUi || _updatingTrigger || TriggerChoices==null)return;
        int index=TriggerChoices.Children.IndexOf((RadioButton)sender);
        if(index>=0)ChangeTrigger((SubtitleTrigger)index);
    }

    private void ShowTriggerMenu(object sender,RoutedEventArgs e)
    {
        var button=(Button)sender;
        var menu=NewMenu(button);
        Section(menu,"字幕翻译时机");
        foreach(var mode in Enum.GetValues<SubtitleTrigger>())
        {
            var title=new StackPanel{Margin=new Thickness(0,3,8,3)};
            title.Children.Add(new TextBlock{Text=SubtitleTriggerPolicy.Label(mode),FontWeight=FontWeights.SemiBold});
            title.Children.Add(new TextBlock{Text=SubtitleTriggerPolicy.Hint(mode),Opacity=.82,FontSize=12,Margin=new Thickness(0,3,0,0)});
            var item=new MenuItem{Header=title,IsChecked=mode==_settings.CaptionTrigger};
            System.Windows.Automation.AutomationProperties.SetName(item,SubtitleTriggerPolicy.Label(mode));
            item.Click+=(_,_)=>ChangeTrigger(mode);
            menu.Items.Add(item);
        }
        if(_monitorWindow is {DirectText:false,HasWindow:true} monitor)
        {
            menu.Items.Add(new Separator());
            var protect=new MenuItem{Header="仅监控原窗口",IsChecked=monitor.ProtectWindow,
                ToolTip="跟随原窗口移动和缩放，遮挡或最小化时暂停。关闭后监控固定屏幕区域，包括其他窗口的内容。"};
            protect.Click+=(_,_)=>monitor.SetProtection(!monitor.ProtectWindow);
            menu.Items.Add(protect);
        }
        if(_monitorWindow!=null && _settings.UseImmersiveSubtitleBar)
        {
            Section(menu,"本次监控");
            var pass=new MenuItem{Header="鼠标穿透字幕条",IsChecked=_subtitleBar?.ClickThrough==true,
                ToolTip="让鼠标直接操作游戏。可在监控框的翻译时机菜单关闭。"};
            pass.Click+=(_,_)=>{
                if(_monitorWindow==null)return;
                var bar=EnsureSubtitleBar();
                bar.SetClickThrough(!bar.ClickThrough);
                RefreshTriggerControls();
            };
            menu.Items.Add(pass);
            var reset=new MenuItem{Header="字幕条归位",IsEnabled=_subtitleBar?.IsVisible==true};
            reset.Click+=(_,_)=>_subtitleBar?.ResetPosition();
            menu.Items.Add(reset);
            if(!_settings.PrivacyMode && _recentCaptions.Count>0)
            {
                var recent=new MenuItem{Header="最近对白"};
                foreach(var entry in _recentCaptions)
                {
                    var title=new TextBlock{Text=entry.Output.ReplaceLineEndings(" "),MaxWidth=350,
                        TextTrimming=TextTrimming.CharacterEllipsis};
                    var option=new MenuItem{Header=title,ToolTip=entry.Lookup.SourceText};
                    option.Click+=(_,_)=>{
                        if(!_settings.PrivacyMode && _recentCaptions.Contains(entry))OpenCaption(entry);
                    };
                    recent.Items.Add(option);
                }
                menu.Items.Add(recent);
            }
        }
        ShowChoices(button,menu);
    }

    private void ChangeTrigger(SubtitleTrigger mode)
    {
        if(mode==_settings.CaptionTrigger)return;
        _settings.CaptionTrigger=mode;
        RefreshTriggerControls();
        _=_settingsStorage.SaveSoonAsync(_settings);
        _lastCaptionClick=0;
        // A mode change is never an explicit request to translate.
        SwitchMonitorLanguage(targetOnly:true);
        StatusBarLeftText.Text="字幕 · "+SubtitleTriggerPolicy.Label(mode)+"  "+TriggerDescription.Text;
    }

    private void RefreshTriggerControls()
    {
        if(!Enum.IsDefined(_settings.CaptionTrigger))_settings.CaptionTrigger=SubtitleTrigger.Manual;
        var mode=_settings.CaptionTrigger;
        var hint=SubtitleTriggerPolicy.Hint(mode);
        _updatingTrigger=true;
        try { ((RadioButton)TriggerChoices.Children[(int)mode]).IsChecked=true; }
        finally {_updatingTrigger=false;}
        TriggerDescription.Text=SourceOnly?"当前只显示原文。选择双语字幕或只看译文后即可翻译。":
            hint+(mode==SubtitleTrigger.Manual?"  ·  "+CaptionKeyHint:"");
        var accent=mode switch
        {
            SubtitleTrigger.Manual=>Color.FromRgb(255,209,136),
            SubtitleTrigger.Stable=>Color.FromRgb(169,207,255),
            _=>Color.FromRgb(124,228,195)
        };
        var brush=new SolidColorBrush(accent);
        brush.Freeze();
        void Apply(Button trigger,Button translate)
        {
            trigger.Content=SubtitleTriggerPolicy.Label(mode)+" ▾";
            trigger.Foreground=brush;
            if(_subtitleBar?.ClickThrough==true && _monitorWindow?.TriggerButton==trigger)
                trigger.Content=SubtitleTriggerPolicy.Label(mode)+" · 穿透 ▾";
            trigger.ToolTip=_subtitleBar?.ClickThrough==true?"字幕条已穿透鼠标，点击菜单可关闭":hint;
            translate.IsEnabled=!SourceOnly && _explicitLine.IsCancellationRequested && _monitorWindow?.Blocked!=true;
            bool capture=mode==SubtitleTrigger.Realtime && _monitorWindow is {DirectText:false} active && translate==active.CaptureButton;
            translate.Content=!_explicitLine.IsCancellationRequested?"翻译中":capture?"捕获":"翻译";
            translate.ToolTip=SourceOnly?TriggerDescription.Text:"翻译当前字幕 · "+CaptionKeyHint;
            ToolTipService.SetShowOnDisabled(translate,true);
        }
        if(_monitorWindow is {} frame)
        {
            Apply(frame.TriggerButton,frame.CaptureButton);
            frame.StateDot.Fill=frame.Blocked?Brushes.NavajoWhite:brush;
        }
        RefreshGamePanel();
        if(_subtitleBar is {} bar)
        {
            Apply(bar.TriggerButton,bar.TranslateButton);
            bar.KeepActionsVisible(mode==SubtitleTrigger.Manual && !SourceOnly);
        }
    }

    private async void RequestCurrentCaption()
    {
        if(_monitorWindow is not {} window || _monitorSession is not {} session || SourceOnly || !_explicitLine.IsCancellationRequested)return;
        if(window.Blocked)return;
        long now=Environment.TickCount64;
        if(_lastCaptionClick!=0 && now-_lastCaptionClick<350)return;
        _lastCaptionClick=now;
        if(!window.DirectText && _settings.CaptionTrigger==SubtitleTrigger.Realtime)
        {
            window.CaptureNow();
            return;
        }
        if(!_settings.UseImmersiveSubtitleBar)
        {
            _monitorPopup?.TranslateDisplayedCaption();
            return;
        }
        // Translate exactly the displayed OCR text, even if the game advances
        // between drawing the line and pressing the button.
        var text=_lastMonitorOcrText;
        if(string.IsNullOrWhiteSpace(text)){window.SetStatus("等待字幕");return;}
        session.CancelLine();
        _subtitleBar?.ClearPrevious();
        _previousCaption=null;
        var line=_explicitLine=session.NextLine();
        RefreshTriggerControls();
        try
        {
            await TranslateSubtitleAsync(text,window.CaptionArea,MonitorPolicy,Stopwatch.StartNew(),
                line,manual:true,confirmed:true);
        }
        finally
        {
            if(line==_explicitLine)
            {
                _explicitLine=new CancellationToken(true);
                RefreshTriggerControls();
            }
        }
    }
}
