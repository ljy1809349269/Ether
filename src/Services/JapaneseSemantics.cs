using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Ether.Services;

// Source-side grammar cues and high-confidence checks. Never rewrite the
// displayed text. Any retry for an omitted role is scoped to a direct request.
internal static class JapaneseSemantics
{
    private static readonly Regex Benefactive=new(
        @"(?<![一-鿿ァ-ヺ])(?<actor>彼女|彼|あなた|お?[一-鿿ァ-ヺ]{1,8}(?:さん|君|ちゃん|先生)|父|母|祖父|祖母|兄|弟|姉|妹|友人|友達|知人|先生|夫|妻|両親|店員|医者|先輩|後輩|同僚|上司|人|[ァ-ヺー]{2,9})(?:に|から)(?<action>[^に、。！？\n]{1,26}[てで])(?:もら|貰|いただ|頂)(?:[いうえっわおきくけか])");
    private static readonly Regex Countdown=new(
        @"まで[には、，\s]*(?:あと|後|残り)[〇零一二三四五六七八九十百千半\d]+(?:秒|分|時間|日|週間|か月|ヶ月|年)");
    private static readonly Regex RecallLoan=new(
        @"貸した[^。！？\n]{1,36}返して");
    private static bool SpeakerIsLender(string text)=>RecallLoan.IsMatch(text) &&
        !Regex.IsMatch(text,@"(?:に|から|が)貸した|[貸借]して(?:もら|貰|くれ)|貸した[^。！？\n]{1,20}(?:彼|先生|友人|友達|父|母|兄|姉|弟|妹)に返");
    internal static string ClarifyLoan(string text)
    {
        if(!SpeakerIsLender(text) || Regex.IsMatch(text,@"誰|だれ|[がはに]|と言|って言|と聞|ですか|[「」]"))return text;
        // A bare request to get a loan back. Rephrase only on a failed role check.
        return Regex.Replace(text,@"^(?<time>(?:(?:この前|先日|先週|先月|昨日|きのう|去年|以前|前)に?)?)貸した(?=.{1,24}返して)",
            "${time}私が貸した");
    }

    private static readonly Regex LeaveBehind=new(
        @"を(?:置いて|置き去りにして|残して)(?:先に|一人で|そのまま)?(?:逃げ|去|帰|進|行|立ち去|出発|出て)");

    // Keep both commands explicit for a compact local instruction model.
    // Only split an unquoted negative adjunct followed by an imperative.
    private static readonly Regex TwoCommands=new(
        @"\A(?<first>[^「」『』。！？、，\n]{1,36}[をは][一-鿿ぁ-ゖ]{1,12}(?<!は))ずに[、，]\s*(?<second>[^「」『』。！？、，\n]{0,42}[一-鿿][えけげせてねべめれろ](?:[。！!]|$))\z");
    internal static string ClarifyImperative(string source)
    {
        var match=TwoCommands.Match(source);
        if(!match.Success)return source;
        var first=match.Groups["first"].Value;
        if(first.EndsWith('せ'))return source; // する vs an ichidan verb
        return first+"ないでください。"+match.Groups["second"].Value;
    }

    internal static void AddHints(string text,StringBuilder hints)
    {
        if(text.Length>1200)return;
        foreach(Match match in Benefactive.Matches(text).Take(2))
        {
            var actor=match.Groups["actor"].Value;
            var action=match.Groups["action"].Value;
            hints.Append($"「～てもらう」表示接受帮助。执行「{action}」这一动作的是「{actor}」，主句主语是受益人。按这个方向表达，避免颠倒。");
        }
        if(Regex.IsMatch(text,@"[てで](?:あげ|くれ|やっ|やる|くださ)"))
            hints.Append("授受助动词说明受益者，主动作由前面的动词决定。不要把为某人做事一概译成赠送或借出。");
        if(Countdown.IsMatch(text))
            hints.Append("「～まで、あと」指事件还未发生，距离该时刻还剩一段时间。采用倒计时语序，保留时间单位。");
        if(SpeakerIsLender(text))
            hints.Append("「貸した」修饰已借出的物品，说话人要求收回。中文可用「之前借出去的」，不要把借出者写成借入者。");
        if(LeaveBehind.IsMatch(text))
            hints.Append("保留连续动作和各自的宾语。这里是把人或东西留在原地，自己离开。若有否定，否定整个行为。");
        if(text.Contains("気づけば") || text.Contains("気がつけば"))
            hints.Append("「気づけば」是回过神来才发现的状态，不要凭空添加身体动作。");
    }

    // Compare only single, unambiguous measurements. Ignore ranges, compound
    // durations and fractional 分の rather than comparing unrelated numbers.
    private const string Number=@"[0-9]{1,6}(?:\.[0-9]{1,3})?|[零〇一二两三四五六七八九十百千]{1,8}";
    private static readonly Regex Duration=new(
        @"(?<![0-9.零〇一二两三四五六七八九十百千万])(?<n>"+Number+@"|半)\s*(?<unit>秒(?:钟|間)?|分钟|分(?!の|け|か|割|量|野|別|類|之|数|配|解)(?:間)?|時間|小时)(?<half>半)?");
    private static readonly Regex Items=new(@"(?<n>[一二三四五六七八九1-9])つ(?:しか|だけ|のみ|もない)");
    private static readonly Regex ChineseItems=new(@"(?<n>"+Number+@")\s*(?:个|枚|颗|件|份|块|道|把|张|支|只|种|瓶|袋|本|粒|条|箱|根|次|处)");
    private static decimal? ParseNumber(string text)
    {
        if(text=="半")return .5m;
        if(decimal.TryParse(text,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var value))return value;
        int sum=0,digit=-1,previous=10000;
        foreach(char c in text)
        {
            int unit=c switch{'十'=>10,'百'=>100,'千'=>1000,_=>0};
            if(unit>0)
            {
                if(unit>=previous)return null;
                previous=unit;
                sum+=(digit<0?1:digit)*unit;
                digit=-1;
            }
            else
            {
                if(digit>0)return null;
                digit=c switch{'两'=>2,'〇'=>0,_=>"零一二三四五六七八九".IndexOf(c)};
                if(digit<0)return null;
            }
        }
        return sum+Math.Max(digit,0);
    }

    private static decimal? Seconds(string text,bool source)
    {
        var matches=Duration.Matches(text);
        if(matches.Count!=1 || Regex.IsMatch(text,@"[~～]|[0-9一二三四五六七八九十][至到–—-][0-9一二三四五六七八九十]"))return null;
        var m=matches[0];
        if(source && m.Value=="十分" && !Regex.IsMatch(text,@"十分(?:後|前|以内|経|待|ほど|ぐらい|くらい)"))return null;
        var n=ParseNumber(m.Groups["n"].Value);
        if(m.Groups["half"].Success)n+=.5m;
        return n*(m.Groups["unit"].Value[0] switch{'秒'=>1,'分'=>60,_=>3600});
    }

    private static readonly Regex Route=new(
        @"(?<dir>[東西南北左右])(?:側|手|の(?:道|通路|路地|階段|方|角|橋))?(?:に|へ|を)(?:曲が|進|向か|行|動|逃げ|移動|寄|回|渡|入|走|抜け)");
    private static readonly Regex Movement=new(
        @"(?:[向往朝靠]|转到|走|去|到)(?<dir>[东西南北左右])|(?<dir>[东西南北左右])(?:转|拐|边|侧|面|方|走|行|进)");
    internal static string CheckFacts(string source,string output)
    {
        if(source.Contains('秒') || source.Contains('分') || source.Contains("時間"))
        {
            var original=source.Normalize(NormalizationForm.FormKC);
            var translated=output.Normalize(NormalizationForm.FormKC);
            if(Seconds(original,true) is decimal a && Seconds(translated,false) is decimal b && a!=b)
                return "时间数值或单位不符，请逐项核实秒、分钟和小时，不要改动时长。";
        }
        if(Regex.IsMatch(source,@"[\d零〇一二三四五六七八九十百千万億]円") &&
           !Regex.IsMatch(output,@"日元|日圆|日圓|JPY|¥|￥") &&
           Regex.IsMatch(output,@"[\d零〇一二两三四五六七八九十百千万亿]\s*(?:元|文钱|块钱|人民币|美元)"))
            return "日元金额不可换成其他币种，请明确写出日元。";
        var counts=Items.Matches(source);
        if(counts.Count==1)
        {
            var targets=ChineseItems.Matches(output.Normalize(NormalizationForm.FormKC));
            if(targets.Count==1 && ParseNumber(counts[0].Groups["n"].Value) is decimal expected &&
               ParseNumber(targets[0].Groups["n"].Value) is decimal actual && actual!=expected)
                return "限定数量改变，请核对物品的个数。";
        }
        var direction=Route.Match(source);
        if(direction.Success)
        {
            char d=direction.Groups["dir"].Value[0];
            char intended=d=='東'?'东':d;
            char opposite=intended switch{'东'=>'西','西'=>'东','南'=>'北','北'=>'南','左'=>'右',_=>'左'};
            if(source.Count(c=>"東西南北左右".Contains(c))==1 && !output.Contains(intended) &&
               Movement.Matches(output).Any(m=>m.Groups["dir"].Value[0]==opposite))
                return $"移动方向相反，请保留「{d}」。";
        }
        return "";
    }

    private static readonly Regex Optional=new(
        @"(?:なくても(?:いい|良い|よい|大丈夫|かまわない|構わない|かまいません|構いません)|必要(?:は|が)?(?:ありま(?:せん|せんでした)|ない))");
    internal static string CheckClause(string s,string d)
    {
        if(s.Length>240)return "";
        if(Countdown.IsMatch(s) && !Regex.IsMatch(s,"あとで|後で|後に|から") &&
           Regex.IsMatch(d,@"(?:之后|以后|来了后|到达后|结束后|开场后).{0,10}(?:剩|还|仅|只)") && !Regex.IsMatch(d,"距|之前|还有.+才"))
            return "事件尚未发生，请按距离该时刻还剩多久的顺序翻译。";
        if(SpeakerIsLender(s) && Regex.IsMatch(d,@"借给(?:了)?我|我借来的|我向[^，。]{1,8}借") && !s.Contains("私に"))
            return "请检查借贷方向。要求收回之前借出去的物品。";
        if(Regex.IsMatch(s,@"(?:私|僕|俺)[はが]") && Benefactive.IsMatch(s) &&
           Regex.IsMatch(s,@"貸して(?:もら|貰|いただ|頂)") &&
           Regex.IsMatch(d,@"我(?:把[^，。]{1,16})?借(?:了[^，。]{0,14})?给(?:了|过)?(?:他|她|你)") &&
           !Regex.IsMatch(d,@"我(?:从|向|跟)|借给我"))
            return "借贷方向颠倒，主句的第一人称是借入方。";
        if(LeaveBehind.IsMatch(s) && Regex.IsMatch(d,@"逃开|逃离|逃脱|躲开|躲避|摆脱") &&
           !Regex.IsMatch(d,@"留|丢|抛|弃|扔|撇|落下|舍下|独自|自己先|不管"))
            return "不要把被留下的人当成逃避的对象，保留留下和离开两个动作。";
        if(Optional.IsMatch(s) && Regex.IsMatch(d,@"(?:必须|务必|非得|一定得|一定要)") &&
           !Regex.IsMatch(d,@"不|无须|无需|没必要|何必|未必|哪用|何须"))
            return "原文允许不做，不能翻译成强制要求。";
        // A request to refrain can be phrased affirmatively in Chinese
        // (忘れないで → 请记住). Only flag an explicit conflicting action.
        if(Regex.IsMatch(s,@"ないで(?:ください|下さい|くれ)[ねよ]?[""」』]?$") &&
           ((s.Contains("急がないで") && Regex.IsMatch(d,"快点|快一|赶快|赶紧|加快|加速|抓紧|快些")) ||
            (s.Contains("開けないで") && Regex.IsMatch(d,"打开|开启|开门")) ||
            (s.Contains("触らないで") && Regex.IsMatch(d,"碰|摸|接触")) ||
            (s.Contains("押さないで") && Regex.IsMatch(d,"按下|按一|推一"))) &&
           !Regex.IsMatch(d,@"不|别|勿|莫|甭|免|禁止|切忌|请勿|放慢|慢点|慢慢|放心|放松|住手|停下|留步|冷静"))
            return "原文请求对方不要做某事，核对否定方向。";
        if(!s.Contains("わけ") && Regex.IsMatch(s,@"まだ[^、。！？]{1,46}(?:て|で)(?:い)?な(?:い|かった)[よねぞ]?[""」』]?$") &&
           Regex.IsMatch(d,@"已经|早就|已然|早已") && !Regex.IsMatch(d,@"不|没|未|无|尚欠|还差"))
            return "原文表示尚未发生或完成，不应译为已经完成。";
        if(Regex.IsMatch(s,@"しか(?:ない|ありません)[よねぞ]?[""」』]?$") &&
           Regex.IsMatch(d,@"很多|许多|好多|大量|不止|有的是") && !Regex.IsMatch(d,@"没|仅|只|就剩|并不"))
            return "原文表示数量有限，请保留限制。";
        if(Regex.IsMatch(s,@"を(?:使わ|用い)ずに") && Regex.IsMatch(d,@"使用|借助|凭借|(?:^|请|要|得|先|你|必须)用") &&
           !Regex.IsMatch(d,@"不|别|勿|免|无需|无须|没|省去|避开|禁止|无[需须]?用"))
            return "原文要求在不使用该物品的情况下行动。";
        return "";
    }

    internal static bool AllowsAffirmative(string s,string d)=>
        Optional.IsMatch(s) && (
            Regex.IsMatch(d,"也行|就行|就好|也可以|也好|尽管|放心|随意|无妨|都行|也成|即可") ||
            (Regex.IsMatch(s,@"料金|料を|支払|払う") && Regex.IsMatch(d,"免费|免收|免票|免付")));
}
