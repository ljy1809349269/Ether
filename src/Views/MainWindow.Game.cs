using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Ether.Models;
using Ether.Services;

namespace Ether.Views;

public partial class MainWindow
{
    private void GameTrigger_Checked(object sender,RoutedEventArgs e)
    {
        if(_isInitializingUi || _updatingTrigger)return;
        int index=GameTriggers.Children.IndexOf((RadioButton)sender);
        if(index>=0)ChangeTrigger((SubtitleTrigger)index);
    }

    private void GameSource_Click(object sender,RoutedEventArgs e)=>_monitorWindow?.ShowSourceMenu(GameSource);
    private void GamePause_Click(object sender,RoutedEventArgs e)
    {
        if(_monitorWindow is {} frame)frame.SetPaused(!frame.Paused);
    }
    private void GameTranslate_Click(object sender,RoutedEventArgs e)=>RequestCurrentCaption();
    private void GameReselect_Click(object sender,RoutedEventArgs e)=>SelectMonitorArea(reselect:true);
    private void GameView_Click(object sender,RoutedEventArgs e)
    {
        var menu=NewMenu(GameView);
        AddViewOptions(menu,SubMode);
        menu.Items.Add(new Separator());
        var sizes=new MenuItem{Header="字幕字号"};
        AddViewOptions(sizes,SubSize);
        menu.Items.Add(sizes);
        ShowChoices(GameView,menu);
    }
    private void OpenCaptionSettings_Click(object sender,RoutedEventArgs e)
    {
        NavSettings_Click(sender,e);
        SelectSettingsGroup("caption");
        SettingsView.UpdateLayout();
        TriggerCard.BringIntoView();
    }

    private void SetGamePreview(string source="",string output="")
    {
        if(_settings.Scene==Scene.Game && SubtitleModelSlot()!=_previousSubtitleSlot)RefreshModelButton();
        GameTargetText.Text=output;
        GameTargetText.Visibility=string.IsNullOrWhiteSpace(output)?Visibility.Collapsed:Visibility.Visible;
        GameSourceText.Text=string.IsNullOrEmpty(source)?
            (_monitorWindow==null?"框选后，这里会同步显示游戏中的对白。":"等待下一句对白…"):source;
    }

    private void RefreshGamePanel()
    {
        if(GameTriggers==null || _settings==null)return;
        var active=_monitorWindow;
        bool paused=active?.Paused==true;
        bool blocked=active?.Blocked==true;
        if(_trayService!=null)_trayService.Paused=paused;
        bool source=active?.InputChoice.Visibility==Visibility.Visible && !paused;
        bool stopped=active==null;
        var label=active?.StatusText.Text??"准备捕获";
        bool issue=blocked || label is "等待窗口" or "等待截图结束" || label.EndsWith("失败") || label.EndsWith("不可用");
        GameStatus.Text=label;
        MonitorActionBtn.SetResourceReference(BackgroundProperty,stopped?"PrimaryFill":"StopFill");
        MonitorActionBtn.ToolTip=stopped?"拖动框选游戏对白区域":"停止监控并关闭字幕条";
        if(stopped)_previousSubtitleSlot=null;
        MonitorStatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,
            stopped?"TextTertiaryBrush":issue?"IosAmberBrush":"IosGreenBrush");
        if(active!=null)
        {
            active.CaptureButton.IsEnabled=!blocked && !SourceOnly && _explicitLine.IsCancellationRequested;
            var area=active.CaptionArea;
            string origin=active.HasWindow && active.ProtectWindow?"跟随原窗口":"固定屏幕区域";
            GameHint.Text=MonitorFrameWindow.StatusHint(label)??$"{origin}  ·  {area.Width} × {area.Height} 像素";
        }
        else
        {
            var hotkey=MonitorKeyLabel.Text;
            GameHint.Text=hotkey is "" or "冲突" or "未设置"?"点击框选字幕区域。可在快捷键设置中绑定按键。":
                $"切到游戏按 {hotkey}，拖动框选对白。再次按下可停止监控。";
        }
        GameSessionActions.Visibility=stopped?Visibility.Collapsed:Visibility.Visible;
        GamePause.Content=paused?"继续":"暂停";
        GameProtect.Content="监控选项 ▾";
        GameProtect.IsEnabled=!paused;
        GameTranslate.IsEnabled=!blocked && !SourceOnly && _explicitLine.IsCancellationRequested;
        GameTranslate.Content=!_explicitLine.IsCancellationRequested?"翻译中":"翻译当前句";
        GameTranslate.ToolTip=SourceOnly?"仅原文模式不翻译":CaptionKeyHint;
        GameSource.Content=(active?.NativeText==true?"游戏原文":active?.DirectText==true?"剪贴板":"屏幕截图")+(source?" ▾":"");
        GameSource.IsEnabled=source;
        GameSource.ToolTip=source?"切换原文来源":"本地沉浸字幕可在框选游戏窗口后切换原文来源";
        ToolTipService.SetShowOnDisabled(GameSource,true);
        GameLanguage.Content=SubtitleDirection.Label(_settings)+" ▾";
        GameView.Visibility=_settings.UseImmersiveSubtitleBar?Visibility.Visible:Visibility.Collapsed;
        GameView.Content=SubtitleModes[Math.Clamp(_settings.SubtitleMode,0,2)]+" · "+_settings.SubtitleSize+" ▾";
        var selected=(int)_settings.CaptionTrigger;
        if(selected>=0 && selected<GameTriggers.Children.Count && ((RadioButton)GameTriggers.Children[selected]).IsChecked!=true)
            ((RadioButton)GameTriggers.Children[selected]).IsChecked=true;
        if(stopped || blocked || label=="等待字幕" || _lastMonitorOcrText.Length==0)SetGamePreview();
        else if(_settings.UseImmersiveSubtitleBar && active!=null && _lastMonitorOcrText.Length>0 &&
            GameSourceText.Text!=_lastMonitorOcrText)SetGamePreview(_lastMonitorOcrText);
        if(_currentTab==0 && _settings.Scene==Scene.Game && active!=null)
            StatusBarLeftText.Text=issue?label:"字幕 · "+SubtitleTriggerPolicy.Label(_settings.CaptionTrigger);
    }
}
