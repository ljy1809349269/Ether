using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Ether.Services;

namespace Ether.Views;

public partial class MainWindow
{
    private readonly DispatcherTimer _noticeTimer=new();
    private Action? _noticeAction;
    private string _lastNotice="";
    private long _lastNoticeAt;
    private bool Confirm(string title, string detail, string action, bool destructive = false, Window? owner = null) =>
        ConfirmationWindow.Ask(owner ?? this, title, detail, action, _settings.InterfacePercent / 100d, destructive);

    private void InitNotices()
    {
        _noticeTimer.Tick+=(_,_)=>{
            if(!NoticeSurface.IsMouseOver && !NoticeSurface.IsKeyboardFocusWithin)HideNotice();
        };
        IsVisibleChanged+=(_,_)=>{if(!IsVisible)HideNotice();};
        Closed+=(_,_)=>HideNotice();
    }

    private void NotifyUser(string message,string? label=null,Action? action=null)
    {
        if(_isExplicitExit || _isInitializingUi || GuideLayer.IsVisible)return;
        StatusBarLeftText.Text=message;
        long now=Environment.TickCount64;
        if(message==_lastNotice && now-_lastNoticeAt<1700)return;
        _lastNotice=message;
        _lastNoticeAt=now;
        if(!IsVisible || WindowState==WindowState.Minimized)return;
        _noticeTimer.Stop();
        _noticeAction=action;
        NoticeText.Text=message;
        NoticeText.ToolTip=message;
        NoticeAction.Content=label;
        NoticeAction.Visibility=action==null?Visibility.Collapsed:Visibility.Visible;
        NoticeSurface.Visibility=Visibility.Visible;
        NoticeSurface.BeginAnimation(OpacityProperty,Appearance.MotionEnabled?
            new DoubleAnimation(.4,1,TimeSpan.FromMilliseconds(140)){FillBehavior=FillBehavior.Stop}:null);
        if(AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(NoticeText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        _noticeTimer.Interval=TimeSpan.FromSeconds(action==null?2.4:7);
        _noticeTimer.Start();
    }

    private void HideNotice()
    {
        _noticeTimer.Stop();
        _noticeAction=null;
        NoticeSurface.Visibility=Visibility.Collapsed;
        NoticeText.Text="";
        NoticeText.ToolTip=null;
    }
    private void DismissNotice_Click(object sender,RoutedEventArgs e)=>HideNotice();
    private void NoticeAction_Click(object sender,RoutedEventArgs e)
    {
        var run=_noticeAction;
        HideNotice();
        run?.Invoke();
    }
}
