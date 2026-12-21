using System.IO;
using System.Text.RegularExpressions;
using Ether.Models;
using System.Runtime.InteropServices;
using System.Text;

namespace Ether.Services;

internal static class ReverseJapanese
{
    internal static readonly Dictionary<string,DictEntry> Common=Load();
    private static Dictionary<string,DictEntry> Load()
    {
        using var stream=typeof(ReverseJapanese).Assembly.GetManifestResourceStream("everyday.tsv")!;
        using var reader=new StreamReader(stream);
        var entries=new Dictionary<string,DictEntry>(StringComparer.Ordinal);
        while(reader.ReadLine() is {} row)
        {
            if(row.Length==0 || row.StartsWith('#'))continue;
            var c=row.Split('\t');
            if(c.Length!=4)throw new InvalidDataException("常用词条格式错误");
            entries.Add(c[0],new(c[1],c[2],"","常用",c[0]+"；"+c[3],Language:"jp",Source:"everyday"));
        }
        return entries;
    }

    private static readonly Regex Han=new(@"[㐀-鿿]");
    private static readonly Regex Rare=new(@"\b(historical|archaic|obsolete|dated|derogatory|vulgar|childish|slang|rare|dialect|abbr)\b|古语|旧称|贬义|蔑称|幼儿用语",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern int LCMapStringEx(string locale,uint flags,string input,int count,
        StringBuilder output,int capacity,nint version,nint reserved,nint sortHandle);

    private static bool MatchesSimplified(string key,string head)
    {
        var output=new StringBuilder(head.Length+4);
        return LCMapStringEx("zh-CN",0x02000000,head,head.Length,output,output.Capacity,0,0,0)>0
               && output.ToString()==key;
    }

    internal static int Rank(string key,string head,string gloss,int priority)
    {
        // Core entries are curated for Japanese -> Chinese. Their secondary
        // glosses are not necessarily the best translation in reverse.
        if(priority>=100000)priority=gloss==key?400:220;
        var first=Han.Match(gloss);
        int score=Math.Clamp(priority,-50,250);
        // Restrict usage labels to the first sense. Later senses may have different registers.
        var end=first.Success?gloss.IndexOf('；',first.Index):-1;
        var sense=end<0?gloss:gloss[..end];
        if(Rare.IsMatch(sense))score-=450;
        if(first.Success && gloss.AsSpan(first.Index).StartsWith(key,StringComparison.Ordinal))
            score+=90;
        if(head==key)score+=180;
        else if(head.Length==key.Length && Han.IsMatch(head))
        {
            // Only compare entries that already have this Chinese gloss, avoiding false friends.
            if(MatchesSimplified(key,head))score+=145;
        }
        if(head.Length==key.Length && head.Length>=2)
        {
            // Distinct Japanese simplified forms need not map through traditional Chinese.
            for(int i=0;i<head.Length;i++)if(head[i]==key[i])score+=15;
        }
        if(head.Length>=2 && head.All(c=>c is >= '㐀' and <= '鿿') && !sense.Contains("kana"))score+=8;
        if(head.Length==1 && key.Length>1)score-=35;
        if(head.Length>key.Length+3)score-=15;
        return score;
    }

    internal static string Description(string key,string gloss)
    {
        var result=gloss.Split(['；',';'],StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries)
            .TakeWhile(s=>s!="forms" && !s.StartsWith("Language of Origin",StringComparison.Ordinal))
            .Where(s=>Han.IsMatch(s)).Take(3);
        var clean=string.Join("；",result.Distinct().Select(s=>
            s.Length%2==0 && s[..(s.Length/2)]==s[(s.Length/2)..] ? s[..(s.Length/2)] : s));
        return clean.Length==0?key:clean;
    }
}
