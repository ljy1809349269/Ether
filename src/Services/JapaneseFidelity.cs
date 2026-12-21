using System.Text.RegularExpressions;

namespace Ether.Services;

internal static class JapaneseFidelity
{
    internal const string Instruction =
        "将日语准确译成自然的简体中文。逐句保留人物关系、动作对象、时间跨度和否定范围。区分没做、不能做和禁止做。保留转折、疑问和双重否定。只输出译文。";
    internal const string Review =
        "重新核对每一句的主语、亲属称谓、否定和时间，尤其不能把持续未做译成持续在做。";

    // Keep the original OCR, token readings and text shown to the user intact.
    internal static string Prepare(string value, bool preserveLines)
    {
        if (!preserveLines) value = LocalLlmService.JoinNovelLines(value);
        // 幸 and 宰 share the lower component. Only infer an office after a polity, never a standalone name.
        value = Regex.Replace(value, @"(?<=(?:国|國|王朝|朝廷)の)幸相(?=[はがもにをと、。])", "宰相");
        return Regex.Replace(value, @"(?<=なか)つ(?=た(?:[。、！？!?」』\s]|$))", "っ");
    }

    // Historical kana in early modern fiction. Limit substitutions to inflections
    // and unambiguous spellings. User-visible text and named entities stay intact.
    internal static string PrepareNarrative(string text)
    {
        if(!Regex.IsMatch(text,@"[てで]ゐ|[ゐゑ]|[とど]いふ|[さや]う[だなに]|[しち]やう|[し買持言思帰待行困]つ[たて]|[ひい]ました|ぢや|[壱弐参拾]円|なつた"))return text;
        text=Regex.Replace(text,@"(?<=[てで])ゐ(?=[るたまなれ])","い");
        text=Regex.Replace(text,@"(?<=[買持言思帰待行困走会入立取知作残使乗送分])つ(?=[てた])","っ");
        text=Regex.Replace(text,@"(?<=[言思買笑払向違])ひ(?=ま[すし])","い");
        text=Regex.Replace(text,@"(?<=な)つ(?=た|て)","っ");
        text=Regex.Replace(text,@"(?<![ぁ-ゖ])さう(?=だ|で|する|すれ|し|な)","そう");
        text=Regex.Replace(text,@"やう(?=[になだで])","よう");
        text=Regex.Replace(text,@"(?<=[帰戻取入乗切作走買使思])らう(?=[。、？！「」ぢと])","ろう");
        text=Regex.Replace(text,@"(?<=[一二三四五六七八九十])疋","匹");
        text=Regex.Replace(text,@"(?<![一-鿿])拾(?=円)","十");
        text=Regex.Replace(text,@"(?<=[てでば])い[ゝ々](?=$|[。！？、」])","いい");
        text=Regex.Replace(text,@"(?<=[いしつ])よ(?=[つっ]と)","ょ");
        text=text.Replace("いつしよに","一緒に").Replace("いつしょに","一緒に");
        return text.Replace("といふ","という").Replace("ぢや","じゃ").Replace("ちやうど","ちょうど");
    }

    // A counterfactual predicts a different outcome. It does not express a moral obligation.
    internal static string ConditionalHint(string text) =>
        Regex.IsMatch(text, @"(?:なければ|だったら|[てで]いたら|[てで]いれば|なかったら|[てで]いなければ)[^。！？\n]{0,160}(?:だろう|でしょう|はずだ|のに|かもしれない)")
            ? "这是反事实假设。译出在该条件下本来会或不会发生的结果，不要把推测译成义务或责备。"
            : "";

    // Only unambiguous active communication verbs. A passive or causative can reverse the roles.
    private static readonly Regex Recipient = new(
        @"(?<![一-鿿])(?<who>妹|弟|姉|兄|父|母|娘|息子|夫|妻|祖母|祖父|先生|彼女|彼)に(?:謝[るっれ]|伝え[たるて]|話(?:す|し(?!かけられ|合))|教え[るてた]|渡[すし]|頼[むん]|相談し|告げ[るたて])",
        RegexOptions.CultureInvariant);
    private static readonly Dictionary<string,string> Relations=new()
    {
        ["妹"]="妹妹",["弟"]="弟弟",["姉"]="姐姐",["兄"]="哥哥",["父"]="父亲",["母"]="母亲",
        ["娘"]="女儿",["息子"]="儿子",["夫"]="丈夫",["妻"]="妻子",["祖母"]="祖母",["祖父"]="祖父",
        ["先生"]="老师",["彼女"]="她",["彼"]="他"
    };

    // A reported reason can carry over the subject of the preceding clause.
    // Limit inference to explicit, unquoted participants and a reason predicate.
    private static readonly Regex FeelingReason=new(
        @"(?:^|[。！？\n])\s*(?<who>妹|弟|姉|兄|父|母|娘|息子|夫|妻|祖母|祖父|先生|彼女|彼)が[^。！？「」がは]{1,32}のは[、， ]*(?<object>私|僕|俺)が(?<feeling>嫌い|好き)だから");

    // Only for a local repair pass after a role inversion. Make the implicit
    // subject and the object of 好き／嫌い explicit in the Japanese clause.
    private static readonly Regex Explanation=new(
        @"\A(?:では|じゃ)な(?:い|かった)。(?<reason>[^。！？「」\nがは]{2,56})(?:のだ|のです|からだ|からです|だけだ|だけです)。");

    internal static string ClarifyRoles(string text)
    {
        text=JapaneseSemantics.ClarifyLoan(text);
        // A contrast such as "X did not do this because ... . It was because ..."
        // can carry X through the explanation. Do not insert a subject when
        // a new topic, speaker or explicit personal pronoun has appeared.
        var clarified=new System.Text.StringBuilder();
        int start=0;
        foreach(Match match in FeelingReason.Matches(text))
        {
            var obj=match.Groups["object"];
            var actor=match.Groups["who"].Value;
            clarified.Append(text,start,obj.Index-start).Append(actor).Append("が").Append(obj.Value)
                .Append("のことを").Append(match.Groups["feeling"].Value=="好き"?"好きでいる":"嫌っている").Append("から");
            start=match.Index+match.Length;
            var explanation=Explanation.Match(text[start..]);
            if(explanation.Success && !Regex.IsMatch(explanation.Groups["reason"].Value,@"私|僕|俺|君|あなた|お前|自分|彼"))
            {
                int length=explanation.Groups["reason"].Index;
                clarified.Append(text,start,length).Append(actor).Append("は");
                start+=length;
            }
        }
        var result=start==0?text:clarified.Append(text,start,text.Length-start).ToString();
        return result.Replace("を一人にできなかった","を一人きりにしておくことはできなかった",StringComparison.Ordinal);
    }

    // Add context only for constructions actually present. Never substitute the user's source.
    internal static string SyntaxHint(string text)
    {
        var hints=new System.Text.StringBuilder();
        JapaneseSemantics.AddHints(text,hints);
        if(Regex.IsMatch(text,@"[\d零〇一二三四五六七八九十百千万億]円"))
            hints.Append("货币「円」译成日元，保留原金额和币种，不进行汇率换算。");
        if(Regex.IsMatch(text,@"[れけせてねべめげえば]ば(?:いい|よい|良い)"))
            hints.Append("「～ばいい」是只需采取这一行动即可，不要改变成办不到或否定。");
        if(Regex.IsMatch(text,@"(?:た|だ)のは[、 ]*(?:昨[日夜年]|先[週月]|今[日朝夜年]|さっき|一昨日|[0-9０-９]+[年月日時分])"))
            hints.Append("动作发生的时间是强调焦点。使用中文的「是＋时间＋动作＋的」结构，时间放在动词前，保留施受关系。");
        if(Regex.IsMatch(text,@"(?:ちゃった|じゃった|てしまった|てきた)の[？?]") && !Regex.IsMatch(text,"彼|私|僕|俺|あの子|君|あなた"))
            hints.Append("问话省略主语且人物不明确时，中文也省略主语，不添加性别。");
        foreach(var who in Recipient.Matches(text).Select(m=>m.Groups["who"].Value).Distinct().Take(3))
            hints.Append($"「{who}に」中{Relations[who]}是动作指向的对象，注意不要把{Relations[who]}译成该动作的发出者。");
        foreach(Match match in FeelingReason.Matches(text).Take(2))
        {
            var actor=Relations[match.Groups["who"].Value];
            string verb=match.Groups["feeling"].Value=="好き"?"喜欢":"讨厌";
            hints.Append($"原因从句的施事是{actor}，情感对象是我（{actor}{verb}我）。后面的省略主语也优先承接{actor}。保留原文否定范围。");
        }
        if(Regex.IsMatch(text,@"[てで](?:ほし|欲し)かったのは"))
            hints.Append("「～てほしかったのは」可能对比愿望的持有者。结合上下文区分谁希望、谁执行，按自然中文表达。");
        if(Regex.IsMatch(text,@"しばらく[^。！？\n]{1,42}(?:なかった|ませんでした)"))
            hints.Append("「しばらく〜なかった」表示有一段时间一直没有做这个动作，不能译成做了但持续时间不长。");
        if(Regex.IsMatch(text,@"を一人に(?:でき|し|させ)"))
            hints.Append("「人を一人にする」指把对方一个人留下。独自一人的是被留下的人，不是离开的人。按语境区分不能和不忍心，避免欧化语序。");
        if(text.Contains("はず"))
            hints.Append("「はず」通常是根据已知情况作出的推断或预期，不表示责任或义务。「～たはず」按语境表达记得已经、明明已经或按理已经；「～はずだった」可能是原定计划。");
        if(Regex.IsMatch(text,@"(?:でき|[一-鿿][えけげせてねべめれ]|られ)(?:なかった|ませんでした)"))
            hints.Append("检查动词是否为可能形。可能形的过去否定表示当时没能、无法做到，保留做不到与单纯没做的区别。一段动词和被动形式按语境判断。");
        if(Regex.IsMatch(text,@"[てで](?:ほし|欲し)(?:い|く|かっ)"))
            hints.Append("「～てほしい」表示说话者希望对方做某事。「～てほしくなかった」是说话者当时不希望对方做这件事。区分愿望的持有者和动作执行者。");
        if(Regex.IsMatch(text,@"(?:しなかった|しない|なかった|たくない)[。！？][^。！？]{1,160}てしまうから(?:だ|です)"))
            hints.Append("后一句说明前一句没有采取行动的原因。事情还未发生，保留隐含的假设，按「因为那样一来，……就会……」表达后果。");
        if(Regex.IsMatch(text,@"理由|口実|きっかけ|動機"))
            hints.Append("保留原文的因果关系和动机。请采用理由＝理由，口実＝借口，きっかけ＝契机。定语和中心词不要拆开，不要添加动作或条件。");
        if(Regex.IsMatch(text,@"減[るらりっれ]|増え"))
            hints.Append("数量增减表示变化量，不是剩余总数。「減る」译为减少、少了，不要译成只剩。注意「てしまう」的遗憾语气。");
        if(Regex.IsMatch(text,@"(?:からだ|からです)(?=[。！？!?」』\s]|$)"))
            hints.Append("句末「からだ」解释前一句的原因。根据上下文补足省略的主语，保持中文通顺。");
        if(Regex.IsMatch(text,@"(?:の|わけ)(?:で|じゃ)は?な|からではな|とは言っていな"))
            hints.Append("注意局部否定，分清被否定的是事实、原因还是说过的话。不要将否定原因译成否定事实。");
        if(Regex.IsMatch(text,@"(?:に|が|を)[^。！？]{0,14}聞(?:こうと|かれ|いてみ|き出)"))
            hints.Append("聞く既有听到也有询问的意思。结合助词、提问内容和被动态判断，不要颠倒询问者与被问者。");
        if(Regex.IsMatch(text,@"(?:なければ|なかったら|[てで]いれば)[^。！？\n]{1,100}のに(?:[。！？!？」』]|$)"))
            hints.Append("这是带遗憾的反事实条件，保留假设和本应发生的结果。");
        return hints.ToString();
    }

    internal static bool NeedsReview(string source,string output)=>ReviewReason(source,output).Length!=0;

    // Only check unambiguous counters. Avoid comparing levels, names and
    // decimal fragments with the amount of time remaining in a dialogue.
    private static readonly Regex Counter=new(
        @"(?<![\d.,])(?<n>[1-9][0-9]?)\s*(?<unit>回|人(?!気|間|格|生|物)|ターン)",RegexOptions.CultureInvariant);
    private static string ChineseNumber(int n)
    {
        const string digits="零一二三四五六七八九";
        if(n<10)return digits[n].ToString();
        return (n<20?"":digits[n/10].ToString())+"十"+(n%10==0?"":digits[n%10].ToString());
    }

    internal static string CheckObjective(string source,string output)
    {
        if(source.Length>240)
        {
            // Only compare corresponding sentences, never infer positions across a merge.
            static string[] Sentences(string text) => Regex.Split(text,@"[。！？!?\r\n]+")
                .Where(s=>s.Any(char.IsLetterOrDigit)).ToArray();
            var a=Sentences(source);
            var b=Sentences(output);
            if(a.Length==b.Length && a.Length>1)
            {
                for(int i=0;i<a.Length;i++)
                {
                    var reason=CheckObjective(a[i],b[i]);
                    if(reason.Length>0)return $"第 {i+1} 句 · {reason}";
                }
                return "";
            }
            return JapaneseSemantics.CheckFacts(source,output);
        }
        string mismatch=JapaneseSemantics.CheckFacts(source,output);
        if(mismatch.Length!=0)return mismatch;
        // A location question is not a request to identify a person.
        if(Regex.IsMatch(source,@"どこ(?:だ|ですか|にいる|にいるんだ|にいますか)[？?。！!」』\s]*$") &&
           !Regex.IsMatch(source,"誰|だれ") && Regex.IsMatch(output,"谁|什么人") &&
           !Regex.IsMatch(output,"哪|何处|何方|什么地方|什么位置|下落|去向"))
            return "原文问的是地点，请保留在哪里的含义，不要改问人物身份。";
        if(source.Any(char.IsDigit))
        {
            var original=source.Normalize(System.Text.NormalizationForm.FormKC);
            var translated=output.Normalize(System.Text.NormalizationForm.FormKC);
            foreach(Match item in Counter.Matches(original))
            {
                int n=int.Parse(item.Groups["n"].Value,System.Globalization.CultureInfo.InvariantCulture);
                string unit=item.Groups["unit"].Value;
                string measure=unit switch
                {
                    "回"=>@"(?:次|回|遍|趟)", "人"=>@"(?:个)?(?:人|名|位)", "ターン"=>@"(?:个)?回合", _=>unit
                };
                // Accept idiomatic omissions such as 独自 or 再来一次.
                if(n==1 || !Regex.IsMatch(translated,@"[\d零一二两三四五六七八九十]\s*"+measure))continue;
                string kanji=n==2?"[二两]":ChineseNumber(n);
                if(!Regex.IsMatch(translated,$@"(?<![\d零一二两三四五六七八九十])(?:{n}|{kanji})\s*{measure}"))
                    return $"核对数量与单位，保留原文中的 {n}{unit}。";
            }
        }
        if(Regex.IsMatch(source,@"(?<!なく)(?:[てで]は(?:いけな|ならな|駄目|ダメ|だめ)|[ちじ]ゃ(?:いけな|ダメ|だめ))") &&
           !Regex.IsMatch(output,"不|没|禁止|别|不能|勿|切忌|不可|休想|莫|严禁|免得|无权|甭|岂能"))
            return "保留禁止语气，不能把禁止行动译成允许行动。";
        return "";
    }

    private static readonly Regex Possibility=new(
        @"かも(?:し|知)れません(?:でした)?[よね]?[""」』]?$");
    private static readonly Regex Restriction=new(
        @"(?<=[一-鿿ァ-ヺ0-9０-９でにとをはうくすつむぶる])しか[^、。！？\s]{1,18}ません(?:でした)?[よね]?[""」』]?$");
    // Plain な is ambiguous after a dictionary form. An involuntary
    // perception, state or potential is usually an observation. Keep なよ
    // and なぞ strict, as well as volitional actions such as 止まるな.
    private static readonly Regex ObservedState=new(
        @"(?:[てで]いる|[いきぎしっん][てで]る|です|[がはもに]ある|(?:気|感じ|音|匂い|臭い)がする|見える|聞こえる|思える|感じられる|分かる|わかる|(?:寂し|淋し|悲し|懐かし|心細)くなる|できる|出来る|になれる|[がはも]要る|[がはも]必要になる)な[""」』]?$");
    private static bool IsProhibition(string sentence) =>
        Regex.IsMatch(sentence,@"(?:[くするむぬつぶぐ]|(?<![よそろこ])う)な[よぞ]?[""」』]?$") &&
        !ObservedState.IsMatch(sentence);

    internal static string ReviewReason(string source,string output)
    {
        var objective=CheckObjective(source,output);
        if(objective.Length>0)return objective;
        foreach(Match match in FeelingReason.Matches(source))
        {
            var actor=Relations[match.Groups["who"].Value];
            string verb=match.Groups["feeling"].Value=="好き"?"喜欢":"讨厌";
            if(Regex.IsMatch(output,$"我(?:很|不|太|最|更)?{verb}(?:他|她|{actor})") && !output.Contains(verb+"我"))
                return $"原因从句的主客体颠倒。表达{actor}{verb}我，保留原来的肯定或否定关系。";
        }
        if (ConditionalHint(source).Length > 0 && !Regex.IsMatch(output, "如果|要是|假如|若|倘|的话|早知|幸亏|多亏|没有.*就"))
            return "条件关系缺失，保留假设而非断言。";
        if(Regex.IsMatch(source,@"から(?:じゃ|では)な(?:い|かった)") && Regex.IsMatch(output,@"因为[^。！？]{1,50}，?才不对"))
            return "用自然中文直接否定原因，例如「并不是因为……」，不要在句末追加纠正语。";
        if(Regex.IsMatch(source,@"[ただ]はず(?:の|なのに|だ[。！？])") &&
           !Regex.IsMatch(source,"べき|なければなら|はずだった") && Regex.IsMatch(output,@"本该|本应当|理应去|本来应当|有义务"))
            return "核对过去的推断与事实，避免把「たはず」误译为本来该做却没做。";
        if(Regex.IsMatch(source,@"減[るらりっれ]") && !Regex.IsMatch(source,@"残[るらりっれ]|しか|だけ|まで減") &&
           Regex.IsMatch(output,@"只剩|仅剩|剩下了"))return "「減る」表示少了多少，不能改成剩下多少。";
        if(source.Contains("理由") && !Regex.IsMatch(source,@"機会|チャンス") &&
           output.Contains("机会") && !Regex.IsMatch(output,@"理由|原因|缘由|借口|由头"))return "「理由」应译为理由，不能变成机会。保留整个定语，使用自然的中文语序。";
        if(Regex.IsMatch(source,@"[てで](?:ほし|欲し)くなかった") &&
           Regex.IsMatch(output,@"(?:他|她|对方)不(?:想|愿)") && !Regex.IsMatch(output,@"不(?:希望|想让|愿让|想要|想看|愿看到)"))return "重新判断谁希望谁做这件事。不要把说话者的愿望变成对方的意愿。";
        // Only check aligned sentences. Chinese can merge clauses or express a negative positively.
        var src = Regex.Split(source, @"[。！？!?\n]+").Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();
        var dst = Regex.Split(output, @"[。！？!?\n]+").Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();
        if (src.Length != dst.Length) return "";
        for (int i = 0; i < src.Length; i++)
        {
            string s = src[i].Trim(), d = dst[i];
            string issue=JapaneseSemantics.CheckClause(s,d);
            if(issue.Length!=0)return issue;
            if(JapaneseSemantics.AllowsAffirmative(s,d))continue;
            if(Regex.IsMatch(s,@"しばらく.{1,42}(?:なかった|ませんでした)") &&
               Regex.IsMatch(d,@"(?:没|未|不曾).{1,15}(?:太久|多久|很久|多长时间)"))
                return "否定范围有误。用「过了好一会儿，仍然没有……」表达动作迟迟未发生。";
            if(s.Contains("を一人にできなかった") && Regex.IsMatch(d,@"独自留下[^，、,。！？!?；;：:\s]{0,10}(母亲|父亲|祖母|祖父|孩子|妹妹|弟弟|姐姐|哥哥)"))
                return "注意谁被独自留下，按「不能把某人一个人留下」的语序重译。";
            foreach(Match m in Recipient.Matches(s))
            {
                string role=Relations[m.Groups["who"].Value];
                if(Regex.IsMatch(d,role+@"(?:向|给|对|跟)我(?:道歉|赔罪|说|讲|解释|传达|求助|请求|交还)") &&
                   !Regex.IsMatch(s,"私に|僕に|俺に|くれ|もら"))
                    return $"检查施受关系，「{m.Groups["who"].Value}に」指向{role}，{role}不是动作发出者。";
            }
            if(Regex.IsMatch(s,@"(?:できなかった|できませんでした)[よね]?[""」』]?$") &&
               !Regex.IsMatch(d,@"没能|不能|无法|不了|不成|没法|未能|不敢|不下|不出|不及|不得|不住|不动|不来|不去|没被|未被|没受到|没成功|没办法|没做到|做不到|办不到|说不出|叫不出|喊不出|没完成|沒能|沒辦法|無法"))
                return "核对可能形，分清未能做到与单纯没做。";
            if(IsProhibition(s) && !Regex.IsMatch(d,"不|别|勿|禁止|严禁|休想|千万|莫|不能|切忌|甭|严令"))
                return "保留禁止语气，不能改成肯定的指令。";
            if(Regex.IsMatch(s,@"(?:なかった|ない)(?:わけ|の)(?:では|じゃ)な(?:い|かった)") &&
               !Regex.IsMatch(d,@"(?:并非|不是|并不|并没|不代表|并无|又不|确实|其实|明明|哪是|可没|非但|怎会|并未|不等于)"))return "保留双重否定，区分没有做和做不到。";
            // The negative morphology of 〜ねばなりません expresses obligation.
            // Validate that meaning instead of demanding a Chinese negation.
            if(Regex.IsMatch(s,@"(?:ねば|なければ|なくては|なくちゃ|ないと)(?:な(?:りません(?:でした)?|らな(?:い|かった))|いけ(?:ません(?:でした)?|な(?:い|かった))|ダメ|だめ|駄目)[よね]?[""」』]?$"))
            {
                if(Regex.IsMatch(d,"不用|不必|无须|无需|不需要|没必要") || !Regex.IsMatch(d,"必须|务必|一定|需要|不得不|得|要|不能不|应该|应当|须|必|只好|只能|非.+不可|该|才行|可不行"))
                    return "保留义务或必要性，表达必须做某事。";
                continue;
            }
            // かもしれません is a modal, not a negation. A negative embedded
            // immediately before it still belongs to the predicate.
            var possibility=Possibility.Match(s);
            if(possibility.Success)
            {
                string predicate=s[..possibility.Index];
                if(Regex.IsMatch(predicate,@"(?:ない|なかった|ません|ませんでした)$") &&
                   !Regex.IsMatch(d,"不|没|未|无|难以|办不到|无法"))
                    return "保留推测范围内的否定，区分可能发生与可能不发生。";
                if(!Regex.IsMatch(d,"可能|也许|或许|或是|兴许|恐怕|说不定|没准|大概|搞不好|未必|不一定|怕是|估计|或有|或为|也说不准"))
                    return "保留推测语气，不能把可能性说成事实。";
                continue;
            }
            // しか + negative predicate expresses a restriction, including
            // potential verbs (e.g. ここでしか買えません).
            if(Restriction.IsMatch(s) && Regex.IsMatch(d,@"只|仅|唯有|唯一|限于|别无|除了|除非|必须|非.+不可") &&
               !Regex.IsMatch(d,@"不只|不仅|并非|不止|不是只"))continue;
            // ません may belong to a fixed expression. Only accept a positive
            // paraphrase if the corresponding meaning is actually present.
            if(Regex.IsMatch(s,@"申し?訳(?:は|が)?(?:あり|ござい)ません(?:でした)?[ねよ]?[""」』]?$") &&
               Regex.IsMatch(d,@"抱歉|对不起|歉意|失礼|过意不去|不好意思|请原谅|请见谅|惭愧") &&
               !Regex.IsMatch(d,@"不(?:会|必|用|需要|感到)?(?:道歉|抱歉|歉疚)|没有歉意"))continue;
            if(Regex.IsMatch(s,@"(?:しか|ほか(?:に)?|他に)(?:あり|ござい)ません[ねよ]?[""」』]?$") &&
               Regex.IsMatch(d,@"只(?:有|好|能|剩|得)|唯[有一]|别无|除此之外没有") &&
               !Regex.IsMatch(d,@"不只|不仅|并非|不止|不是只"))continue;
            if(Regex.IsMatch(s,@"間違い(?:は|が)?(?:あり|ござい)ません[ねよ]?[""」』]?$") &&
               Regex.IsMatch(d,@"确实|肯定|确定|千真万确|毫无疑问|一定是"))continue;
            // Japanese uses the polite negative in existential questions and
            // invitations even when Chinese naturally uses an affirmative question.
            if(Regex.IsMatch(s,@"(?:誰|だれ|どなた|何|なに)か(?:そこに|ここに|ほかに|他に)?(?:居|い|あり|ござい)ませんか[ね]?[""」』]?$") &&
               Regex.IsMatch(d,@"有|在吗|在么|在不在") && Regex.IsMatch(d,@"吗|么|呢|有没有|在不在|什么|谁"))continue;
            if(Regex.IsMatch(s,@"(?:一緒に|いっしょに|よかったら|よろしければ|良ければ|せっかくだから).{1,32}ませんか[""」』]?$") &&
               Regex.IsMatch(d,@"要不要|愿意|一起|好吗|好么|如何|怎么样|可以|想不想"))continue;
            // A polite invitation/request can be an affirmative Chinese question.
            // Keep negative fact checks such as 知りませんか and statements strict.
            if(Regex.IsMatch(s,@"[てで](?:もらえ|いただけ|頂け|くれ|下さい|ください)ませんか[""」』]?$") &&
               Regex.IsMatch(d,@"可以|能|可否|请|愿意|好[吗么]|可[不否]|行吗|方便|劳驾|麻烦|如何|能否"))continue;
            if (Regex.IsMatch(s, @"(?:なかった|ませんでした|できない|ません)[よねか]?[""」』]?$") &&
                !Regex.IsMatch(d, "没|未|不|无|难以|别|莫|拒绝|并非|休想|忘了"))
                return "不要遗漏否定，保留原句的时态和否定范围。";
            if (Regex.IsMatch(s, @"^[「『]?(?:私の)?夫[はがも]") && !Regex.IsMatch(d, "丈夫|老公|夫君|先生|爱人|夫婿")) return "保留丈夫的身份，避免泛指。";
            if (Regex.IsMatch(s, @"^[「『]?(?:私の)?妻[はがも]") && !Regex.IsMatch(d, "妻|老婆|太太|爱人|夫人|媳妇")) return "保留妻子的身份，避免泛指。";
        }
        return "";
    }
}
