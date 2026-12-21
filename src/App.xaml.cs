using System.IO;
using System.Windows;
using Ether.Models;
using Ether.Services;
using Ether.Views;
using SkiaSharp;

namespace Ether;

public partial class App : System.Windows.Application
{
    public static string DisplayName { get; } = "以太 Ether · " + typeof(App).Assembly.GetName().Version?.ToString(3);

    private void ClearSearchField(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { TemplatedParent: System.Windows.Controls.TextBox query }) return;
        query.Clear();
        query.Focus();
    }

    private void AnimateSwitch(object sender,RoutedEventArgs e)
    {
        if(sender is not System.Windows.Controls.CheckBox { IsLoaded:true } box ||
           box.Template.FindName("Knob",box) is not FrameworkElement { RenderTransform:System.Windows.Media.TranslateTransform slide } knob)return;
        if(slide.IsFrozen)knob.RenderTransform=slide=slide.Clone();
        double from=slide.X+(box.IsChecked==true?-20:20);
        slide.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty,null);
        if(Appearance.MotionEnabled && Appearance.GetAnimate(box))
            slide.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty,
                new System.Windows.Media.Animation.DoubleAnimation(from,0,Appearance.Motion(MotionTime.Jump))
                { EasingFunction=UiMotionResources.SnappyEaseOut, FillBehavior=System.Windows.Media.Animation.FillBehavior.Stop });
    }

    static App()
    {
        // Pixel-snapped layout and GDI-compatible glyph metrics keep small CJK text sharp at 96 DPI.
        // Zoomed roots switch back to Ideal locally because Display text degrades under scale transforms.
        FrameworkElement.UseLayoutRoundingProperty.OverrideMetadata(typeof(Window),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.Inherits));
        System.Windows.Media.TextOptions.TextHintingModeProperty.OverrideMetadata(typeof(Window),
            new FrameworkPropertyMetadata(System.Windows.Media.TextHintingMode.Fixed, FrameworkPropertyMetadataOptions.Inherits));
        System.Windows.Media.TextOptions.TextFormattingModeProperty.OverrideMetadata(typeof(Window),
            new FrameworkPropertyMetadata(System.Windows.Media.TextFormattingMode.Display, FrameworkPropertyMetadataOptions.Inherits));
    }

    public App()
    {
        // Windows opened after a preferences change inherit the same motion policy.
        EventManager.RegisterClassHandler(typeof(Window),FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender,_)=>Appearance.ApplyMotion((Window)sender)));
        // Resolve focus before WPF creates the keyboard adorner, even for controls
        // supplied by a system template or created after a window has loaded.
        EventManager.RegisterClassHandler(typeof(FrameworkElement),
            System.Windows.Input.Keyboard.PreviewGotKeyboardFocusEvent,
            new System.Windows.Input.KeyboardFocusChangedEventHandler(PrepareFocusVisual),true);
    }

    private static void PrepareFocusVisual(object sender,System.Windows.Input.KeyboardFocusChangedEventArgs args)
    {
        if (!ReferenceEquals(sender,args.NewFocus) || sender is not FrameworkElement element) return;
        if (element is System.Windows.Controls.CheckBox && element.Style==Current.Resources["IosToggleSwitchStyle"]) return;
        var key=element is System.Windows.Controls.ScrollViewer ? "ScrollFocus":"KeyboardRing";
        if(Current.Resources[key] is Style style && element.FocusVisualStyle!=style)
            element.SetCurrentValue(FrameworkElement.FocusVisualStyleProperty,style);
    }

    private const string MutexName = @"Local\KotoLensPrototype_SingleInstance";
    private const string WakeEventName = @"Local\KotoLensPrototype_WakeEvent";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _wakeEvent;
    private CancellationTokenSource? _wakeCts;

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Any(a => string.Equals(a, "--build-dict", StringComparison.OrdinalIgnoreCase)))
        {
            int code = DictionaryBuilderService.BuildAllAsync(downloadOcr: true).GetAwaiter().GetResult();
            Environment.Exit(code);
            return;
        }

        if (e.Args.Any(a => string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase)))
        {
            int code = RunSelfTests();
            Environment.Exit(code);
            return;
        }

        if(e.Args is ["--voice-test",var output])
        {
            try
            {
                Directory.CreateDirectory(output);
                foreach(int id in ResourceCatalog.Current.Voices.Select(v=>v.Id))
                {
                    int previous=int.MaxValue;
                    foreach(double speed in new[]{.5,1,1.5})
                    {
                        var sample=LearningVoice.Render("今日はいい天気ですね。駅まで歩きましょう。",id,speed,85,default);
                        if(sample.Wave.Length>=previous || sample.Wave.Length<48000 || sample.Accent.Length<4 ||
                           !sample.Wave.AsSpan().StartsWith("RIFF"u8) || !sample.Wave.Skip(44).Any(b=>b!=0)) throw new InvalidDataException();
                        previous=sample.Wave.Length;
                        Console.WriteLine($"{id} {speed} {previous} {sample.Accent}");
                        File.WriteAllBytes(Path.Combine(output,$"jp-{id}-{speed}.wav"),sample.Wave);
                    }
                }
                SpeechService.Speaker=ResourceCatalog.Current.Voices[0].Id;
                SpeechService.SentenceRepeats=2;
                SpeechService.PassageRepeats=2;
                SpeechService.Volume=0;
                SpeechService.PrivatePlayback=true;
                var offsets=new List<int>();
                SpeechService.CurrentSentenceChanged+=range=>{ if(range!=null) offsets.Add(range.Start); };
                var played=Task.Run(()=>SpeechService.SpeakAsync("はい。はい。","jp")).GetAwaiter().GetResult();
                if(!played.Spoke || !offsets.SequenceEqual(new[]{0,0,3,3,0,0,3,3})) throw new InvalidOperationException("repeat/highlight "+played.Hint);
                Console.WriteLine("Neural playback + sentence and passage repeats OK");
                Environment.Exit(0);
            }
            catch(Exception ex) { Console.Error.WriteLine(ex); Environment.Exit(1); }
            return;
        }

        if(e.Args is ["--subtitle-test",var subtitleModel])
        {
            try { Task.Run(()=>SubtitleBenchmark.Run(subtitleModel)).GetAwaiter().GetResult(); Environment.Exit(0); }
            catch(Exception ex){Console.Error.WriteLine(ex);Environment.Exit(1);}
            return;
        }
        if(e.Args is ["--interaction-check"])
        {
            try { InteractionChecks.Run(); }
            catch(Exception ex){Console.Error.WriteLine(ex);Environment.Exit(1);}
            Environment.Exit(0);
            return;
        }
        if(e.Args is ["--glm-check"])
        {
            try{Task.Run(async()=>{await GlmBench.Run(false,Console.WriteLine,default);await GlmBench.TestFallback();}).GetAwaiter().GetResult();}
            catch(Exception ex){Console.WriteLine(ex);Environment.Exit(1);}
            finally{LocalEngine.Stop();}
            Environment.Exit(0);
            return;
        }
        if (e.Args is ["--model-test",var device,var model])
        {
            try { Environment.Exit(Task.Run(() => ModelTest.Run(device,model)).GetAwaiter().GetResult()); }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); Environment.Exit(1); }
            return;
        }
        if (e.Args is ["--preview", var folder])
        {
            try
            {
                Directory.CreateDirectory(folder);
                new MainWindow(preview:true).RenderPreview(folder);
                Environment.Exit(0);
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); Environment.Exit(1); }
            return;
        }

        bool createdNew;
        _instanceMutex = new Mutex(true, MutexName, out createdNew);
        if (!createdNew)
        {
            try
            {
                using var existingWake = EventWaitHandle.OpenExisting(WakeEventName);
                existingWake.Set();
            }
            catch { }

            _instanceMutex.Dispose();
            _instanceMutex = null;
            Shutdown(0);
            return;
        }

        base.OnStartup(e);
        // Enable native 120Hz smooth spring & hover animations across high-refresh monitors
        System.Windows.Media.Animation.Timeline.DesiredFrameRateProperty.OverrideMetadata(
            typeof(System.Windows.Media.Animation.Timeline),
            new System.Windows.FrameworkPropertyMetadata { DefaultValue = 120 });

        MainWindow main;
        try { main = new MainWindow(); }
        catch (Exception ex) when (ex.GetBaseException() is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(ex.GetBaseException().Message,"以太 · 数据目录无法访问",MessageBoxButton.OK,MessageBoxImage.Warning);
            Shutdown(1);
            return;
        }
        MainWindow = main;

        _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName);
        _wakeCts = new CancellationTokenSource();
        var token = _wakeCts.Token;
        _ = Task.Run(() =>
        {
            WaitHandle[] handles = [_wakeEvent, token.WaitHandle];
            while (!token.IsCancellationRequested)
            {
                int idx = WaitHandle.WaitAny(handles);
                if (idx == 0)
                    main.Dispatcher.BeginInvoke(main.WakeFromSingleInstance);
                else
                    break;
            }
        }, token);

        if(e.Args is not ["--tray"] || !main.StartInTray())main.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        LocalEngine.Stop();
        try { _wakeCts?.Cancel(); } catch { }
        _wakeCts?.Dispose();
        _wakeEvent?.Dispose();
        if (_instanceMutex is not null)
        {
            try { _instanceMutex.ReleaseMutex(); } catch { }
            _instanceMutex.Dispose();
        }
        base.OnExit(e);
    }

    private static void VerifyPlayback(string cache,bool privacy = false)
    {
        const string text = "はい。はい。";
        var input = new System.Windows.Controls.TextBox { Text = " " + text };
        var output = new System.Windows.Controls.TextBlock { Text = text };
        var host = new Window();
        SpeechHighlighter.Attach(host,input);
        SpeechHighlighter.Attach(host,output);
        var frame = new System.Windows.Threading.DispatcherFrame();
        var oldCache = SpeechService.TtsCacheDir;
        SpeechService.TtsCacheDir = cache;
        SpeechService.PrivatePlayback = privacy;
        SpeechService.Volume = 0;
        int seen = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var play = SpeechService.SpeakContinuousAsync(text,"jp",(i,n) =>
        {
            if (n != 2 || input.SelectionStart != 1 + (i-1)*3 || input.SelectedText != "はい。" ||
                output.Inlines.Count != 3 || output.Text != text)
                throw new InvalidOperationException("Incorrect sentence highlight");
            seen++;
        },timeout.Token);
        play.GetAwaiter().OnCompleted(() => frame.Continue = false);
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        var result = play.GetAwaiter().GetResult();
        SpeechService.TtsCacheDir = oldCache;
        SpeechService.PrivatePlayback = false;
        SpeechService.Volume = 100;
        if (!result.Spoke || seen != 2 || input.SelectionLength != 0 || output.Text != text ||
            output.Inlines.Count > 1 || SpeechService.IsSpeaking)
            throw new InvalidOperationException($"Playback test failed ({seen}): {result.Hint}");
        Console.WriteLine(privacy ? "  Private in-memory playback + highlights OK" : "  Muted MCI playback + repeated sentence highlights + reset OK");
    }

    private static int RunSelfTests()
    {
        try
        {
            InteractionChecks.Run();
            if(!JapanesePhraseHints.ForText("手を差し伸べてくれた。",Scene.Auto,default).Contains("伸出援手") ||
               !JapanesePhraseHints.ForText("彼はお茶を入れようとした。",Scene.Novel,default).Contains("泡茶") ||
               !JapanesePhraseHints.ForText("友達に写真を見せてあげた。",Scene.Auto,default).Contains("見せる"))
                throw new InvalidOperationException("日语固定搭配或活用查词失败");
            Console.WriteLine("Offline Japanese phrase retrieval OK");
            foreach (var (raw, expected) in new[] { ("ren2 wu4","rén wù"), ("Zhang1","Zhāng"),
                ("lu:4","lǜ"), ("lv4","lǜ"), ("shang4 ban4 bu4 fen4","shàng bàn bù fèn"),
                ("ma5","ma"), ("ゆうしゃ","ゆうしゃ") })
                if (PinyinFormatter.Format(raw) != expected) throw new InvalidOperationException(raw);
            if (!ScenePolicy.Modes.Select(p => p.Id).SequenceEqual(new[] { Scene.Auto, Scene.Game, Scene.Manga }) ||
                ScenePolicy.Mode(Scene.Technical) != Scene.Auto ||
                ScenePolicy.Resolve(new AppSettings { Scene=Scene.Auto },InputKind.Subtitle).Id != Scene.Game ||
                ScenePolicy.ForTranslation(Scene.Auto,"https://example.org") != Scene.Web ||
                JapaneseFidelity.Prepare("行かなかつ\nた。",false) != "行かなかった。" ||
                JapaneseFidelity.Prepare("昨日\n明日",true) != "昨日\n明日" ||
                JapaneseFidelity.Prepare("幸相さん",false) != "幸相さん" ||
                !JapaneseFidelity.NeedsReview("急いでいたら間に合っただろう。","赶路时应该来得及。") ||
                !JapaneseFidelity.NeedsReview("窓を開けるな！","打开窗户！") ||
                JapaneseFidelity.NeedsReview("窓を開けるな！","别打开窗户！") ||
                !JapaneseFidelity.NeedsReview("彼に来てほしくなかった。","他不想来。") ||
                JapaneseFidelity.NeedsReview("彼に来てほしくなかった。","我不希望他来。") ||
                !JapaneseFidelity.NeedsReview("妹に謝る。","妹妹向我道歉。") ||
                JapaneseFidelity.NeedsReview("妹に謝る。","我向妹妹道歉。") ||
                !JapaneseFidelity.NeedsReview("二つ減った。","只剩两个。") ||
                JapaneseFidelity.NeedsReview("二つ減った。","少了两个。") ||
                !JapaneseFidelity.NeedsReview("妹は帰らなかった。","妹妹回家了。") ||
                JapaneseFidelity.NeedsReview("妹は帰らなかった。","妹妹没回来。"))
                throw new InvalidOperationException("Mode or Japanese fidelity check failed");
            var cover=new CoverState();
            if(cover.Update(false,false,0) || !cover.Update(true,true,250) ||
                !cover.Update(false,false,500) || cover.Update(false,true,750) ||
                !cover.Update(true,false,1000) || cover.Update(false,false,2600))
                throw new InvalidOperationException("Screenshot transition failed");
            if(WindowFeed.CheckRegion()!=1)throw new InvalidOperationException("D3D11 crop failed");
            Console.WriteLine("  D3D11 offscreen readback and overlay transitions OK");
            var originalSignature=new byte[]{240,128,60,0,160,200};
            var dimmedSignature=new byte[]{120,64,30,0,80,100};
            if(!ScreenCaptureService.IsDimmedCopy(originalSignature,dimmedSignature) ||
               ScreenCaptureService.IsDimmedCopy(originalSignature,originalSignature))
                throw new InvalidOperationException("Unexpected screenshot overlay classification");
            using(var offsetTest=new SKBitmap(26,20)){
                offsetTest.Erase(SKColors.Red);
                for(int y=7;y<20;y++)for(int x=5;x<26;x++)offsetTest.SetPixel(x,y,SKColors.White);
                var selected=new byte[21*13*4];
                ScreenCaptureService.CopyClientRegion(offsetTest.GetPixels(),selected,26,5,7,21,13);
                if(selected.Any(x=>x!=255))throw new InvalidOperationException("Window region offset");
            }
            var dict = new OfflineDictionaryService();
            if(!JapaneseDeinflector.GetCandidates("行きたくなかった").Any(c=>c.BaseForm=="行く" && c.Reason.Contains("否定")) ||
               dict.Translate("今日は🌙です").Tokens.Any(t=>t.Surface.Length>0 && char.IsHighSurrogate(t.Surface[^1])))
                throw new InvalidOperationException("Japanese inflection or Unicode split failed");
            var pixels=new byte[32*32*4];
            pixels[4*(32*3+2)]=237;
            pixels[4*(32*3+2)+3]=255;
            var frozen=new CapturedScreenFrame(32,32,pixels,[]).CreatePreviewBitmapSource();
            var region=SnipOverlayWindow.CropSelection(frozen,-20,-10,new PhysicalRect(-18,-7,20,20));
            if(region==null || region.BgraPixels[0]!=237)throw new InvalidOperationException("Frozen selection offset");
            using(var ocrRegion=ReadingDocument.OcrCrop(frozen,new Int32Rect(2,3,20,20)))
            {
                if(ocrRegion.Width!=20 || ocrRegion.Height!=20 || ocrRegion.GetPixel(0,0).Blue!=237)
                    throw new InvalidOperationException("OCR pixel crop");
            }
            if(dict.ScreenshotHint("入力",OcrLanguageMode.JapaneseEnglish)!=SourceLanguage.Japanese ||
               dict.ScreenshotHint("输入",OcrLanguageMode.JapaneseEnglish)!=SourceLanguage.Auto ||
               dict.ScreenshotHint("入力",OcrLanguageMode.ChineseEnglish)!=SourceLanguage.Auto)
                throw new InvalidOperationException("Screenshot language routing failed");
            if (!ScenePolicy.IsWord(dict.Translate("日本", ChineseTargetLanguage.Japanese,Scene.Auto)) ||
                ScenePolicy.IsWord(dict.Translate("彼は帰らなかった。",ChineseTargetLanguage.Japanese,Scene.Auto)))
                throw new InvalidOperationException("Word/sentence routing failed");
            if (File.Exists(ExampleLibrary.PathName))
            {
                foreach (var (query,lang) in new[] { ("学校","jp"),("train","en"),("车站","zh") })
                {
                    var results = ExampleLibrary.Search(query,lang);
                    if (results.Count==0 || results.Any(row=> !row.Source.Contains(query,StringComparison.OrdinalIgnoreCase) ||
                        !row.Credit.Contains("Tatoeba") || string.IsNullOrEmpty(row.Translation)))
                        throw new InvalidOperationException($"Invalid examples for {query}");
                    Console.WriteLine($"  Examples {lang}: {results.Count}");
                }
            }
            foreach (var (term,expected) in new[] { ("てぇてぇ","太好磕了"),("解釈一致","理解一致"),
                ("rizz","撩人魅力"),("显眼包","目立ちたがり屋"),("dry brush","干画笔技法") })
                if (!dict.Translate(term).LiteralPreview.Contains(expected))
                    throw new InvalidOperationException($"Specialty lookup failed: {term}");
            var stats = dict.Stats;
            if (!stats.HasSqliteDb)
                throw new InvalidOperationException("SQLite database data/dict.sqlite not found. Run --build-dict first.");
            if (stats.JpCount < 100_000 || stats.EnCount < 500_000 || stats.ZhCount < 80_000)
                throw new InvalidOperationException($"Unexpected SQLite counts: jp={stats.JpCount}, en={stats.EnCount}, zh={stats.ZhCount}");

            // 1. Japanese deinflection & SQLite lookup (both core & Jitendex-ZH)
            var cands1 = JapaneseDeinflector.GetCandidates("食べられなかった");
            if (!cands1.Any(c => c.BaseForm == "食べる"))
                throw new InvalidOperationException("Failed to deinflect 食べられなかった -> 食べる");
            var cands2 = JapaneseDeinflector.GetCandidates("行っちゃった");
            if (!cands2.Any(c => c.BaseForm == "行く"))
                throw new InvalidOperationException("Failed to deinflect 行っちゃった -> 行く");

            InteractionChecks.CheckReader(dict);
            var resJp = dict.Translate("勇者が魔王を倒した。図書館の雰囲気。");
            if (!resJp.Tokens.Any(t => t.Entry?.Headword == "勇者") ||
                !resJp.Tokens.Any(t => t.Entry?.Headword == "倒す") ||
                !resJp.Tokens.Any(t => t.Entry?.Headword == "図書館") ||
                !resJp.Tokens.Any(t => t.Entry?.Headword == "雰囲気"))
            {
                throw new InvalidOperationException("Failed JP->ZH SQLite lookup");
            }

            // 2. English lemmatization (irregular + regular) & ECDICT lookup
            var resEn = dict.Translate("The adventurers were running toward the ancient castle. They went.");
            bool HasEn(string lemma) => resEn.Tokens.Any(t =>
                string.Equals(t.Entry?.Headword, lemma, StringComparison.OrdinalIgnoreCase) ||
                (t.DeinflectionNote?.Contains(lemma, StringComparison.OrdinalIgnoreCase) ?? false));
            if (resEn.DetectedLanguage != SourceLanguage.English ||
                !HasEn("adventurer") || !HasEn("run") || !HasEn("go"))
            {
                var diag = string.Join(" | ", resEn.Tokens.Where(t => !t.IsPunctuationOrSpace).Select(t => $"{t.Surface}=>{t.Entry?.Headword ?? "NULL"}({t.DeinflectionNote})"));
                throw new InvalidOperationException($"Failed EN->ZH SQLite / lemmatization lookup: lang={resEn.DetectedLanguage}, tokens=[{diag}]");
            }

            // 3. Chinese reverse lookup: ZH->JP and ZH->EN
            var resZhJp = dict.Translate("冒险", ChineseTargetLanguage.Japanese);
            if (!resZhJp.Tokens.Any(t => t.Entry?.Headword == "冒険"))
                throw new InvalidOperationException("Failed ZH->JP lookup for 冒险");

            var resZhEn = dict.Translate("人工智能", ChineseTargetLanguage.English);
            if (!resZhEn.Tokens.Any(t => t.Entry is not null && t.Entry.MeaningZh.Contains("artificial intelligence", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Failed ZH->EN lookup for 人工智能");

            // 4. Extensible user CSV overlay
            var resUserJp = dict.Translate("推し活");
            if (!resUserJp.Tokens.Any(t => t.Entry?.Source == "user" && t.Entry.Headword == "推し活"))
                throw new InvalidOperationException("Failed user dictionary lookup for 推し活");
            var resUserEn = dict.Translate("soulslike");
            if (!resUserEn.Tokens.Any(t => t.Entry?.Source == "user" && t.Entry.Headword == "soulslike"))
                throw new InvalidOperationException("Failed user dictionary lookup for soulslike");

            // 5. Real Offline OCR test on synthetic bitmap
            using (var ocr = new OfflineOcrService())
            {
                if (!ocr.AreModelsReady(OcrLanguageMode.JapaneseEnglish))
                    throw new InvalidOperationException("OCR models missing under data/ocr/");

                using var testBmp = new SKBitmap(new SKImageInfo(560, 120, SKColorType.Bgra8888, SKAlphaType.Premul));
                using (var canvas = new SKCanvas(testBmp))
                {
                    canvas.Clear(SKColors.White);
                    using var typeface = SKTypeface.FromFamilyName("Microsoft YaHei UI", SKFontStyle.Normal) ?? SKTypeface.Default;
                    using var font = new SKFont(typeface, 36f);
                    using var paint = new SKPaint { IsAntialias = true, Color = SKColors.Black };
                    canvas.DrawText("魔王を倒した Game", 28f, 74f, SKTextAlign.Left, font, paint);
                }

                var ocrOutcome = ocr.RecognizeAsync(testBmp, OcrLayoutMode.Horizontal, OcrLanguageMode.JapaneseEnglish)
                    .GetAwaiter().GetResult();
                if (!ocrOutcome.Success || !ocrOutcome.Text.Contains("魔王", StringComparison.Ordinal) || !ocrOutcome.Text.Contains("Game", StringComparison.Ordinal))
                    throw new InvalidOperationException($"Offline OCR mismatch: success={ocrOutcome.Success}, text='{ocrOutcome.Text}', err='{ocrOutcome.ErrorMessage}'");
                Console.WriteLine($"  OCR verified text: \"{ocrOutcome.Text}\"");
            }

            // 5.5 Win32 + CleanSentenceGloss + Japanese TTS audio cache check
            _ = Win32Interop.IsForegroundTerminalProcess();
            var cleanedEn = OfflineDictionaryService.CleanSentenceGloss("n. 冒险家, 投机者；冒险者", "en");
            if (cleanedEn != "冒险家")
                throw new InvalidOperationException($"Unexpected CleanSentenceGloss output: '{cleanedEn}'");
            var voiceDir = Directory.CreateTempSubdirectory("KotoVoice");
            try
            {
                long previous = long.MaxValue;
                foreach (var rate in new[] { .8, 1, 1.25 })
                {
                    var wav = JapaneseVoice.RenderAsync("勇者が魔王を倒した。", rate, 100,
                        voiceDir.FullName, default).GetAwaiter().GetResult();
                    var pcm = File.ReadAllBytes(wav);
                    if (pcm.Length >= previous || !pcm.Skip(44).Any(b => b != 0))
                        throw new InvalidOperationException("Invalid Japanese speech rate or silence");
                    previous = pcm.Length;
                    if (!SpeechService.VerifyMciCanOpenWave(wav, out var detail))
                        throw new InvalidOperationException(detail);
                    Console.WriteLine($"  Offline Japanese {rate}x {detail}");
                }
                VerifyPlayback(voiceDir.FullName);
                var privateDir = Path.Combine(voiceDir.FullName,"private");
                VerifyPlayback(privateDir,true);
                if (Directory.Exists(privateDir)) throw new IOException("Unexpected private speech cache");
                var word = JapaneseVoice.RenderAsync("ゆうしゃ", 1, 100, voiceDir.FullName, default).GetAwaiter().GetResult();
                if (!SpeechService.VerifyMciCanOpenWave(word, out var probe)) throw new InvalidOperationException(probe);
            }
            finally { voiceDir.Delete(true); }
            var chunks = SpeechService.SplitIntoSpeechChunks("勇者が魔王を倒した！経験値を獲得した。次の街へ向かおう。");
            if (chunks.Count != 3) throw new InvalidOperationException("Sentence segmentation failed");
            if (SpeechService.CleanForTranslatedSpeech("冒険[ぼうけん] 探索[たんさく]") != "冒険 探索")
                throw new InvalidOperationException("CleanForTranslatedSpeech check failed");

            Console.WriteLine($"  TTS sentence verified: chunks={chunks.Count}");

            // 6. Vocab JSON + CSV round-trip
            var tmpDir = Path.Combine(Path.GetTempPath(), "EtherSelfTest_" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                var jsonPath = Path.Combine(tmpDir, "vocab.json");
                var csvPath = Path.Combine(tmpDir, "vocab.csv");
                var storage = new VocabStorageService(jsonPath);
                var sample = new List<VocabItem>
                {
                    new()
                    {
                        Headword = "経験値",
                        Reading = "けいけんち",
                        Romaji = "keikenchi",
                        Pos = "名词",
                        MeaningZh = "经验值(EXP)",
                        ExampleContext = "勇者が魔王を倒した！経験値を獲得した。",
                        Language = "jp"
                    }
                };
                storage.Save(sample);
                var reloaded = storage.Load();
                if (reloaded.Count != 1 || reloaded[0].Headword != "経験値")
                    throw new InvalidOperationException("Vocab JSON round-trip mismatch");

                storage.ExportCsv(csvPath, reloaded);
                var csv = File.ReadAllText(csvPath);
                if (!csv.Contains("経験値") || !csv.Contains("经验值(EXP)"))
                    throw new InvalidOperationException("Vocab CSV export mismatch");
            }
            finally
            {
                if (Directory.Exists(tmpDir))
                    Directory.Delete(tmpDir, true);
            }

            Console.WriteLine($"SELF-TEST PASS: jp={stats.JpCount}, en={stats.EnCount}, zh={stats.ZhCount}, user={stats.UserCount}, deinflector=OK, lemmatizer=OK, ocr=OK, vocab_csv=OK");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"SELF-TEST FAIL: {ex.Message}");
            return 1;
        }
    }
}
