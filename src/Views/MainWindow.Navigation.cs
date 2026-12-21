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
    private int _currentTab;
    private void NavSlots_SizeChanged(object sender,SizeChangedEventArgs e)=>PositionNav(false);
    private void PositionNav(bool animate)
    {
        PageTitle.Text=_currentTab switch {1=>"历史",2=>"生词",3=>"设置",_=>"以太 Ether"};
        var labels=new[]{NavHomeText,NavHistoryText,NavVocabText,NavSettingsText};
        for(int i=0;i<labels.Length;i++)
        {
            labels[i].SetResourceReference(ForegroundProperty,i==_currentTab?"IosBlueBrush":"TextSecondaryBrush");
        }
        if(NavSlots.ActualWidth<=0)return;
        var column=NavSlots.ColumnDefinitions[_currentTab];
        MoveIndicator(NavSlidingPill,NavPillSlide,column.Offset,column.ActualWidth,animate);
    }

    // Animate only the background, never a text ancestor. A mid-flight switch
    // starts at the current visual position and settles on the layout value.
    private static void MoveIndicator(Border indicator,TranslateTransform slide,double left,double width,bool animate)
    {
        double start=slide.X;
        slide.BeginAnimation(TranslateTransform.XProperty,null);
        indicator.Width=Math.Max(0,width);
        if(!animate || !Appearance.MotionEnabled || Math.Abs(left-start)<=.01)
        {
            slide.X=left;
            return;
        }
        // Keep the old position until the first WPF tick. Replace this single
        // animation on the next switch or layout change, even during rapid clicks.
        slide.X=left;
        var motion=new DoubleAnimation(start,left,Appearance.Motion(MotionTime.Navigation))
            { EasingFunction=UiMotionResources.SnappyEaseOut,FillBehavior=FillBehavior.Stop };
        motion.Completed+=(_,_)=>
        {
            if(Math.Abs(slide.X-left)<.01 && (double)slide.GetAnimationBaseValue(TranslateTransform.XProperty)==left)
                slide.BeginAnimation(TranslateTransform.XProperty,null);
        };
        slide.BeginAnimation(TranslateTransform.XProperty,motion);
    }

    private void SettingTabs_SizeChanged(object sender,SizeChangedEventArgs e)=>PositionSetting(false);
    private void PositionSetting(bool animate)
    {
        if(SettingTabs.ActualWidth<=0)return;
        var buttons=SettingTabs.Children.OfType<Button>().ToList();
        int index=buttons.FindIndex(b=>Equals(b.Tag,_settingsPage));
        if(index<0 || !string.IsNullOrWhiteSpace(PreferenceQuery.Text))
        {
            SettingsThumb.Visibility=Visibility.Hidden;
            return;
        }
        double width=SettingTabs.ActualWidth/buttons.Count;
        MoveIndicator(SettingsThumb,SettingsSlide,index*width+2,width-4,
            animate && SettingsThumb.Visibility==Visibility.Visible);
        SettingsThumb.Visibility=Visibility.Visible;
    }

    private string _settingsPage="top";
    private void SettingsJump_Click(object sender,RoutedEventArgs e)
    {
        if(sender is Button {Tag:string key})SelectSettingsGroup(key);
    }

    private void SelectSettingsGroup(string key)
    {
        _settingsPage=key;
        if(PreferenceQuery.Text.Length>0)PreferenceQuery.Clear();
        else FilterSettings();
    }

    private void PreferenceQueryChanged(object sender,TextChangedEventArgs e)
    {
        if(SettingsCards!=null)FilterSettings();
    }

    private void FilterSettings()
    {
        var terms=PreferenceQuery.Text.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
        bool searching=terms.Length>0;
        PositionSetting(SettingsView.Visibility==Visibility.Visible);
        foreach(Button button in SettingTabs.Children)
        {
            bool active=!searching && Equals(button.Tag,_settingsPage);
            button.Background=Brushes.Transparent;
            button.SetResourceReference(ForegroundProperty,active?"IosBlueBrush":"TextSecondaryBrush");
        }
        bool found=false;
        foreach(var card in SettingsCards.Children.OfType<Border>())
        {
            // Only search curated labels. Never index typed endpoints, keys or user text.
            var parts=((string)card.Tag).Split('|',2);
            bool match=searching?terms.All(t=>parts[1].Contains(t,StringComparison.OrdinalIgnoreCase)):
                parts[0]==_settingsPage;
            card.Visibility=match?Visibility.Visible:Visibility.Collapsed;
            found|=match;
        }
        if(searching && LocalGroup.Visibility==Visibility.Visible)
        {
            bool Matches(params string[] labels)=>terms.Any(t=>labels.Any(label=>label.Contains(t,StringComparison.OrdinalIgnoreCase)));
            if(Matches("CPU","GPU","设备","线程","空闲","释放","内存","硬件","推理"))DeviceOptions.IsExpanded=true;
            if(Matches("分配","用途","模型路由"))ModelAssignment.IsExpanded=true;
            if(Matches("温度","参数","提示词"))GenerationOptions.IsExpanded=true;
        }
        SettingsNoMatch.Visibility=found?Visibility.Collapsed:Visibility.Visible;
        if(_recording!=null && KeysGroup.Visibility!=Visibility.Visible)FinishRecording("已取消修改");
        SettingsScroll.ScrollToTop();
    }

    private void ShowEngineSummary()
    {
        if(EngineSummary==null)return;
        string mode=!_settings.LocalLlmEnabled?"仅词典 · 整句翻译已关闭":
            CloudGateway.Active(_settings)?"在线优先 · "+CloudGateway.Selected(_settings).NameFor(_settings)+" · 受限时回退本地":
            !_settings.UseBundledModel?(_settings.PrivacyMode?"隐私模式 · 仅词典":"本机兼容接口"):
            string.IsNullOrEmpty(_settings.ModelPath)?"离线 · 按语言和场景选择模型":"离线 · "+ModelRouter.Label(_settings.ModelPath);
        EngineSummary.Text="当前使用  "+mode;
    }

    private void SwitchNavTab(int index)
    {
        if(GuideLayer.Visibility==Visibility.Visible || index==_currentTab)return;
        if(_recording!=null)FinishRecording("已取消修改");
        if(_currentTab==2)ForgetRemovedWord();
        HideNotice();
        _currentTab=index;
        if(index is 1 or 2)RefreshLibraryState();
        StatusBarLeftText.Text=index switch
        {
            1=>_settings.PrivacyMode?"隐私模式 · 历史记录已暂停":_settings.SaveHistory?
                $"点击记录回看 · 保留 {_settings.HistoryDays} 天":"点击记录回看 · 仅本次使用",
            2=>_vocabView.IsEmpty?"": "双击查看原文 · 连读和导出使用当前列表",
            3=>_settingsStorage.LoadIssue??"搜索设置或选择分类",
            _=>TaskStatus
        };
        PositionNav(true);
        HomeView.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        HistoryView.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        VocabView.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void NavHome_Click(object sender, RoutedEventArgs e) => SwitchNavTab(0);
    private void NavHistory_Click(object sender, RoutedEventArgs e) => SwitchNavTab(1);
    private void NavVocab_Click(object sender, RoutedEventArgs e) => SwitchNavTab(2);
    private void NavSettings_Click(object sender, RoutedEventArgs e)
    {
        ListModels();
        ShowCloudStatus();
        ShowSpace();
        ShowEngineSummary();
        SwitchNavTab(3);
    }

    private void ThemeToggle_Click(object sender,RoutedEventArgs e)
    {
        var theme=Appearance.LightMode?DarkTheme:LightTheme;
        theme.IsChecked=true;
    }

    private void OnPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(() => { if (_settings.Theme == "System") Appearance.Apply(_settings); });
    }

    private double _lastZoom=1;
    private void ApplyInterfaceZoom(int requested)
    {
        _settings.InterfacePercent=InterfaceScale.Clamp(requested);
        if(IsLoaded)FitMainToDisplay();
        else ReflowForWorkArea(SystemParameters.WorkArea.Size);
        _popupWindow?.ApplyZoom();
        _monitorPopup?.ApplyZoom();
    }

    // Keep the user's preferred zoom separate from the zoom which actually fits this display.
    private void ReflowForWorkArea(Size area)
    {
        if(area.Width<=0 || area.Height<=0)return;
        double requested=_settings.InterfacePercent/100d;
        double fit=Math.Floor(Math.Min(area.Width/500d,area.Height/470d)*100)/100;
        double factor=Math.Min(requested,Math.Max(.5,fit));
        ZoomLabel.Text=$"{_settings.InterfacePercent}%";
        ZoomNote.Text=factor<requested
            ?$"已临时适配当前屏幕至 {factor*100:0}%，返回大屏后恢复原字号。"
            :"主窗口与浮窗同步缩放 · 在「快捷键」中调整缩放按键";
        ZoomSmaller.IsEnabled=_settings.InterfacePercent>InterfaceScale.Min;
        ZoomLarger.IsEnabled=_settings.InterfacePercent<InterfaceScale.Max;
        double ratio=factor/_lastZoom;
        double w=Width*ratio,h=Height*ratio;
        if(factor!=_lastZoom)
        {
            _lastZoom=factor;
            InterfaceRoot.LayoutTransform=factor==1?Transform.Identity:new ScaleTransform(factor,factor);
            TextOptions.SetTextFormattingMode(InterfaceRoot,factor==1?TextFormattingMode.Display:TextFormattingMode.Ideal);
        }
        MinWidth=Math.Min(Math.Ceiling(500*factor),area.Width);
        MinHeight=Math.Min(Math.Ceiling(470*factor),area.Height);
        if(WindowState==WindowState.Normal)
        {
            Width=Math.Clamp(w,MinWidth,area.Width);
            Height=Math.Clamp(h,MinHeight,area.Height);
        }
    }

    private void FitMainToDisplay()
    {
        if(WindowState==WindowState.Minimized || !IsVisible)return;
        var hwnd=new WindowInteropHelper(this).Handle;
        if(hwnd==IntPtr.Zero || !Win32Interop.GetWindowRect(hwnd,out var old))return;
        var screen=Win32Interop.DisplayOf(hwnd);
        ReflowForWorkArea(new Size(screen.WidthDip,screen.HeightDip));
        if(WindowState!=WindowState.Normal)return;
        var pos=screen.Fit(old.Left,old.Top,screen.Pixels(Width),screen.Pixels(Height));
        if(pos.X!=old.Left || pos.Y!=old.Top)Win32Interop.SetPixelBounds(hwnd,pos.X,pos.Y);
    }

    private void ChangeZoom(int percent)
    {
        ApplyInterfaceZoom(percent);
        _=_settingsStorage.SaveSoonAsync(_settings);
        StatusBarLeftText.Text=$"界面字号 {ZoomLabel.Text}";
    }
    private void ZoomIn_Click(object sender,RoutedEventArgs e)=>ChangeZoom(_settings.InterfacePercent+InterfaceScale.Step);
    private void ZoomOut_Click(object sender,RoutedEventArgs e)=>ChangeZoom(_settings.InterfacePercent-InterfaceScale.Step);
    private void ZoomReset_Click(object sender,RoutedEventArgs e)=>ChangeZoom(InterfaceScale.Default);

    private void AppearanceChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializingUi) return;
        _settings.Theme = LightTheme.IsChecked == true ? "Light" : SystemTheme.IsChecked == true ? "System" : "Dark";
        _settings.Accent = MintAccent.IsChecked == true ? "Mint" : VioletAccent.IsChecked == true ? "Violet" : "Blue";
        _settings.ReduceMotion = ReduceMotionCheck.IsChecked == true;
        _settings.ReadingSize = (int)ReadingSizeSlider.Value;
        _settings.GlassOpacity = (int)GlassSlider.Value;
        Appearance.Apply(_settings);
        RefreshReadingLayout();
        _popupWindow?.ApplyZoom();
        _monitorPopup?.ApplyZoom();
        _=_settingsStorage.SaveSoonAsync(_settings);
    }
}
