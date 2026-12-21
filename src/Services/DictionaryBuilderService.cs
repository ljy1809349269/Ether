using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ether.Models;
using Microsoft.Data.Sqlite;

namespace Ether.Services;

/// <summary>
/// Downloads open-source trilingual dictionaries (Jitendex-ZH / JMdict, ECDICT, CC-CEDICT)
/// and PP-OCRv4 ONNX models, then compiles everything into an indexed SQLite database.
/// Invoked cleanly via CLI `--build-dict`.
/// </summary>
public static partial class DictionaryBuilderService
{
    private const string JitendexZhUrl =
        "https://github.com/greyindex/jitendex-yomitan-zh/releases/download/v2026.08.11-zh.4/jitendex-yomitan-zh-full-review-dedup-20260927.zip";
    private const string JmdictFallbackUrl =
        "https://github.com/yomidevs/jmdict-yomitan/releases/download/2026-12-12/JMdict_english_legacy.zip";
    private const string EcdictCsvUrl =
        "https://raw.githubusercontent.com/skywind3000/ECDICT/master/ecdict.csv";
    private const string CedictGzUrl =
        "https://www.mdbg.net/chinese/export/cedict/cedict_1_0_ts_utf-8_mdbg.txt.gz";

    private static readonly (string FileName, string Url, long MinBytes)[] OcrAssetDownloads =
    [
        ("ch_PP-OCRv5_rec_mobile.onnx", "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/rec/ch_PP-OCRv5_rec_mobile.onnx", 16_000_000),
        ("ppocrv5_dict.txt", "https://raw.githubusercontent.com/PaddlePaddle/PaddleOCR/main/ppocr/utils/dict/ppocrv5_dict.txt", 70_000),
        ("ch_PP-OCRv4_det_mobile.onnx", "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv4/det/ch_PP-OCRv4_det_mobile.onnx", 1_000_000),
        ("ch_ppocr_mobile_v2.0_cls_mobile.onnx", "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv4/cls/ch_ppocr_mobile_v2.0_cls_mobile.onnx", 200_000),
        ("japan_PP-OCRv4_rec_mobile.onnx", "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv4/rec/japan_PP-OCRv4_rec_mobile.onnx", 2_000_000),
        ("japan_dict.txt", "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/paddle/PP-OCRv4/rec/japan_PP-OCRv4_rec_mobile/japan_dict.txt", 5_000),
        ("ch_PP-OCRv4_rec_mobile.onnx", "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv4/rec/ch_PP-OCRv4_rec_mobile.onnx", 2_000_000),
        ("ppocr_keys_v1.txt", "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/paddle/PP-OCRv4/rec/ch_PP-OCRv4_rec_mobile/ppocr_keys_v1.txt", 10_000)
    ];

    public static async Task<int> BuildAllAsync(bool downloadOcr = true, CancellationToken ct = default)
    {
        AppPaths.EnsureDirectoriesExist();
        Directory.CreateDirectory(AppPaths.RawCacheDir);
        EnsureStarterUserDict();

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("EtherBuilder/1.0");

        if (downloadOcr)
        {
            Console.WriteLine("[1/4] Checking PP-OCRv4 ONNX models...");
            foreach (var (fileName, url, minBytes) in OcrAssetDownloads)
            {
                var target = Path.Combine(AppPaths.OcrModelsDir, fileName);
                await DownloadIfMissingAsync(http, url, target, minBytes, ct);
            }
        }

        Console.WriteLine("[2/4] Downloading open-source trilingual dictionaries...");
        string jpDictZip = Path.Combine(AppPaths.RawCacheDir, "jitendex-yomitan-zh.zip");
        bool usedJitendexZh = false;
        try
        {
            await DownloadIfMissingAsync(http, JitendexZhUrl, jpDictZip, 10_000_000, ct);
            usedJitendexZh = true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  Jitendex-ZH failed ({ex.Message}), falling back to JMdict...");
            jpDictZip = Path.Combine(AppPaths.RawCacheDir, "JMdict_english_legacy.zip");
            await DownloadIfMissingAsync(http, JmdictFallbackUrl, jpDictZip, 3_000_000, ct);
        }

        string ecdictCsv = Path.Combine(AppPaths.RawCacheDir, "ecdict.csv");
        await DownloadIfMissingAsync(http, EcdictCsvUrl, ecdictCsv, 20_000_000, ct);

        string cedictGz = Path.Combine(AppPaths.RawCacheDir, "cedict.txt.gz");
        await DownloadIfMissingAsync(http, CedictGzUrl, cedictGz, 1_000_000, ct);

        Console.WriteLine("[3/4] Compiling SQLite database (dict.sqlite.tmp)...");
        string tmpDb = AppPaths.SqliteDictPath + ".tmp";
        if (File.Exists(tmpDb))
            File.Delete(tmpDb);

        long jpCount = 0;
        long enCount = 0;
        long zhCount = 0;
        long zhJpCount = 0;

        await using (var conn = new SqliteConnection($"Data Source={tmpDb}"))
        {
            await conn.OpenAsync(ct);
            ExecuteNonQuery(conn, @"
                PRAGMA journal_mode = MEMORY;
                PRAGMA synchronous = OFF;
                PRAGMA temp_store = MEMORY;
                PRAGMA cache_size = -64000;

                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE jp_entries (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    headword TEXT NOT NULL,
                    reading TEXT NOT NULL,
                    pos TEXT NOT NULL,
                    meaning_zh TEXT NOT NULL,
                    priority INTEGER NOT NULL,
                    source TEXT NOT NULL
                );
                CREATE TABLE en_entries (
                    word_lower TEXT PRIMARY KEY,
                    headword TEXT NOT NULL,
                    phonetic TEXT NOT NULL,
                    pos TEXT NOT NULL,
                    meaning_zh TEXT NOT NULL,
                    tags TEXT NOT NULL,
                    priority INTEGER NOT NULL
                );
                CREATE TABLE en_inflections (
                    form_lower TEXT NOT NULL,
                    lemma_lower TEXT NOT NULL,
                    note TEXT NOT NULL
                );
                CREATE TABLE zh_entries (
                    headword TEXT NOT NULL,
                    pinyin TEXT NOT NULL,
                    meaning_en TEXT NOT NULL,
                    priority INTEGER NOT NULL
                );
                CREATE TABLE zh_jp_index (
                    zh_key TEXT NOT NULL,
                    jp_headword TEXT NOT NULL,
                    jp_reading TEXT NOT NULL,
                    pos TEXT NOT NULL,
                    meaning_zh TEXT NOT NULL,
                    priority INTEGER NOT NULL
                );
            ");

            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

            var reverseBuffer = new List<(string ZhKey, string Headword, string Reading, string Pos, string Meaning, int Priority)>(64000);
            jpCount += SeedCuratedCoreEntries(conn, tx, reverseBuffer);
            jpCount += ImportYomitanZip(conn, tx, jpDictZip, usedJitendexZh ? "jitendex-zh" : "jmdict", reverseBuffer);
            zhJpCount = InsertZhJpReverseIndex(conn, tx, reverseBuffer);
            reverseBuffer.Clear();

            enCount = ImportEcdictCsv(conn, tx, ecdictCsv);
            zhCount = ImportCedictGz(conn, tx, cedictGz);

            using (var metaCmd = conn.CreateCommand())
            {
                metaCmd.Transaction = tx;
                metaCmd.CommandText = "INSERT INTO meta(key, value) VALUES ($k, $v)";
                var kParam = metaCmd.Parameters.Add("$k", SqliteType.Text);
                var vParam = metaCmd.Parameters.Add("$v", SqliteType.Text);

                void PutMeta(string k, string v)
                {
                    kParam.Value = k;
                    vParam.Value = v;
                    metaCmd.ExecuteNonQuery();
                }

                PutMeta("schema_version", "2.0");
                PutMeta("built_utc", DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"));
                PutMeta("jp_source", usedJitendexZh ? "jitendex-zh + core" : "jmdict + core");
                PutMeta("jp_count", jpCount.ToString());
                PutMeta("en_count", enCount.ToString());
                PutMeta("zh_count", zhCount.ToString());
                PutMeta("zh_jp_count", zhJpCount.ToString());
            }

            await tx.CommitAsync(ct);

            Console.WriteLine("[4/4] Building B-tree indexes...");
            ExecuteNonQuery(conn, @"
                CREATE INDEX idx_jp_headword ON jp_entries(headword, priority DESC);
                CREATE INDEX idx_jp_reading ON jp_entries(reading, priority DESC);
                CREATE INDEX idx_en_infl_form ON en_inflections(form_lower);
                CREATE INDEX idx_zh_headword ON zh_entries(headword, priority DESC);
                CREATE INDEX idx_zhjp_key ON zh_jp_index(zh_key, priority DESC);
                PRAGMA journal_mode = DELETE;
                PRAGMA optimize;
            ");
        }

        SqliteConnection.ClearAllPools();
        if (File.Exists(AppPaths.SqliteDictPath))
            File.Delete(AppPaths.SqliteDictPath);
        File.Move(tmpDb, AppPaths.SqliteDictPath);

        var dbSizeMb = new FileInfo(AppPaths.SqliteDictPath).Length / (1024.0 * 1024.0);
        Console.WriteLine($"DICT-BUILD PASS: db={dbSizeMb:F1}MB, jp={jpCount}, en={enCount}, zh={zhCount}, zh2jp={zhJpCount}");
        return 0;
    }

    public static void EnsureStarterUserDict()
    {
        if (File.Exists(Path.Combine(AppPaths.BundledDictsDir,"custom_example.csv"))) return;
        var sampleCsv = Path.Combine(AppPaths.UserDictsDir, "custom_example.csv");
        if (!File.Exists(sampleCsv))
        {
            var sb = new StringBuilder();
            sb.AppendLine("# 以太 Ether 用户热更词库示例（UTF-8 CSV）");
            sb.AppendLine("# 格式: lang,headword,reading,pos,meaning   (lang 可填 jp / en / zh；支持拖入多个 .csv / .json / Yomitan .zip)");
            sb.AppendLine("lang,headword,reading,pos,meaning");
            sb.AppendLine("jp,推し活,おしかつ,名词,推活；为喜欢的角色或偶像应援消费");
            sb.AppendLine("jp,草生える,くさはえる,惯用语,笑死；太好笑了（日本网络流行语）");
            sb.AppendLine("jp,タイパ,たいぱ,名词,时间性价比（Time Performance，2020s流行词）");
            sb.AppendLine("en,soulslike,/ˈsoʊlzlaɪk/,名词/形容词,类魂游戏；高难度动作RPG风格");
            sb.AppendLine("en,roguelike,/ˈrɒɡlaɪk/,名词/形容词,肉鸽；随机生成地牢且含永久死亡机制的游戏");
            sb.AppendLine("zh,肉鸽,ròu gē,名词,Roguelike / ローグライク（随机地牢冒险游戏）");
            File.WriteAllText(sampleCsv, sb.ToString(), new UTF8Encoding(false));
        }
    }

    private static async Task DownloadIfMissingAsync(HttpClient http, string url, string destination, long minBytes, CancellationToken ct)
    {
        if (File.Exists(destination) && new FileInfo(destination).Length >= minBytes)
        {
            Console.WriteLine($"  [cached] {Path.GetFileName(destination)} ({new FileInfo(destination).Length / 1024.0:F0} KB)");
            return;
        }

        Console.WriteLine($"  [download] {Path.GetFileName(destination)} <- {url}");
        var tmp = destination + ".part";
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        await using (var net = await resp.Content.ReadAsStreamAsync(ct))
        await using (var fs = File.Create(tmp))
        {
            await net.CopyToAsync(fs, 81920, ct);
        }

        if (File.Exists(destination))
            File.Delete(destination);
        File.Move(tmp, destination);
        Console.WriteLine($"  [saved] {Path.GetFileName(destination)} ({new FileInfo(destination).Length / (1024.0 * 1024.0):F2} MB)");
    }

    private static long SeedCuratedCoreEntries(
        SqliteConnection conn,
        SqliteTransaction tx,
        List<(string ZhKey, string Headword, string Reading, string Pos, string Meaning, int Priority)> reverseBuffer)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO jp_entries(headword, reading, pos, meaning_zh, priority, source) VALUES ($h, $r, $p, $m, 100000, 'core')";
        var pH = cmd.Parameters.Add("$h", SqliteType.Text);
        var pR = cmd.Parameters.Add("$r", SqliteType.Text);
        var pP = cmd.Parameters.Add("$p", SqliteType.Text);
        var pM = cmd.Parameters.Add("$m", SqliteType.Text);

        long count = 0;
        foreach (var e in OfflineDictionaryService.BuildPrototypeEntries())
        {
            pH.Value = e.Headword;
            pR.Value = string.IsNullOrWhiteSpace(e.Reading) ? e.Headword : e.Reading;
            pP.Value = e.Pos;
            pM.Value = e.MeaningZh;
            cmd.ExecuteNonQuery();
            count++;

            if (e.Pos != "助词")
                AddReverseClauses(e.Headword, pR.Value.ToString()!, e.Pos, e.MeaningZh, 100000, reverseBuffer);
        }
        return count;
    }

    private static long ImportYomitanZip(
        SqliteConnection conn,
        SqliteTransaction tx,
        string zipPath,
        string sourceTag,
        List<(string ZhKey, string Headword, string Reading, string Pos, string Meaning, int Priority)> reverseBuffer)
    {
        Console.WriteLine($"  Importing JP dictionary from {Path.GetFileName(zipPath)} ({sourceTag})...");
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO jp_entries(headword, reading, pos, meaning_zh, priority, source) VALUES ($h, $r, $p, $m, $prio, $src)";
        var pH = cmd.Parameters.Add("$h", SqliteType.Text);
        var pR = cmd.Parameters.Add("$r", SqliteType.Text);
        var pP = cmd.Parameters.Add("$p", SqliteType.Text);
        var pM = cmd.Parameters.Add("$m", SqliteType.Text);
        var pPrio = cmd.Parameters.Add("$prio", SqliteType.Integer);
        var pSrc = cmd.Parameters.Add("$src", SqliteType.Text);
        pSrc.Value = sourceTag;

        long count = 0;
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries.Where(e =>
                     e.Name.StartsWith("term_bank_", StringComparison.OrdinalIgnoreCase) &&
                     e.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
        {
            using var stream = entry.Open();
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var row in doc.RootElement.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() < 6)
                    continue;

                string headword = row[0].GetString()?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(headword))
                    continue;

                string reading = row[1].GetString()?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(reading))
                    reading = headword;

                string defTags = row[2].GetString()?.Trim() ?? string.Empty;
                string rules = row[3].GetString()?.Trim() ?? string.Empty;
                int score = row[4].ValueKind == JsonValueKind.Number ? row[4].GetInt32() : 0;

                var glosses = new List<string>(4);
                ExtractYomitanGlosses(row[5], glosses, maxItems: 5);
                if (glosses.Count == 0)
                    continue;

                string meaning = string.Join("；", glosses);
                if (meaning.Length > 200)
                    meaning = meaning[..197] + "…";

                string pos = MapYomitanPos(rules, defTags);
                int priority = Math.Clamp(score, -10000, 90000);
                // Prefer entries that match common modern vocabulary
                if (headword.Length == 1 && !char.IsLetter(headword[0]))
                    priority -= 50;

                pH.Value = headword;
                pR.Value = reading;
                pP.Value = pos;
                pM.Value = meaning;
                pPrio.Value = priority;
                cmd.ExecuteNonQuery();
                count++;

                if (reverseBuffer.Count < 450_000 && priority >= 0)
                    AddReverseClauses(headword, reading, pos, meaning, priority, reverseBuffer);
            }
        }

        Console.WriteLine($"  Imported {count} JP entries.");
        return count;
    }

    private static void ExtractYomitanGlosses(JsonElement el, List<string> glosses, int maxItems)
    {
        if (glosses.Count >= maxItems)
            return;

        switch (el.ValueKind)
        {
            case JsonValueKind.String:
            {
                var s = CleanGlossText(el.GetString());
                if (!string.IsNullOrEmpty(s) && !glosses.Contains(s, StringComparer.Ordinal))
                    glosses.Add(s);
                break;
            }
            case JsonValueKind.Array:
            {
                foreach (var item in el.EnumerateArray())
                {
                    if (glosses.Count >= maxItems) break;
                    ExtractYomitanGlosses(item, glosses, maxItems);
                }
                break;
            }
            case JsonValueKind.Object:
            {
                // Jitendex / Yomitan v3 structured-content envelope
                if (el.TryGetProperty("type", out var typeProp) &&
                    typeProp.GetString() == "structured-content" &&
                    el.TryGetProperty("content", out var scContent))
                {
                    var collected = CollectStructuredGlosses(scContent);
                    foreach (var g in collected)
                    {
                        if (glosses.Count >= maxItems) break;
                        if (!glosses.Contains(g, StringComparer.Ordinal))
                            glosses.Add(g);
                    }
                    return;
                }

                if (el.TryGetProperty("content", out var contentProp))
                {
                    ExtractYomitanGlosses(contentProp, glosses, maxItems);
                }
                break;
            }
        }
    }

    private static List<string> CollectStructuredGlosses(JsonElement node)
    {
        var results = new List<string>(4);
        WalkStructured(node, results, depth: 0);
        return results;
    }

    private static void WalkStructured(JsonElement node, List<string> results, int depth)
    {
        if (results.Count >= 5 || depth > 14)
            return;

        if (node.ValueKind == JsonValueKind.String)
        {
            var s = CleanGlossText(node.GetString());
            if (!string.IsNullOrEmpty(s))
                results.Add(s);
            return;
        }

        if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in node.EnumerateArray())
                WalkStructured(child, results, depth + 1);
            return;
        }

        if (node.ValueKind == JsonValueKind.Object)
        {
            // Skip example blocks, attribution tags, notes badges in Jitendex structured content
            if (node.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object)
            {
                if (dataEl.TryGetProperty("content", out var dc))
                {
                    var tag = dc.GetString();
                    if (tag is "examples" or "example-sentence" or "attribution" or "info-gloss-group" or "notes" or "antonym" or "xref" or "sense-note")
                        return;
                }
            }

            string? htmlTag = node.TryGetProperty("tag", out var tagEl) ? tagEl.GetString() : null;
            if (htmlTag == "li")
            {
                var sb = new StringBuilder();
                CollectInlineText(node, sb, 0);
                var cleaned = CleanGlossText(sb.ToString());
                if (!string.IsNullOrEmpty(cleaned))
                    results.Add(cleaned);
                return;
            }

            if (node.TryGetProperty("content", out var c))
                WalkStructured(c, results, depth + 1);
        }
    }

    private static void CollectInlineText(JsonElement node, StringBuilder sb, int depth)
    {
        if (sb.Length > 140 || depth > 10) return;

        if (node.ValueKind == JsonValueKind.String)
        {
            sb.Append(node.GetString());
            return;
        }
        if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in node.EnumerateArray())
                CollectInlineText(c, sb, depth + 1);
            return;
        }
        if (node.ValueKind == JsonValueKind.Object)
        {
            if (node.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object &&
                dataEl.TryGetProperty("content", out var dc))
            {
                var tag = dc.GetString();
                if (tag is "examples" or "example-sentence" or "part-of-speech-info" or "info-gloss-group")
                    return;
            }

            string? htmlTag = node.TryGetProperty("tag", out var tagEl) ? tagEl.GetString() : null;
            if (htmlTag is "ul" or "ol")
            {
                if (node.TryGetProperty("content", out var listContent))
                {
                    bool first = true;
                    if (listContent.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in listContent.EnumerateArray())
                        {
                            if (!first) sb.Append("；");
                            first = false;
                            CollectInlineText(item, sb, depth + 1);
                        }
                    }
                    else
                    {
                        CollectInlineText(listContent, sb, depth + 1);
                    }
                }
                return;
            }

            if (node.TryGetProperty("content", out var content))
                CollectInlineText(content, sb, depth + 1);
        }
    }

    private static string CleanGlossText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = MultiWhitespaceRegex().Replace(raw.Trim(), " ");
        // Ignore pure meta labels
        if (s.Length <= 1 && !IsCjk(s[0])) return string.Empty;
        return s;
    }

    private static string MapYomitanPos(string rules, string defTags)
    {
        var r = string.IsNullOrEmpty(rules) ? defTags : rules;
        if (r.Contains("v1")) return "一段动词";
        if (r.Contains("v5")) return "五段动词";
        if (r.Contains("vs")) return "サ变动词";
        if (r.Contains("vk")) return "カ变动词";
        if (r.Contains("adj-i")) return "い形容词";
        if (r.Contains("adj-na")) return "形容动词";
        if (r.Contains("adv")) return "副词";
        if (r.Contains("prt")) return "助词";
        if (r.Contains("pn")) return "代词";
        if (r.Contains("n")) return "名词";
        return string.IsNullOrWhiteSpace(r) ? "词条" : r.Split(' ')[0];
    }

    private static void AddReverseClauses(
        string headword,
        string reading,
        string pos,
        string meaningZh,
        int priority,
        List<(string ZhKey, string Headword, string Reading, string Pos, string Meaning, int Priority)> buffer)
    {
        // Clean parenthetical notes before splitting short Chinese keywords
        var clean = ParenRegex().Replace(meaningZh, "");
        var parts = clean.Split(['；', ';', '，', ',', '、', '/', '。'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts.Take(4))
        {
            var key = part.Trim();
            if (key.Length is >= 1 and <= 6 && key.All(IsCjk))
            {
                buffer.Add((key, headword, reading, pos, meaningZh, priority));
            }
        }
    }

    private static long InsertZhJpReverseIndex(
        SqliteConnection conn,
        SqliteTransaction tx,
        List<(string ZhKey, string Headword, string Reading, string Pos, string Meaning, int Priority)> items)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO zh_jp_index(zh_key, jp_headword, jp_reading, pos, meaning_zh, priority) VALUES ($k, $h, $r, $p, $m, $prio)";
        var pK = cmd.Parameters.Add("$k", SqliteType.Text);
        var pH = cmd.Parameters.Add("$h", SqliteType.Text);
        var pR = cmd.Parameters.Add("$r", SqliteType.Text);
        var pP = cmd.Parameters.Add("$p", SqliteType.Text);
        var pM = cmd.Parameters.Add("$m", SqliteType.Text);
        var pPrio = cmd.Parameters.Add("$prio", SqliteType.Integer);

        long count = 0;
        var dedup = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            string sig = $"{item.ZhKey}\0{item.Headword}\0{item.Reading}";
            if (!dedup.Add(sig)) continue;

            pK.Value = item.ZhKey;
            pH.Value = item.Headword;
            pR.Value = item.Reading;
            pP.Value = item.Pos;
            pM.Value = item.Meaning;
            pPrio.Value = item.Priority;
            cmd.ExecuteNonQuery();
            count++;
        }
        return count;
    }

    private static long ImportEcdictCsv(SqliteConnection conn, SqliteTransaction tx, string csvPath)
    {
        Console.WriteLine("  Importing ECDICT (EN -> ZH)...");
        using var insertWord = conn.CreateCommand();
        insertWord.Transaction = tx;
        insertWord.CommandText =
            "INSERT OR REPLACE INTO en_entries(word_lower, headword, phonetic, pos, meaning_zh, tags, priority) VALUES ($wl, $h, $ph, $pos, $m, $tags, $prio)";
        var pWl = insertWord.Parameters.Add("$wl", SqliteType.Text);
        var pH = insertWord.Parameters.Add("$h", SqliteType.Text);
        var pPh = insertWord.Parameters.Add("$ph", SqliteType.Text);
        var pPos = insertWord.Parameters.Add("$pos", SqliteType.Text);
        var pM = insertWord.Parameters.Add("$m", SqliteType.Text);
        var pTags = insertWord.Parameters.Add("$tags", SqliteType.Text);
        var pPrio = insertWord.Parameters.Add("$prio", SqliteType.Integer);

        using var insertInfl = conn.CreateCommand();
        insertInfl.Transaction = tx;
        insertInfl.CommandText = "INSERT INTO en_inflections(form_lower, lemma_lower, note) VALUES ($f, $l, $n)";
        var pForm = insertInfl.Parameters.Add("$f", SqliteType.Text);
        var pLemma = insertInfl.Parameters.Add("$l", SqliteType.Text);
        var pNote = insertInfl.Parameters.Add("$n", SqliteType.Text);

        long count = 0;
        using var reader = new StreamReader(csvPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 65536);
        var header = ReadCsvRow(reader); // skip header
        if (header is null) return 0;

        while (true)
        {
            var cols = ReadCsvRow(reader);
            if (cols is null) break;
            if (cols.Count < 11) continue;

            string word = cols[0].Trim();
            if (string.IsNullOrEmpty(word)) continue;
            string wordLower = word.ToLowerInvariant();

            string phonetic = cols[1].Trim();
            string definition = cols[2].Trim();
            string translation = cols[3].Trim();
            string pos = cols[4].Trim();
            int.TryParse(cols[5], out int collins);
            int.TryParse(cols[6], out int oxford);
            string tag = cols[7].Trim();
            int.TryParse(cols[8], out int bnc);
            int.TryParse(cols[9], out int frq);
            string exchange = cols[10].Trim();

            string meaningZh = !string.IsNullOrEmpty(translation)
                ? translation.Replace("\\n", "；").Replace("\r\n", "；").Replace("\n", "；").Trim()
                : definition.Replace("\\n", "; ").Replace("\n", "; ").Trim();
            if (string.IsNullOrEmpty(meaningZh))
                continue;
            if (meaningZh.Length > 240)
                meaningZh = meaningZh[..237] + "…";

            if (!string.IsNullOrEmpty(phonetic) && !phonetic.StartsWith('/') && !phonetic.StartsWith('['))
                phonetic = $"/{phonetic}/";

            int priority = collins * 200 + oxford * 300;
            if (frq > 0) priority += Math.Max(0, 5000 - frq) / 20;
            if (bnc > 0) priority += Math.Max(0, 5000 - bnc) / 25;
            if (!string.IsNullOrEmpty(translation)) priority += 100;

            pWl.Value = wordLower;
            pH.Value = word;
            pPh.Value = phonetic;
            pPos.Value = NormalizeEcdictPos(pos);
            pM.Value = meaningZh;
            pTags.Value = tag;
            pPrio.Value = priority;
            insertWord.ExecuteNonQuery();
            count++;

            if (!string.IsNullOrEmpty(exchange))
            {
                foreach (var seg in exchange.Split('/'))
                {
                    int colon = seg.IndexOf(':');
                    if (colon <= 0 || colon >= seg.Length - 1) continue;
                    string kind = seg[..colon];
                    string val = seg[(colon + 1)..].Trim().ToLowerInvariant();
                    if (string.IsNullOrEmpty(val)) continue;

                    if (kind == "0")
                    {
                        // ECDICT marks inflected word -> base lemma ("0:go" on row "went")
                        pForm.Value = wordLower;
                        pLemma.Value = val;
                        pNote.Value = "不规则词形";
                        insertInfl.ExecuteNonQuery();
                    }
                    else if (kind is "p" or "d" or "i" or "3" or "s" or "r" or "t")
                    {
                        // ECDICT marks base word -> inflected forms ("p:went/d:gone" on row "go")
                        pForm.Value = val;
                        pLemma.Value = wordLower;
                        pNote.Value = ExchangeKindLabel(kind);
                        insertInfl.ExecuteNonQuery();
                    }
                }
            }
        }

        Console.WriteLine($"  Imported {count} EN entries.");
        return count;
    }

    private static string ExchangeKindLabel(string kind) => kind switch
    {
        "p" => "过去式",
        "d" => "过去分词",
        "i" => "现在分词",
        "3" => "第三人称单数",
        "s" => "名词复数",
        "r" => "比较级",
        "t" => "最高级",
        _ => "词形变化"
    };

    private static string NormalizeEcdictPos(string pos)
    {
        if (string.IsNullOrWhiteSpace(pos)) return "英文";
        var first = pos.Split('/')[0];
        int colon = first.IndexOf(':');
        return colon > 0 ? first[..colon] : first;
    }

    private static long ImportCedictGz(SqliteConnection conn, SqliteTransaction tx, string gzPath)
    {
        Console.WriteLine("  Importing CC-CEDICT (ZH -> EN)...");
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO zh_entries(headword, pinyin, meaning_en, priority) VALUES ($h, $py, $m, $prio)";
        var pH = cmd.Parameters.Add("$h", SqliteType.Text);
        var pPy = cmd.Parameters.Add("$py", SqliteType.Text);
        var pM = cmd.Parameters.Add("$m", SqliteType.Text);
        var pPrio = cmd.Parameters.Add("$prio", SqliteType.Integer);

        long count = 0;
        using var fs = File.OpenRead(gzPath);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var reader = new StreamReader(gz, Encoding.UTF8);

        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
                continue;

            int firstSpace = line.IndexOf(' ');
            int bracketOpen = line.IndexOf('[');
            int bracketClose = line.IndexOf(']');
            int firstSlash = line.IndexOf('/');
            if (firstSpace <= 0 || bracketOpen <= firstSpace || bracketClose <= bracketOpen || firstSlash <= bracketClose)
                continue;

            string trad = line[..firstSpace].Trim();
            string simp = line[(firstSpace + 1)..bracketOpen].Trim();
            string pinyin = line[(bracketOpen + 1)..bracketClose].Trim();
            string defsRaw = line[(firstSlash + 1)..].TrimEnd('/').Trim();
            if (string.IsNullOrEmpty(simp) || string.IsNullOrEmpty(defsRaw))
                continue;

            string defs = string.Join("; ", defsRaw.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(5));
            if (defs.Length > 220) defs = defs[..217] + "…";
            int prio = simp.Length * 10;

            pH.Value = simp;
            pPy.Value = pinyin;
            pM.Value = defs;
            pPrio.Value = prio + 5;
            cmd.ExecuteNonQuery();
            count++;

            if (!string.Equals(trad, simp, StringComparison.Ordinal))
            {
                pH.Value = trad;
                pPrio.Value = prio;
                cmd.ExecuteNonQuery();
                count++;
            }
        }

        Console.WriteLine($"  Imported {count} ZH->EN entries.");
        return count;
    }

    private static List<string>? ReadCsvRow(TextReader reader)
    {
        var first = reader.Read();
        if (first == -1) return null;

        var row = new List<string>(14);
        var field = new StringBuilder(64);
        bool inQuotes = false;
        int chInt = first;

        while (chInt != -1)
        {
            char c = (char)chInt;
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (reader.Peek() == '"')
                    {
                        reader.Read();
                        field.Append('"');
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(c);
                }
            }
            else
            {
                if (c == '"')
                {
                    inQuotes = true;
                }
                else if (c == ',')
                {
                    row.Add(field.ToString());
                    field.Clear();
                }
                else if (c == '\r')
                {
                    if (reader.Peek() == '\n') reader.Read();
                    break;
                }
                else if (c == '\n')
                {
                    break;
                }
                else
                {
                    field.Append(c);
                }
            }
            chInt = reader.Read();
        }

        row.Add(field.ToString());
        return row;
    }

    private static void ExecuteNonQuery(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static bool IsCjk(char c) =>
        (c >= '\u4E00' && c <= '\u9FFF') || (c >= '\u3400' && c <= '\u4DBF');

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiWhitespaceRegex();

    [GeneratedRegex(@"[\(（\[【].*?[\)）\]】]")]
    private static partial Regex ParenRegex();
}
