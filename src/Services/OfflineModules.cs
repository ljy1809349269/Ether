using System.IO;
using System.Security.Cryptography;

namespace Ether.Services;

// The package manifest is fixed. The local resource UI can additionally inspect installed
// models, without putting user file names or paths in diagnostic reports.
internal static class OfflineModules
{
    internal sealed record Asset(string Path,long Size,string Hash);
    internal sealed record Group(string Id,string Title,bool Optional,Asset[] Files);
    internal sealed record Status(Group Module,long Bytes,int Missing,int Invalid,bool Verified,bool Known=true)
    {
        public bool Absent=>Missing==Module.Files.Length && Module.Optional;
        public bool Ready=>Missing==0 && Invalid==0;
        public string Label=>Absent?"未安装":Invalid>0?$"{Invalid} 项异常":Missing>0?$"缺 {Missing} 项":!Known?"仅计大小":Verified?"已验证":"已就绪";
    }

    internal static readonly Group[] Groups=Load();
    private static Group[] Load()
    {
        using var reader=new StreamReader(typeof(OfflineModules).Assembly.GetManifestResourceStream("offline-files.tsv")!);
        if(reader.ReadLine()!="Module\tPath\tBytes\tSha256")throw new InvalidDataException("资源清单格式不正确");
        var assets=new Dictionary<string,List<Asset>>();
        var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while(reader.ReadLine() is {} line)
        {
            var f=line.Split('\t');
            if(f.Length!=4 || f[1].IndexOfAny(['\\',':'])>=0 || f[1].Split('/').Any(s=>s is "" or "." or "..") ||
               !paths.Add(f[1]) || !long.TryParse(f[2],out long size) || size<0 ||
               f[3].Length!=64 || !f[3].All(Uri.IsHexDigit) ||
               (f[0]=="dictionary" ? f[1] is not ("dict.sqlite" or "examples.sqlite") : !f[1].StartsWith(f[0]+"/",StringComparison.Ordinal)))
                throw new InvalidDataException("无效资源条目");
            if(!assets.TryGetValue(f[0],out var list))assets[f[0]]=list=[];
            list.Add(new(f[1],size,f[3].ToUpperInvariant()));
        }
        Group Module(string id,string title,bool optional=false)=>new(id,title,optional,assets[id].ToArray());
        return [Module("dictionary","离线词典"),Module("ocr","截图识别"),Module("engine","推理引擎"),
            Module("tts","日语朗读"),Module("voicevox","学习语音",true),
            Module("jmanga","JManga 模型",true),Module("jm-runtime","JManga 运行库",true)];
    }

    private static IEnumerable<Group> LocalModels(string root)
    {
        var dir=Path.Combine(root,"models");
        bool hasDefault=false;
        var main=ResourceCatalog.Current.Models.Single(m=>m.Edition=="Pro");
        if(Directory.Exists(dir) && !Linked(dir))
        {
            // Never scan reference paths, model caches or subdirectories belonging to the user.
            foreach(var folder in new[]{dir,Path.Combine(dir,"installed")})
            {
                if(!Directory.Exists(folder) || Linked(folder))continue;
                foreach(var path in Directory.EnumerateFiles(folder,"*.gguf").Order(StringComparer.OrdinalIgnoreCase))
                {
                    var name=Path.GetFileName(path);
                    var entry=ResourceCatalog.FindModel(name);
                    hasDefault|=entry==main;
                    string title=ModelRouter.Label(name)+(folder==dir?"":" · 副本");
                    var size=entry is {Bytes:>0}?entry.Bytes:Linked(path)?0:new FileInfo(path).Length;
                    yield return new("gguf",title,true,[new(Path.GetRelativePath(root,path),size,entry?.Sha256??"")]);
                }
            }
        }
        if(!hasDefault)yield return new("gguf",ModelRouter.Label(main.File),true,[new("models/"+main.File,main.Bytes,main.Sha256)]);
    }

    private static bool Linked(string path)=>(File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0;

    internal static async Task<List<Status>> InspectAsync(string root,bool verify,CancellationToken ct,
        IProgress<int>? progress=null,bool includeModels=false)
    {
        List<Status> results=[];
        var modules=includeModels?Groups.Concat(LocalModels(root)).ToArray():Groups;
        var present=new HashSet<Asset>();
        long done=0,total=0;
        int last=-1;
        foreach(var asset in modules.SelectMany(m=>m.Files))
        {
            ct.ThrowIfCancellationRequested();
            if(File.Exists(Path.Combine(root,asset.Path))){total+=asset.Size;present.Add(asset);}
        }
        void Report(long offset=0)
        {
            int percent=(int)(100*(done+offset)/Math.Max(total,1));
            if(percent!=last){progress?.Report(percent);last=percent;}
        }
        byte[]? buffer=null;
        foreach(var module in modules)
        {
            long bytes=0;
            int missing=0,invalid=0;
            bool known=module.Files.All(f=>f.Hash.Length>0);
            foreach(var file in module.Files)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var info=new FileInfo(Path.Combine(root,file.Path));
                    if(!info.Exists)missing++;
                    else if((info.Attributes & FileAttributes.ReparsePoint)!=0)invalid++;
                    else
                    {
                        bytes+=info.Length;
                        if(info.Length!=file.Size)invalid++;
                        else if(verify && known)
                        {
                            await using var stream=new FileStream(info.FullName,FileMode.Open,FileAccess.Read,
                                FileShare.ReadWrite|FileShare.Delete,65536,FileOptions.SequentialScan|FileOptions.Asynchronous);
                            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                            buffer??=new byte[256*1024];
                            int count;
                            while((count=await stream.ReadAsync(buffer.AsMemory(),ct).ConfigureAwait(false))!=0)
                            {
                                hash.AppendData(buffer,0,count);
                                if(present.Contains(file))Report(Math.Min(stream.Position,file.Size));
                            }
                            if(!string.Equals(Convert.ToHexString(hash.GetHashAndReset()),file.Hash,StringComparison.OrdinalIgnoreCase))invalid++;
                        }
                    }
                }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){invalid++;}
                if(present.Contains(file))done+=file.Size;
                Report();
            }
            results.Add(new(module,bytes,missing,invalid,verify && known,known));
        }
        return results;
    }
}
