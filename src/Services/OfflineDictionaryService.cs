using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ether.Models;
using Microsoft.Data.Sqlite;

namespace Ether.Services;

/// <summary>
/// Trilingual (JP / EN / ZH) offline dictionary engine powered by:
/// 1) External user-extensible overlay dictionaries in data/user_dicts/ (.csv, .json, Yomitan .zip)
/// 2) Indexed SQLite database (data/dict.sqlite: Jitendex-ZH/JMdict + ECDICT + CC-CEDICT + core)
/// 3) Built-in curated RPG/Manga/Novel core entries as instant fallback
/// </summary>
public sealed partial class OfflineDictionaryService
{
    public const int MaxInteractiveTokens = 80;

    private readonly object _sync = new();
    private readonly List<DictEntry> _coreEntries;
    private readonly Dictionary<string, DictEntry> _coreJpByWord = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DictEntry> _userJp = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DictEntry> _userEn = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<DictEntry>> _userZhJp = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DictEntry> _userZhEn = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DictEntry?> _queryCache = new(StringComparer.Ordinal);

    private string? _sqliteConnString;
    private DictStats _stats;

    public OfflineDictionaryService()
    {
        AppPaths.EnsureDirectoriesExist();
        DictionaryBuilderService.EnsureStarterUserDict();

        _coreEntries = BuildPrototypeEntries();
        foreach (var e in _coreEntries)
        {
            _coreJpByWord.TryAdd(e.Headword, e);
            if (!string.IsNullOrEmpty(e.Reading) && e.Reading != e.Headword)
                _coreJpByWord.TryAdd(e.Reading, e);
        }

        _stats = new DictStats(_coreEntries.Count, 0, 0, 0, false, "仅内置核心词");
        ReloadDatabases();
    }

    public int EntryCount => (int)Math.Min(int.MaxValue, _stats.JpCount + _stats.EnCount + _stats.ZhCount + _stats.UserCount);
    public DictStats Stats => _stats;

    public void ReloadDatabases()
    {
        lock (_sync)
        {
            _queryCache.Clear();
            LoadUserDictionariesUnsafe();

            if (File.Exists(AppPaths.SqliteDictPath))
            {
                _sqliteConnString = new SqliteConnectionStringBuilder
                {
                    DataSource = AppPaths.SqliteDictPath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Cache = SqliteCacheMode.Shared,
                    Pooling = true
                }.ToString();

                try
                {
                    using var conn = OpenSqliteConnection();
                    long jp = ReadMetaLong(conn, "jp_count");
                    long en = ReadMetaLong(conn, "en_count");
                    long zh = ReadMetaLong(conn, "zh_count");
                    string builtUtc = ReadMetaString(conn, "built_utc");
                    string jpSrc = ReadMetaString(conn, "jp_source");
                    int userCount = _userJp.Count + _userEn.Count + _userZhEn.Count + _userZhJp.Count;
                    _stats = new DictStats(
                        jp,
                        en,
                        zh,
                        userCount,
                        HasSqliteDb: true,
                        string.IsNullOrEmpty(builtUtc) ? jpSrc : $"{jpSrc} · {builtUtc}");
                    return;
                }
                catch
                {
                    _sqliteConnString = null;
                }
            }
            else
            {
                _sqliteConnString = null;
            }

            int uCount = _userJp.Count + _userEn.Count + _userZhEn.Count + _userZhJp.Count;
            _stats = new DictStats(_coreEntries.Count, 0, 0, uCount, false, "未构建完整库（使用内置核心词）");
        }
    }

    public int ReloadUserDictionaries()
    {
        lock (_sync)
        {
            _queryCache.Clear();
            LoadUserDictionariesUnsafe();
            int userCount = _userJp.Count + _userEn.Count + _userZhEn.Count + _userZhJp.Count;
            _stats = _stats with { UserCount = userCount };
            return userCount;
        }
    }

    [ThreadStatic] private static Scene _lookupScene;
    public TranslationResult Translate(string input, ChineseTargetLanguage zhTarget = ChineseTargetLanguage.Japanese,
        Scene scene=Scene.Auto,SourceLanguage language=SourceLanguage.Auto,CancellationToken cancellation=default)
        => Lookup(input,zhTarget,scene,language,MaxInteractiveTokens,cancellation);

    // Reading pages are bounded by ReadingDocument.Split and have no chip panel.
    internal TranslationResult TranslatePage(ReadingPage page,ChineseTargetLanguage target,Scene scene,CancellationToken cancellation)
        => Lookup(page.Body,target,scene,SourceLanguage.Auto,page.Body.Length,cancellation);

    private TranslationResult Lookup(string input,ChineseTargetLanguage zhTarget,Scene scene,
        SourceLanguage language,int limit,CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var previous=_lookupScene;
        _lookupScene=scene;
        try { return TranslateCore(input,zhTarget,language,limit,cancellation); }
        finally { _lookupScene=previous; }
    }

    private TranslationResult TranslateCore(string input, ChineseTargetLanguage zhTarget,SourceLanguage language,int limit,CancellationToken cancellation)
    {
        var text = (input ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(text))
        {
            return new TranslationResult
            {
                SourceText = string.Empty,
                DirectionLabel = "待输入"
            };
        }

        var lang = language==SourceLanguage.Auto ? DetectLanguage(text) : language;
        if (language==SourceLanguage.Auto && SpecialtyLexicon.Find(text,"jp")!=null && SpecialtyLexicon.Find(text,"zh")==null)
            lang=SourceLanguage.Japanese;
        string key=lang==SourceLanguage.English ? "en" : lang==SourceLanguage.Japanese ? "jp" : zhTarget==ChineseTargetLanguage.English ? "zhen" : "zhjp";
        if (SpecialtyLexicon.Lookup(text,key,_lookupScene,true) is { } term)
        {
            bool custom;
            lock (_sync) custom=key switch {
                "jp"=>_userJp.ContainsKey(text),"en"=>_userEn.ContainsKey(text),
                "zhjp"=>_userZhJp.ContainsKey(text),_=>_userZhEn.ContainsKey(text)
            };
            if(!custom)
            {
                string direction=key switch { "jp"=>"日 → 中","en"=>"英 → 中","zhen"=>"中 → 英",_=>"中 → 日" };
                string display=key=="zhjp" ? $"{term.Headword}[{term.Reading}]" : term.MeaningZh;
                return new TranslationResult { SourceText=text, DetectedLanguage=lang,ZhTarget=zhTarget,
                    DirectionLabel=direction+" · "+term.Pos, LiteralPreview=display,
                    Tokens=[new TokenSegment { Surface=text,Entry=term }] };
            }
        }
        return lang switch
        {
            SourceLanguage.English => TranslateEnglish(text,limit,cancellation),
            SourceLanguage.Chinese => zhTarget == ChineseTargetLanguage.English
                ? TranslateChineseToEnglish(text,limit,cancellation)
                : TranslateChineseToJapanese(text,limit,cancellation),
            _ => TranslateJapanese(text,limit,cancellation)
        };
    }

    internal SourceLanguage ScreenshotHint(string text,OcrLanguageMode mode)
    {
        if(mode!=OcrLanguageMode.JapaneseEnglish || text.Length is 0 or >12 ||
           !text.All(c=>c is >= '一' and <= '鿿'))return SourceLanguage.Auto;
        // For ambiguous kanji, require a whole Japanese entry, never a partial match.
        return MatchJapanese(text,0)?.Surface==text ? SourceLanguage.Japanese : SourceLanguage.Auto;
    }

    public static SourceLanguage DetectLanguage(string text)
    {
        int kana = 0;
        int han = 0;
        int latin = 0;

        foreach (char c in text)
        {
            if ((c >= '\u3040' && c <= '\u309F') || (c >= '\u30A0' && c <= '\u30FF'))
                kana++;
            else if ((c >= '\u4E00' && c <= '\u9FFF') || (c >= '\u3400' && c <= '\u4DBF'))
                han++;
            else if (char.IsAsciiLetter(c))
                latin++;
        }

        if (kana > 0)
            return SourceLanguage.Japanese;

        int total = kana + han + latin;
        if (total > 0 && latin >= han && (latin * 100 / total) >= 45)
            return SourceLanguage.English;

        if (han > 0)
            return SourceLanguage.Chinese;

        return latin > 0 ? SourceLanguage.English : SourceLanguage.Japanese;
    }

    private TranslationResult TranslateJapanese(string text,int limit,CancellationToken cancellation)
    {
        var (tokens, truncated, totalCount) = SegmentJapaneseAndLookup(text,limit,cancellation);
        var literalParts = new List<string>();
        foreach (var tok in tokens)
        {
            if (tok.IsPunctuationOrSpace)
            {
                literalParts.Add(tok.Surface switch
                {
                    "。" => "。",
                    "、" => "，",
                    "！" => "！",
                    "？" => "？",
                    "「" => "“",
                    "」" => "”",
                    _ => tok.Surface
                });
                continue;
            }

            if (tok.Entry is not null)
            {
                if (tok.Entry.Pos == "助词")
                {
                    if (tok.Entry.Headword is "は" or "が" or "を") continue;
                    if (tok.Entry.Headword == "の") { literalParts.Add("的"); continue; }
                    if (tok.Entry.Headword == "と") { literalParts.Add("和"); continue; }
                    if (tok.Entry.Headword is "に" or "へ") { literalParts.Add("向/在"); continue; }
                    if (tok.Entry.Headword == "で") { literalParts.Add("用/在"); continue; }
                }

                var shortMeaning = CleanSentenceGloss(tok.Entry.MeaningZh, "jp");
                if(tok.DeinflectionNote is {} note)
                {
                    if(note.Contains("愿望"))
                        shortMeaning=(note.Contains("否定")?"不想":"想")+shortMeaning;
                    else if(note.Contains("否定"))
                        shortMeaning=(note.Contains("过去")?"没":"不")+shortMeaning;
                    else if(note.Contains("意向形"))shortMeaning+="吧";
                    if(note.Contains("条件"))shortMeaning+="的话";
                    else if(!note.Contains("否定") && !note.Contains("愿望") && note.Contains("过去"))shortMeaning+="了";
                }
                literalParts.Add(shortMeaning);
            }
            else
            {
                literalParts.Add(tok.Surface);
            }
        }

        var literalPreview = JoinCleanSentence(literalParts);
        return new TranslationResult
        {
            SourceText = text,
            DetectedLanguage = SourceLanguage.Japanese,
            DirectionLabel = _stats.HasSqliteDb ? "日 → 中 · 离线词库" : "日 → 中 · 核心词库",
            LiteralPreview = literalPreview,
            LocalLlmPreview = BuildCuratedSampleOrDefault(text, literalPreview),
            Tokens = tokens,
            IsTruncated = truncated,
            TotalTokenCount = totalCount
        };
    }

    private TranslationResult TranslateEnglish(string text,int limit,CancellationToken cancellation)
    {
        var rawParts = EnglishTokenRegex().Matches(text);
        var items = new List<(string Text, bool IsWord)>(Math.Min(256,text.Length));
        foreach (Match m in rawParts)
        {
            cancellation.ThrowIfCancellationRequested();
            bool isWord = char.IsAsciiLetter(m.Value[0]);
            items.Add((m.Value, isWord));
            // Three-word phrases consume at most five raw matches. Retain
            // one additional match to distinguish a truncated preview.
            if(items.Count>limit*5L)break;
        }

        var tokens = new List<TokenSegment>();
        var previewParts = new List<string>();
        bool truncated = false;
        int totalCount = items.Count;

        for (int i = 0; i < items.Count;)
        {
            cancellation.ThrowIfCancellationRequested();
            if (tokens.Count >= limit)
            {
                truncated = true;
                break;
            }

            if (!items[i].IsWord)
            {
                if (!string.IsNullOrWhiteSpace(items[i].Text))
                    previewParts.Add(items[i].Text);
                tokens.Add(new TokenSegment { Surface = items[i].Text, IsPunctuationOrSpace = true });
                i++;
                continue;
            }

            // Phrase check (3-word then 2-word: e.g. "in order to", "game over", "give up")
            bool matchedPhrase = false;
            for (int span = 3; span >= 2; span--)
            {
                if (i + (span - 1) * 2 >= items.Count)
                    continue;

                bool validSpan = true;
                var phraseWords = new List<string>(span);
                for (int k = 0; k < span; k++)
                {
                    int idx = i + k * 2;
                    if (!items[idx].IsWord) { validSpan = false; break; }
                    if (k > 0 && !string.IsNullOrWhiteSpace(items[idx - 1].Text)) { validSpan = false; break; }
                    phraseWords.Add(items[idx].Text);
                }
                if (!validSpan) continue;

                string phrase = string.Join(' ', phraseWords);
                var phraseEntry = LookupEnglishExact(phrase);
                if (phraseEntry is not null)
                {
                    tokens.Add(new TokenSegment { Surface = phrase, Entry = phraseEntry });
                    previewParts.Add(CleanSentenceGloss(phraseEntry.MeaningZh, "en"));
                    i += span * 2 - 1;
                    matchedPhrase = true;
                    break;
                }
            }
            if (matchedPhrase) continue;

            string word = items[i].Text;
            var (entry, note) = LookupEnglishWithLemmatization(word);
            tokens.Add(new TokenSegment
            {
                Surface = word,
                Entry = entry,
                DeinflectionNote = note
            });

            if (entry is not null)
            {
                var g = CleanSentenceGloss(entry.MeaningZh, "en");
                if (!string.IsNullOrEmpty(note) && note.Contains("过去")) g += "了";
                previewParts.Add(g);
            }
            else
            {
                previewParts.Add(word);
            }
            i++;
        }

        string preview = JoinCleanSentence(previewParts);
        return new TranslationResult
        {
            SourceText = text,
            DetectedLanguage = SourceLanguage.English,
            DirectionLabel = _stats.HasSqliteDb ? "英 → 中 · ECDICT 离线" : "英 → 中 · 核心词库",
            LiteralPreview = preview,
            LocalLlmPreview = string.Empty,
            Tokens = tokens,
            IsTruncated = truncated,
            TotalTokenCount = totalCount
        };
    }

    private TranslationResult TranslateChineseToJapanese(string text,int limit,CancellationToken cancellation)
    {
        var tokens = new List<TokenSegment>();
        var glossParts = new List<string>();
        bool truncated = false;
        int totalCount = 0;

        for (int i = 0; i < text.Length;)
        {
            cancellation.ThrowIfCancellationRequested();
            if (tokens.Count >= limit)
            {
                truncated = true;
                break;
            }

            char c = text[i];
            if (char.IsWhiteSpace(c) || char.IsPunctuation(c) || char.IsSurrogatePair(text,i))
            {
                string element=System.Globalization.StringInfo.GetNextTextElement(text,i);
                tokens.Add(new TokenSegment { Surface = element, IsPunctuationOrSpace = true });
                glossParts.Add(element);
                i+=element.Length;
                totalCount++;
                continue;
            }

            bool matched = false;
            int maxWindow = Math.Min(6, text.Length - i);
            for (int len = maxWindow; len >= 1; len--)
            {
                if(char.IsHighSurrogate(text[i+len-1]))continue;
                var sub = text.Substring(i, len);
                if (sub.Any(ch => char.IsWhiteSpace(ch) || char.IsPunctuation(ch)))
                    continue;

                var hit = LookupChineseToJapanese(sub);
                if (hit is not null && (len >= 2 || maxWindow == 1 || text.Length <= 2))
                {
                    tokens.Add(new TokenSegment { Surface = sub, Entry = hit });
                    glossParts.Add(string.IsNullOrWhiteSpace(hit.Reading) || hit.Headword==hit.Reading
                        ?hit.Headword:$"{hit.Headword}[{hit.Reading}]");
                    i += len;
                    totalCount++;
                    matched = true;
                    break;
                }
            }

            if (!matched)
            {
                var single = text.Substring(i, 1);
                var singleHit = LookupChineseToJapanese(single);
                tokens.Add(new TokenSegment { Surface = single, Entry = singleHit });
                glossParts.Add(singleHit is not null ? singleHit.Headword : single);
                i++;
                totalCount++;
            }
        }

        string preview = string.Join(" ", glossParts).Trim();
        return new TranslationResult
        {
            SourceText = text,
            DetectedLanguage = SourceLanguage.Chinese,
            ZhTarget = ChineseTargetLanguage.Japanese,
            DirectionLabel = "中 → 日 · 离线反查",
            LiteralPreview = string.IsNullOrEmpty(preview) ? "未命中日文对应词条" : preview,
            LocalLlmPreview = string.Empty,
            Tokens = tokens,
            IsTruncated = truncated,
            TotalTokenCount = totalCount
        };
    }

    private static string ChineseEnglishPreview(DictEntry entry)
    {
        var raw=FirstGloss(entry.MeaningZh);
        if(entry.Source!="cedict")return raw;
        var gloss=System.Text.RegularExpressions.Regex.Replace(raw,@"\([^()]*\)","").Trim();
        return gloss.Length==0?raw:gloss;
    }

    private TranslationResult TranslateChineseToEnglish(string text,int limit,CancellationToken cancellation)
    {
        var tokens = new List<TokenSegment>();
        var glossParts = new List<string>();
        bool truncated = false;
        int totalCount = 0;

        for (int i = 0; i < text.Length;)
        {
            cancellation.ThrowIfCancellationRequested();
            if (tokens.Count >= limit)
            {
                truncated = true;
                break;
            }

            char c = text[i];
            if (char.IsWhiteSpace(c) || char.IsPunctuation(c) || char.IsSurrogatePair(text,i))
            {
                string element=System.Globalization.StringInfo.GetNextTextElement(text,i);
                tokens.Add(new TokenSegment { Surface = element, IsPunctuationOrSpace = true });
                glossParts.Add(element);
                i+=element.Length;
                totalCount++;
                continue;
            }

            bool matched = false;
            int maxWindow = Math.Min(6, text.Length - i);
            for (int len = maxWindow; len >= 1; len--)
            {
                if(char.IsHighSurrogate(text[i+len-1]))continue;
                var sub = text.Substring(i, len);
                if (sub.Any(ch => char.IsWhiteSpace(ch) || char.IsPunctuation(ch)))
                    continue;

                var hit = LookupChineseToEnglish(sub);
                if (hit is not null && (len >= 2 || maxWindow == 1 || text.Length <= 2))
                {
                    tokens.Add(new TokenSegment { Surface = sub, Entry = hit });
                    glossParts.Add(ChineseEnglishPreview(hit));
                    i += len;
                    totalCount++;
                    matched = true;
                    break;
                }
            }

            if (!matched)
            {
                var single = text.Substring(i, 1);
                var singleHit = LookupChineseToEnglish(single);
                tokens.Add(new TokenSegment { Surface = single, Entry = singleHit });
                glossParts.Add(singleHit is not null ? ChineseEnglishPreview(singleHit) : single);
                i++;
                totalCount++;
            }
        }

        string preview = string.Join(" ", glossParts).Trim();
        return new TranslationResult
        {
            SourceText = text,
            DetectedLanguage = SourceLanguage.Chinese,
            ZhTarget = ChineseTargetLanguage.English,
            DirectionLabel = "中 → 英 · CC-CEDICT",
            LiteralPreview = string.IsNullOrEmpty(preview) ? "未命中英文对应词条" : preview,
            LocalLlmPreview = string.Empty,
            Tokens = tokens,
            IsTruncated = truncated,
            TotalTokenCount = totalCount
        };
    }

    private (List<TokenSegment> Tokens, bool Truncated, int TotalCount) SegmentJapaneseAndLookup(string text,int limit,CancellationToken cancellation)
    {
        var tokens = new List<TokenSegment>();
        int idx = 0;
        bool truncated = false;
        int totalCount = 0;

        while (idx < text.Length)
        {
            cancellation.ThrowIfCancellationRequested();
            if (tokens.Count >= limit)
            {
                truncated = true;
                break;
            }

            char c = text[idx];
            if (char.IsWhiteSpace(c) || char.IsPunctuation(c) || char.IsSurrogatePair(text,idx))
            {
                string element=System.Globalization.StringInfo.GetNextTextElement(text,idx);
                tokens.Add(new TokenSegment { Surface = element, IsPunctuationOrSpace = true });
                idx+=element.Length;
                totalCount++;
                continue;
            }

            // Embedded English word inside Japanese text (e.g. "HP回復", "Game Over")
            if (char.IsAsciiLetter(c))
            {
                int end = idx + 1;
                while (end < text.Length && (char.IsAsciiLetter(text[end]) || text[end] is '\'' or '-')) end++;
                var enWord = text[idx..end];
                var (enEntry, enNote) = LookupEnglishWithLemmatization(enWord);
                tokens.Add(new TokenSegment { Surface = enWord, Entry = enEntry, DeinflectionNote = enNote });
                idx = end;
                totalCount++;
                continue;
            }

            var best = MatchJapanese(text, idx,cancellation);
            if (best is null)
            {
                if (char.IsAsciiDigit(c))
                {
                    int end = idx + 1;
                    while (end < text.Length && char.IsAsciiDigit(text[end])) end++;
                    tokens.Add(new TokenSegment { Surface = text[idx..end] });
                    idx = end;
                }
                else
                {
                    tokens.Add(new TokenSegment { Surface = c.ToString() });
                    idx++;
                }
            }
            else
            {
                tokens.Add(best);
                idx += best.Surface.Length;
            }
            totalCount++;
        }

        return (tokens, truncated, totalCount);
    }

    private TokenSegment? MatchJapanese(string text, int start,CancellationToken cancellation=default)
    {
        // Preserve the existing order: longest surface, exact form, then deinflections.
        var probes = new List<(string Term, string Surface, string? Note)>();
        var terms = new Dictionary<string, DictEntry?>(StringComparer.Ordinal);
        for (int length = Math.Min(12, text.Length - start); length > 0; length--)
        {
            if(char.IsHighSurrogate(text[start+length-1]))continue;
            var surface = text.Substring(start, length);
            if (surface.IndexOfAny([' ', '\r', '\n', '。', '、', '！', '？', '「', '」', '.', ',', '!', '?']) >= 0)
                continue;

            probes.Add((surface, surface, null));
            terms.TryAdd(surface, null);
            if (length < 2) continue;
            foreach (var candidate in JapaneseDeinflector.GetCandidates(surface))
            {
                probes.Add((candidate.BaseForm, surface, $"{candidate.BaseForm}（{candidate.Reason}）"));
                terms.TryAdd(candidate.BaseForm, null);
            }
        }

        var missing = new List<string>();
        lock (_sync)
        {
            foreach (var term in terms.Keys)
            {
                if (_userJp.TryGetValue(term, out var user)) terms[term] = user;
                else if (SpecialtyLexicon.Lookup(term,"jp",_lookupScene) is { } extra) terms[term]=extra;
                else if (_queryCache.TryGetValue("jp:" + term, out var cached)) terms[term] = cached;
                else missing.Add(term);
            }
        }

        cancellation.ThrowIfCancellationRequested();
        if (missing.Count > 0) ResolveJapaneseBatch(missing, terms);
        foreach (var (term, surface, note) in probes)
        {
            if (terms[term] is not {} entry)continue;
            // An exact spelling or user entry wins. A kana reading of an unrelated
            // noun should not outrank the negative of a common irregular verb.
            if(note==null && entry.Headword!=surface && entry.Source!="user" &&
               surface is "しない" or "こない" or "しなかった" or "こなかった" &&
               terms.GetValueOrDefault(surface.StartsWith('し')?"する":"来る")!=null)continue;
            if(note!=null && (note.Contains("意向形") || note.Contains("愿望")) && !entry.Pos.Contains("动词") && !entry.Pos.Contains("サ变"))continue;
            return new TokenSegment { Surface = surface, Entry = entry, DeinflectionNote = note };
        }
        return null;
    }

    private void ResolveJapaneseBatch(List<string> missing, Dictionary<string, DictEntry?> terms)
    {
        bool cacheable = true;
        if (_sqliteConnString is not null)
        {
            try
            {
                using var conn = OpenSqliteConnection();
                using var cmd = conn.CreateCommand();
                // Each indexed probe stops at the top priority. Prefer headword over reading.
                cmd.CommandText = """
                    SELECT q.value, e.headword, e.reading, e.pos, e.meaning_zh, e.source
                    FROM json_each($terms) AS q
                    JOIN jp_entries AS e ON e.id = COALESCE(
                        (SELECT id FROM jp_entries WHERE headword=q.value ORDER BY priority DESC LIMIT 1),
                        (SELECT id FROM jp_entries WHERE reading=q.value ORDER BY priority DESC LIMIT 1))
                    """;
                cmd.Parameters.AddWithValue("$terms", JsonSerializer.Serialize(missing));
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    terms[reader.GetString(0)] = new DictEntry(reader.GetString(1), reader.GetString(2),
                        string.Empty, reader.GetString(3), reader.GetString(4), Language: "jp", Source: reader.GetString(5));
            }
            catch (SqliteException ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                cacheable = false;
            }
        }

        foreach (var term in missing)
        {
            terms[term] ??= _coreJpByWord.GetValueOrDefault(term);
            if (cacheable) CachePut("jp:" + term, terms[term]);
        }
    }

    private DictEntry? LookupEnglishExact(string word)
    {
        var lower = word.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(lower)) return null;

        string cacheKey = "en:" + lower;
        lock (_sync)
        {
            if (_userEn.TryGetValue(lower, out var uHit))
                return uHit;
            if (SpecialtyLexicon.Lookup(lower,"en",_lookupScene) is { } extra) return extra;
            if (_queryCache.TryGetValue(cacheKey, out var cached))
                return cached;
        }

        DictEntry? result = null;
        if (_sqliteConnString is not null)
        {
            try
            {
                using var conn = OpenSqliteConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT headword, phonetic, pos, meaning_zh, tags
                    FROM en_entries
                    WHERE word_lower = $w
                    LIMIT 1";
                cmd.Parameters.AddWithValue("$w", lower);
                using var r = cmd.ExecuteReader();
                if (r.Read())
                {
                    result = new DictEntry(
                        r.GetString(0),
                        r.GetString(1),
                        string.Empty,
                        r.GetString(2),
                        r.GetString(3),
                        DomainTag: r.GetString(4),
                        Language: "en",
                        Source: "ecdict");
                }
            }
            catch { }
        }

        CachePut(cacheKey, result);
        return result;
    }

    private (DictEntry? Entry, string? Note) LookupEnglishWithLemmatization(string word)
    {
        var direct = LookupEnglishExact(word);
        var lower = word.ToLowerInvariant();

        // Check SQLite inflection table (handles irregulars: went->go, ran->run, etc.)
        if (_sqliteConnString is not null)
        {
            try
            {
                using var conn = OpenSqliteConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT lemma_lower, note FROM en_inflections WHERE form_lower = $f LIMIT 3";
                cmd.Parameters.AddWithValue("$f", lower);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var lemma = r.GetString(0);
                    var note = r.GetString(1);
                    if (lemma != lower)
                    {
                        var baseEntry = LookupEnglishExact(lemma);
                        if (baseEntry is not null)
                        {
                            bool isStubMeaning = direct is not null &&
                                (direct.MeaningZh.EndsWith("过去式", StringComparison.Ordinal) ||
                                 direct.MeaningZh.EndsWith("过去分词", StringComparison.Ordinal) ||
                                 direct.MeaningZh.EndsWith("现在分词", StringComparison.Ordinal) ||
                                 direct.MeaningZh.Contains("的复数", StringComparison.Ordinal));
                            if (direct is null || isStubMeaning)
                                return (baseEntry, $"{baseEntry.Headword}（{note}）");
                            return (direct, $"{baseEntry.Headword}（{note}）");
                        }
                    }
                }
            }
            catch { }
        }

        if (direct is not null)
            return (direct, null);

        foreach (var cand in EnglishLemmatizer.GetRuleCandidates(lower))
        {
            var hit = LookupEnglishExact(cand.BaseForm);
            if (hit is not null)
                return (hit, $"{hit.Headword}（{cand.Note}）");
        }

        return (null, null);
    }

    private DictEntry? LookupChineseToJapanese(string zhKey)
    {
        string cacheKey = "zhjp:" + zhKey;
        lock (_sync)
        {
            if (_userZhJp.TryGetValue(zhKey, out var uList) && uList.Count > 0)
                return uList[0];
            if (SpecialtyLexicon.Lookup(zhKey,"zhjp",_lookupScene) is { } extra) return extra;
            if (_queryCache.TryGetValue(cacheKey, out var cached))
                return cached;
        }

        if(ReverseJapanese.Common.TryGetValue(zhKey,out var common))return common;
        DictEntry? result=null;
        if(_sqliteConnString!=null)
        {
            try
            {
                using var conn=OpenSqliteConnection();
                using var cmd=conn.CreateCommand();
                // The reverse index contains many ties and secondary glosses.
                cmd.CommandText = """
                    SELECT jp_headword,jp_reading,pos,meaning_zh,priority
                    FROM zh_jp_index WHERE zh_key=$k
                    ORDER BY priority DESC,rowid LIMIT 64
                    """;
                cmd.Parameters.AddWithValue("$k",zhKey);
                using var r=cmd.ExecuteReader();
                int best=int.MinValue;
                while(r.Read())
                {
                    var head=r.GetString(0);
                    var reading=r.GetString(1);
                    var gloss=r.GetString(3);
                    var score=ReverseJapanese.Rank(zhKey,head,gloss,r.GetInt32(4));
                    if(result!=null && result.Headword==head && result.Reading!=reading &&
                       score>=best-2 && score<=best && !result.MeaningZh.Contains("也读",StringComparison.Ordinal) &&
                       !string.IsNullOrWhiteSpace(reading) && ReverseJapanese.Description(zhKey,gloss)==result.MeaningZh)
                        result=result with {MeaningZh=result.MeaningZh+"；也读「"+reading+"」"};
                    if(score<=best)continue;
                    best=score;
                    result=new DictEntry(head,reading,"",r.GetString(2),ReverseJapanese.Description(zhKey,gloss),
                        Language:"jp",Source:"zh_jp_index");
                }
            }
            catch(SqliteException) { }
        }

        if(result==null)
        {
            // Never map an unknown single character to a random containing phrase.
            result=_coreEntries.FirstOrDefault(e=>e.Pos!="助词" &&
                e.MeaningZh.Split(['；',';','，',',','、','/','。'],StringSplitOptions.TrimEntries).Contains(zhKey));
        }

        CachePut(cacheKey, result);
        return result;
    }

    private DictEntry? LookupChineseToEnglish(string zhKey)
    {
        string cacheKey = "zhen:" + zhKey;
        lock (_sync)
        {
            if (_userZhEn.TryGetValue(zhKey, out var uHit))
                return uHit;
            if (SpecialtyLexicon.Lookup(zhKey,"zhen",_lookupScene) is { } extra) return extra;
            if (_queryCache.TryGetValue(cacheKey, out var cached))
                return cached;
        }

        DictEntry? result = null;
        if (_sqliteConnString is not null)
        {
            try
            {
                using var conn = OpenSqliteConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT headword, pinyin, meaning_en
                    FROM zh_entries
                    WHERE headword = $k
                    ORDER BY CASE WHEN meaning_en LIKE 'old variant of %' OR meaning_en LIKE 'variant of %'
                                  OR meaning_en LIKE 'archaic variant of %' THEN 2
                                  WHEN meaning_en LIKE 'surname %' THEN 1 ELSE 0 END,priority DESC,rowid
                    LIMIT 1";
                cmd.Parameters.AddWithValue("$k", zhKey);
                using var r = cmd.ExecuteReader();
                if (r.Read())
                {
                    result = new DictEntry(
                        r.GetString(0),
                        r.GetString(1),
                        string.Empty,
                        "中→英",
                        r.GetString(2),
                        Language: "zh",
                        Source: "cedict");
                }
            }
            catch { }
        }

        CachePut(cacheKey, result);
        return result;
    }

    private void CachePut(string key, DictEntry? value)
    {
        lock (_sync)
        {
            if (_queryCache.Count >= 4096)
                _queryCache.Clear();
            _queryCache[key] = value;
        }
    }

    private SqliteConnection OpenSqliteConnection()
    {
        var conn = new SqliteConnection(_sqliteConnString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA mmap_size=67108864; PRAGMA cache_size=-8000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private static long ReadMetaLong(SqliteConnection conn, string key)
    {
        var s = ReadMetaString(conn, key);
        return long.TryParse(s, out var v) ? v : 0;
    }

    private static string ReadMetaString(SqliteConnection conn, string key)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = $k LIMIT 1";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar()?.ToString() ?? string.Empty;
    }



    private static string FirstGloss(string meaning)
    {
        int depth=0;
        for(int i=0;i<meaning.Length;i++)
        {
            char c=meaning[i];
            if(c is '(' or '（' or '[' or '〔')depth++;
            else if(c is ')' or '）' or ']' or '〕')depth=Math.Max(0,depth-1);
            else if(depth==0 && i>0 && c is '；' or ';' or '，' or ',')return meaning[..i];
        }
        return meaning;
    }

    public static string CleanSentenceGloss(string meaning, string lang)
    {
        var s = meaning.Trim();
        if (lang == "en")
        {
            s = EnglishPosPrefixRegex().Replace(s, "").Trim();
            s = BracketTagRegex().Replace(s, "").Trim();
        }
        if(lang=="jp")
        {
            // Jitendex sometimes prefixes definitions with semicolon-separated grammar labels.
            foreach(var part in s.Split(['；',';'],StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
            {
                if(!part.Any(c=>c is >= '一' and <= '鿿'))continue;
                var note=part.IndexOf("Note",StringComparison.Ordinal);
                s=note>0?part[..note]:part;
                s=JapaneseLabelRegex().Replace(s,"");
                if(s.StartsWith('〔') && s.IndexOf('〕') is int end && end>0 && end<s.Length-1 && s[..end].Contains("only"))
                    s=s[(end+1)..].TrimStart();
                break;
            }
        }
        s = FirstGloss(s).Trim();
        s = ParenRegex().Replace(s, "").Trim();
        return string.IsNullOrEmpty(s) ? FirstGloss(meaning) : s;
    }

    [GeneratedRegex(@"^(?:(?:kana|forms|auxiliary|historical|archaism|colloquial|slang|onomatopoeic|honorific|humble|polite|obsolete|rare|intransitive|transitive|adverb|noun|verb|adjective)\s*)+(?=[\u3400-\u9fff])")]
    private static partial Regex JapaneseLabelRegex();

    private static string JoinCleanSentence(List<string> parts)
    {
        var raw = MultiSpaceRegex().Replace(string.Join(" ", parts), " ").Trim();
        return SpaceBeforePunctRegex().Replace(raw, "$1");
    }

    [GeneratedRegex(@"^(?:(?:vt|vi|v|n|adj|adv|prep|conj|pron|art|num|int|aux|pl|abbr|a)\.\s*)+", RegexOptions.IgnoreCase)]
    private static partial Regex EnglishPosPrefixRegex();

    [GeneratedRegex(@"^\[[^\]]+\]\s*")]
    private static partial Regex BracketTagRegex();

    [GeneratedRegex(@"[\(（].*?[\)）]$")]
    private static partial Regex ParenRegex();

    [GeneratedRegex(@"\s+([。，！？；：、.,!?;:”“])")]
    private static partial Regex SpaceBeforePunctRegex();

    private static string BuildCuratedSampleOrDefault(string jp, string literal) => jp switch
    {
        "勇者が魔王を倒した！経験値を獲得した。" => "勇者打倒了魔王！获得了经验值。",
        "そんな無茶な……お前、本気で言ってるのか！？" => "怎么可能这么乱来……你小子，是认真的吗！？",
        "冷たい夜風が路地裏を吹き抜け、彼女は古い手帳を握りしめた。" => "冰冷的夜风穿巷而过，她紧紧攥住了那本旧笔记本。",
        "食べられなかったケーキを思い出しちゃった。" => "突然想起了当时没能吃到的那块蛋糕。",
        _ => string.Empty
    };

    [GeneratedRegex(@"[A-Za-z]+(?:['’][A-Za-z]+)?|[^A-Za-z]+")]
    private static partial Regex EnglishTokenRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();

    public static List<DictEntry> BuildPrototypeEntries() => CoreSeedEntries.Create();
}
