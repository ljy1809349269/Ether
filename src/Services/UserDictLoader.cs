using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Ether.Models;

namespace Ether.Services;

public sealed partial class OfflineDictionaryService
{
    private void LoadUserDictionariesUnsafe()
    {
        _userJp.Clear();
        _userEn.Clear();
        _userZhJp.Clear();
        _userZhEn.Clear();

        LoadDirectory(AppPaths.BundledDictsDir);
        LoadDirectory(AppPaths.UserDictsDir);
    }

    private void LoadDirectory(string directory)
    {
        if (!Directory.Exists(directory))
            return;

        foreach (var file in Directory.EnumerateFiles(directory, "*.csv").OrderBy(f => f))
        {
            try
            {
                foreach (var rawLine in File.ReadLines(file, Encoding.UTF8))
                {
                    var line = rawLine.Trim();
                    if (string.IsNullOrEmpty(line) || line.StartsWith('#') ||
                        line.StartsWith("lang,", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var cols = SplitSimpleCsvLine(line);
                    if (cols.Count < 5) continue;

                    string lang = cols[0].Trim().ToLowerInvariant();
                    string headword = cols[1].Trim();
                    string reading = cols[2].Trim();
                    string pos = cols[3].Trim();
                    string meaning = cols[4].Trim();
                    if (string.IsNullOrEmpty(headword) || string.IsNullOrEmpty(meaning)) continue;

                    RegisterUserEntry(lang, headword, reading, pos, meaning);
                }
            }
            catch { }
        }

        foreach (var file in Directory.EnumerateFiles(directory, "*.json").OrderBy(f => f))
        {
            try
            {
                using var stream = File.OpenRead(file);
                using var doc = JsonDocument.Parse(stream);
                if (doc.RootElement.ValueKind != JsonValueKind.Array) continue;
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string lang = item.TryGetProperty("lang", out var l) ? (l.GetString() ?? "jp") : "jp";
                    string headword = item.TryGetProperty("headword", out var h) ? (h.GetString() ?? "") : "";
                    string reading = item.TryGetProperty("reading", out var r) ? (r.GetString() ?? "") : "";
                    string pos = item.TryGetProperty("pos", out var p) ? (p.GetString() ?? "自定义") : "自定义";
                    string meaning = item.TryGetProperty("meaning", out var m) ? (m.GetString() ?? "") : "";
                    if (!string.IsNullOrEmpty(headword) && !string.IsNullOrEmpty(meaning))
                        RegisterUserEntry(lang.ToLowerInvariant(), headword, reading, pos, meaning);
                }
            }
            catch { }
        }

        // Also support lightweight Yomitan term-bank zip drops in user_dicts/
        foreach (var zipPath in Directory.EnumerateFiles(directory, "*.zip").OrderBy(f => f))
        {
            try
            {
                using var archive = ZipFile.OpenRead(zipPath);
                foreach (var entry in archive.Entries.Where(e =>
                             e.Name.StartsWith("term_bank_", StringComparison.OrdinalIgnoreCase) &&
                             e.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
                {
                    using var stream = entry.Open();
                    using var doc = JsonDocument.Parse(stream);
                    if (doc.RootElement.ValueKind != JsonValueKind.Array) continue;

                    foreach (var row in doc.RootElement.EnumerateArray())
                    {
                        if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() < 6) continue;
                        string headword = row[0].GetString()?.Trim() ?? "";
                        string reading = row[1].GetString()?.Trim() ?? headword;
                        if (string.IsNullOrEmpty(headword)) continue;
                        string? gloss = row[5].ValueKind == JsonValueKind.Array && row[5].GetArrayLength() > 0 && row[5][0].ValueKind == JsonValueKind.String
                            ? row[5][0].GetString()
                            : null;
                        if (!string.IsNullOrEmpty(gloss))
                            RegisterUserEntry("jp", headword, reading, "用户词典", gloss);
                    }
                }
            }
            catch { }
        }
    }

    private void RegisterUserEntry(string lang, string headword, string reading, string pos, string meaning)
    {
        var entry = new DictEntry(headword, reading, string.Empty, pos, meaning, "用户词库", lang, "user");
        if (lang == "en")
        {
            _userEn[headword.ToLowerInvariant()] = entry;
        }
        else if (lang == "zh")
        {
            _userZhEn[headword] = entry;
        }
        else
        {
            _userJp[headword] = entry;
            if (!string.IsNullOrEmpty(reading) && reading != headword)
                _userJp.TryAdd(reading, entry);

            var clean = meaning.Split(['；', ';', '，', ','])[0].Trim();
            if (clean.Length is >= 1 and <= 6)
            {
                if (!_userZhJp.TryGetValue(clean, out var list))
                {
                    list = [];
                    _userZhJp[clean] = list;
                }
                list.Add(entry);
            }
        }
    }

    private static List<string> SplitSimpleCsvLine(string line)
    {
        var cols = new List<string>(5);
        var sb = new StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inQuotes)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"')
                {
                    sb.Append('"');
                    i++;
                }
                else if (c == '"')
                {
                    inQuotes = false;
                }
                else
                {
                    sb.Append(c);
                }
            }
            else if (c == '"')
            {
                inQuotes = true;
            }
            else if (c == ',')
            {
                cols.Add(sb.ToString());
                sb.Clear();
            }
            else
            {
                sb.Append(c);
            }
        }
        cols.Add(sb.ToString());
        return cols;
    }
}
