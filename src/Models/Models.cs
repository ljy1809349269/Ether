namespace Ether.Models;

public enum OcrLayoutMode
{
    Horizontal,
    VerticalManga
}

public enum SourceLanguage
{
    Auto,
    Japanese,
    English,
    Chinese
}

public enum ChineseTargetLanguage
{
    Japanese,
    English
}

public enum OcrLanguageMode
{
    JapaneseEnglish,
    ChineseEnglish
}

public sealed record DictEntry(
    string Headword,
    string Reading,
    string Romaji,
    string Pos,
    string MeaningZh,
    string DomainTag = "常用",
    string Language = "jp",
    string Source = "core");

public sealed record DictStats(
    long JpCount,
    long EnCount,
    long ZhCount,
    int UserCount,
    bool HasSqliteDb,
    string BuildInfo);

public sealed class TokenSegment
{
    public string Surface { get; init; } = string.Empty;
    public DictEntry? Entry { get; init; }
    public string? DeinflectionNote { get; init; }
    public bool IsKnown => Entry is not null;
    public bool IsPunctuationOrSpace { get; init; }

    public string DisplayReading => Services.PinyinFormatter.Format(Entry?.Reading);
    public string DisplayMeaning => Entry?.MeaningZh ?? (IsPunctuationOrSpace ? string.Empty : "（离线词库未收录 · 可在用户词库补充）");
    public string ChipTooltip => Entry is null
        ? Surface
        : $"{Entry.Headword}" +
          (string.IsNullOrWhiteSpace(Entry.Reading) ? "" : $" [{Entry.Reading}]") +
          $" · {Entry.Pos}\n{Entry.MeaningZh}" +
          (string.IsNullOrWhiteSpace(DeinflectionNote) ? "" : $"\n词形还原: {DeinflectionNote}");
}

public sealed class TranslationResult
{
    public string SourceText { get; init; } = string.Empty;
    public SourceLanguage DetectedLanguage { get; init; } = SourceLanguage.Auto;
    public ChineseTargetLanguage ZhTarget { get; init; } = ChineseTargetLanguage.Japanese;
    public string DirectionLabel { get; init; } = "日 → 中";
    public string LiteralPreview { get; init; } = string.Empty;
    public string LocalLlmPreview { get; init; } = string.Empty;
    public IReadOnlyList<TokenSegment> Tokens { get; init; } = Array.Empty<TokenSegment>();
    public bool ExactChineseToJapanese => DetectedLanguage==SourceLanguage.Chinese &&
        ZhTarget==ChineseTargetLanguage.Japanese && Tokens.Count==1 && Tokens[0].IsKnown &&
        Tokens[0].Surface==SourceText;
    public bool IsTruncated { get; init; }
    public int TotalTokenCount { get; init; }
    public DateTime CreatedAt { get; init; } = DateTime.Now;
}

public sealed class VocabItem
{
    public string Headword { get; set; } = string.Empty;
    public string Reading { get; set; } = string.Empty;
    public string Romaji { get; set; } = string.Empty;
    public string Pos { get; set; } = string.Empty;
    public string MeaningZh { get; set; } = string.Empty;
    public string ExampleContext { get; set; } = string.Empty;
    public string Language { get; set; } = "jp";
    public DateTime SavedAt { get; set; } = DateTime.Now;
}

public sealed class HistoryItem
{
    internal bool Matches(string text,SourceLanguage source,ChineseTargetLanguage? target) =>
        SourceText==text && Source==source && (source!=SourceLanguage.Chinese || Target==target);

    public SourceLanguage Source { get; init; } = SourceLanguage.Auto;
    public ChineseTargetLanguage? Target { get; init; }
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public string SourceMode { get; init; } = "查词";
    [System.Text.Json.Serialization.JsonIgnore]
    public string SourceLabel=>(string.IsNullOrEmpty(Review)?"":"待核对 · ")+SourceMode+(Source switch
    {
        SourceLanguage.Chinese when Target==ChineseTargetLanguage.English=>" · 中→英",
        SourceLanguage.Chinese when Target==ChineseTargetLanguage.Japanese=>" · 中→日",
        SourceLanguage.Japanese=>" · 日→中",
        SourceLanguage.English=>" · 英→中",
        _=>""
    });
    public string SourceText { get; init; } = string.Empty;
    public string? Review {get;init;}
    public string PreviewText { get; init; } = string.Empty;
}

public enum TranslationStyle { Natural, Literal, Game, Novel, Dialogue }

public enum Scene { Auto, Quick, Game, Manga, Novel, Web, Technical }

public enum SubtitleTrigger { Realtime, Stable, Manual }

public sealed record RecentDocument(string Path,int Page,int Count);

public sealed class AppSettings
{
    // Copy mutable collections before serializing on a worker thread.
    internal AppSettings Snapshot()
    {
        var copy=(AppSettings)MemberwiseClone();
        copy.AppScenes=new(AppScenes);
        copy.Shortcuts=new(Shortcuts);
        copy.ModelRoutes=new(ModelRoutes);
        copy.ExtraModels=new(ExtraModels);
        copy.RecentDocuments=new(RecentDocuments);
        return copy;
    }

    public Scene Scene { get; set; } = Scene.Auto;
    public Dictionary<string,Scene> AppScenes { get; set; } = new();
    public TranslationStyle TranslationStyle { get; set; }
    public bool UseContext { get; set; } = true;
    public string Glossary { get; set; } = "";
    public bool PrivacyMode { get; set; }
    public bool CacheTranslations { get; set; }
    public bool SaveHistory { get; set; }
    public int HistoryDays { get; set; } = 90;
    public int CacheLimitMb { get; set; } = 500;
    public bool GuideCompleted { get; set; }
    public bool RememberDocuments { get; set; }
    public List<RecentDocument> RecentDocuments { get; set; } = [];
    public bool CloseToTray { get; set; } = true;
    public string Theme { get; set; } = "Dark";
    public string Accent { get; set; } = "Blue";
    public int InterfacePercent { get; set; } = Services.InterfaceScale.Default;
    public int ReadingSize { get; set; } = 15;
    public bool ReduceMotion { get; set; }
    public int GlassOpacity { get; set; } = 92;
    public bool MouseSelectionEnabled { get; set; } = true;
    public bool MouseSelectionDirectPopup { get; set; }
    public string PictureWheel { get; set; } = "Alt";
    public Dictionary<string,string> Shortcuts { get; set; } = new();
    public SubtitleTrigger CaptionTrigger { get; set; } = SubtitleTrigger.Realtime;
    public string SubtitleDirection { get; set; } = "auto";
    public int SubtitleMode { get; set; }
    public int SubtitleSize { get; set; } = 16;
    public bool ReuseSubtitleArea { get; set; }
    public bool UseImmersiveSubtitleBar { get; set; } = true;
    public int JapaneseSpeaker { get; set; } = Services.ResourceCatalog.Current.Voices[0].Id;
    public int SentenceRepeats { get; set; } = 1;
    public int PassageRepeats { get; set; } = 1;
    public int ShadowSeconds { get; set; }
    public double SpeechRate { get; set; } = 1;
    public int SpeechVolume { get; set; } = 100;
    public bool AutoReadAloudEnabled { get; set; }
    public bool AutoReadTranslated { get; set; }
    public bool ClipboardWatchEnabled { get; set; }
    public bool LocalLlmPreviewEnabled { get; set; } = true;
    public bool UseBundledModel { get; set; }
    public string ModelPath { get; set; } = "";
    public Dictionary<string,string> ModelRoutes { get; set; } = new();
    public List<string> ExtraModels { get; set; } = new();
    public string InferencePreference { get; set; } = "Balanced";
    public string TranslationInstruction { get; set; } = "";
    public double SamplingTemperature { get; set; }
    public double SamplingTopP { get; set; } = 0.95;
    public string Device { get; set; } = "Auto";
    public int Threads { get; set; }
    public bool QualitySubtitles {get;set;}=true;
    public bool BalancedSubtitles {get;set;}=true;
    public int IdleMinutes { get; set; } = 5;
    public bool CustomApiEnabled { get; set; }
    public string CustomApiEndpoint { get; set; } = "";
    public string CustomApiModels { get; set; } = "";
    public string CustomApiModel { get; set; } = "";
    public bool GlmEnabled { get; set; }
    public bool GeminiEnabled { get; set; }
    public string GeminiTier { get; set; } = "hydrogen";
    public int GeminiDailyLimit { get; set; } = 100;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool OnlineEnabled => (GlmEnabled?1:0)+(GeminiEnabled?1:0)+(CustomApiEnabled?1:0)==1;
    public bool LocalLlmEnabled { get; set; }
    public string LocalLlmEndpoint { get; set; } = "http://127.0.0.1:11434/v1/chat/completions";
    public string LocalLlmModel { get; set; } = "qwen2.5:7b";
    public double PopupOpacity { get; set; } = 0.94;
    public OcrLayoutMode LastOcrLayout { get; set; } = OcrLayoutMode.Horizontal;
    public bool EnhanceOcrContrast { get; set; }
    public bool FilterMangaRuby { get; set; }
    public OcrLanguageMode OcrLanguage { get; set; } = OcrLanguageMode.JapaneseEnglish;
    public ChineseTargetLanguage DefaultZhTarget { get; set; } = ChineseTargetLanguage.Japanese;
}

public sealed record PhysicalRect(int X, int Y, int Width, int Height);
