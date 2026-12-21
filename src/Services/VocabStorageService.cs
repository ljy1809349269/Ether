using System.IO;
using System.Text;
using System.Text.Json;
using Ether.Models;

namespace Ether.Services;

public sealed class VocabStorageService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly UTF8Encoding Utf8WithBom = new(true);

    public string StoragePath { get; }

    public VocabStorageService(string? customStoragePath = null)
    {
        if (!string.IsNullOrWhiteSpace(customStoragePath))
        {
            StoragePath = customStoragePath;
        }
        else
        {
            StoragePath = AppPaths.LocalAppDataDir == AppPaths.StandardRoot
                ? ResolveStoragePath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))
                : Path.Combine(AppPaths.LocalAppDataDir,"vocab.json");
        }
    }

    internal static string ResolveStoragePath(string root)
    {
        string legacy = Path.Combine(root, "KotoLensPrototype", "vocab.json");
        string current = Path.Combine(root, "KotoLens", "vocab.json");
        if (File.Exists(current) || !File.Exists(legacy)) return current;
        try
        {
            var json = File.ReadAllText(legacy, Utf8NoBom);
            if (JsonSerializer.Deserialize<List<VocabItem>>(json, JsonOpts) is null) return legacy;
            WriteAtomically(current, json, overwrite: false);
            return current;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return File.Exists(current) ? current : legacy;
        }
    }

    private static void WriteAtomically(string path, string json, bool overwrite)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, json, Utf8NoBom);
            File.Move(temp, path, overwrite);
        }
        finally { File.Delete(temp); }
    }

    internal string? LoadIssue { get; private set; }

    public List<VocabItem> Load()
    {
        LoadIssue=null;
        try
        {
            var items=JsonSerializer.Deserialize<List<VocabItem>>(File.ReadAllText(StoragePath,Utf8NoBom),JsonOpts);
            if(items is null || items.Any(item=>item is null || string.IsNullOrWhiteSpace(item.Headword)
                || item.Reading is null || item.MeaningZh is null || item.Language is null || item.ExampleContext is null))
                throw new JsonException();
            return items;
        }
        catch(Exception ex) when(ex is FileNotFoundException or DirectoryNotFoundException){return [];}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LoadIssue="生词本读取失败，已保护原文件";
            return [];
        }
    }

    public void Save(IEnumerable<VocabItem> items)
    {
        if(LoadIssue!=null)throw new IOException(LoadIssue);
        WriteAtomically(StoragePath, JsonSerializer.Serialize(items, JsonOpts), overwrite: true);
    }

    public void ExportCsv(string csvPath, IEnumerable<VocabItem> items)
    {
        var dir = Path.GetDirectoryName(csvPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var sb = new StringBuilder();
        sb.AppendLine("词汇,读音,罗马音,词性,中文释义,例句语境,收藏时间");
        foreach (var item in items)
        {
            sb.AppendLine(string.Join(",",
                CsvEscape(item.Headword),
                CsvEscape(item.Reading),
                CsvEscape(item.Romaji),
                CsvEscape(item.Pos),
                CsvEscape(item.MeaningZh),
                CsvEscape(item.ExampleContext),
                CsvEscape(item.SavedAt.ToString("yyyy-MM-dd HH:mm"))));
        }

        File.WriteAllText(csvPath, sb.ToString(), Utf8WithBom);
    }

    public void ExportAnkiTsv(string txtPath, IEnumerable<VocabItem> items)
    {
        var dir = Path.GetDirectoryName(txtPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var sb = new StringBuilder();
        sb.AppendLine("#separator:tab");
        sb.AppendLine("#html:true");
        foreach (var item in items)
        {
            string front = string.IsNullOrWhiteSpace(item.Reading)
                ? SanitizeTab(item.Headword)
                : $"{SanitizeTab(item.Headword)} [{SanitizeTab(item.Reading)}]";
            string back = $"<b>{SanitizeTab(item.Pos)}</b> {SanitizeTab(item.MeaningZh)}";
            if (!string.IsNullOrWhiteSpace(item.ExampleContext))
                back += $"<br><small>{SanitizeTab(item.ExampleContext)}</small>";
            sb.AppendLine($"{front}\t{back}");
        }

        File.WriteAllText(txtPath, sb.ToString(), Utf8NoBom);
    }

    private static string SanitizeTab(string? val) =>
        System.Net.WebUtility.HtmlEncode((val ?? string.Empty).Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim());

    private static string CsvEscape(string? val)
    {
        var s = val ?? string.Empty;
        if (s.Contains('"') || s.Contains(',') || s.Contains('\n') || s.Contains('\r'))
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        return s;
    }
}
