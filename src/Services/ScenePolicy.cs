using System.Diagnostics;
using System.IO;
using Ether.Models;

namespace Ether.Services;

internal enum InputKind { Typed, Selection, Screenshot, Subtitle, Document }

internal sealed record ScenePolicy(Scene Id,string Name,string Guidance,string Prompt,int MaxTokens)
{
    // Keep legacy scene IDs for saved settings and specialized internal routing.
    internal static Scene Mode(Scene scene) => scene is Scene.Game or Scene.Manga ? scene : Scene.Auto;
    internal static IEnumerable<ScenePolicy> Modes => All.Where(p => Mode(p.Id) == p.Id);

    internal static bool IsWord(TranslationResult result)
    {
        if (result.ExactChineseToJapanese) return true;
        return !result.IsTruncated && result.Tokens is [{ IsKnown: true, IsPunctuationOrSpace: false } word]
            && word.Surface == result.SourceText.Trim();
    }

    internal static Scene ForTranslation(Scene scene, string text)
    {
        if (scene == Scene.Quick) scene = Scene.Auto;
        if (scene != Scene.Auto) return scene;
        if (text.Contains("://", StringComparison.Ordinal)) return Scene.Web;
        if (text.Contains("```", StringComparison.Ordinal) || text.Contains("::", StringComparison.Ordinal))
            return Scene.Technical;
        if (text.Length >= 100 && text.Contains('。') && text.Any(c => c is >= 'ぁ' and <= 'ヺ'))
            return Scene.Novel;
        return Scene.Auto;
    }

    internal static string ReviewNote(SourceLanguage language,string source,string output)
    {
        if(language!=SourceLanguage.Japanese || string.IsNullOrWhiteSpace(output))return "";
        string reason=JapaneseFidelity.ReviewReason(JapaneseFidelity.Prepare(source,false),output);
        return reason.Length==0?"":"待核对 · "+reason;
    }

    internal static string ModelDirection(SourceLanguage language, ChineseTargetLanguage target,string? name=null) =>
        (language == SourceLanguage.Chinese ? (target == ChineseTargetLanguage.English ? "中 → 英" : "中 → 日")
            : language == SourceLanguage.English ? "英 → 中" : "日 → 中") + " · "+(name??"本地模型")+" ▾";

    internal bool DictionaryOnly => Id == Scene.Quick;
    internal bool Enhance(AppSettings s) => Id == Scene.Game || s.EnhanceOcrContrast;
    internal bool FilterRuby(AppSettings s) => Id == Scene.Manga || s.FilterMangaRuby;
    internal OcrLayoutMode Layout(AppSettings s) => Id switch {
        Scene.Game => OcrLayoutMode.Horizontal, Scene.Manga => OcrLayoutMode.VerticalManga, _ => s.LastOcrLayout
    };

    internal static ScenePolicy[] All => ResourceCatalog.Current.Scenes;
    internal static ScenePolicy Get(Scene scene) => All.FirstOrDefault(p=>p.Id==scene) ?? All.Single(p=>p.Id==Scene.Auto);

    internal static ScenePolicy Resolve(AppSettings settings,InputKind kind,string? process = null)
    {
        if (Mode(settings.Scene) != Scene.Auto) return Get(settings.Scene);
        var key = process?.ToLowerInvariant() ?? "";
        if (key.Length > 0 && settings.AppScenes?.TryGetValue(key,out var saved) == true &&
            Mode(saved) != Scene.Auto) return Get(saved);
        if (kind == InputKind.Subtitle) return Get(Scene.Game);
        if (kind == InputKind.Document) return Get(Scene.Novel);
        if (ResourceCatalog.Current.WebApps.Contains(key,StringComparer.OrdinalIgnoreCase)) return Get(Scene.Web);
        return Get(Scene.Auto);
    }

    internal static string? Foreground()
    {
        try
        {
            Win32Interop.GetWindowThreadProcessId(Win32Interop.GetForegroundWindow(),out var id);
            if (id == 0 || id == Environment.ProcessId) return null;
            using var app = Process.GetProcessById((int)id);
            return app.ProcessName.ToLowerInvariant();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
        { return null; }
    }
}
