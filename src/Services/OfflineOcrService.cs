using System.IO;
using System.Text;
using Ether.Models;
using RapidOcrNet;
using SkiaSharp;

namespace Ether.Services;

public sealed record OcrRecognitionOutcome(bool Success, string Text, string? ErrorMessage = null);

/// <summary>
/// Lazy-initialized offline ONNX OCR engine (RapidOcrNet + PP-OCRv4).
/// Idle memory impact is 0 MB until the user runs an OCR snip or monitor capture.
/// Supports Horizontal (games/UI) and VerticalManga (right-to-left column sorting) modes.
/// </summary>
public sealed partial class OfflineOcrService : IDisposable
{
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly Dictionary<OcrLanguageMode,RapidOcr> _engines = [];
    private RapidOcr? _gameEngine;
    private bool _gameUnavailable;
    private MangaReader? _reader;
    private Timer? _readerIdle;
    private long _readerUsed;
    // Reader sessions are heavy. Release them when the user leaves manga reading.
    private string ReadBubble(SKBitmap bitmap,CancellationToken ct,bool invert=false,int limit=96)
    {
        Interlocked.Increment(ref _lastScan);
        try {return (_reader??=new MangaReader()).Read(bitmap,ct,invert,limit);}
        finally
        {
            _readerUsed=Environment.TickCount64;
            _readerIdle??=new Timer(ReleaseReader);
            _readerIdle.Change(120000,Timeout.Infinite);
        }
    }

    private void ReleaseReader(object? state)
    {
        if(!_initLock.Wait(0))
        {
            try {_readerIdle?.Change(15000,Timeout.Infinite);}catch(ObjectDisposedException){}
            return;
        }
        try
        {
            if(_disposed || Environment.TickCount64-_readerUsed<119000)return;
            _reader?.Dispose();
            _reader=null;
            _readerIdle?.Dispose();
            _readerIdle=null;
        }
        finally {_initLock.Release();}
    }
    // Native OCR allocations grow even on repeated input and are released
    // with the sessions. Rotate only between scans, on the serialized worker.
    private const int MaxScansPerEngineSet=256;
    private int _scans;
    private void ReleaseEngines()
    {
        foreach(var engine in _engines.Values)engine.Dispose();
        _engines.Clear();
        _gameEngine?.Dispose();
        _gameEngine=null;
        _scans=0;
    }

    private long _lastScan;
    // Use the interval between monitor samples to pay the reload cost. If
    // another scan wins the lock it performs the same check before inference.
    internal void MaintainMonitor(OcrLanguageMode language,OcrLayoutMode layout,bool game,CancellationToken ct)
    {
        if(Volatile.Read(ref _scans)<MaxScansPerEngineSet || ct.IsCancellationRequested)return;
        _=Task.Run(async ()=>{
            await _initLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if(_disposed || ct.IsCancellationRequested || _scans<MaxScansPerEngineSet)return;
                ReleaseEngines();
                if(!ct.IsCancellationRequested)_=EngineFor(language,layout,game);
            }
            catch(Exception ex){System.Diagnostics.Debug.WriteLine($"OCR reload: {ex.GetType().Name}");}
            finally{_initLock.Release();}
        });
    }

    internal Task PrepareMonitorAsync(OcrLanguageMode language,bool game,CancellationToken ct) =>
        Task.Run(async ()=>
        {
            if(!AreModelsReady(language))return;
            await _initLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if(_disposed || ct.IsCancellationRequested)return;
                Interlocked.Increment(ref _lastScan);
                _=EngineFor(language,OcrLayoutMode.Horizontal,game);
            }
            finally{_initLock.Release();}
        },ct);

    private RapidOcr EngineFor(OcrLanguageMode language,OcrLayoutMode layout,bool game) =>
        game && language==OcrLanguageMode.JapaneseEnglish && layout==OcrLayoutMode.Horizontal
            ? GameEngine()??GetOrCreateEngine(language) : GetOrCreateEngine(language);

    internal async Task ReleaseWhenIdleAsync(int delayMs=6500)
    {
        var stoppedAt=Interlocked.Read(ref _lastScan);
        await Task.Delay(delayMs).ConfigureAwait(false);
        // A long scan may still be finishing. Recheck its generation under
        // the lock so a busy engine neither leaks nor evicts a new session.
        await _initLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if(_disposed || _lastScan!=stoppedAt)return;
            ReleaseEngines();
            _lastRaw=_lastRead="";
            if(_reader!=null)
            {
                _reader.Dispose();
                _reader=null;
            }
        }
        finally {_initLock.Release();}
    }

    private bool _readerFailed;
    private bool _disposed;

    public bool AreModelsReady(OcrLanguageMode mode)
    {
        var (det, cls, rec, keys) = GetModelPaths(mode);
        return File.Exists(det) && File.Exists(cls) && File.Exists(rec) && File.Exists(keys);
    }

    public async Task<OcrRecognitionOutcome> RecognizeAsync(
        SKBitmap sourceBitmap, OcrLayoutMode layoutMode, OcrLanguageMode languageMode,
        CancellationToken ct = default, bool enhanceContrast = false, bool filterRuby = false, bool mangaBubble = false, bool wholePage = false, bool gameCaption = false)
    {
        if(mangaBubble && (layoutMode!=OcrLayoutMode.Horizontal || sourceBitmap.Width<sourceBitmap.Height*5) && languageMode==OcrLanguageMode.JapaneseEnglish &&
           Math.Max(sourceBitmap.Width,sourceBitmap.Height)<=850 &&
           (long)sourceBitmap.Width*sourceBitmap.Height<=280000 && MangaReader.Installed)
        {
            var balloon=await Task.Run(async ()=>
            {
                await _initLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if(_disposed || _readerFailed)return "";
                    return ReadBubble(sourceBitmap,ct);
                }
                catch(Exception ex) when(ex is Microsoft.ML.OnnxRuntime.OnnxRuntimeException or IOException or InvalidDataException)
                {
                    _readerFailed=true;
                    return "";
                }
                finally { _initLock.Release(); }
            },ct).ConfigureAwait(false);
            if(balloon.Length>0)return new(true,balloon);
        }
        Task<OcrRecognitionOutcome> Read(OcrLanguageMode mode) =>
            RecognizeOneAsync(sourceBitmap,layoutMode,mode,ct,enhanceContrast,filterRuby,wholePage,gameCaption);
        var first=await Read(languageMode).ConfigureAwait(false);
        if(wholePage && layoutMode==OcrLayoutMode.VerticalManga)return first;
        // Only retry an empty game strip with stroke evidence. A cutscene
        // fade or a blank dialogue box should not run a second OCR pass.
        if(gameCaption && enhanceContrast && !wholePage && layoutMode==OcrLayoutMode.Horizontal &&
           first.Success && string.IsNullOrWhiteSpace(first.Text) && HasStrokeContrast(sourceBitmap))
        {
            ct.ThrowIfCancellationRequested();
            var original=await RecognizeOneAsync(sourceBitmap,layoutMode,languageMode,ct,false,filterRuby,gameCaption:true).ConfigureAwait(false);
            if(original.Success && original.Text.Count(char.IsLetter)>=2)first=original;
        }
        // A dense block of tiny text can pass through detection with no boxes.
        if(!gameCaption && !wholePage && layoutMode==OcrLayoutMode.Horizontal &&
            first.Success && string.IsNullOrWhiteSpace(first.Text) &&
            sourceBitmap.Width is >=100 and <=800 && sourceBitmap.Height is >=35 and <=420)
        {
            first=await Task.Run(async ()=>{
                ct.ThrowIfCancellationRequested();
                using var larger=sourceBitmap.Resize(new SKImageInfo(sourceBitmap.Width*3,sourceBitmap.Height*3,
                    SKColorType.Bgra8888,SKAlphaType.Premul),new SKSamplingOptions(SKFilterMode.Linear));
                if(larger==null)return first;
                return await RecognizeOneAsync(larger,layoutMode,languageMode,ct,true,filterRuby);
            },ct).ConfigureAwait(false);
        }
        if(languageMode!=OcrLanguageMode.JapaneseEnglish || !first.Success ||
           !CheckChinese(first.Text) || !AreModelsReady(OcrLanguageMode.ChineseEnglish)) return first;
        var second=await Read(OcrLanguageMode.ChineseEnglish).ConfigureAwait(false);
        return second.Success && PreferChinese(first.Text,second.Text) ? second : first;
    }

    private static int HanCount(string text)=>text.Count(c=>c is >= '一' and <= '鿿');
    internal static bool HasStrokeContrast(SKBitmap image)
    {
        if(image.Width<96 || image.Height<20 || image.Height>380 || image.Width<image.Height*2 ||
           image.ColorType!=SKColorType.Bgra8888 || image.RowBytes!=image.Width*4)return false;
        using var map=image.PeekPixels();
        var pixels=map.GetPixelSpan<SKColor>();
        int strongRows=0;
        for(int y=1;y<image.Height-1;y+=2)
        {
            var row=pixels.Slice(y*image.Width,image.Width);
            int crossings=0;
            for(int x=2;x<row.Length;x+=2)
                if(Math.Abs(row[x].Green-row[x-2].Green)>65)crossings++;
            if(crossings>=8 && crossings<row.Length/5 && ++strongRows>=4)return true;
        }
        return false;
    }

    internal static bool CheckChinese(string text)=>HanCount(text)>=5 &&
        !text.Any(c=>c is >= 'ぁ' and <= 'ゖ' or >= 'ァ' and <= 'ヺ');

    internal static bool PreferChinese(string original,string alternative)
    {
        const string simplified="这说时发对们经补镜问题让过从为应书读语译页动关门见车开爱风电脑进样实优还话现间认处变达频击设长边简标图显汉转录误迟获复节听声轻准备输";
        // Require multiple distinct simplified forms absent from common Japanese orthography.
        return HanCount(alternative)*4>=HanCount(original)*3 &&
            alternative.Where(c=>simplified.Contains(c)).Distinct().Take(2).Count()==2;
    }

    private async Task<OcrRecognitionOutcome> RecognizeOneAsync(
        SKBitmap sourceBitmap,
        OcrLayoutMode layoutMode,
        OcrLanguageMode languageMode,
        CancellationToken ct = default,
        bool enhanceContrast = false, bool filterRuby = false,bool wholePage = false,bool gameCaption = false)
    {
        if (!AreModelsReady(languageMode))
        {
            return new OcrRecognitionOutcome(
                false,
                string.Empty,
                "离线 OCR 模型缺失，请先运行 --build-dict 下载 PP-OCRv4 模型到 data/ocr/");
        }

        return await Task.Run(async () =>
        {
            ct.ThrowIfCancellationRequested();
            await _initLock.WaitAsync(ct).ConfigureAwait(false);

            Interlocked.Increment(ref _lastScan);
            SKBitmap workingBmp = sourceBitmap;
            SKBitmap? body=null;
            bool ownsWorkingBmp = false;
            try
            {
                if(languageMode==OcrLanguageMode.JapaneseEnglish && layoutMode==OcrLayoutMode.Horizontal &&
                    !wholePage && sourceBitmap.Height>=36 && sourceBitmap.Width>=sourceBitmap.Height)
                {
                    body=WithoutRuby(sourceBitmap,ct);
                    workingBmp=body??sourceBitmap;
                }
                // Tiny RPG subtitle bars benefit significantly from 2x bilinear upscaling before DBNet
                bool smallPrint=languageMode==OcrLanguageMode.ChineseEnglish &&
                    layoutMode==OcrLayoutMode.Horizontal && sourceBitmap.Width<=1250 &&
                    sourceBitmap.Height is >=90 and <=450;
                if (NeedsUpscale(sourceBitmap.Width,sourceBitmap.Height) || smallPrint)
                {
                    int scale=smallPrint && !enhanceContrast ? 3 : 2;
                    int targetW = Math.Clamp(sourceBitmap.Width * scale, 16, 4096);
                    int targetH = Math.Clamp(sourceBitmap.Height * scale, 16, 4096);
                    var resized = workingBmp.Resize(
                        new SKImageInfo(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Premul),
                        new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
                    if (resized is not null)
                    {
                        workingBmp = resized;
                        ownsWorkingBmp = true;
                    }
                }

                if(_scans>=MaxScansPerEngineSet)ReleaseEngines();
                var engine=EngineFor(languageMode,layoutMode,gameCaption);
                _scans++;
                if (enhanceContrast)
                {
                    var enhanced = EnhanceContrast(workingBmp, layoutMode==OcrLayoutMode.Horizontal);
                    if (ownsWorkingBmp) workingBmp.Dispose();
                    workingBmp = enhanced;
                    ownsWorkingBmp = true;
                }

                // RapidOcrOptions with Padding + ImageNet-normalized PP-OCRv4 mobile detector
                var options = RapidOcrOptions.Default with
                {
                    Padding = 24,
                    BoxThresh = 0.25f,
                    BoxScoreThresh = 0.45f,
                    TextScore = 0.42f,
                    // Horizontal HUD text is upright. An angle vote can flip the entire line.
                    DoAngle = !gameCaption || layoutMode!=OcrLayoutMode.Horizontal
                };

                bool page=wholePage && layoutMode==OcrLayoutMode.VerticalManga &&
                    languageMode==OcrLanguageMode.JapaneseEnglish && MangaReader.Installed && !_readerFailed;
                if(page)
                {
                    var blocks=engine.DetectBoxes(workingBmp,options with{BoxThresh=.19f,BoxScoreThresh=.32f,LimitSideLen=1248,ImgResize=1408},ct);
                    try
                    {
                        var rects=MangaPage.Group(blocks.Where(b=>b.BoxPoints.Length>0).Select(b=>new SKRectI(
                            b.BoxPoints.Min(p=>p.X),b.BoxPoints.Min(p=>p.Y),b.BoxPoints.Max(p=>p.X),b.BoxPoints.Max(p=>p.Y))),workingBmp.Width,workingBmp.Height);
                        if(rects.Count is >0 and <=36)
                        {
                            var lines=new List<string>();
                            foreach(var box in rects)
                            {
                                ct.ThrowIfCancellationRequested();
                                using var crop=new SKBitmap();
                                var pad=Math.Clamp(box.Width/8,4,12);
                                var bounds=new SKRectI(Math.Max(0,box.Left-pad),Math.Max(0,box.Top-pad),
                                    Math.Min(workingBmp.Width,box.Right+pad),Math.Min(workingBmp.Height,box.Bottom+pad));
                                if(!workingBmp.ExtractSubset(crop,bounds))continue;
                                var line=ReadBubble(crop,ct);
                                if(line.Length>0)lines.Add(line);
                            }
                            if(lines.Count>0)return new OcrRecognitionOutcome(true,string.Join("\n",lines));
                        }
                    }
                    catch(Exception ex) when(ex is Microsoft.ML.OnnxRuntime.OnnxRuntimeException or IOException or InvalidDataException)
                    {
                        _readerFailed=true;
                    }
                }
                OcrResult result;
                try { result=engine.Detect(workingBmp,options,ct); }
                catch(Exception ex) when(engine==_gameEngine && ex is not OperationCanceledException)
                {
                    _gameUnavailable=true;
                    _gameEngine.Dispose();
                    _gameEngine=null;
                    result=GetOrCreateEngine(languageMode).Detect(workingBmp,options,ct);
                }
                var assembled = AssembleText(result, layoutMode, filterRuby);
                if(languageMode==OcrLanguageMode.JapaneseEnglish && layoutMode==OcrLayoutMode.Horizontal)
                {
                    if(gameCaption && !_readerFailed && assembled.Length is >0 and <=48 && MangaReader.Installed)
                        assembled=CheckGameLine(workingBmp,result,assembled,ct);
                    // On narrow strips the game recognizer sometimes returns only the first word.
                    if(gameCaption && engine==_gameEngine && sourceBitmap.Width>=sourceBitmap.Height*8 &&
                       sourceBitmap.Height<=96 && assembled.Length*sourceBitmap.Height<sourceBitmap.Width*.6)
                    {
                        var general=GetOrCreateEngine(languageMode).Detect(workingBmp,options,ct);
                        var other=AssembleText(general,layoutMode,false);
                        if(other.Length>assembled.Length && other.Any(c=>c is >= 'ぁ' and <= 'ヺ'))assembled=other;
                    }
                    if(!wholePage && (!gameCaption || assembled.Length*sourceBitmap.Height<sourceBitmap.Width*.65) &&
                        sourceBitmap.Width is >=180 and <=4096 &&
                        sourceBitmap.Height<=180 && sourceBitmap.Width>=sourceBitmap.Height*5)
                        assembled=RecoverLongLine(body??sourceBitmap,engine,options,assembled,ct);
                    if(body!=null && assembled.Contains('ー'))
                        assembled=System.Text.RegularExpressions.Regex.Replace(assembled,@"(?<=[ぁ-ゖ、。])([ァィゥェォ])(?=ー)",m=>((char)(m.Value[0]+1)).ToString());
                    assembled=RepairKana(assembled);
                }
                return new OcrRecognitionOutcome(true, assembled);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new OcrRecognitionOutcome(false, string.Empty, $"OCR 识别异常: {ex.Message}");
            }
            finally
            {
                body?.Dispose();
                _initLock.Release();
                if (ownsWorkingBmp)
                    workingBmp.Dispose();
            }
        }, ct).ConfigureAwait(false);
    }

    private string _lastRaw="",_lastRead="";
    private long _checkedAt;

    // The second recognizer expects a single dark-on-light Japanese line.
    // Keep other dialogue lines, labels, numeric counters and Latin HUD text intact.
    private string CheckGameLine(SKBitmap bitmap,OcrResult result,string original,CancellationToken ct)
    {
        var blocks=result.TextBlocks.Where(b=>!string.IsNullOrWhiteSpace(b.Text) && b.BoxPoints.Length>0)
            .Select(b=>(Text:b.Text.Trim(), Box:new SKRectI(b.BoxPoints.Min(p=>p.X),b.BoxPoints.Min(p=>p.Y),
                b.BoxPoints.Max(p=>p.X),b.BoxPoints.Max(p=>p.Y)))).OrderByDescending(b=>b.Box.Width).ToArray();
        if(blocks.Length==0)return original;
        var (text,box)=blocks[0];
        if(box.Height<10 || box.Width<box.Height || box.Width>box.Height*14 ||
            text.Length is <2 or >18 || !text.Any(IsJapanese) || !original.Contains(text))return original;
        // Discard only very small annotations immediately over this line.
        if(blocks.Skip(1).Any(b=>b.Box.Height*1.4>box.Height || b.Box.MidX<box.Left ||
            b.Box.MidX>box.Right || b.Box.Bottom>box.Top+box.Height*.35 ||
            b.Box.Bottom<box.Top-box.Height*.8))return original;
        if(!text.Any(c=>char.IsDigit(c) || char.IsLetter(c) && !IsJapanese(c)) &&
            blocks.Length==1 && !text.Contains('ゞ'))return original;
        // Avoid loading the secondary recognizer for results its acceptance
        // filter will always reject (timestamps, measurements, latin words).
        if(!CanCorrectGameLine(text))return original;
        if(original==_lastRaw && Environment.TickCount64-_checkedAt<1100)return _lastRead;
        var bounds=new SKRectI(Math.Max(0,box.Left-4),Math.Max(0,box.Top-2),
            Math.Min(bitmap.Width,box.Right+4),Math.Min(bitmap.Height,box.Bottom+2));
        using var crop=new SKBitmap();
        if(!bitmap.ExtractSubset(crop,bounds))return original;
        try
        {
            var candidate=ReadBubble(crop,ct,invert:true,limit:22);
            _lastRaw=original;
            _checkedAt=Environment.TickCount64;
            return _lastRead=UsefulCorrection(text,candidate)?candidate:text;
        }
        catch(Exception ex) when(ex is Microsoft.ML.OnnxRuntime.OnnxRuntimeException or IOException or InvalidDataException)
        {
            _readerFailed=true;
            return original;
        }
    }

    private static bool IsJapanese(char c)=>c is >= 'ぁ' and <= 'ヺ' or >= '一' and <= '鿿';
    internal static bool CanCorrectGameLine(string source)=>
        source.Length>0 && !(source.Any(char.IsDigit) && (char.IsDigit(source[0]) || source.Contains(':') || source.Contains('/'))) &&
        !System.Text.RegularExpressions.Regex.IsMatch(source,@"[0-9０-９]+[年月日時分秒人回個枚階点円％%]|[A-Za-z]{2,}");

    internal static bool UsefulCorrection(string source,string candidate)
    {
        if(!CanCorrectGameLine(source))return false;
        if(candidate.Length<2 || candidate.Length>source.Length+3 || candidate.Length*2<source.Length ||
           !candidate.Any(c=>c is >= 'ぁ' and <= 'ヺ') || candidate.Any(char.IsDigit) ||
           candidate.Any(c=>char.IsLetter(c) && !IsJapanese(c)))return false;
        int overlap=source.Where(IsJapanese).Distinct().Count(candidate.Contains);
        return overlap>=(source.Count(IsJapanese)>=5?2:1);
    }

    // Wide subtitle strips already contain enough pixels. Enlarging them first
    // causes the detector to shrink the whole line and miss the text.
    internal static bool IsMangaPage(int width,int height,OcrLayoutMode layout,bool manga) =>
        manga && layout==OcrLayoutMode.VerticalManga && width>=480 && height>=640 &&
        height>=width && (long)width*height>=420000;

    internal static bool NeedsUpscale(int width,int height)=>
        width<180 || height<90 && (height<38 || width<720);


    internal static string RepairKana(string text)
    {
        text=System.Text.RegularExpressions.Regex.Replace(text,@"(?<=[入出窓])ロ(?=[はがにをでのへかも。、！？]|$)","口");
        text=System.Text.RegularExpressions.Regex.Replace(text,@"(?<=[ァ-ヺ])-(?=[ァ-ヺ])","ー");
        // Distinguish the look-alike kana in kanji-stem volitional verb endings.
        text=System.Text.RegularExpressions.Regex.Replace(text,@"(?<=[一-鿿])ニ(?=う(?:[。、？！!?」』\s]|$))","こ");
        // Legacy large tsu in modern verb endings is a frequent OCR ambiguity.
        text=System.Text.RegularExpressions.Regex.Replace(text,@"(?<=[使言行待持思取作笑帰買走知入分立会乗送守見合切変終怒聞戻打食勝残困黙決張始])つ(?=[てた])","っ");
        text=System.Text.RegularExpressions.Regex.Replace(text,@"(?<=[ぁ-ゖァ-ヺ一-鿿])だつた","だった");
        text=System.Text.RegularExpressions.Regex.Replace(text,@"(?<=[なねよぞぁぇぉァェォ])一(?=[!！?？。]|$)","ー");
        text=System.Text.RegularExpressions.Regex.Replace(text,@"(?m)(?<=^[よやおえ])一つ(?=[しと])","ーっ");
        return System.Text.RegularExpressions.Regex.Replace(text,@"(?<=[ーてぞだ])つ(?=[!！?？])","っ");
    }

    // Detector, classifier and recognizer run consecutively. Their workers
    // should sleep between calls instead of competing with the game or each other.
    private static Microsoft.ML.OnnxRuntime.SessionOptions OcrOptions(int workers)
    {
        var options=new Microsoft.ML.OnnxRuntime.SessionOptions
        {
            IntraOpNumThreads=workers,InterOpNumThreads=1
        };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning","0");
        options.AddSessionConfigEntry("session.inter_op.allow_spinning","0");
        return options;
    }

    private RapidOcr? GameEngine()
    {
        if(_gameEngine!=null || _gameUnavailable)return _gameEngine;
        var (det,cls,_,_)=GetModelPaths(OcrLanguageMode.JapaneseEnglish);
        var rec=Path.Combine(AppPaths.OcrModelsDir,"ch_PP-OCRv5_rec_mobile.onnx");
        var keys=Path.Combine(AppPaths.OcrModelsDir,"ppocrv5_dict.txt");
        if(!File.Exists(rec) || !File.Exists(keys))return null;
        var next=new RapidOcr();
        try
        {
            using var options=OcrOptions(Math.Clamp(Environment.ProcessorCount/3,1,3));
            next.InitModels(det,cls,rec,keys,options);
            return _gameEngine=next;
        }
        catch
        {
            next.Dispose();
            _gameUnavailable=true;
            return null;
        }
    }

    private RapidOcr GetOrCreateEngine(OcrLanguageMode mode)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_engines.TryGetValue(mode,out var existing)) return existing;
        var (det, cls, rec, keys) = GetModelPaths(mode);
        var next = new RapidOcr();
        try
        {
            using var options=OcrOptions(Math.Clamp(Environment.ProcessorCount/2,2,4));
            next.InitModels(det,cls,rec,keys,options);
        }
        catch { next.Dispose(); throw; }
        return _engines[mode] = next;
    }

    internal static SKBitmap EnhanceContrast(SKBitmap input,bool dialogue=false)
    {
        // Stretch the central 98% of luminance. Keep flat backgrounds unchanged.
        using var map=input.PeekPixels();
        var output=new SKBitmap(input.Width,input.Height,SKColorType.Bgra8888,SKAlphaType.Premul);
        var pixels=System.Runtime.InteropServices.MemoryMarshal.Cast<byte,SKColor>(output.GetPixelSpan());
        var bins = new int[256];
        static int Gray(SKColor c) => (77 * c.Red + 150 * c.Green + 29 * c.Blue) >> 8;
        if(input.ColorType==SKColorType.Bgra8888 && input.RowBytes==input.Width*4)
            map.GetPixelSpan<SKColor>().CopyTo(pixels);
        else input.Pixels.AsSpan().CopyTo(pixels);
        foreach (var pixel in pixels) bins[Gray(pixel)]++;
        int low = 0, high = 255, tail = pixels.Length / 100;
        for (int count = 0; low < 255 && (count += bins[low]) <= tail; low++) { }
        for (int count = 0; high > 0 && (count += bins[high]) <= tail; high--) { }
        // A short caption may cover less than one percent of a wide bar.
        // Preserve isolated light or dark strokes instead of stretching the
        // background texture over the entire grayscale range.
        if(dialogue && (high<128 || low>127))
        {
            int sparse=Math.Max(4,pixels.Length/1000);
            if(high<128)
            {
                int peak=255;
                for(int n=0;peak>high && (n+=bins[peak])<=sparse;peak--){}
                if(peak-high>=60)high=peak;
            }
            else
            {
                int trough=0;
                for(int n=0;trough<low && (n+=bins[trough])<=sparse;trough++){}
                if(low-trough>=60)low=trough;
            }
        }
        if (high - low < 12) return output;
        for (int i = 0; i < pixels.Length; i++)
        {
            byte value = (byte)Math.Clamp((Gray(pixels[i]) - low) * 255 / (high - low), 0, 255);
            pixels[i] = new SKColor(value, value, value, pixels[i].Alpha);
        }
        if(dialogue)DialogueMarker.Clear(pixels,input.Width,input.Height);
        return output;
    }

    private static (string Det, string Cls, string Rec, string Keys) GetModelPaths(OcrLanguageMode mode)
    {
        string dir = AppPaths.OcrModelsDir;
        string det = Path.Combine(dir, "ch_PP-OCRv4_det_mobile.onnx");
        string cls = Path.Combine(dir, "ch_ppocr_mobile_v2.0_cls_mobile.onnx");
        if (mode == OcrLanguageMode.JapaneseEnglish)
        {
            return (
                det,
                cls,
                Path.Combine(dir, "japan_PP-OCRv4_rec_mobile.onnx"),
                Path.Combine(dir, "japan_dict.txt"));
        }

        return (
            det,
            cls,
            Path.Combine(dir, "ch_PP-OCRv4_rec_mobile.onnx"),
            Path.Combine(dir, "ppocr_keys_v1.txt"));
    }

    private static string AssembleText(OcrResult result, OcrLayoutMode layoutMode, bool filterRuby)
    {
        if (result.TextBlocks is null || result.TextBlocks.Length == 0)
            return string.Empty;

        var items = new List<OcrBlockBox>(result.TextBlocks.Length);
        foreach (var b in result.TextBlocks)
        {
            if (string.IsNullOrWhiteSpace(b.Text)) continue;
            if (b.CharScores is { Length: > 0 } scores && scores.Average() < 0.42f)
                continue;

            int minX = b.BoxPoints.Min(p => p.X);
            int maxX = b.BoxPoints.Max(p => p.X);
            int minY = b.BoxPoints.Min(p => p.Y);
            int maxY = b.BoxPoints.Max(p => p.Y);
            items.Add(new OcrBlockBox(
                b.Text.Trim(),
                minX,
                maxX,
                minY,
                maxY,
                (minX + maxX) * 0.5,
                (minY + maxY) * 0.5,
                Math.Max(1, maxX - minX),
                Math.Max(1, maxY - minY)));
        }

        return OrderBlocks(items, layoutMode, filterRuby);
    }

    internal static string OrderBlocks(List<OcrBlockBox> items, OcrLayoutMode layoutMode, bool filterRuby)
    {
        if(layoutMode==OcrLayoutMode.Horizontal)
        {
            items=items.Where(mark=>!mark.Text.All(c=>c is >= 'ぁ' and <= 'ヿ') ||
                !items.Any(body=>body.Width>body.Height*3 && body.Height>=mark.Height*1.55 &&
                    mark.CenterX>=body.MinX && mark.CenterX<=body.MaxX &&
                    mark.MaxY<=body.MinY+body.Height*.25 && body.MinY-mark.MaxY<body.Height*.6)).ToList();
        }
        if (filterRuby && layoutMode == OcrLayoutMode.VerticalManga)
        {
            items = items.Where(ruby => !ruby.Text.All(c => c is >= 'ぁ' and <= 'ヿ') ||
                !items.Any(body => body.Width >= ruby.Width * 1.8 &&
                    body.Height > body.Width && ruby.MinX >= body.MaxX - 2 &&
                    ruby.MinX - body.MaxX < body.Width * 0.7 &&
                    ruby.CenterY >= body.MinY && ruby.CenterY <= body.MaxY)).ToList();
        }
        if (items.Count == 0)
            return string.Empty;

        if (layoutMode == OcrLayoutMode.VerticalManga)
        {
            // Group vertical strips by overlapping X center (reading manga right-to-left)
            var sortedX = items.OrderByDescending(i => i.CenterX).ToList();
            var columns = new List<List<OcrBlockBox>>();
            foreach (var item in sortedX)
            {
                var col = columns.FirstOrDefault(c =>
                {
                    double colCenter = c.Average(x => x.CenterX);
                    double avgWidth = c.Average(x => x.Width);
                    return Math.Abs(item.CenterX - colCenter) <= Math.Max(avgWidth, item.Width) * 0.7;
                });
                if (col is null)
                    columns.Add([item]);
                else
                    col.Add(item);
            }

            var sbVert = new StringBuilder();
            foreach (var col in columns.OrderByDescending(c => c.Average(x => x.CenterX)))
            {
                foreach (var block in col.OrderBy(b => b.MinY))
                {
                    if (sbVert.Length > 0 && NeedsSpaceBetween(sbVert[^1], block.Text[0]))
                        sbVert.Append(' ');
                    sbVert.Append(block.Text);
                }
                sbVert.Append('\n');
            }
            return sbVert.ToString().Trim();
        }

        // Horizontal game subtitle / novel layout: top-to-bottom rows, left-to-right within row
        var sortedY = items.OrderBy(i => i.CenterY).ToList();
        var rows = new List<List<OcrBlockBox>>();
        foreach (var item in sortedY)
        {
            var row = rows.FirstOrDefault(r =>
            {
                double rowCenter = r.Average(x => x.CenterY);
                double avgHeight = r.Average(x => x.Height);
                return Math.Abs(item.CenterY - rowCenter) <= Math.Max(avgHeight, item.Height) * 0.55;
            });
            if (row is null)
                rows.Add([item]);
            else
                row.Add(item);
        }

        var lines = new List<string>(rows.Count);
        foreach (var row in rows.OrderBy(r => r.Average(x => x.CenterY)))
        {
            var sbRow = new StringBuilder();
            foreach (var block in row.OrderBy(b => b.MinX))
            {
                if (sbRow.Length > 0 && NeedsSpaceBetween(sbRow[^1], block.Text[0]))
                    sbRow.Append(' ');
                sbRow.Append(block.Text);
            }
            lines.Add(sbRow.ToString());
        }

        return string.Join("\n", lines).Trim();
    }

    private static bool NeedsSpaceBetween(char left, char right) =>
        (char.IsAsciiLetterOrDigit(left) && char.IsAsciiLetterOrDigit(right)) ||
        (char.IsAsciiLetter(left) && IsCjkOrKana(right)) ||
        (IsCjkOrKana(left) && char.IsAsciiLetter(right));

    private static bool IsCjkOrKana(char c) =>
        (c >= '\u3040' && c <= '\u30FF') || (c >= '\u4E00' && c <= '\u9FFF');

    public void Dispose()
    {
        _initLock.Wait();
        try
        {
            _disposed = true;
            _readerIdle?.Dispose();
            ReleaseEngines();
            _reader?.Dispose();
            _reader=null;
        }
        finally { _initLock.Release(); }
    }

    internal sealed record OcrBlockBox(
        string Text,
        int MinX,
        int MaxX,
        int MinY,
        int MaxY,
        double CenterX,
        double CenterY,
        int Width,
        int Height);
}
