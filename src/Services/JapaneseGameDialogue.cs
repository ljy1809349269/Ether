using System.Text.RegularExpressions;

namespace Ether.Services;

// Preserve the OCR source and token readings. Changes apply only to model input.
internal static class JapaneseGameDialogue
{
    private static readonly (string Source,string Target)[] Units =
    [
        ("オーク","兽人"), ("ドワーフ","矮人"), ("エルフ","精灵"),
        ("ゴブリン","哥布林"), ("アンデッド","亡灵"), ("グリフォン","狮鹫")
    ];
    private static readonly Regex Combat = new(
        @"戦[うえわっいて闘場争]|敵|味方|援軍|軍勢|兵士|攻撃|襲[うわっい]|倒[すせし]|討伐|侵略|迎撃|撃退|殺[すせし]|包囲|部隊|弓兵|騎兵|騎士|将軍");
    private static readonly Regex Support = new(
        @"の(捕縛|逮捕|救出|討伐|捜索|救助|護衛|警備|防衛)(?:の)?応援の(?:為|ため)");
    private static readonly Regex Water = new(@"水中|(?:川|海|湖|岸)[をにでへま]|泳ぎ|渡[るれっ]|歩[くいけ]|徒歩");
    private static readonly Regex Surveillance = new(@"犯人|容疑者|見張|尾行|捜査|監視|証拠|警察|黒幕");

    internal static string Glossary(string source,string user,string? current=null)
    {
        if(source.Length>240)return user;
        // Let a player-defined translation win, even for a partial name.
        if(user.Length!=0 && TranslationText.ParseTerms(user,"zh").Keys.Any(source.Contains))return user;
        var result=user;
        // Vocative in fantasy dialogue. Leave literal judgements about who
        // deserves to die unchanged in other grammatical contexts.
        if(Regex.IsMatch(source,@"(?:^|[、！])死すべき者(?:たち|ども)(?:よ|め)?[！!]") &&
           !Regex.IsMatch(source,"罪|罰|裁|処刑|殺人"))
        {
            foreach(string name in new[]{"死すべき者たち","死すべき者ども"})
                if(source.Contains(name) && current?.Contains("凡人")!=true)result+="\nzh:"+name+"=凡人们";
        }
        if(!Combat.IsMatch(source))return result;
        foreach(var (term,translation) in Units)
        {
            if(!source.Contains(term) || current?.Contains(translation)==true)continue;
            // Skip compounds and wood-related uses of オーク.
            if(Regex.IsMatch(source,$@"[ァ-ヿ]{term}|{term}[ァ-ヿ]"))continue;
            if(term=="オーク" && Regex.IsMatch(source,"木材|木製|オークの木|樽|丸太|樫"))continue;
            result+="\nzh:"+term+"="+translation;
        }
        return result;
    }

    internal static string Prepare(string text)
    {
        text=Regex.Replace(text,@"(?<=[ぁ-ヺ一-鿿])\r?\n(?=[ぁ-ヺ一-鿿])","");
        // Make the user of equipment explicit, so the model doesn't turn
        // a weapon for a soldier into a weapon against that soldier.
        text=Regex.Replace(text,@"が使えそうな(?=武器|武装|装備|道具|防具|兵器)","が使用できそうな");
        text=Regex.Replace(text,@"(奴|やつ|人|者|仲間|部隊|敵|兵士)はどこだ(?=[？?。！!]|$)","$1はどこにいるんだ");
        text=Support.Replace(text,"の$1を手伝うため");
        // 泳がせる can also mean deliberately leaving a suspect at large.
        if(text.Contains("泳がせて") && Water.IsMatch(text) && !Surveillance.IsMatch(text))
            text=Regex.Replace(text,@"泳がせて(?=もら|いただ|くれ|くださ)","泳ぐことを許して");
        // A request followed by the speaker's contrasting plan addresses the listener.
        // Do not inject a subject for a quoted sentence or a named third party.
        text=Regex.Replace(text,@"^(先に(?:行|帰|戻|進|逃)(?:って|んで|げて))[、，]\s*(?=(?:僕|私|俺)は(?:後|あと|ここ|まだ|すぐ))","$1ください。");
        return text;
    }

    // A rejected multi-sentence line gets one bounded retry in the same worker.
    internal static string? SplitForRetry(string source)
    {
        if(source.Length>140 || source.IndexOfAny(['\n','「','」','『','』','“','”','"'])>=0)return null;
        var lines=Regex.Split(source,@"(?<=[。！？!?])\s*(?=[ぁ-ヺ一-鿿A-Za-z0-9⟦])");
        return lines.Length is >=2 and <=3 && lines.All(s=>s.Any(char.IsLetterOrDigit)) ?
            string.Join('\n',lines):null;
    }
}
