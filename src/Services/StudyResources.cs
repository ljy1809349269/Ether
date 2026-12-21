using System.IO;
using System.Text.RegularExpressions;
using Ether.Models;
using Microsoft.Data.Sqlite;

namespace Ether.Services;

internal sealed record SpecialtyTerm(string Category,string Japanese,string Reading,string English,string Chinese,string Note)
{
    public string Title => $"{Chinese}    ·    {English}";
    public string JapaneseLine => $"{Japanese}   〔{Reading}〕    {Category}";
    public string Explanation => Note;
    internal bool Matches(string query) => Chinese.Contains(query,StringComparison.Ordinal) ||
        Japanese.Contains(query,StringComparison.Ordinal) || Reading.Contains(query,StringComparison.Ordinal) ||
        English.Contains(query,StringComparison.OrdinalIgnoreCase);
    internal bool Relevant(Scene scene) => Category switch {
        "绘画" => scene is Scene.Technical,
        "游戏" => scene is Scene.Game,
        "日网" or "英网" or "中网" => scene is Scene.Web or Scene.Manga,
        "动漫" or "拟声" => scene is Scene.Manga or Scene.Novel,
        _ => scene is Scene.Manga or Scene.Novel or Scene.Game
    };
}

internal static class SpecialtyLexicon
{
    internal static readonly IReadOnlyList<SpecialtyTerm> Terms=Load();
    private static readonly Dictionary<string,SpecialtyTerm> Ja = Terms.ToDictionary(t=>t.Japanese);
    private static readonly Dictionary<string,SpecialtyTerm> En = Terms.ToDictionary(t=>t.English,StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string,SpecialtyTerm> Zh = Terms.ToDictionary(t=>t.Chinese);
    private static List<SpecialtyTerm> Load()
    {
        using var stream=typeof(SpecialtyLexicon).Assembly.GetManifestResourceStream("terms.tsv")!;
        using var reader=new StreamReader(stream);
        List<SpecialtyTerm> rows=[];
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith('#') || line.Length==0) continue;
            var c=line.Split('\t');
            if(c.Length!=6 || c.Any(string.IsNullOrWhiteSpace)) throw new InvalidDataException("术语字段缺失");
            rows.Add(new(c[0],c[1],c[2],c[3],c[4],c[5]));
        }
        return rows;
    }
    internal static SpecialtyTerm? Find(string text,string lang)
        => (lang switch { "jp"=>Ja, "en"=>En, _=>Zh }).GetValueOrDefault(text);

    internal static DictEntry? Lookup(string text,string lang,Scene scene,bool exact=false)
    {
        var t=Find(text,lang);
        if(t==null) return null;
        if (!exact && !t.Relevant(scene) && lang is "jp" or "en")
        {
            if (lang=="jp" && t.Category is not ("日网" or "动漫" or "游戏" or "拟声")) return null;
            if (lang=="en" && t.Category!="英网") return null;
        }
        var meaning=t.Chinese+"；"+t.Note;
        return lang switch {
            "en"=>new(t.English,"","",t.Category,meaning,"专项","en","Ether"),
            "zhen"=>new(t.Chinese,"","",t.Category,t.English,"专项","zh","Ether"),
            _=>new(t.Japanese,t.Reading,"",t.Category,meaning,"专项","jp","Ether")
        };
    }
}

internal sealed record StudyExample(string Source,string Translation,string Credit,string Code);
internal static class ExampleLibrary
{
    internal static string PathName => Path.Combine(AppPaths.DataDir,"examples.sqlite");
    internal static List<StudyExample> Search(string query,string language,string? file=null)
    {
        query=query.Trim();
        string path=file??PathName;
        if (!File.Exists(path) || query.Length is 0 or >130) return [];
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource=path,Mode=SqliteOpenMode.ReadOnly,Pooling=false }.ToString());
        db.Open();
        var match=Regex.Match(query,language=="en" ? @"[A-Za-z]+(?:['’][A-Za-z]+)?" : @"\p{L}{2}");
        string token=match.Value.ToLowerInvariant();
        bool chinese=language=="zh";
        string column=chinese ? "p.zh" : "p.other";
        using var cmd=db.CreateCommand();
        var join=token.Length==0 ? "pairs p" : "terms t JOIN pairs p ON p.id=t.pair_id";
        var condition=token.Length==0 ? "" : "t.lang=$lang AND t.token=$token AND ";
        if (!chinese) condition+="p.lang=$lang AND ";
        if(token.Length>0) cmd.Parameters.AddWithValue("$token",token);
        if(token.Length>0 || !chinese) cmd.Parameters.AddWithValue("$lang",language);
        cmd.Parameters.AddWithValue("$word",query.ToLowerInvariant());
        cmd.CommandText=$"""
            SELECT p.zh,p.other,p.ch_id,p.other_id,p.ch_by,p.other_by,p.lang FROM {join}
            WHERE {condition}instr(lower({column}),$word)>0 LIMIT 120
            """;
        using var r=cmd.ExecuteReader();
        // A sentence pair can be linked by several contributors. Keep one card
        // per translation, with the credits of every matching link on that card.
        var seen = new Dictionary<(string Source, string Translation, string Code), int>();
        List<StudyExample> examples = [];
        while (r.Read())
        {
            var key = (Source: r.GetString(chinese ? 0 : 1), Translation: r.GetString(chinese ? 1 : 0),
                Code: chinese ? "zh" : r.GetString(6));
            string credit = $"中文 #{r.GetInt64(2)} {r.GetString(4)}  /  #{r.GetInt64(3)} {r.GetString(5)}";
            if (seen.TryGetValue(key, out int index))
            {
                var card = examples[index];
                examples[index] = card with { Credit = card.Credit + "\n" + credit };
            }
            else
            {
                seen.Add(key, examples.Count);
                examples.Add(new(key.Source, key.Translation, $"Tatoeba · {credit} · CC BY 2.0 FR", key.Code));
            }
        }
        // Vary the sentences shown first. Punctuation variants are still
        // available when the corpus is small, and questions stay distinct.
        static string Form(string text) => text.Trim().TrimEnd('.', '。', '!', '！').ToUpperInvariant();
        var forms = new HashSet<(string, string)>();
        var senses = new HashSet<(string, string, string)>();
        List<StudyExample> primary = [], alternatives = [], variants = [];
        foreach (var card in examples)
        {
            string source = Form(card.Source);
            bool firstSense = senses.Add((source, Form(card.Translation), card.Code));
            if (forms.Add((source, card.Code))) primary.Add(card);
            else if (firstSense) alternatives.Add(card);
            else variants.Add(card);
        }
        return primary.Concat(alternatives).Concat(variants).Take(30).ToList();
    }
}
