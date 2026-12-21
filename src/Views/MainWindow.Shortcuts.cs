using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Ether.Services;
using static Ether.Services.EtherShortcuts;

namespace Ether.Views;

public partial class MainWindow
{
    private readonly Dictionary<Shortcut,int> _registered=new();
    private readonly Dictionary<string,Button> _shortcutButtons=new();
    private Dictionary<string,Shortcut> _bindings=new();
    private string? _recording;
    private nint _shortcutHandle;
    private bool _temporarySelection;
    private const string KeyHelp="支持 Alt 搭配字母或数字、功能键，窗口内还可使用方向键等。";
    private static string TabFor(string group)=>group switch{
        "全局" or "监控期间" or "首页和阅读器"=>"常用","主窗口" or "首页"=>"主窗口","阅读器"=>"阅读器",_=>"其他窗口"};

    private void ShowKeyGroup(string tab)
    {
        foreach(FrameworkElement row in KeyRows.Children)row.Visibility=(string)row.Tag==tab?Visibility.Visible:Visibility.Collapsed;
        WheelRow.Visibility=tab=="阅读器"?Visibility.Visible:Visibility.Collapsed;
    }

    private void WheelChoice_Click(object sender,RoutedEventArgs e)
    {
        var menu=NewMenu(WheelChoice);
        foreach(var choice in new[]{"Alt","Shift","关闭"})
        {
            var item=new MenuItem{Header=choice=="关闭"?choice:choice+" + 滚轮",IsChecked=choice==_settings.PictureWheel};
            item.Click+=(_,_)=>{
                var old=_settings.PictureWheel;
                _settings.PictureWheel=choice;
                if(!_settingsStorage.TrySave(_settings)){_settings.PictureWheel=old;FinishRecording("保存失败");return;}
                FinishRecording("滚轮设置已保存");
            };
            menu.Items.Add(item);
        }
        ShowChoices(WheelChoice,menu);
    }

    private void InitShortcuts()
    {
        var migrate=_settings.Shortcuts?.Values.Any(v=>v?.Contains("Ctrl+",StringComparison.OrdinalIgnoreCase)==true)==true;
        _bindings=Normalize(_settings);
        if(migrate)_settingsStorage.TrySave(_settings);
        if(_settings.PictureWheel is not ("Alt" or "Shift" or "关闭"))_settings.PictureWheel="Alt";
        foreach(var group in Actions.Select(a=>TabFor(a.Group)).Distinct())
        {
            var tab=new RadioButton{Content=group,Style=(Style)FindResource("IosSegmentedRadioStyle"),IsChecked=group=="常用"};
            tab.Checked+=(_,_)=>ShowKeyGroup(group);
            KeyGroups.Children.Add(tab);
        }
        foreach(var action in Actions)
        {
            var row=new DockPanel{Tag=TabFor(action.Group),Margin=new Thickness(0,3,0,3)};
            var key=new Button{MinWidth=155,Style=(Style)FindResource("IosMicroChipButtonStyle"),
                ToolTip="点击后按新组合，Delete 取消绑定"};
            System.Windows.Automation.AutomationProperties.SetName(key,action.Name+"快捷键");
            var reset=new Button{Content="↺",ToolTip="恢复 "+action.Default,Style=(Style)FindResource("IosMicroChipButtonStyle"),Margin=new Thickness(5,0,0,0)};
            reset.Click+=(_,_)=>{_recording=action.Id;ApplyShortcut(action.Id,Shortcut.Parse(action.Default));};
            DockPanel.SetDock(reset,Dock.Right);
            row.Children.Add(reset);
            DockPanel.SetDock(key,Dock.Right);
            row.Children.Add(key);
            _shortcutButtons[action.Id]=key;
            key.Click+=(_,_)=>{
                bool cancel=_recording==action.Id;
                FinishRecording(KeyHelp);
                if(cancel)return;
                key.Focus();
                _recording=action.Id;
                key.Content="请按新快捷键…";
                KeyFeedback.Text="正在设置"+action.Name+"，Esc 取消，Delete 清除。";
            };
            key.LostKeyboardFocus+=(_,_)=>{if(_recording==action.Id)FinishRecording(KeyHelp);};
            var scope=new TextBlock{Text=action.Group,
                Width=100,VerticalAlignment=VerticalAlignment.Center,FontSize=11};
            scope.SetResourceReference(ForegroundProperty,"TextSecondaryBrush");
            DockPanel.SetDock(scope,Dock.Right);
            row.Children.Add(scope);
            var title=new TextBlock{Text=action.Name,VerticalAlignment=VerticalAlignment.Center};
            title.SetResourceReference(ForegroundProperty,"TextPrimaryBrush");
            row.Children.Add(title);
            KeyRows.Children.Add(row);
        }
        ShowKeyGroup("常用");
        Deactivated+=(_,_)=>{if(_recording!=null)FinishRecording(KeyHelp);};
        FinishRecording(KeyHelp);
    }

    private bool Reserve(Shortcut shortcut)
    {
        if(shortcut==default || _registered.ContainsKey(shortcut))return true;
        int id=9100;
        while(_registered.ContainsValue(id))id++;
        if(!Win32Interop.RegisterHotKey(_shortcutHandle,id,shortcut.Flags,shortcut.VirtualKey))return false;
        _registered.Add(shortcut,id);
        return true;
    }

    private bool HotkeyActive(EtherShortcuts.Binding action)=>action.Global &&
        (action.Id!=TranslateCaption || _monitorWindow!=null);

    private void SyncCaptionHotkey()
    {
        if(_shortcutHandle==0)return;
        if(_monitorWindow!=null)Reserve(_bindings[TranslateCaption]);
        else ReleaseUnused(_bindings);
        if(_recording==null)FinishRecording(KeyHelp);
    }

    private void RegisterGlobalHotkeys(nint handle)
    {
        _shortcutHandle=handle;
        var issues=new List<string>();
        foreach(var a in Actions.Where(HotkeyActive))
        {
            var key=_bindings[a.Id];
            if(Reserve(key))continue;
            var fallback=Shortcut.Parse("Alt+D");
            if(a.Id==Selection && key==Shortcut.Parse("Alt+Q") && !_bindings.ContainsValue(fallback) && Reserve(fallback))
            {
                _bindings[a.Id]=fallback;
                _temporarySelection=true;
                issues.Add("Alt+Q 被占用，划词暂用 Alt+D");
            }
            else issues.Add($"{a.Name} {key} 被占用");
        }
        FinishRecording(issues.Count==0?KeyHelp:string.Join("，",issues));
    }

    private void RecordShortcut(KeyEventArgs e)
    {
        e.Handled=true;
        var k=Shortcut.Actual(e);
        if(Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            KeyFeedback.Text="不支持 Ctrl 组合。请松开后换用 Alt 或功能键。";
            return;
        }
        if(e.IsRepeat || k is Key.LeftAlt or Key.RightAlt or Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)return;
        if(k==Key.Escape){FinishRecording("已取消修改");return;}
        var key=new Shortcut(k,Keyboard.Modifiers);
        if(k==Key.Delete && Keyboard.Modifiers==ModifierKeys.None)key=default;
        else if(!key.Supported(Actions.First(a=>a.Id==_recording).Global))
        {
            KeyFeedback.Text="该按键不可用，请改用 Alt+J 或 F8 等组合。";
            return;
        }
        ApplyShortcut(_recording!,key);
    }

    private void ApplyShortcut(string action,Shortcut key)
    {
        var duplicate=Actions.FirstOrDefault(a=>a.Id!=action && Overlap(a.Id,action) && _bindings[a.Id]==key);
        if(key!=default && duplicate.Id!=null)
        {
            FinishRecording($"{key} 已用于{duplicate.Name}，原快捷键已保留。");
            return;
        }
        CommitKeys(new(_bindings){[action]=key});
    }

    private void DefaultKeys_Click(object sender,RoutedEventArgs e)
    {
        _recording=null;
        CommitKeys(Actions.ToDictionary(a=>a.Id,a=>Shortcut.Parse(a.Default)),true);
    }

    private void ReleaseUnused(Dictionary<string,Shortcut> keep)
    {
        foreach(var (key,id) in _registered.ToArray())
        {
            if(Actions.Any(a=>HotkeyActive(a) && keep[a.Id]==key))continue;
            Win32Interop.UnregisterHotKey(_shortcutHandle,id);
            _registered.Remove(key);
        }
    }

    private void CommitKeys(Dictionary<string,Shortcut> next,bool reset=false)
    {
        var before=_registered.Keys.ToHashSet();
        void Rollback()
        {
            foreach(var key in _registered.Keys.Except(before).ToArray())
            {
                Win32Interop.UnregisterHotKey(_shortcutHandle,_registered[key]);
                _registered.Remove(key);
            }
        }
        foreach(var a in Actions.Where(a=>a.Global))
        {
            if(next[a.Id]==_bindings[a.Id] && _recording!=a.Id && _recording!=null)continue;
            if(Reserve(next[a.Id]))continue;
            Rollback();
            FinishRecording($"{next[a.Id]} 已被其他程序占用或系统保留，未修改。");
            return;
        }
        var old=_settings.Shortcuts;
        var wheel=_settings.PictureWheel;
        if(reset)_settings.PictureWheel="Alt";
        _settings.Shortcuts=next.ToDictionary(p=>p.Key,p=>p.Value==default?"":p.Value.ToString());
        bool retainFallback=_temporarySelection && _recording!=null && _recording!=Selection;
        if(retainFallback)_settings.Shortcuts[Selection]="Alt+Q";
        if(!_settingsStorage.TrySave(_settings))
        {
            _settings.Shortcuts=old;
            _settings.PictureWheel=wheel;
            Rollback();
            FinishRecording("无法保存设置，原快捷键已保留。");
            return;
        }
        _temporarySelection=retainFallback;
        ReleaseUnused(next);
        _bindings=next;
        FinishRecording("已保存，快捷键立即生效。");
    }

    private void FinishRecording(string message)
    {
        _recording=null;
        string Label(string id)
        {
            var key=_bindings[id];
            if(key==default)return "未设置";
            if(_shortcutHandle!=0 && Actions.Any(a=>HotkeyActive(a) && a.Id==id) && !_registered.ContainsKey(key))return "冲突";
            return key.ToString();
        }
        foreach(var (id,button) in _shortcutButtons)
            button.Content=Label(id)=="冲突"?_bindings[id]+" · 冲突":Label(id);
        _captionKeyLabel=Label(TranslateCaption);
        RefreshTriggerControls();
        _selectionHotkeyLabel=Label(Selection);
        Win32Interop.SelectionTriggerKey=_bindings[Selection]==default?0x43:(int)_bindings[Selection].VirtualKey;
        SnipKeyLabel.Text=Label(Snip);
        MonitorKeyLabel.Text=Label(EtherShortcuts.Monitor);
        void Hint(Button button,string label,string action)
        {
            System.Windows.Automation.AutomationProperties.SetAcceleratorKey(button,label is "冲突" or "未设置"?"":label);
            button.ToolTip=label switch
            {
                "冲突"=>"快捷键已被占用，仍可点击使用。可在设置 → 快捷键中修改。",
                "未设置"=>"点击使用，或在设置 → 快捷键中绑定按键。",
                _=>action+" · "+label
            };
        }
        Hint(SnipAction,SnipKeyLabel.Text,"截图翻译");
        Hint(ReadHome,Label(Read),"在阅读器中打开翻译页原文");
        RefreshGamePanel();
        ReaderKeyLabel.Text=Label(Read);
        WheelChoice.Content=_settings.PictureWheel=="关闭"?"关闭":_settings.PictureWheel+" + 滚轮 ▾";
        HomeFile.ToolTip="打开文件 · "+Label(OpenFile);
        HomePaste.ToolTip="粘贴图片 · "+Label(PastePicture);
        MainInputBox.ToolTip="提交翻译 · "+Label(Submit);
        UpdateRetryHint(_dictionaryPending || _mainFallback!=null);
        HotkeyStatusText.Text=$"截图 {Label(Snip)} · 划词 {Label(Selection)} · 字幕 {Label(EtherShortcuts.Monitor)}";
        if(_trayService!=null){_trayService.SnipLabel=Label(Snip);_trayService.MonitorLabel=Label(EtherShortcuts.Monitor);}
        KeyFeedback.Text=message;
        if(_temporarySelection && !message.Contains("Alt+D"))KeyFeedback.Text+="  划词暂用 Alt+D。";
        UpdateSelectionTileVisualState();
    }
}
