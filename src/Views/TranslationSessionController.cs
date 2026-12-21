using Ether.Models;
using Ether.Services;

namespace Ether.Views;

// A completed view can be reopened without submitting its text to a model.
internal sealed record DisplayedTranslation(TranslationResult Lookup,string Output,string Direction);

// Each window owns its result and cancellation lifetime, while sharing the dictionary.
internal sealed class TranslationSessionController : IDisposable
{
    internal TranslationContext Context { get; } = new();
    private CancellationTokenSource? _refinement;
    public ChineseTargetLanguage Target { get; set; } = ChineseTargetLanguage.Japanese;
    public SourceLanguage Source { get; private set; } = SourceLanguage.Japanese;
    public string SpeechLanguage => Source == SourceLanguage.Chinese
        ? (Target == ChineseTargetLanguage.English ? "en" : "jp") : "zh";

    public (TranslationResult Result,string Display) Translate(OfflineDictionaryService dictionary,
        string text, bool preview,Scene scene=Scene.Auto,SourceLanguage source=SourceLanguage.Auto)
    {
        CancelRefinement();
        var result = dictionary.Translate(text,Target,scene,source);
        Source = result.DetectedLanguage;
        var display = preview && !string.IsNullOrWhiteSpace(result.LocalLlmPreview)
            ? result.LocalLlmPreview : result.LiteralPreview;
        return (result, display ?? "");
    }

    internal void Accept(TranslationResult result)
    {
        Source=result.DetectedLanguage;
        if(Source==SourceLanguage.Chinese)Target=result.ZhTarget;
    }

    public CancellationToken StartRefinement()
    {
        CancelRefinement();
        _refinement = new();
        return _refinement.Token;
    }

    internal void CancelRefinement()
    {
        _refinement?.Cancel();
        _refinement?.Dispose();
        _refinement = null;
    }

    public void Dispose() { CancelRefinement(); Context.Clear(); }
}
