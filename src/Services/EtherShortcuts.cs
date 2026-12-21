using System.Windows.Input;
using Ether.Models;

namespace Ether.Services;

internal readonly record struct Shortcut(Key Key,ModifierKeys Modifiers)
{
    internal uint VirtualKey=>(uint)KeyInterop.VirtualKeyFromKey(Key);
    internal uint Flags=>(uint)Modifiers | Win32Interop.ModNoRepeat;
    internal static Key Actual(KeyEventArgs e)=>e.Key==Key.System?e.SystemKey:e.Key==Key.ImeProcessed?e.ImeProcessedKey:e.Key;
    internal bool Matches(KeyEventArgs e)=>Key!=Key.None && Actual(e)==Key && Keyboard.Modifiers==Modifiers;
    public override string ToString()
    {
        if(Key==Key.None)return "未设置";
        var label=Key switch{
            >=Key.D0 and <=Key.D9=>((int)Key-(int)Key.D0).ToString(),
            Key.Escape=>"Esc",Key.Enter=>"Enter",Key.PageUp=>"PgUp",Key.PageDown=>"PgDn",
            _=>Key.ToString()};
        return (Modifiers.HasFlag(ModifierKeys.Alt)?"Alt+":"")+
            (Modifiers.HasFlag(ModifierKeys.Shift)?"Shift+":"")+label;
    }
    internal bool Supported(bool global=false)
    {
        if((Modifiers & ~(ModifierKeys.Alt|ModifierKeys.Shift))!=0)return false;
        if(Key is >=Key.F1 and <=Key.F24)
            return Key!=Key.F12 && !(Key==Key.F4 && Modifiers.HasFlag(ModifierKeys.Alt));
        if(!global && Key is Key.PageUp or Key.PageDown or Key.Up or Key.Down or Key.Left or Key.Right or Key.Home or Key.End or Key.Enter or Key.Escape)
            return Key!=Key.Escape || Modifiers==ModifierKeys.None;
        return Modifiers.HasFlag(ModifierKeys.Alt) && Key is >=Key.A and <=Key.Z or >=Key.D0 and <=Key.D9;
    }
    internal static Shortcut Parse(string value)
    {
        if(string.IsNullOrEmpty(value))return default;
        var parts=value.Split('+');
        var name=parts[^1] switch{"Esc"=>"Escape","PgUp"=>"PageUp","PgDn"=>"PageDown",_=>parts[^1]};
        if(name.Length==1 && char.IsAsciiDigit(name[0]))name="D"+name;
        if(!Enum.TryParse<Key>(name,out var key))return default;
        ModifierKeys mods=0;
        foreach(var part in parts[..^1])
            mods|=part switch{"Shift"=>ModifierKeys.Shift,"Alt"=>ModifierKeys.Alt,_=>ModifierKeys.Windows};
        var result=new Shortcut(key,mods);
        return result.Supported() && result.ToString()==value ? result:default;
    }
}

internal static class EtherShortcuts
{
    internal const string Snip="snip", Selection="selection", Monitor="monitor", TranslateCaption="translateCaption", Read="read", Retry="retry";
    internal const string OpenFile="open",PastePicture="pastePicture",Submit="submit",Minimize="minimize",
        ZoomIn="zoomIn",ZoomOut="zoomOut",ZoomReset="zoomReset",PreviousPage="previousPage",NextPage="nextPage",
        LeaveFocus="leaveFocus",PictureIn="pictureIn",PictureOut="pictureOut",HidePopup="hidePopup",
        PrevWord="prevWord",NextWord="nextWord",CancelSnip="cancelSnip",SearchStudy="searchStudy";
    internal readonly record struct Binding(string Id,string Name,string Default,string Group)
    {
        internal bool Global=>Group is "全局" or "监控期间";
    }
    internal static readonly Binding[] Actions=[
        new(Snip,"截图翻译","Alt+S","全局"),new(Selection,"划词翻译","Alt+Q","全局"),
        new(Monitor,"字幕监控","Alt+M","全局"),new(TranslateCaption,"翻译当前字幕","Alt+T","监控期间"),
        new(Retry,"重新翻译","F5","首页和阅读器"),
        new(Read,"打开阅读器","Alt+R","首页"),new(OpenFile,"打开文件","Alt+O","首页"),
        new(PastePicture,"粘贴图片","Alt+V","首页"),new(Submit,"提交翻译","Enter","首页"),
        new(Minimize,"收进托盘","Esc","主窗口"),new(ZoomIn,"放大界面","Alt+Up","主窗口"),
        new(ZoomOut,"缩小界面","Alt+Down","主窗口"),new(ZoomReset,"还原界面","Alt+0","主窗口"),
        new(PreviousPage,"上一页","PgUp","阅读器"),new(NextPage,"下一页","PgDn","阅读器"),
        new(LeaveFocus,"退出沉浸","Esc","阅读器"),new(PictureIn,"放大图片","Alt+Up","阅读器"),
        new(PictureOut,"缩小图片","Alt+Down","阅读器"),
        new(PrevWord,"上一个词","Left","浮窗"),new(NextWord,"下一个词","Right","浮窗"),
        new(HidePopup,"关闭浮窗","Esc","浮窗"),new(CancelSnip,"取消框选","Esc","截图"),
        new(SearchStudy,"搜索例句","Enter","例句窗口")];

    internal static bool Overlap(string first,string second)
    {
        static int Mask(string id)=>Actions.First(a=>a.Id==id).Group switch{
            "全局" or "监控期间"=>31,"首页" or "主窗口"=>1,"阅读器"=>2,"首页和阅读器"=>3,"浮窗"=>4,"例句窗口"=>16,_=>8};
        return (Mask(first)&Mask(second))!=0;
    }
    internal static bool Hit(AppSettings s,string id,KeyEventArgs e)=>Get(s,id).Matches(e);
    internal static Shortcut Get(AppSettings s,string id)
    {
        var action=Actions.First(a=>a.Id==id);
        var value=s.Shortcuts?.GetValueOrDefault(id)??action.Default;
        if(value=="")return default;
        var key=Shortcut.Parse(value);
        return key.Supported(action.Global)?key:Shortcut.Parse(action.Default);
    }

    // Prefer a user's valid custom binding over a newly introduced default.
    internal static Dictionary<string,Shortcut> Normalize(AppSettings s)
    {
        var result=new Dictionary<string,Shortcut>();
        foreach(var a in Actions.OrderByDescending(a=>s.Shortcuts?.TryGetValue(a.Id,out var v)==true &&
            v!=a.Default && Shortcut.Parse(v).Supported(a.Global)))
        {
            var key=Get(s,a.Id);
            if(key!=default && result.Any(p=>p.Value==key && Overlap(a.Id,p.Key)))key=default;
            result[a.Id]=key;
        }
        s.Shortcuts=result.ToDictionary(p=>p.Key,p=>p.Value==default?"":p.Value.ToString());
        return result;
    }
}
