using System.IO;
using Microsoft.Data.Sqlite;
using System.Text.RegularExpressions;
using Ether.Models;

namespace Ether.Services;

// Query just the bundled dictionary. No user dictionaries, files found on
// screen or previously translated text are added to model instructions.
internal static class JapanesePhraseHints
{
    // Keep the linking stem in compound verbs (e.g. 差し伸べる). A bare
    // suffix can be a real dictionary entry with an unrelated meaning.
    private const string VerbStem=@"[一-鿿]{1,3}(?:[いきぎしちびみりえけげせてねべめれ][一-鿿]{1,3})?";
    private static readonly Regex Compound=new(
        @"(?<noun>[おご]?[一-鿿ァ-ヺー]{1,6})(?<link>を|が|に)(?<verb>"+VerbStem+@"[ぁ-ゖ]{1,10})");
    private static readonly Regex Benefactive=new(
        @"(?<![一-鿿])"+VerbStem+@"(?:(?![をはがにのも])[ぁ-ゖ]){0,5}?[てで](?=あげ|くれ|やっ|やる|くださ)");
    private static readonly Regex Noun=new(@"(?<![一-鿿])[一-鿿]{2,4}(?=[をがはのにでとも])");
    private static readonly Regex Gloss=new(@"^[一-鿿]{1,8}$");

    internal static string ForText(string source,Scene scene,CancellationToken ct)
    {
        if(source.Length is <3 or >1200 || !File.Exists(AppPaths.SqliteDictPath))return "";
        var expressions=new HashSet<string>();
        var actions=new HashSet<string>();
        var nouns=new HashSet<string>();
        foreach(Match match in Compound.Matches(source).Take(12))
        {
            ct.ThrowIfCancellationRequested();
            string prefix=match.Groups["noun"].Value+match.Groups["link"].Value;
            string verb=match.Groups["verb"].Value;
            for(int i=verb.Length;i>=2 && expressions.Count<144;i--)
            {
                string surface=verb[..i];
                expressions.Add(prefix+surface);
                foreach(var c in JapaneseDeinflector.GetCandidates(surface))expressions.Add(prefix+c.BaseForm);
            }
        }
        foreach(Match m in Benefactive.Matches(source).Take(5))
            foreach(var c in JapaneseDeinflector.GetCandidates(m.Value))actions.Add(c.BaseForm);
        if(scene==Scene.Novel)
            foreach(Match m in Noun.Matches(source).Take(12))nouns.Add(m.Value);
        var words=expressions.Concat(actions).Concat(nouns).Distinct().Take(200).ToArray();
        if(words.Length==0)return "";
        try
        {
            using var db=new SqliteConnection(new SqliteConnectionStringBuilder{
                DataSource=AppPaths.SqliteDictPath,Mode=SqliteOpenMode.ReadOnly,DefaultTimeout=1}.ToString());
            db.Open();
            using var cmd=db.CreateCommand();
            var parameters=words.Select((word,i)=>cmd.Parameters.AddWithValue("$w"+i,word).ParameterName);
            cmd.CommandText="SELECT headword,meaning_zh,priority FROM jp_entries WHERE source='jitendex-zh' AND headword IN ("+
                string.Join(',',parameters)+") ORDER BY length(headword) DESC,priority DESC,id LIMIT 40";
            using var reader=cmd.ExecuteReader();
            var notes=new Dictionary<string,string>();
            while(reader.Read() && notes.Count<4)
            {
                ct.ThrowIfCancellationRequested();
                var word=reader.GetString(0);
                var entry=reader.GetString(1);
                bool phrase=expressions.Contains(word) && entry.StartsWith("exp；",StringComparison.Ordinal);
                bool noun=nouns.Contains(word) && entry.StartsWith("noun；",StringComparison.Ordinal) &&
                    !entry.Contains("suru") && reader.GetInt32(2)>=150;
                if(!phrase && !noun && !actions.Contains(word))continue;
                if(notes.Keys.Any(k=>k.EndsWith(word,StringComparison.Ordinal) || k.StartsWith(word,StringComparison.Ordinal)))continue;
                var glosses=entry.Split("forms",2)[0].Split('；').Where(g=>Gloss.IsMatch(g) && g!=word)
                    .Distinct().Take(3).ToArray();
                if(glosses.Length==0 || noun && glosses.Length>2)continue;
                notes.TryAdd(word,string.Join("、",glosses.Take(2)));
            }
            if(notes.Count==0)return "";
            return " 词典参考（按语境选用，固定搭配优先，不要输出注释）："+
                string.Join("；",notes.Select(pair=>pair.Key+"＝"+pair.Value))+"。";
        }
        catch(SqliteException){return "";}
    }
}
