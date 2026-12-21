using Ether.Models;

namespace Ether.Services;

// Owned by one monitor, shared between the immersive bar and the pop-up.
// A line owns its preview. The session also owns queued translations of prior lines.
internal sealed class SubtitleSession : IDisposable
{
    internal CaptionQueue Translations { get; }=new();
    internal TranslationContext Context { get; }=new();
    private CancellationTokenSource _session=new();
    private CancellationTokenSource? _line;
    private bool _closed;
    internal CancellationToken Session=>_closed?new CancellationToken(true):_session.Token;

    internal void Reset()
    {
        if(_closed)return;
        CancelLine();
        Context.Clear();
        var previous=_session;
        _session=new();
        previous.Cancel();
        previous.Dispose();
    }

    internal CancellationToken NextLine(CancellationToken parent=default)
    {
        ClearLine();
        if(_closed)return new CancellationToken(true);
        _line=parent.CanBeCanceled?CancellationTokenSource.CreateLinkedTokenSource(parent):new();
        return _line.Token;
    }

    internal void CancelLine()
    {
        Translations.Cancel();
        ClearLine();
    }

    private void ClearLine()
    {
        _line?.Cancel();
        _line?.Dispose();
        _line=null;
    }

    public void Dispose()
    {
        if(_closed)return;
        _closed=true;
        CancelLine();
        _session.Cancel();
        _session.Dispose();
        Context.Clear();
    }
}

// Freeze routing and timing for a single line. The gateway still checks live
// privacy and provider settings before sending, accepting or retrying a request.
internal sealed class CaptionRequest(SubtitleSession owner,string text,AppSettings settings,
    Scene scene,bool requested,bool confirmed=false)
{
    private readonly CancellationToken _session=owner.Session;
    private readonly bool _quality=settings.QualitySubtitles;
    private readonly bool _balanced=settings.CaptionTrigger==SubtitleTrigger.Realtime &&
        scene==Scene.Game && settings.BalancedSubtitles && settings.UseBundledModel && !requested;
    internal SubtitleTrigger Trigger { get; }=settings.CaptionTrigger;
    internal ChineseTargetLanguage Target { get; }=SubtitleDirection.Target(settings);
    internal SourceLanguage Hint { get; }=SubtitleDirection.Source(settings,text);
    internal bool AllowsModel=>settings.LocalLlmEnabled && !ScenePolicy.Get(scene).DictionaryOnly;
    internal bool CanRun=>SubtitleTriggerPolicy.CanRun(Trigger,requested);
    internal bool Waiting=>!requested && Trigger!=SubtitleTrigger.Realtime;
    internal Task WaitAsync(CancellationToken line)=>SubtitleTriggerPolicy.WaitAsync(Trigger,requested,line);

    internal Task<TranslationResult> LookupAsync(OfflineDictionaryService dictionary,CancellationToken line)=>
        Task.Run(()=>dictionary.Translate(text,Target,scene,Hint,line),line);

    internal async Task<TranslationOutcome> TranslateAsync(TranslationResult result,IProgress<string> progress,
        CancellationToken line,IProgress<string>? stage=null)
    {
        if(!CanRun || !AllowsModel)return TranslationOutcome.Empty;
        if(_balanced && !confirmed && !_quality)
            await Task.Delay(SubtitleText.DelayMs(text,false),line);
        line.ThrowIfCancellationRequested();
        _session.ThrowIfCancellationRequested();
        Task<TranslationOutcome> Translate(CancellationToken token)=>LocalLlmService.TranslateAsync(
            text,result.DetectedLanguage,Target,settings,token,scene,progress,owner.Context,
            live:!requested || Trigger!=SubtitleTrigger.Realtime,force:requested,stage:stage);
        if(!_balanced)return await Translate(line);
        return await owner.Translations.RunAsync(text,line,_session,Translate,_quality,
            confirmed?0:SubtitleText.StableDelay(text)) ?? TranslationOutcome.Empty;
    }
}
