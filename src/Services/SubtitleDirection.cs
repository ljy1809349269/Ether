using Ether.Models;
namespace Ether.Services;

internal static class SubtitleDirection
{
    internal static readonly (string Key,string Label)[] Options=[
        ("auto","自动"),("ja","日 → 中"),("en","英 → 中"),("zh-ja","中 → 日"),("zh-en","中 → 英")];
    internal static string Label(AppSettings s)=>Options.FirstOrDefault(o=>o.Key==s.SubtitleDirection).Label??"自动";
    internal static ChineseTargetLanguage Target(AppSettings s)=>s.SubtitleDirection=="zh-en"?
        ChineseTargetLanguage.English:ChineseTargetLanguage.Japanese;
    internal static OcrLanguageMode Ocr(AppSettings s)=>s.SubtitleDirection switch
    {
        "zh-ja" or "zh-en"=>OcrLanguageMode.ChineseEnglish,
        "ja"=>OcrLanguageMode.JapaneseEnglish,
        _=>s.OcrLanguage
    };
    internal static SourceLanguage Source(AppSettings s,string text)=>s.SubtitleDirection switch
    {
        "zh-ja" or "zh-en"=>SourceLanguage.Chinese,
        "ja"=>SourceLanguage.Japanese,
        "en"=>SourceLanguage.English,
        _=>GameTextSource.LanguageHint(text,s.OcrLanguage)
    };
}
