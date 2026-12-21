using System.Diagnostics;
using Ether.Models;
using SkiaSharp;

namespace Ether.Services;

internal static class SubtitleBenchmark
{
    private sealed class FirstOutput(Stopwatch timer):IProgress<string>
    {
        internal long At;
        public void Report(string text){if(At==0 && text.Length>=5) At=timer.ElapsedMilliseconds;}
    }

    internal static async Task Run(string model)
    {
        var settings=new AppSettings{PrivacyMode=true,LocalLlmEnabled=true,UseBundledModel=true,
            Device="CPU",ModelPath=model,CacheTranslations=false};
        using var ocr=new OfflineOcrService();
        var dict=new OfflineDictionaryService();
        using var font=new SKFont(SKTypeface.FromFamilyName("Microsoft YaHei UI"),36);
        using var ink=new SKPaint{Color=SKColors.White,IsAntialias=true};
        var warm=LocalEngine.UseAsync(settings,Scene.Game,LocalEngine.ResolveModel(settings,Scene.Game),
            (_,_,_)=>Task.FromResult(true),default);
        try
        {
            foreach(string sample in new[]{"勇者が魔王を倒した！","雨が止んだら、駅まで行こう。","明日また会いましょう。","ここはどこですか？"})
            {
                using var image=new SKBitmap(680,110);
                using(var canvas=new SKCanvas(image))
                {
                    canvas.Clear(SKColors.Black);
                    canvas.DrawText(sample,18,68,SKTextAlign.Left,font,ink);
                }
                var timer=Stopwatch.StartNew();
                var result=await ocr.RecognizeAsync(image,OcrLayoutMode.Horizontal,OcrLanguageMode.JapaneseEnglish,default,true);
                if(!result.Success || result.Text.Length<2)throw new InvalidOperationException("OCR failed");
                result=result with {Text=SubtitleText.Normalize(result.Text,OcrLanguageMode.JapaneseEnglish)};
                long read=timer.ElapsedMilliseconds;
                var value=await Task.Run(()=>dict.Translate(result.Text,ChineseTargetLanguage.Japanese,Scene.Game));
                if(string.IsNullOrWhiteSpace(value.LiteralPreview))throw new InvalidOperationException("No preview");
                long preview=timer.ElapsedMilliseconds;
                await warm;
                var progress=new FirstOutput(timer);
                var final=await LocalLlmService.TranslateAsync(result.Text,value.DetectedLanguage,
                    ChineseTargetLanguage.Japanese,settings,default,Scene.Game,progress);
                if(string.IsNullOrWhiteSpace(final.Text))throw new InvalidOperationException(final.Message);
                Console.WriteLine($"OCR={read}ms preview={preview}ms partial={progress.At}ms final={timer.ElapsedMilliseconds}ms {result.Text} -> {final.Text}");
            }
        }
        finally { LocalEngine.Stop(); }
    }
}
