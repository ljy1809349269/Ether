using System.Net.Http;
using System.Net.Http.Headers;
using System.IO;
using System.Text;
using System.Text.Json;
using Ether.Models;

namespace Ether.Services;

/// <summary>
/// Optional OpenAI-compatible local LLM bridge (Ollama / LM Studio / SakuraLLM / vLLM on RTX 3060 Ti).
/// Fails silently to null when local model server is offline so dictionary lookup stays instant.
/// </summary>
public static class LocalLlmService
{
    private static readonly HttpClient SharedClient = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(120)
    };

    internal static bool IsLocalEndpoint(string address) =>
        Uri.TryCreate(address.Trim(),UriKind.Absolute,out var endpoint) &&
        endpoint.Scheme is "http" or "https" && endpoint.IsLoopback && endpoint.UserInfo.Length == 0 &&
        endpoint.Host is "127.0.0.1" or "[::1]" or "localhost";

    // Owned by a single request, including its sequential text fragments.
    private sealed class Attempt
    {
        internal string? Model, Error, Review;
        internal TranslationOutcome Complete(string? text,string? fallback=null)=>
            new(text,Model,string.IsNullOrWhiteSpace(text)?Error:null,fallback,Review);
    }

    internal static bool UnreliableCaption(string original,string translated)
    {
        if(original.Count(char.IsLetterOrDigit)>=16 &&
           translated.Count(char.IsLetterOrDigit)*4<original.Count(char.IsLetterOrDigit))return true;
        return !original.Contains("意味") && !original.Contains("理解") && !original.Contains("情報") &&
            (translated.Contains("无法理解其含义") || translated.Contains("无法找到该人物") ||
             translated.Contains("无法翻译该输入") || translated.Contains("无法提供该内容的翻译") || translated.Contains("无法提供翻译") || translated.Contains("请提供需要翻译"));
    }

    internal static bool WrongLanguage(string output,string language)
    {
        if (string.IsNullOrWhiteSpace(output)) return true;
        int kana=0,han=0,english=0;
        foreach (var c in output)
        {
            if (c is >= 'ぁ' and <= 'ヺ') kana++;
            else if (c is >= '一' and <= '鿿') han++;
            else if (char.IsAsciiLetter(c)) english++;
        }
        return language switch
        {
            "zh" => kana>=2 || han==0 && english>8,
            "ja" => kana==0 && han+english>=7,
            "en" => han+kana>2 && english==0,
            _ => false
        };
    }

    internal static bool KeepsIntervals(string source,string result)
    {
        const string interval=@"每\s*(\d+(?:\.\d+)?)\s*秒";
        foreach(System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(source,interval))
        {
            var number=System.Text.RegularExpressions.Regex.Escape(m.Groups[1].Value);
            if(!System.Text.RegularExpressions.Regex.IsMatch(result, $@"(?i)(?<![\d.]){number}\s*(?:seconds?|secs?|s)\b(?!\s*(?:per|/)\s*second)"))return false;
        }
        return true;
    }

    internal static string JoinNovelLines(string value) =>
        System.Text.RegularExpressions.Regex.Replace(value,@"(?<=[ぁ-ヺ一-鿿、，ー])\r?\n(?=[ぁ-ヺ一-鿿、。！？])","");

    internal static bool CompleteBubbles(string source,string result)
    {
        var a=source.Split('\n',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
        var b=result.Split('\n',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
        return a.Length==b.Length && a.Zip(b).All(pair=>!UnreliableCaption(pair.First,pair.Second)
            && (!pair.First.Any(char.IsLetter) || pair.Second.Any(char.IsLetter)));
    }

    private const string GamePrompt="把日语游戏对白忠实译成简体中文，只输出译文。准确保留动作对象、时态、语气与专名，勿遗漏名词。";
    private const string ExtendedPrompt="请作为日语游戏本地化译者，翻译为准确、自然的简体中文。换行只是字幕折行，片假名可能仅表示强调。结合助词判断谁做了什么，区分已完成与即将发生。保留专名、数字、疑问和否定。只输出译文。";
    private static string Prompt(string language,ScenePolicy policy,TranslationStyle style,bool protect,bool retry,SourceLanguage source,bool extended)
    {
        string prompt = language switch
        {
            "ja" => "Translate from Simplified Chinese to natural contemporary Japanese. Output Japanese only. Do not add explanations.",
            "en" => "Translate Chinese to idiomatic English. Preserve numbers, units and line breaks exactly. 每 N 秒 means every N seconds. Never convert intervals into frame rates. Output only the translation.",
            _ => "你是一名专业译者。将用户发来的外文翻译成简体中文。"+policy.Prompt+"请只输出简体中文译文。"
        };
        if(language=="zh" && source==SourceLanguage.Japanese)
            prompt=JapaneseFidelity.Instruction + (policy.Id is Scene.Web or Scene.Technical or Scene.Novel ? policy.Prompt : "");
        if(language=="zh" && source==SourceLanguage.Japanese && policy.Id==Scene.Novel)
            prompt+="先通读全文，理清每个动作的发出者和承受者。省略主语时沿用当前叙述对象，不擅自改成第一人称。长定语可拆成短句，按中文习惯重组语序，保留叙事视角和言外之意。";
        if(language=="zh" && source==SourceLanguage.Japanese && policy.Id==Scene.Game)
            prompt=extended || retry ? ExtendedPrompt : GamePrompt;
        if (retry && source == SourceLanguage.Japanese && language == "zh")
            prompt += JapaneseFidelity.Review;
        prompt += style switch
        {
            TranslationStyle.Literal => " Translate literally while retaining the meaning and syntax as far as possible.",
            TranslationStyle.Game => " Write concise localized video game dialogue. Keep item names consistent.",
            TranslationStyle.Novel => " Use literary prose with consistent character voices. Preserve paragraphs.",
            TranslationStyle.Dialogue => " Write natural informal dialogue, retaining the speaker's emotion.",
            _ => ""
        };
        if (protect) prompt+=" Copy each symbol like ⟦0⟧ unchanged exactly once.";
        if (retry) prompt+= language switch {
            "zh" => "请重新翻译，禁止保留日语假名。输出语言必须是中文。", "ja"=>" 日本語に訳して、訳文だけを返してください。", _=>" English only." };
        return prompt;
    }

    private static readonly Lazy<Dictionary<string,string>> ArtTerms=new(()=>{
        using var stream=typeof(LocalLlmService).Assembly.GetManifestResourceStream("art.tsv")!;
        using var reader=new StreamReader(stream);
        var terms=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        while(reader.ReadLine() is {} row)
        {
            var pair=row.Split('\t');
            if(pair.Length==2)terms[pair[0]]=pair[1];
        }
        return terms;
    });

    internal static bool IsTagList(string text)
    {
        if(text.Count(c=>c==',')<5 || !text.Any(char.IsAsciiLetter))return false;
        var fields=text.Split(',',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
        return fields.Length>=6 && fields.Any(f=>ArtTerms.Value.ContainsKey(f) || f.Contains('_') ||
            f.StartsWith("<lora:",StringComparison.OrdinalIgnoreCase)) && fields.Count(s=>s.Length<=50 && s.Count(c=>c==' ')<=6)>=fields.Length*.75;
    }

    // Split without breaking surrogate pairs. Preserve tag and sentence boundaries when available.
    internal static IEnumerable<string> Segments(string text,int budget,bool novel=false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(budget,2);
        while(text.Length>budget)
        {
            int at=novel ? ReadingDocument.PassageBreak(text,budget) : text.LastIndexOfAny(['\n','。','！','？','!','?',',','，',';','；'],budget-1,budget/2)+1;
            if(at==0)
            {
                int period=text.LastIndexOf(". ",budget-1,budget/2,StringComparison.Ordinal);
                if(period>=0)at=period+1;
            }
            if(at==0)at=text.LastIndexOf(' ',budget-1,budget/2)+1;
            if(at==0)at=budget;
            if(char.IsHighSurrogate(text[at-1]))at--;
            yield return text[..at].Trim();
            text=text[at..].TrimStart();
        }
        if(text.Length!=0)yield return text;
    }

    internal static async Task<TranslationOutcome> TranslateAsync(
        string text,SourceLanguage lang,ChineseTargetLanguage target,AppSettings settings,
        CancellationToken ct,Scene? scene=null,IProgress<string>? progress=null,TranslationContext? context=null,
        bool live=false,bool force=false,string? route=null,CloudGateway? gateway=null,bool fallback=true,
        IProgress<string>? stage=null)
    {
        // Keep the live privacy and gateway guards: a settings change may revoke a request.
        if(gateway==null && CloudGateway.Active(settings))gateway=CloudGateway.Selected(settings);
        if(gateway==null)
        {
            var local=new Attempt();
            var value=await TranslateCore(local,text,lang,target,settings,ct,scene,progress,context,live,
                force:force,route:route,stage:stage).ConfigureAwait(false);
            return local.Complete(value);
        }
        if(!gateway.Matches(settings))return TranslationOutcome.Empty;
        using var active=CancellationTokenSource.CreateLinkedTokenSource(ct,gateway.Session);
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(active.Token);
        limit.CancelAfter(TimeSpan.FromSeconds((gateway.Google || gateway.IsCustom)?(live?6:75):(live?3:45)));
        var online=new Attempt();
        string reason;
        try
        {
            var output=await TranslateCore(online,text,lang,target,settings,limit.Token,scene,null,context,live,
                force:force,gateway:gateway,stage:stage).ConfigureAwait(false);
            if(active.IsCancellationRequested || !gateway.Matches(settings))return TranslationOutcome.Empty;
            if(!string.IsNullOrWhiteSpace(output))return online.Complete(output);
            reason=limit.IsCancellationRequested?gateway.Provider+"超时":online.Error??"校验失败";
        }
        catch(OperationCanceledException){reason=gateway.Provider+"超时";}
        if(active.IsCancellationRequested || !gateway.Matches(settings))return TranslationOutcome.Empty;
        if(!fallback)return new(null,null,reason);
        stage?.Report("本地回退");
        var retry=new Attempt();
        var result=await TranslateCore(retry,text,lang,target,settings,active.Token,scene,progress,context,live,
            force:force,route:route,stage:stage).ConfigureAwait(false);
        return active.IsCancellationRequested?TranslationOutcome.Empty:retry.Complete(result,reason);
    }

    private static async Task<TranslationOutcome?> TryMangaAsync(AppSettings settings,Scene scene,string text,
        bool game,bool live,CancellationToken ct,IProgress<string>? stage)
    {
        var input=new TranslationText(text,settings.Glossary,"zh");
        if(input.HasReserved || (!game && input.Protected))return null;
        if(!input.HasWords)return input.Protected ? new(input.Restore(input.Text),"术语") : null;

        var source=JapaneseFidelity.Prepare(input.Text,scene==Scene.Manga);
        if(game)source=JapaneseGameDialogue.Prepare(source);
        if(scene==Scene.Novel)source=JoinNovelLines(source);

        async Task<string?> Decode(string request,TranslationText protectedText,bool split=false)
        {
            ct.ThrowIfCancellationRequested();
            var value=await Task.Run(()=>LocalEngine.UseMangaAsync(settings,request,ct,live,stage),ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if(string.IsNullOrWhiteSpace(value) || WrongLanguage(value,"zh"))return null;
            if(split || (scene==Scene.Manga && request.Contains('\n')))
            {
                if(!CompleteBubbles(request,value))return null;
                if(split)value=value.ReplaceLineEndings("");
            }
            if(live && UnreliableCaption(source,value))return null;
            if(JapaneseFidelity.NeedsReview(source,value))return null;
            if(!protectedText.Protected)return value;
            // Reject damaged, repeated or missing placeholders before displaying anything.
            try { return protectedText.Restore(value); }
            catch(InvalidDataException){return null;}
        }
        var translated=await Decode(source,input).ConfigureAwait(false);
        // A masked noun can change which actor a pronoun refers to. Leave a
        // correct first result untouched and use at most one targeted retry.
        if(game)
        {
            var missing=input.Protected ? "" : JapaneseGameDialogue.Glossary(source,"",translated);
            if(missing.Length!=0)
            {
                var terms=new TranslationText(source,missing,"zh");
                translated=await Decode(terms.Text,terms).ConfigureAwait(false);
            }
            else if(translated==null && JapaneseGameDialogue.SplitForRetry(source) is {} retry)
                translated=await Decode(retry,input,true).ConfigureAwait(false);
        }
        return translated==null ? null : new(translated,"JManga");
    }

    private static async Task<string?> TranslateCore(Attempt attemptState,
        string sourceText,SourceLanguage sourceLang,ChineseTargetLanguage zhTarget,AppSettings settings,
        CancellationToken ct,Scene? scene=null,IProgress<string>? progress=null,TranslationContext? context=null,
        bool live=false,bool tagSegment=false,bool force=false,string? route=null,CloudGateway? gateway=null,
        IProgress<string>? stage=null)
    {
        var policy = ScenePolicy.Get(scene ?? settings.Scene);
        attemptState.Error = null;
        bool cloud=gateway!=null;
        bool bundled = !cloud && settings.UseBundledModel;
        if ((policy.DictionaryOnly && !force) || !settings.LocalLlmEnabled) return null;
        if (cloud && !gateway!.Matches(settings))return null;
        if (!cloud && !bundled)
        {
            if (settings.PrivacyMode) return null;
            if (string.IsNullOrWhiteSpace(settings.LocalLlmEndpoint) || !IsLocalEndpoint(settings.LocalLlmEndpoint) ||
                string.IsNullOrWhiteSpace(settings.LocalLlmModel))
            {
                attemptState.Error = "请在设置中检查本机接口地址和模型 ID";
                return null;
            }
        }
        string trimmed = (sourceText ?? "").Trim();
        if(trimmed.Length==0)return null;
        var slot=ModelRouter.Slot(policy.Id,sourceLang,trimmed);
        route ??= bundled ? ModelRouter.Choose(settings,slot) : "";
        if(route==ModelRouter.Manga)
        {
            route=ModelRouter.General;
            if(ct.IsCancellationRequested)return null;
            if(trimmed.Length<=1200)
            {
                try
                {
                    var game=policy.Id==Scene.Game && sourceLang==SourceLanguage.Japanese;
                    bool cache=game && (live || force) && context!=null && settings.CacheTranslations &&
                        !settings.PrivacyMode && trimmed.Length<=240 && settings.Glossary.Length<=16384;
                    var memo=cache ? context!.Caption(trimmed,settings.Glossary,StorageManager.Current.ClearEpoch,force) : default;
                    if(!string.IsNullOrEmpty(memo.Hit))
                    {
                        ct.ThrowIfCancellationRequested();
                        attemptState.Model="JManga · 缓存";
                        return memo.Hit;
                    }
                    var value=await TryMangaAsync(settings,policy.Id,trimmed,game,live,ct,stage).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if(value!=null)
                    {
                        if(cache && live && value.Text!=null && value.Model=="JManga" &&
                           settings.CacheTranslations && !settings.PrivacyMode)
                            context!.RememberCaption(memo.Epoch,trimmed,value.Text);
                        attemptState.Model=value.Model;
                        return value.Text;
                    }
                }
                catch(OperationCanceledException){return null;}
                catch(Exception) when(!ct.IsCancellationRequested) { /* 运行库不可用时回退到 GGUF */ }
            }
            if(ct.IsCancellationRequested)return null;
            stage?.Report("通用模型重译");
        }
        bool tags=tagSegment || (!live && sourceLang==SourceLanguage.English && IsTagList(trimmed));
        if(tags && !tagSegment && trimmed.Length<=24000 && !ct.IsCancellationRequested)
        {
            // Resolve exact art terms locally. Send only the remaining descriptors, in order.
            var user=TranslationText.ParseTerms(settings.Glossary,"zh");
            var fields=trimmed.Split(',',StringSplitOptions.TrimEntries);
            var pending=new List<int>();
            for(int i=0;i<fields.Length;i++)
            {
                string field=fields[i];
                if(field.Length==0)continue;
                string key=field.Replace(@"\(","(").Replace(@"\)",")");
                if(user.TryGetValue(field,out var custom))fields[i]=custom;
                else if(ArtTerms.Value.TryGetValue(key,out var known))fields[i]=known;
                else if(field.Contains('_') && !field.Any(char.IsWhiteSpace))continue;
                else pending.Add(i);
            }
            if(pending.Count==0){attemptState.Model="本地术语";return string.Join("，",fields);}
            if(pending.Count<fields.Length && pending.All(i=>fields[i].Length<=380))
            {
                int start=0;
                while(start<pending.Count)
                {
                    int end=start, size=0;
                    while(end<pending.Count && size+fields[pending[end]].Length<=380)
                        size+=fields[pending[end++]].Length+2;
                    var remainder=string.Join(", ",pending.GetRange(start,end-start).Select(i=>fields[i]));
                    var translated=await TranslateCore(attemptState,remainder,sourceLang,zhTarget,settings,ct,policy.Id,tagSegment:true,force:force,route:route,gateway:gateway,stage:stage);
                    if(ct.IsCancellationRequested)return null;
                    var items=translated?.TrimEnd('。').Split([',','，'],StringSplitOptions.TrimEntries);
                    if(items==null || items.Length!=end-start || items.Any(x=>x.Length==0))break;
                    for(int i=start;i<end;i++)fields[pending[i]]=items[i-start];
                    start=end;
                }
                if(start==pending.Count)return string.Join("，",fields);
            }
        }
        int budget=tags ? 380 : sourceLang==SourceLanguage.English?1050:Math.Clamp(policy.MaxTokens/2,160,850);
        if(!live && trimmed.Length>budget && (tags || trimmed.Length>1200 || policy.Id!=Scene.Manga))
        {
            if(trimmed.Length>24000){attemptState.Error="文本过长，请分段或用阅读器打开";return null;}
            var parts=new List<string>();
            bool novel=policy.Id==Scene.Novel && !tags;
            // Keep the same context policy for pasted novels as for reader pages.
            var passageContext=novel && settings.UseContext && !settings.PrivacyMode
                ?context??new TranslationContext():null;
            var pieces=Segments(trimmed,budget,novel).ToArray();
            foreach(var piece in pieces)
            {
                if(ct.IsCancellationRequested)return null;
                stage?.Report($"第 {parts.Count+1}/{pieces.Length} 段翻译");
                var translated=await TranslateCore(attemptState,piece,sourceLang,zhTarget,settings,ct,policy.Id,context:passageContext,tagSegment:tags,force:force,route:route,gateway:gateway,stage:stage);
                if(string.IsNullOrWhiteSpace(translated))return null;
                parts.Add(translated);
                progress?.Report(string.Join("\n",parts));
            }
            return string.Join("\n",parts);
        }
        if(trimmed.Length>1200)return null;

        try
        {
            var model = cloud?gateway!.ModelFor(settings):bundled ? ModelRouter.Resolve(route,policy.Id) : settings.LocalLlmModel.Trim();
            attemptState.Model=cloud?gateway!.NameFor(settings):bundled?ModelRouter.Label(model):"本机接口";
            var language = sourceLang == SourceLanguage.Chinese ? (zhTarget==ChineseTargetLanguage.English ? "en" : "ja") : "zh";
            var input = new TranslationText(trimmed,settings.Glossary,language);
            if (!input.HasWords) return input.Restore(input.Text);
            if (bundled && !File.Exists(model)) throw new IOException("未找到已选模型，请在资源中心选择 GGUF");
            var style = settings.TranslationStyle;
            bool remember = settings.UseContext && !settings.PrivacyMode && context!=null &&
                policy.Id is Scene.Game or Scene.Manga or Scene.Novel;
            var scope = $"{policy.Id}/{sourceLang}/{language}/{model}/{style}";
            if(gateway?.IsCustom==true)scope+="/"+gateway.EndpointFor(settings).AbsoluteUri;
            var (epoch,previous) = context?.Begin(scope,trimmed,policy.Id,remember) ??
                (0L,Array.Empty<TranslationContext.Turn>());
            var endpoint = cloud?gateway!.EndpointFor(settings):bundled ? null : new Uri(settings.LocalLlmEndpoint.Trim());
            bool checkIntervals=language=="en" && trimmed.Contains("每") && trimmed.Contains("秒");
            bool specialist=bundled && Path.GetFileName(model).StartsWith("HY-MT1.5-",StringComparison.OrdinalIgnoreCase);
            string hints=!specialist && !live && sourceLang==SourceLanguage.Japanese && policy.Id==Scene.Game && !input.Protected
                ?await Task.Run(()=>DialogueHints.Katakana(trimmed),ct).ConfigureAwait(false):"";
            string prepared=(specialist || (live && policy.Id==Scene.Game && settings.QualitySubtitles)) && sourceLang==SourceLanguage.Japanese && !input.Protected
                ?await Task.Run(()=>DialogueHints.NormalizeEmphasis(input.Text),ct).ConfigureAwait(false):input.Text;
            bool multiBubble=policy.Id==Scene.Manga && sourceLang==SourceLanguage.Japanese && trimmed.Contains('\n') && !input.Protected;
            bool reviewJapanese = (!live || settings.QualitySubtitles) && !specialist && !input.Protected && sourceLang == SourceLanguage.Japanese && language == "zh";
            if (reviewJapanese && (!live || policy.Id==Scene.Game))
                prepared = JapaneseFidelity.Prepare(prepared, multiBubble || policy.Id == Scene.Technical);
            else if (policy.Id == Scene.Novel && sourceLang == SourceLanguage.Japanese && !input.Protected)
                prepared = JoinNovelLines(prepared);
            if(reviewJapanese && !live && policy.Id==Scene.Novel)
            {
                var modern=JapaneseFidelity.PrepareNarrative(prepared);
                if(modern!=prepared) hints+="这是旧假名小说。按现代日语语义理解，严守肯否、时间和数量，保留说话人的原意。";
                prepared=modern;
            }
            bool complex=hints.Length>0;
            string conditional = reviewJapanese ? JapaneseFidelity.ConditionalHint(prepared) : "";
            hints += conditional;
            if(reviewJapanese)hints+=JapaneseFidelity.SyntaxHint(prepared);
            if(reviewJapanese && !live && policy.Id is Scene.Novel or Scene.Auto or Scene.Manga)
                hints+=await Task.Run(()=>JapanesePhraseHints.ForText(prepared,policy.Id,ct),ct).ConfigureAwait(false);
            if(gateway?.Google==true && sourceLang==SourceLanguage.Japanese && language=="zh")
                hints+=" 核对说话人、动作的施受关系、否定范围和时态。根据上下文处理省略的主语，无法确定时保留歧义。按中文自然语序翻译，保持人物称呼和语气一致，不补写情节。只输出译文。";
            string correction="";
            string Payload(bool retry)
            {
                var messages = new List<object> { new { role="system",content=Prompt(language,policy,style,input.Protected,retry,sourceLang,complex)+hints+correction+
                    (retry && conditional.Length>0 ? "用“如果……，就……”明确表达假设，保留推测程度。" : "")+(tags?" 这是英文图像提示词列表。gouache 指水粉，matte painting 指数字绘景，impasto 指厚涂。按视觉艺术语境逐项译成简体中文，保留顺序、数量、逗号、括号、权重、作者标识及占位符。把换行视为排版断行。只返回译后的标签列表。":"")+(multiBubble?" 每行是独立气泡，逐行一一对应，保留拟声词、语气词和标点行，不合并、不编号。":"") } };
                if(language=="zh" && sourceLang==SourceLanguage.Japanese && (policy.Id==Scene.Manga || complex) && previous.Length==0)
                {
                    messages.Add(new { role="user",content="本当に行ってもいいの？" });
                    messages.Add(new { role="assistant",content="真的可以去吗？" });
                    messages.Add(new { role="user",content="間に合ったじゃないか！" });
                    messages.Add(new { role="assistant",content="这不是赶上了吗！" });
                }
                if (language=="ja" && !retry && previous.Length==0)
                {
                    messages.Add(new { role="user", content="今天还要去学校吗？" });
                    messages.Add(new { role="assistant", content="今日も学校に行くの？" });
                    messages.Add(new { role="user", content="他竟然一个人完成了这项任务。" });
                    messages.Add(new { role="assistant", content="まさか彼が一人でこの任務を成し遂げるとは。" });
                }
                if (!retry) foreach (var turn in previous)
                {
                    messages.Add(new { role="user",content=turn.Source });
                    messages.Add(new { role="assistant",content=turn.Target });
                }
                var content=retry && bundled && reviewJapanese && correction.Length>0
                    ?JapaneseFidelity.ClarifyRoles(prepared):prepared;
                if(bundled && reviewJapanese && policy.Id==Scene.Game)
                    content=JapaneseSemantics.ClarifyImperative(content);
                if(sourceLang==SourceLanguage.Japanese && policy.Id==Scene.Game)
                    content=System.Text.RegularExpressions.Regex.Replace(content,@"(?<=[ぁ-ヺ一-鿿])\r?\n(?=[ぁ-ヺ一-鿿])","");

                if(sourceLang==SourceLanguage.Japanese && policy.Id==Scene.Game && !input.Protected)
                    content=System.Text.RegularExpressions.Regex.Replace(content,@"^([ぁ-ゖ])\1{2,}([、，])","$1、$1$2");
                if(specialist)
                {
                    messages.Clear();
                    string target=language switch {"ja"=>"日语","en"=>"英语",_=>"简体中文"};
                    var contextText=(live && !settings.QualitySubtitles) || previous.Length==0 || retry ? "" :
                        string.Join("\n",previous.TakeLast(live?2:previous.Length).Select(t=>t.Source+" → "+t.Target))+"\n\n";
                    string instruction=contextText.Length>0?"参考上文，仅翻译下面的内容为":"将下文翻译为";
                    content=contextText+instruction+target+"，只输出译文，不作解释。"+
                        (retry?"请把人名也译成目标语言。":"")+
                        (input.Protected?"保留所有 ⟦数字⟧ 标记。":"")+"\n\n"+content;
                }
                if(bundled && sourceLang==SourceLanguage.Japanese && Path.GetFileName(model).Contains("GalTransl",StringComparison.OrdinalIgnoreCase))
                {
                    messages.Clear();
                    messages.Add(new {role="system",content="你是视觉小说日译中翻译助手。保留人称、否定、换行及 ⟦数字⟧ 标记，只输出简体中文译文。"});
                    if(!retry)foreach(var turn in previous)
                    {
                        messages.Add(new {role="user",content=turn.Source});
                        messages.Add(new {role="assistant",content=turn.Target});
                    }
                    content="结合历史剧情和上下文，将下面的文本从日文翻译成简体中文：\n"+content;
                }
                if(!string.IsNullOrWhiteSpace(settings.TranslationInstruction))
                    content=settings.TranslationInstruction.Trim()+"\n"+content;
                messages.Add(new { role="user",content });
                if(cloud)return gateway!.Payload(model,messages,policy.MaxTokens,live);
                return JsonSerializer.Serialize(new { model=bundled ? "ether":model,temperature=Math.Clamp(settings.SamplingTemperature,0,1),top_p=Math.Clamp(settings.SamplingTopP,0.05,1),
                    max_tokens=policy.MaxTokens,stream=bundled,messages });
            }

            string json=Payload(false);
            string key=(bundled ? $"{model}:{File.GetLastWriteTimeUtc(model).Ticks}" : endpoint!.AbsoluteUri)
                + (reviewJapanese || (input.Protected && sourceLang==SourceLanguage.Japanese)?"\n32/":"\n23/")+language+"\n"+trimmed+"\n"+settings.Glossary+"\n"+json;
            var store=StorageManager.Current;
            var cacheEpoch=store.ClearEpoch;
            if (!force && settings.CacheTranslations && !settings.PrivacyMode)
            {
                var hit = await Task.Run(() => store.ReadTranslation(key,settings),ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(hit) && !ct.IsCancellationRequested)
                {
                    if (remember && !settings.PrivacyMode && settings.UseContext && !(cloud && input.Protected)) context!.Commit(epoch,trimmed,hit);
                    return hit;
                }
            }
            ct.ThrowIfCancellationRequested();
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
            if(!cloud)deadline.CancelAfter(TimeSpan.FromSeconds(bundled?180:30));
            string? unverified = null;
            for (int attempt=0;attempt<(cloud?1:2);attempt++)
            {
                if (attempt!=0) json=Payload(true);
                string? result;
                if(cloud)
                {
                    if(!gateway!.Matches(settings))return null;
                    result=await gateway!.Send(endpoint!,json,live,deadline.Token,CloudGateway.DailyLimit(settings)).ConfigureAwait(false);
                }
                else if (bundled)
                    result=await LocalEngine.UseAsync(settings,policy.Id,model,(url,auth,token) =>
                        Send(url,auth,json,input.Protected || checkIntervals || multiBubble || reviewJapanese || (live && (specialist || settings.QualitySubtitles)) ? null : progress,token),deadline.Token,monitoring:live,stage:stage).ConfigureAwait(false);
                else
                {
                    if (settings.PrivacyMode) return null;
                    result=await Send(endpoint!,null,json,null,deadline.Token).ConfigureAwait(false);
                }
                if (ct.IsCancellationRequested || (!bundled && settings.PrivacyMode)) return null;
                if (string.IsNullOrWhiteSpace(result))continue;
                if(sourceLang==SourceLanguage.Japanese && language=="zh" && result.Any(c=>c is >= '가' and <= '힣')
                    && !trimmed.Any(c=>c is >= '가' and <= '힣'))continue;
                if(WrongLanguage(result,language) && !(attempt==1 && sourceLang==SourceLanguage.Japanese &&
                    language=="zh" && result.Count(c=>c is >= '一' and <= '鿿')>=5 &&
                    System.Text.RegularExpressions.Regex.IsMatch(result,@"^[^ぁ-ゖ]*[ァ-ヺ]{2,}[^ぁ-ゖ]*$") &&
                    !System.Text.RegularExpressions.Regex.Matches(result,@"[ァ-ヺー]{2,}").Any(m=>!trimmed.Contains(m.Value))))continue;
                if(multiBubble && !CompleteBubbles(trimmed,result))
                {
                    if(attempt==0)continue;
                    var lines=trimmed.Split('\n',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
                    if(lines.Length>36)return null;
                    var output=new List<string>();
                    foreach(string bubble in lines)
                    {
                        deadline.Token.ThrowIfCancellationRequested();
                        var part=await TranslateCore(attemptState,bubble,sourceLang,zhTarget,settings,deadline.Token,policy.Id,live:live,force:force,route:route,gateway:gateway,stage:stage).ConfigureAwait(false);
                        if(string.IsNullOrWhiteSpace(part))return null;
                        output.Add(part.ReplaceLineEndings(" "));
                    }
                    result=string.Join("\n",output);
                    if(!CompleteBubbles(trimmed,result))return null;
                }
                if(live && language=="zh" && UnreliableCaption(trimmed,result))
                {
                    if(attempt==0)continue;
                    attemptState.Error="字幕可能不完整，已保留词典预览";
                    return null;
                }
                // A protected placeholder disables grammar inference, but
                // independent quantities and directions are still comparable
                // before restoring URLs, variables or translated names.
                if(input.Protected && sourceLang==SourceLanguage.Japanese && language=="zh" &&
                   JapaneseFidelity.CheckObjective(prepared,result) is {Length:>0} mismatch)
                {
                    correction=mismatch;
                    attemptState.Error="原文与译文不符 · "+mismatch;
                    continue;
                }
                try { result=input.Restore(result); }
                catch (InvalidDataException) when (attempt==0) { continue; }
                if(checkIntervals && !KeepsIntervals(trimmed,result))continue;
                if(reviewJapanese && JapaneseFidelity.ReviewReason(prepared,result) is {Length:>0} reason)
                {
                    // A local retry receives the actual failed check, never a model-generated instruction.
                    correction=reason;
                    attemptState.Error="译文待核对 · "+reason;
                    unverified=result;
                    continue;
                }
                if(ct.IsCancellationRequested)return null;
                if (remember && !settings.PrivacyMode && settings.UseContext && !(cloud && input.Protected)) context!.Commit(epoch,trimmed,result);
                store.SaveTranslation(key,result,settings,cacheEpoch);
                return result;
            }
            if (!cloud && unverified != null)
            {
                attemptState.Review="待核对 · "+correction;
                return unverified;
            }
            attemptState.Error??="译文未通过语言或数值校验，已保留词典结果";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
        catch (HttpRequestException ex) when (!cloud && !bundled)
        {
            attemptState.Error = ex.StatusCode switch
            {
                System.Net.HttpStatusCode.NotFound => "本机接口未找到，请检查地址和模型 ID",
                System.Net.HttpStatusCode.TooManyRequests => "本机服务繁忙，请稍后重试",
                null => "无法连接本机服务，请检查服务是否启动",
                _ => $"本机服务暂不可用（{(int)ex.StatusCode.Value}）"
            };
        }
        catch (OperationCanceledException) when (!cloud && !bundled)
        {
            attemptState.Error = "本机服务响应超时";
        }
        catch (Exception ex) when (!cloud && !bundled && ex is JsonException or InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException)
        {
            attemptState.Error = "本机返回格式不符，请检查接口和模型 ID";
        }
        catch (Exception ex)
        {
            attemptState.Error = ex is IOException or InvalidDataException ? ex.Message : "模型暂时不可用，请重试";
        }
        return null;
    }

    private static async Task<string?> Send(Uri endpoint,string? auth,string json,IProgress<string>? progress,CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,endpoint)
        { Content = new StringContent(json,Encoding.UTF8,"application/json") };
        if (auth != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",auth);
        using var response = await SharedClient.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        if (auth==null)
        {
            using var doc = await JsonDocument.ParseAsync(body,cancellationToken:ct).ConfigureAwait(false);
            return doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString()?.Trim();
        }
        using var reader = new StreamReader(body);
        var buffer = new StringBuilder();
        long last = 0;
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith("data:",StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data == "[DONE]") return buffer.ToString().Trim();
            using var chunk = JsonDocument.Parse(data);
            var choice = chunk.RootElement.GetProperty("choices")[0];
            if (choice.TryGetProperty("finish_reason",out var reason) && reason.GetString()=="length")
                throw new IOException("译文超出长度限制，请缩短段落");
            if (!choice.GetProperty("delta").TryGetProperty("content",out var piece)) continue;
            buffer.Append(piece.GetString());
            if (Environment.TickCount64-last > 50)
            {
                progress?.Report(buffer.ToString().TrimStart());
                last = Environment.TickCount64;
            }
        }
        throw new IOException("模型响应中断");
    }
}
