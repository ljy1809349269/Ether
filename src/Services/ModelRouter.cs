using System.IO;
using Ether.Models;

namespace Ether.Services;

internal static class ModelRouter
{
    internal const string Manga = "@jmanga", General = "@general";
    internal static readonly (string Id,string Label)[] Slots = [
        ("short","日语短句"), ("long","日语长文"), ("game","日语游戏字幕"),
        ("manga","日语漫画"), ("other","中文与英文") ];
    internal static string Root => Path.Combine(AppPaths.DataDir,"jmanga");
    internal static string Runtime => Path.Combine(AppPaths.DataDir,"jm-runtime");
    internal static string Python => Path.Combine(Runtime,"runtime","python.exe");
    internal static IEnumerable<string> Files=>Expected.Keys;
    private static readonly Dictionary<string,(long Size,string Hash)> Expected=
        OfflineModules.Groups.Single(g=>g.Id=="jmanga").Files.ToDictionary(
            f=>f.Path["jmanga/".Length..],f=>(f.Size,f.Hash));

    internal static void ChangePack(bool remove,string path)
    {
        try { ChangePackCore(remove,path); }
        finally { Invalidate(); }
    }
    private static void ChangePackCore(bool remove,string path)
    {
        if(remove)
        {
            void Validate(string folder)
            {
                if((File.GetAttributes(folder)&FileAttributes.ReparsePoint)!=0)throw new IOException("目录包含链接，取消移除");
                foreach(var file in Directory.GetFiles(folder))
                    if(!Files.Contains(Path.GetRelativePath(Root,file).Replace('\\','/')) || (File.GetAttributes(file)&FileAttributes.ReparsePoint)!=0)
                        throw new IOException("目录包含额外文件，取消移除");
                foreach(var dir in Directory.GetDirectories(folder))
                {
                    if(Path.GetRelativePath(Root,dir) is not ("tokenizer" or "onnx"))throw new IOException("包含额外目录");
                    Validate(dir);
                }
            }
            Validate(Root);
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(Root,Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            return;
        }
        if(Directory.Exists(Root))throw new IOException("已有模型目录，请检查完整性");
        using var zip=System.IO.Compression.ZipFile.OpenRead(path);
        var temp=Root+"-"+Guid.NewGuid().ToString("N");
        try
        {
            foreach(var f in Files)
            {
                var entry=zip.GetEntry("data/jmanga/"+f)??zip.GetEntry(f);
                var expected=Expected[f];
                if(entry==null || entry.Length!=expected.Size)throw new IOException("需要完整的 JManga Fast v1 模型包");
                var to=Path.Combine(temp,f);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                using var input=entry.Open();
                using var output=File.Create(to);
                input.CopyTo(output);
                output.Position=0;
                if(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(output))!=expected.Hash)throw new IOException("模型校验失败");
            }
            Directory.Move(temp,Root);
        }
        finally {if(Directory.Exists(temp))Directory.Delete(temp,true);}
    }
    internal static bool HasRuntime=>File.Exists(Python) && File.Exists(Path.Combine(Runtime,"worker.py"));
    private static long _expires;
    private static bool _installed;
    internal static void Invalidate()=>Volatile.Write(ref _expires,0);
    internal static bool Installed
    {
        get
        {
            long now=Environment.TickCount64;
            if(now>=Volatile.Read(ref _expires))
            {
                _installed=HasRuntime && Files.All(f=>File.Exists(Path.Combine(Root,f)));
                Volatile.Write(ref _expires,now+1500);
            }
            return _installed;
        }
    }
    internal static string Slot(Scene scene,SourceLanguage language,string text)
    {
        if (language!=SourceLanguage.Japanese) return "other";
        if (scene==Scene.Game) return "game";
        if (scene==Scene.Manga) return "manga";
        return scene is Scene.Novel or Scene.Technical || text.Trim().Length>80 ? "long" : "short";
    }
    internal static bool JapaneseOnly(string name) =>
        Path.GetFileName(name).Contains("galtransl",StringComparison.OrdinalIgnoreCase) ||
        Path.GetFileName(name).Contains("murasaki",StringComparison.OrdinalIgnoreCase) ||
        Path.GetFileName(name).Contains("sakura",StringComparison.OrdinalIgnoreCase);
    internal static string Choose(AppSettings settings,string slot)
    {
        string selected = settings.ModelRoutes?.GetValueOrDefault(slot) ?? "";
        if (selected.Length==0) selected = settings.ModelPath ?? "";
        if (selected.Length>0 && selected!="@auto")
        {
            if (selected==Manga) return slot!="other" && Installed ? Manga : General;
            if (selected==General || (slot=="other" && JapaneseOnly(selected))) return General;
            return File.Exists(LocalEngine.Library.Resolve(selected)) ? selected : General;
        }
        if (slot=="other" || (slot=="long" && settings.InferencePreference!="Speed") || !Installed) return General;
        if (settings.InferencePreference=="Quality" && slot is "short" or "game") return General;
        return Manga;
    }
    internal static string Resolve(string choice,Scene scene)
    {
        if (choice==General) return LocalEngine.Library.Best(Scene.Novel);
        return LocalEngine.Library.Resolve(choice);
    }
    internal static string Label(string name)
    {
        if (name==Manga) return "JManga";
        if (name==General) return "通用 GGUF";
        if (string.IsNullOrEmpty(name)) return "智能自动";
        string stem=Path.GetFileNameWithoutExtension(name);
        if (stem.StartsWith("Qwen3.5-4B",StringComparison.OrdinalIgnoreCase))return "Qwen 4B";
        return stem.Length>16 ? stem[..15]+"…" : stem;
    }
}
