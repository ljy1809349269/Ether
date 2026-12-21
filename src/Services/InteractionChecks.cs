using System.IO;
using System.Text.Json;
using Ether.Models;

namespace Ether.Services;

// Runs without dictionaries, model files, system-wide hotkeys or network I/O.
// The shipped self-test runs these checks before hardware-dependent tests.
internal static class InteractionChecks
{
    internal static void CheckReader(OfflineDictionaryService dict)
    {
        foreach(var (phrase,end,target) in new[]{
            ("行きます。","東京",ChineseTargetLanguage.Japanese),
            ("book. ","lastword",ChineseTargetLanguage.Japanese),
            ("你好。","中国",ChineseTargetLanguage.English),
            ("你好。","中国",ChineseTargetLanguage.Japanese)})
        {
            string body=string.Concat(Enumerable.Repeat(phrase,55))+end;
            var page=ReadingDocument.Prepare(body,false).Pages.Single();
            var shortResult=dict.Translate(body,target);
            var full=dict.TranslatePage(page,target,Scene.Novel,CancellationToken.None);
            if(!shortResult.IsTruncated || full.IsTruncated || full.Tokens.Count<=OfflineDictionaryService.MaxInteractiveTokens ||
               !string.Concat(full.Tokens.Select(t=>t.Surface)).EndsWith(end,StringComparison.Ordinal))
                throw new InvalidOperationException($"阅读页末丢失 {end} · {full.Tokens.Count} / {shortResult.Tokens.Count}");
            try
            {
                dict.TranslatePage(page,target,Scene.Novel,new CancellationToken(true));
                throw new InvalidOperationException("取消分词失败");
            }
            catch(OperationCanceledException){}
        }
        Console.WriteLine("Full page, interactive cap and cancelled dictionary work OK (4 directions)");
    }

    private static void CheckStorage()
    {
        var history=new HistoryItem{Source=SourceLanguage.Chinese,SourceText="日本",Target=ChineseTargetLanguage.Japanese};
        if(!history.Matches("日本",SourceLanguage.Chinese,ChineseTargetLanguage.Japanese) ||
            history.Matches("日本",SourceLanguage.Chinese,ChineseTargetLanguage.English) ||
            history.Matches("日本",SourceLanguage.Japanese,ChineseTargetLanguage.Japanese))
            throw new InvalidOperationException("历史翻译方向混用");
        string root=Path.Combine(Path.GetTempPath(),"Ether-check-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string vocab=Path.Combine(root,"vocab.json"),settings=Path.Combine(root,"settings.json");
        string progress=Path.Combine(root,"reading.json");
        var storage=new StorageManager(root);
        try
        {
            var words=new VocabStorageService(vocab);
            var prefs=new SettingsStorageService(settings);
            var cfg=new AppSettings{SaveHistory=true};
            foreach(string broken in new[]{"null","{","[null]"})
            {
                foreach(string file in new[]{vocab,settings,storage.HistoryPath,progress})File.WriteAllText(file,broken);
                words.Load();
                try {words.Save([]);throw new InvalidOperationException("生词保护失败");}
                catch(IOException){}
                if(!prefs.Load().PrivacyMode || prefs.TrySave(cfg))throw new InvalidOperationException("设置保护失败");
                try {storage.LoadHistory(cfg);throw new InvalidOperationException("历史保护失败");}
                catch(JsonException){}
                try {new ReadingProgress(root).Save("test",new(),false);throw new InvalidOperationException("进度保护失败");}
                catch(JsonException){}
                if(new[]{vocab,settings,storage.HistoryPath,progress}.Any(file=>File.ReadAllText(file)!=broken))
                    throw new InvalidOperationException("损坏数据被覆盖");
            }
            File.WriteAllText(vocab,"[]");
            words.Load();
            words.Save([new VocabItem{Headword="空"}]);
            if(words.Load().Single().Headword!="空")throw new InvalidOperationException("生词恢复失败");
            File.WriteAllText(settings,"{\"HistoryDays\":2147483647}");
            if(prefs.Load().HistoryDays!=365)throw new InvalidOperationException("历史天数越界");
            var delayed=prefs.SaveSoonAsync(cfg);
            cfg.ReadingSize=19;
            if(!prefs.TrySave(cfg))throw new InvalidOperationException("设置保存失败");
            delayed.GetAwaiter().GetResult();
            if(prefs.Load().ReadingSize!=19)throw new InvalidOperationException("过时写入覆盖新设置");
            Console.WriteLine("Profile corruption guards, recovery, save ordering and history directions OK");
        }
        finally
        {
            foreach(string file in new[]{vocab,settings,storage.HistoryPath,progress})File.Delete(file);
            Directory.Delete(root);
        }
    }

    private static void CheckPassages()
    {
        const string passage="今日は大雨です。「僕は歩くよ。」そして、町へ向かった。朝になっても雨は止まなかった。";
        var pages=ReadingDocument.Split(passage,16);
        var parts=LocalLlmService.Segments(passage,16,true).ToList();
        if(string.Concat(pages.Select(x=>x.Body))!=passage || !parts.SequenceEqual(pages.Select(x=>x.Body)) ||
            parts.Any(x=>x.StartsWith('」') || x.Length>16))
            throw new InvalidOperationException("引号跨页");
        for(int i=0;i<=36;i++)
        {
            string value=new string('空',i)+"🌙"+new string('夜',35);
            var split=ReadingDocument.Split(value,16);
            if(string.Concat(split.Select(x=>x.Body))!=value || split.Any(x=>char.IsHighSurrogate(x.Body[^1])))
                throw new InvalidOperationException("跨页 Unicode");
        }
        var ctx=new TranslationContext();
        var turn=ctx.Begin("story","start",Scene.Novel,true);
        ctx.Commit(turn.Epoch,new string('甲',740)+"。次の朝。",new string('乙',600)+"。第二天早上。");
        var previous=ctx.Begin("story","continue",Scene.Novel,true).Previous;
        if(previous is not [{Source:"次の朝。",Target:"第二天早上。"}] ||
            ctx.Begin("story","private",Scene.Novel,false).Previous.Length!=0)
            throw new InvalidOperationException("长文上下文");
        const string subject="姉が黙ったのは、僕が嫌いだからじゃない。私が先に話したからだ。";
        if(!JapaneseFidelity.NeedsReview(subject,"姐姐沉默并不是因为我讨厌她。是因为我先说话了。") ||
            JapaneseFidelity.NeedsReview(subject,"姐姐沉默并不是因为她讨厌我。是因为我先说话了。") ||
            !JapaneseFidelity.ClarifyRoles(subject).EndsWith("。私が先に話したからだ。",StringComparison.Ordinal) ||
            JapaneseFidelity.ClarifyRoles("私が嫌いなのは雨だ。")!="私が嫌いなのは雨だ。" ||
            JapaneseFidelity.NeedsReview("約束を守ることすらできなかった。","连遵守约定都做不到。"))
            throw new InvalidOperationException("日语角色关系或否定判断");
        if(JapaneseFidelity.NeedsReview("父を一人にできなかったので、姉は残った。","因为无法把父亲独自留下，姐姐留了下来。"))
            throw new InvalidOperationException("角色判断跨越分句");
        const string duration="彼はしばらくドアを開けなかった。";
        if(!JapaneseFidelity.NeedsReview(duration,"他没开门太久。") ||
           JapaneseFidelity.NeedsReview(duration,"过了好一会儿，他也没开门。") ||
           JapaneseFidelity.NeedsReview("彼は長く待たなかった。","他没等太久。"))
            throw new InvalidOperationException("时间与否定范围");
        Console.WriteLine("Novel boundaries, paired context, roles and negation OK");
    }

    private static void CheckDialogueReview()
    {
        foreach(var (source,correct,wrong) in new[]{
            ("誠に申し訳ございません。","真的很抱歉。","我非常高兴。"),
            ("行くしかありません。","只好去了。","可以随意行动。"),
            ("ここには宝箱があるな。","这里有个宝箱啊。",""),
            ("あそこに明かりが見えるな。","能看见那边的亮光。",""),
            ("風の音がするな。","听到风声了。",""),
            ("何か忘れた気がするな。","总觉得忘了什么。",""),
            ("二人なら仲間になれるな。","两个人就能成为同伴了。",""),
            ("一人で行動するな。","不要单独行动。","自己行动吧。"),
            ("雪が降るかもしれません。","也许会下雪。","肯定会下雪。"),
            ("明日は来ないかもしれません。","明天可能不来。","明天可能会来。"),
            ("ここでしか買えません。","只能在这里买。","哪里都能买。"),
            ("しかし彼は来ません。","可是他不来。","可他只会来一次。"),
            ("誰か居ませんか？","有人吗？","这里很安全。"),
            ("一緒に帰りませんか？","一起回去好吗？","马上回家！"),
            ("誰もいません。","没有人。","有人。"),
            ("ほかに何かありませんか？","还有别的什么吗？","有。"),
            ("雨が降ってるな。","下雨了啊。",""),
            ("まだ生きてるな。","还活着啊。",""),
            ("命を捨てるな！","别放弃生命。","放弃生命。"),
            ("今は止まるな！","现在别停！","马上停下。"),
            ("隠れているなよ！","不要躲着！","藏起来。"),
            ("守衛はどこだ？","守卫在哪儿？","守卫是谁？"),
            ("木の下に隠れるな！","别躲在树下！","藏到树下！"),
            ("鍵はありません。","没找到钥匙。","有钥匙。"),
            ("あの子を見かけませんでした。","我没见到那孩子。","我看见那孩子了。")})
            if(JapaneseFidelity.NeedsReview(source,correct) ||
               (wrong.Length!=0 && !JapaneseFidelity.NeedsReview(source,wrong)))
                throw new InvalidOperationException("语气和否定检查 "+source);
        const string battle="エルフとオークが戦っている。", custom="zh:エルフ=森之民";
        var terms=new TranslationText(battle,JapaneseGameDialogue.Glossary(battle,""),"zh");
        if(terms.Text!="⟦0⟧と⟦1⟧が戦っている。" || terms.Restore("⟦1⟧和⟦0⟧正在交战。")!="兽人和精灵正在交战。" ||
           JapaneseGameDialogue.Glossary(battle,custom)!=custom ||
           JapaneseGameDialogue.Glossary(battle,"","精灵与兽人正在战斗。")!="" ||
           JapaneseGameDialogue.Glossary("敵のオークション会場に入る。","")!="" ||
           JapaneseGameDialogue.Glossary("敵のオークの木を切る。","")!="" ||
           !new TranslationText("彼に{item}を渡す。","","zh").HasReserved ||
           JapaneseGameDialogue.Prepare("警察は犯人を川岸で泳がせてくれた。")!="警察は犯人を川岸で泳がせてくれた。" ||
           !JapaneseGameDialogue.Prepare("市民の救出応援のために来た。").Contains("救出を手伝う") ||
           JapaneseGameDialogue.SplitForRetry("「待て！行くな！」")!=null ||
           JapaneseGameDialogue.SplitForRetry("出発だ！ 橋を渡れ。")!="出発だ！\n橋を渡れ。")
            throw new InvalidOperationException("游戏术语、分句或语义保护失败");
        foreach(var invalid in new[]{"⟦0⟧和⟦0⟧","⟦0⟧","⟦1⟧和⟦2⟧"})
        {
            try { terms.Restore(invalid); }
            catch(InvalidDataException){continue;}
            throw new InvalidOperationException("损坏的术语标记未被拦截");
        }
        Console.WriteLine("Dialogue polarity, compound nouns, glossary integrity and retry boundaries OK");
    }

    private static void CheckGameCaptions()
    {
        static CaptionDecision Classify(string a,string b,int gap=0,string? pending=null)=>
            SubtitleText.Classify(b,a,pending,gap,false,true,true,true);
        const string line="石橋を渡って！";
        if(SubtitleText.FilterGameRows("HP 90/100\n"+line)!=line ||
            SubtitleText.FilterGameRows("HP 80/100 MP 20/50")!="" ||
            SubtitleText.FilterGameRows("100/100")!="" ||
            SubtitleText.FilterGameRows("12/24\n"+line)!="12/24\n"+line ||
            SubtitleText.FilterGameRows("07/31"+line)!="07/31"+line ||
            SubtitleText.Normalize("残り1０人",OcrLanguageMode.JapaneseEnglish)!="残り10人" ||
            OfflineOcrService.CanCorrectGameLine("10:25まで待て") ||
            OfflineOcrService.CanCorrectGameLine("残り15秒") ||
            !OfflineOcrService.CanCorrectGameLine("あ1う") ||
            new TranslationText("07/31に会おう","", "zh").Protected ||
            !new TranslationText("open /var/log/app","", "zh").Protected)
            throw new InvalidOperationException("字幕数值和状态栏");
        if(Classify(line,line)!=CaptionDecision.Ignore || Classify(line,line,1)!=CaptionDecision.Ignore ||
            Classify(line,line,2)!=CaptionDecision.Accept ||
            Classify("入り口は東だ！","入り口は西だ！")!=CaptionDecision.Accept ||
            Classify("残り20秒です。","残り10秒です。")!=CaptionDecision.Accept ||
            Classify("森の中で待って","森の中で持って")!=CaptionDecision.Confirm ||
            Classify("森の中で待って","森の中で持って",0,"森の中で持って")!=CaptionDecision.Confirmed ||
            LocalLlmService.CompleteBubbles("待って！\nどこに行く？","等一下！"))
            throw new InvalidOperationException("字幕确认或气泡漏译");
        Console.WriteLine("Caption gap, single-frame change, HUD, counters and OCR routing OK");
    }

    private static void CheckFollowWindow()
    {
        var anchor=new ScreenCaptureService.MonitorTarget(1,1,123,720,new(123,720,1600,180),1920,1080);
        if(anchor.Project(-1920,45,960,540)!=new PhysicalRect(-1858,405,800,90) ||
            anchor.Project(0,0,0,0)!=null)throw new InvalidOperationException("Window anchor scaling");
        for(int i=0;i<1000;i++)
        {
            int width=400+i*23%3107,height=240+i*19%1901,left=-3100+i*5,top=i-600;
            var rect=anchor.Project(left,top,width,height);
            if(rect==null || rect.X<left || rect.Y<top || rect.X+rect.Width>left+width ||
                rect.Y+rect.Height>top+height || anchor.Project(0,0,1920,1080)!=anchor.Selection)
                throw new InvalidOperationException("Window anchor drift");
        }
        Console.WriteLine("Window-relative capture and resize OK: 1000 cases");
    }

    private static void CheckJapaneseSemantics()
    {
        foreach(var (source,good,bad) in new[]{
            ("百二十秒以内に戻れ。","两分钟内回来。","20秒内回来。"),
            ("あと一分半だ。","还剩90秒。","还有半分钟。"),
            ("あと０.５秒だ。","还剩半秒。","还剩5秒。"),
            ("西の道を進め。","沿西边的路走。","沿东边的路走。"),
            ("薬を二つだけ取れ。","拿两份药就行。","只拿三份药。"),
            ("払う必要はありません。","免费。","你必须付钱。"),
            ("僕は彼に本を貸してもらった。","他借了本书给我。","我把书借给了他。"),
            ("彼を置いて逃げるわけにはいかない。","我不能丢下他逃走。","我不能逃离他。"),
            ("まだ荷物は届いていない。","包裹还没到。","包裹已经到了。"),
            ("気にしなくてもかまいません。","放心就好。","必须在意。")})
            if(JapaneseFidelity.NeedsReview(source,good) || !JapaneseFidelity.NeedsReview(source,bad))
                throw new InvalidOperationException("日语语义回归 "+source);
        if(JapaneseFidelity.NeedsReview("忘れないでください。","请记住。") ||
           JapaneseFidelity.NeedsReview("一分二十秒待て。","等80秒。") ||
           JapaneseFidelity.NeedsReview("食料は十分ある。","食物很充足。") ||
           JapaneseFidelity.SyntaxHint("駅に来てもらった。").Contains("「駅」") ||
           JapaneseSemantics.ClarifyImperative("声を出さずに、進んだ。")!="声を出さずに、進んだ。" ||
           JapaneseSemantics.ClarifyImperative("道具を使わずに、登れ！")!="道具を使わないでください。登れ！")
            throw new InvalidOperationException("日语结构误判");
        Console.WriteLine("Japanese roles, paired commands, duration conversion and optional actions OK");
    }

    private static void CheckCaptionCache()
    {
        var context=new TranslationContext();
        var epoch=context.Caption("0","",0,false).Epoch;
        for(int i=0;i<65;i++)context.RememberCaption(epoch,i.ToString(),"字幕");
        if(context.Caption("0","",0,false).Hit!=null || context.Caption("1","",0,false).Hit!="字幕")
            throw new InvalidOperationException("字幕缓存容量异常");
        var retry=context.Caption("1","",0,true);
        context.RememberCaption(epoch,"1","过期");
        if(retry.Hit!=null || !string.IsNullOrEmpty(context.Caption("1","",0,false).Hit))
            throw new InvalidOperationException("刷新后复用了旧字幕");
        context.RememberCaption(retry.Epoch,"1","刷新");
        if(context.Caption("1","术语",0,false).Hit!=null)throw new InvalidOperationException("术语变更未清空缓存");
        context.RememberCaption(context.Caption("1","术语",0,false).Epoch,"1","更新");
        if(context.Caption("1","术语",1,false).Hit!=null)throw new InvalidOperationException("清理后复用了旧字幕");
        context.RememberCaption(context.Caption("1","术语",1,false).Epoch,"1","更新");
        context.Clear();
        if(context.Caption("1","术语",1,false).Hit!=null)throw new InvalidOperationException("缓存跨会话");
    }

    internal static void Run()
    {
        var prose=string.Concat(Enumerable.Repeat("いつもの道を歩いていた。",26));
        var chinese=string.Concat(Enumerable.Repeat("走在熟悉的路上。",26));
        var longNote=ScenePolicy.ReviewNote(SourceLanguage.Japanese,prose+"残りは45秒です。",chinese+"还剩54秒。");
        if(longNote.Length==0 || ScenePolicy.ReviewNote(SourceLanguage.Japanese,prose+"残りは45秒です。",chinese+"还剩45秒。").Length!=0)
            throw new InvalidOperationException("长段落时间核对失败");
        var item=new HistoryItem{Review=longNote,Source=SourceLanguage.Japanese};
        var restored=System.Text.Json.JsonSerializer.Deserialize<HistoryItem>(System.Text.Json.JsonSerializer.Serialize(item));
        if(restored?.Review!=longNote || !restored.SourceLabel.Contains("待核对"))throw new InvalidOperationException("历史复核标记丢失");
        var diagnostic=Task.Run(DiagnosticSummary.CreateAsync).GetAwaiter().GetResult();
        if(!diagnostic.Contains("离线词典") || diagnostic.Contains(AppPaths.DataDir) || diagnostic.Contains("://"))
            throw new InvalidOperationException("诊断摘要检查失败");
        if(JapaneseFidelity.PrepareNarrative("仕事をしてゐました。切手を買つた。")!="仕事をしていました。切手を買った。" ||
           JapaneseFidelity.PrepareNarrative("夏になった。")!="夏になった。" ||
           OfflineOcrService.RepairKana("窓ロにセ-ター")!="窓口にセーター")
            throw new InvalidOperationException("Kana normalization");
        if(JapaneseFidelity.CheckObjective("代金は五千円です。","价格是五千美元。").Length==0 ||
           JapaneseFidelity.CheckObjective("代金は五千円です。","价格是五千日元。").Length!=0)
            throw new InvalidOperationException("货币单位复核");
        if(!OfflineOcrService.IsMangaPage(800,1100,OcrLayoutMode.VerticalManga,true) ||
           OfflineOcrService.IsMangaPage(800,1100,OcrLayoutMode.Horizontal,true) ||
           OfflineOcrService.IsMangaPage(800,1100,OcrLayoutMode.VerticalManga,false) ||
           OfflineOcrService.IsMangaPage(220,510,OcrLayoutMode.VerticalManga,true))
            throw new InvalidOperationException("整页与气泡路由");
        if(!JapaneseFidelity.NeedsReview("開演まであと七分だ。","开场之后只剩七分钟。") ||
           JapaneseFidelity.NeedsReview("開演まであと七分だ。","距离开场还有七分钟。") ||
           !JapaneseFidelity.NeedsReview("昨日貸した傘を返して。","把昨天借给我的伞还给我。") ||
           JapaneseFidelity.NeedsReview("昨日貸した傘を返して。","把昨天借出去的伞还给我。"))
            throw new InvalidOperationException("Countdown or loan direction");
        if(JapaneseFidelity.ClarifyRoles("昨日貸した工具を返して。")!="昨日私が貸した工具を返して。" ||
           JapaneseFidelity.ClarifyRoles("兄が貸した工具を返して。")!="兄が貸した工具を返して。")
            throw new InvalidOperationException("借贷方向重试边界");
        CheckFollowWindow();
        CheckPassages();
        var panels=MangaPage.Group([new(10,0,44,790),new(180,45,210,200),new(680,420,710,630)],800,1000);
        if(panels.Count!=2 || panels[0].Left!=180 ||
            JapaneseGameDialogue.Prepare("先に帰って、私はここで待つ。")!="先に帰ってください。私はここで待つ。" ||
            JapaneseGameDialogue.Prepare("彼は先に帰って、私はここで待つ。")!="彼は先に帰って、私はここで待つ。")
            throw new InvalidOperationException("Dialogue subjects or panel reading order");
        CheckGameCaptions();
        CheckDialogueReview();
        CheckJapaneseSemantics();
        CheckCaptionCache();
        if(OfflineModules.Groups.SelectMany(g=>g.Files).Count()<1 || !ModelRouter.Files.Contains("config.json"))
            throw new InvalidOperationException("资源清单缺失");
        foreach(var (source,good,bad) in new[]{
            ("右に曲がってください。","请右转。","请左转。"),
            ("門を開けてはいけない。","不要开门。","把门打开。"),
            ("あと１２秒だ。","还剩十二秒。","还有二秒。"),
            ("敵は2人いる。","有两名敌人。","敌人有十二人。"),
            ("あと3ターン待て。","再等三个回合。","再等五个回合。")})
            if(JapaneseFidelity.CheckObjective(source,good)!="" || JapaneseFidelity.CheckObjective(source,bad)=="")
                throw new InvalidOperationException("日文指令保真校验 "+source);
        if(JapaneseFidelity.NeedsReview("扉が開いているな。","门开着啊。") ||
           JapaneseFidelity.NeedsReview("出発しなければなりません。","我们必须出发。") ||
           JapaneseFidelity.NeedsReview("もう行かなくてはいけない。","我必须走了。") ||
           JapaneseFidelity.NeedsReview("今すぐ逃げなくちゃダメ。","现在必须逃跑。") ||
           !JapaneseFidelity.NeedsReview("行かなくてはならない。","不用去。") ||
           JapaneseFidelity.NeedsReview("本当に静かですな。","这里可真安静啊。") ||
           JapaneseFidelity.NeedsReview("写真を撮っていただけませんか？","能帮我拍张照吗？") ||
           !JapaneseFidelity.NeedsReview("写真を撮ってくれません。","他会给我拍照。") ||
           !JapaneseFidelity.NeedsReview("走るな！","快跑！") ||
           !JapaneseFidelity.NeedsReview("出発しなければなりません。","不用出发。"))
            throw new InvalidOperationException("日语语气或义务校验失败");
        Console.WriteLine("Game directions, counters, obligations and prohibitions OK");
        CheckStorage();
        foreach(var (key,source,target,ocr) in new[]{
            ("auto",SourceLanguage.Japanese,ChineseTargetLanguage.Japanese,OcrLanguageMode.JapaneseEnglish),
            ("ja",SourceLanguage.Japanese,ChineseTargetLanguage.Japanese,OcrLanguageMode.JapaneseEnglish),
            ("en",SourceLanguage.English,ChineseTargetLanguage.Japanese,OcrLanguageMode.JapaneseEnglish),
            ("zh-ja",SourceLanguage.Chinese,ChineseTargetLanguage.Japanese,OcrLanguageMode.ChineseEnglish),
            ("zh-en",SourceLanguage.Chinese,ChineseTargetLanguage.English,OcrLanguageMode.ChineseEnglish)})
        {
            var cfg=new AppSettings{SubtitleDirection=key,DefaultZhTarget=ChineseTargetLanguage.English};
            if(SubtitleDirection.Source(cfg,"東京")!=source || SubtitleDirection.Target(cfg)!=target ||
               SubtitleDirection.Ocr(cfg)!=ocr)throw new InvalidOperationException("字幕方向 "+key);
        }
        foreach(string key in new[]{"Alt+S","Alt+Shift+5","F5","Shift+F8","Alt+R","Enter","Esc","PgDn","PgUp","Alt+Up","Alt+Q","Alt+M"})
            if(Shortcut.Parse(key).ToString()!=key)throw new InvalidOperationException("快捷键 "+key);
        foreach(string key in new[]{"Ctrl+C","Ctrl+Alt+Shift+5","Ctrl+F8","Ctrl+R","Alt+F4","A","F12","Shift+T","Win+L","Ctrl+0"})
            if(Shortcut.Parse(key)!=default)throw new InvalidOperationException("保留键 "+key);
        var migrated=new AppSettings{Shortcuts=new(){["read"]="Ctrl+R",["snip"]="Alt+O",["monitor"]=""}};
        var keys=EtherShortcuts.Normalize(migrated);
        if(keys["read"].ToString()!="Alt+R" || keys["open"]!=default || keys["monitor"]!=default ||
            keys["snip"].ToString()!="Alt+O" || EtherShortcuts.Overlap("leaveFocus","minimize") ||
            !EtherShortcuts.Overlap("retry","submit"))throw new InvalidOperationException("快捷键迁移与冲突检查失败");
        var defaults=EtherShortcuts.Normalize(new AppSettings());
        foreach(var a in EtherShortcuts.Actions)
            if(defaults[a.Id].ToString()!=a.Default || !defaults[a.Id].Supported(a.Global))
                throw new InvalidOperationException("默认快捷键 "+a.Id);
        Console.WriteLine($"Shortcut validation OK: {defaults.Count}");
        CheckDisplayAndReading();
        if(new AppSettings().CaptionTrigger!=SubtitleTrigger.Realtime ||
           SubtitleTriggerPolicy.CanRun(SubtitleTrigger.Manual,false) ||
           !SubtitleTriggerPolicy.CanRun(SubtitleTrigger.Manual,true) ||
           !SubtitleTriggerPolicy.WaitAsync(SubtitleTrigger.Stable,true,default).IsCompletedSuccessfully ||
           !SubtitleTriggerPolicy.WaitAsync(SubtitleTrigger.Realtime,false,default).IsCompletedSuccessfully)
            throw new InvalidOperationException("Subtitle triggers");
        using(var cancel=new CancellationTokenSource())
        {
            var wait=SubtitleTriggerPolicy.WaitAsync(SubtitleTrigger.Stable,false,cancel.Token);
            if(wait.IsCompleted)throw new InvalidOperationException("Stable caption dispatched too early");
            cancel.Cancel();
            if(!wait.IsCanceled)throw new InvalidOperationException("Stale caption was not canceled");
        }
        Console.WriteLine("Subtitle directions and trigger modes OK");
        Task.Run(async ()=>{
            using var pipeline=new SubtitlePipeline<string>();
            var received=new List<string>();
            var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task Process(string item,bool manual,CancellationToken token){
                received.Add(item);
                if(item=="first")await ready.Task.WaitAsync(token);
            }
            var pending=pipeline.OfferAsync("first",false,Process);
            await pipeline.OfferAsync("during",false,(frame,manual,token)=>Process(frame+"-vertical",manual,token));
            await pipeline.OfferAsync("after",false,Process);
            ready.SetResult();
            await pending;
            if(string.Join(",",received)!="first,during-vertical,after")throw new InvalidOperationException("Overlay backlog");
            received.Clear();
            ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
            var oldInput=pipeline.Session;
            var oldLine=pipeline.NextLine();
            async Task DelayedOcr(string item,bool manual,CancellationToken token)
            {
                received.Add(item);
                await ready.Task;
                token.ThrowIfCancellationRequested();
            }
            var busy=pipeline.OfferAsync("first",false,DelayedOcr);
            await pipeline.OfferAsync("stale",true,DelayedOcr);
            pipeline.ResetInput();
            await pipeline.OfferAsync("new",false,DelayedOcr);
            ready.SetResult();
            await busy.WaitAsync(TimeSpan.FromSeconds(2));
            if(!oldInput.IsCancellationRequested || !oldLine.IsCancellationRequested ||
                pipeline.Session.IsCancellationRequested || pipeline.Recognizing ||
                string.Join(",",received)!="first,new" || !SubtitleText.HasStop("Good morning.") ||
                SubtitleText.HasStop("3."))
                throw new InvalidOperationException("Switching subtitle direction");
            Console.WriteLine("  Subtitle direction reset and pending OCR cancellation OK");
            using var images=new SubtitlePipeline<CapturedScreenFrame>();
            var pixels=new byte[2048*1025*4];
            CapturedScreenFrame Image(byte id)=>new(2048,1025,pixels,[id]);
            var entered=new List<(byte Id,bool Forced)>();
            var resume=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task Capture(CapturedScreenFrame frame,bool forced,CancellationToken ct)
            {
                entered.Add((frame.Signature[0],forced));
                return resume.Task;
            }
            var firstFrame=images.OfferAsync(Image(1),false,Capture);
            await images.OfferAsync(Image(2),true,Capture);
            for(byte i=3;i<=30;i++)await images.OfferAsync(Image(i),false,Capture);
            resume.SetResult();
            await firstFrame.WaitAsync(TimeSpan.FromSeconds(2));
            if(!entered.SequenceEqual(new (byte,bool)[]{(1,false),(2,true),(30,false)}))
                throw new InvalidOperationException("Manual capture lost behind large frames");
            Console.WriteLine("  Large-frame burst preserves manual capture and latest frame OK");
        }).GetAwaiter().GetResult();
        using var captions=new SubtitleSession();
        var settings=new AppSettings{CaptionTrigger=SubtitleTrigger.Manual,SubtitleDirection="en"};
        var pending=new CaptionRequest(captions,"Stop!",settings,Scene.Game,false);
        var explicitRequest=new CaptionRequest(captions,"Stop!",settings,Scene.Game,true);
        settings.CaptionTrigger=SubtitleTrigger.Stable;
        settings.SubtitleDirection="ja";
        if(pending.CanRun || pending.Hint!=SourceLanguage.English || !explicitRequest.CanRun ||
            !explicitRequest.WaitAsync(default).IsCompletedSuccessfully)
            throw new InvalidOperationException("Caption settings changed retroactively");
        using var popup=new CancellationTokenSource();
        var request=new CaptionRequest(captions,"待って",settings,Scene.Game,false);
        var delay=request.WaitAsync(captions.NextLine(popup.Token));
        popup.Cancel();
        if(!delay.IsCanceled || captions.Session.IsCancellationRequested)
            throw new InvalidOperationException("Popup lifetime leaked into monitor");
        var line=captions.NextLine();
        var session=captions.Session;
        captions.Reset();
        if(!line.IsCancellationRequested || !session.IsCancellationRequested || captions.Session.IsCancellationRequested)
            throw new InvalidOperationException("Caption cancellation isolation");
        Task.Run(GlmBench.CheckConcurrentResults).GetAwaiter().GetResult();
        Console.WriteLine("Caption snapshots, lifetimes and concurrent responses OK");
    }

    private static void CheckDisplayAndReading()
    {
        int tested=0;
        foreach(int origin in new[]{-2560,0,2560})
        foreach(double scale in new[]{1,1.25,1.5,1.75,2})
        foreach(int x in new[]{0,1230,2390})
        foreach(int y in new[]{0,740,1250})
        {
            var screen=new DisplayBounds(new Win32Interop.RectNative{Left=origin,Top=-100,Right=origin+2560,Bottom=1300},scale);
            var region=new PhysicalRect(origin+x,y-100,160,90);
            int w=screen.Pixels(535),h=screen.Pixels(160);
            var (left,top)=screen.Subtitle(region,w,h);
            var frame=Views.MonitorFrameWindow.FrameBounds(region,screen);
            if(left<origin || top<screen.Work.Top || left+w>screen.Work.Right || top+h>screen.Work.Bottom ||
               top<region.Y+region.Height && top+h>region.Y && left<region.X+region.Width && left+w>region.X ||
               frame.X>region.X || frame.X+frame.Width<region.X+region.Width ||
               frame.Y>region.Y || frame.Y+frame.Height<region.Y+region.Height)
                throw new InvalidOperationException("字幕或框选区域跨屏错位");
            tested++;
        }
        const string raw="  冒険[ぼうけん]。 \r\n 朝[あさ]です。  ";
        var clean=SpeechService.CleanForTranslatedSpeech(raw);
        var mapped=Views.SpeechHighlighter.Map(raw,new SpeechRange(clean,4,4));
        if(clean!="冒険。 朝です。" || mapped is not {} span || raw.Substring(span.Start,span.Length)!="朝[あさ]です。" ||
           Views.SpeechHighlighter.Map(raw,new SpeechRange(clean,clean.Length,1))!=null)
            throw new InvalidOperationException("朗读注音偏移");
        Console.WriteLine($"Monitor placement: {tested} cases and ruby sentence offsets OK");
    }
}
