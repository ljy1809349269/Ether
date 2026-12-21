using System.Diagnostics;
using Ether.Models;

namespace Ether.Services;

internal static class ModelTest
{
    internal static async Task<int> Run(string device,string model)
    {
        var settings = new AppSettings { LocalLlmEnabled=true, UseBundledModel=true, Device=device, ModelPath=model };
        settings.CacheTranslations=false;
        try
        {
            if(ModelRouter.Installed)
            {
                settings.ModelPath="";
                int last=0;
                foreach(string selected in new[]{"",model,ModelRouter.Manga})
                {
                    settings.ModelRoutes["game"]=selected;
                    var output=await LocalLlmService.TranslateAsync("今日はいい天気ですね。",SourceLanguage.Japanese,
                        ChineseTargetLanguage.Japanese,settings,default,Scene.Game);
                    var name=output.ModelLabel;
                    var pid=LocalEngine.Usage().Pid;
                    Console.WriteLine($"{name} {pid} {output.Text}");
                    if(pid==0 || (model.Length>0 && pid==last) || string.IsNullOrWhiteSpace(output.Text) ||
                        ((selected=="" || selected==ModelRouter.Manga)!=(name=="JManga") && model.Length>0))
                        throw new InvalidOperationException("路由或进程切换失败 "+output.Message);
                    last=pid;
                }
                settings.ModelRoutes.Clear();
                settings.ModelPath=model;
            }
            foreach (var (scene,lang,target,text) in new[] {
                (Scene.Game,SourceLanguage.Japanese,ChineseTargetLanguage.Japanese,"勇者が魔王を倒した！経験値を獲得した。"),
                (Scene.Manga,SourceLanguage.Japanese,ChineseTargetLanguage.Japanese,"いや、普通に考えてそれはないでしょ……"),
                (Scene.Web,SourceLanguage.English,ChineseTargetLanguage.Japanese,"That post went viral overnight."),
                (Scene.Novel,SourceLanguage.Chinese,ChineseTargetLanguage.Japanese,"我没想到会在这里遇见你。"),
                (Scene.Novel,SourceLanguage.Chinese,ChineseTargetLanguage.Japanese,"等雨停了，我们再去车站吧。"),
                (Scene.Game,SourceLanguage.Chinese,ChineseTargetLanguage.Japanese,"取得钥匙后，返回城堡。"),
                (Scene.Technical,SourceLanguage.Chinese,ChineseTargetLanguage.English,"请保留模型名称和文件路径。") })
            {
                var watch = Stopwatch.StartNew();
                var result = await LocalLlmService.TranslateAsync(text,lang,target,settings,default,scene);
                if (string.IsNullOrWhiteSpace(result.Text) || result.Text==text)
                    throw new InvalidOperationException(result.Message ?? "empty or unchanged translation");
                Console.WriteLine($"{device} {model} {scene} {watch.ElapsedMilliseconds}ms {result.Text}");
            }
            var context = new TranslationContext();
            settings.Glossary = "zh:アリス=爱丽丝";
            foreach (var line in new[]{ "アリスは駅へ向かった。","そこで友達に会った。","アリスの名前は {player} です。" })
            {
                var translated=await LocalLlmService.TranslateAsync(line,SourceLanguage.Japanese,
                    ChineseTargetLanguage.Japanese,settings,default,Scene.Manga,context:context);
                Console.WriteLine($"{line} -> {translated.Text}");
                if (string.IsNullOrWhiteSpace(translated.Text) ||
                    (line.Contains("アリス") && !translated.Text.Contains("爱丽丝")) ||
                    (line.Contains("{player}") && !translated.Text.Contains("{player}")))
                    throw new InvalidOperationException(translated.Message ?? "glossary mismatch");
            }
        }
        finally { LocalEngine.Stop(); }
        return LocalEngine.Running ? 1 : 0;
    }
}
