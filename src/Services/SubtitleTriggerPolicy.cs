using Ether.Models;

namespace Ether.Services;

// Triggering is independent of engine selection, presentation and inference quality.
// Each wait belongs to one line. A revision, language change or stop cancels it.
internal static class SubtitleTriggerPolicy
{
    internal const int StableMs=650;
    internal static string Label(SubtitleTrigger mode)=>mode switch
    {
        SubtitleTrigger.Realtime=>"实时",
        SubtitleTrigger.Stable=>"稳定",
        _=>"手动"
    };

    internal static string Hint(SubtitleTrigger mode)=>mode switch
    {
        SubtitleTrigger.Realtime=>"识别到新字幕就翻译，适合快速对白",
        SubtitleTrigger.Stable=>$"文字停稳 {StableMs} 毫秒后翻译，适合逐字显示",
        _=>"只识别原文，点击翻译或按快捷键才发送"
    };

    internal static bool CanRun(SubtitleTrigger mode,bool requested)=>
        requested || mode is SubtitleTrigger.Realtime or SubtitleTrigger.Stable;

    internal static Task WaitAsync(SubtitleTrigger mode,bool requested,CancellationToken line)=>
        mode==SubtitleTrigger.Stable && !requested
            ? Task.Delay(StableMs,line) : Task.CompletedTask;
}
