using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Ether.Services;

// Only built-in catalog entries can be installed. ZIP metadata never supplies a destination.
internal static class ExpansionPack
{
    internal static string Install(string archive,string data,CancellationToken token,IProgress<int>? progress=null)
    {
        using var zip=ZipFile.OpenRead(archive);
        var kind=zip.GetEntry("data/jm-runtime/worker.py")!=null?"jmanga":
            zip.GetEntry("data/voicevox/voicevox_core.dll")!=null?"voicevox":"models";
        var model=ResourceCatalog.Current.Models.Single(m=>m.Edition=="Pro");
        string[] groups=kind=="jmanga"?["jm-runtime","jmanga"]:[kind];
        var files=OfflineModules.Groups.Where(g=>groups.Contains(g.Id)).SelectMany(g=>g.Files).ToList();
        if(kind=="models")
        {
            string path="models/"+model.File;
            var entry=zip.GetEntry("data/"+path)??throw new InvalidDataException("请选择以太配套的单个扩展 ZIP");
            if(model.Bytes<=0 || entry.Length!=model.Bytes)throw new InvalidDataException("模型大小不匹配");
            files.Add(new(path,entry.Length,model.Sha256.ToUpperInvariant()));
        }
        if(zip.Entries.Any(e=>e.FullName.StartsWith("data/",StringComparison.OrdinalIgnoreCase) &&
           !groups.Any(g=>e.FullName.StartsWith("data/"+g+"/",StringComparison.Ordinal))))
            throw new InvalidDataException("请使用单独的扩展包，完整包可直接解压使用");
        var temp=Path.Combine(data,".install-"+Guid.NewGuid().ToString("N"));
        var staged=new List<(string From,string To)>();
        long done=0,total=files.Sum(f=>f.Size);
        int last=-1;
        byte[] buffer=new byte[131072];
        void Check(string path)
        {
            if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new IOException("无法安装到链接目录");
        }
        Check(data);
        Directory.CreateDirectory(temp);
        try
        {
            foreach(var file in files)
            {
                token.ThrowIfCancellationRequested();
                var entry=zip.GetEntry("data/"+file.Path);
                if(entry==null || entry.Length!=file.Size)throw new InvalidDataException("扩展包缺少文件或版本不符");
                string target=Path.Combine(temp,file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var input=entry.Open();
                using var output=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long copied=0;
                int n;
                while((n=input.Read(buffer))>0)
                {
                    token.ThrowIfCancellationRequested();
                    copied+=n;
                    if(copied>file.Size)throw new InvalidDataException("扩展文件过大");
                    output.Write(buffer,0,n);
                    hash.AppendData(buffer,0,n);
                    done+=n;
                    int percent=(int)(100*done/total);
                    if(percent!=last){last=percent;progress?.Report(percent);}
                }
                if(copied!=file.Size || Convert.ToHexString(hash.GetHashAndReset())!=file.Hash)
                    throw new InvalidDataException("扩展校验失败，未启用");
            }
            token.ThrowIfCancellationRequested();
            if(kind=="models")
            {
                var root=Path.Combine(data,"models");
                Directory.CreateDirectory(root);Check(root);
                var installed=Path.Combine(root,"installed");
                Directory.CreateDirectory(installed);Check(installed);
                if(File.Exists(Path.Combine(root,model.File)))throw new IOException("完整包已包含该模型");
                File.Move(Path.Combine(temp,"models",model.File),Path.Combine(installed,model.File));
            }
            else
            {
                foreach(var group in groups)
                {
                    string original=Path.Combine(data,group);
                    if(Directory.Exists(original))
                    {
                        Check(original);
                        foreach(var file in files.Where(f=>f.Path.StartsWith(group+"/",StringComparison.Ordinal)))
                        {
                            var path=Path.Combine(data,file.Path);
                            Check(path);
                            using var stream=File.OpenRead(path);
                            if(stream.Length!=file.Size || Convert.ToHexString(SHA256.HashData(stream))!=file.Hash)
                                throw new IOException("原有模块与发行版不一致，请先检查完整性");
                        }
                        continue;
                    }
                    staged.Add((Path.Combine(temp,group),original));
                }
                token.ThrowIfCancellationRequested();
                int moved=0;
                try
                {
                    foreach(var dir in staged){Directory.Move(dir.From,dir.To);moved++;}
                }
                catch
                {
                    while(moved>0){var dir=staged[--moved];Directory.Move(dir.To,dir.From);}
                    throw;
                }
            }
            return kind;
        }
        finally { if(Directory.Exists(temp))Directory.Delete(temp,true); }
    }
}
