using System.IO;
using System.Security.Cryptography;

namespace Ether.Services;

// Only files installed in this dedicated subdirectory are eligible for removal.
// The path stored in settings remains relative when the portable app moves.
internal sealed class ModelLibrary(string root)
{
    private const string Folder="installed";
    private string InstalledDir=>Path.Combine(root,Folder);
    internal static string Relative(string file)=>Path.Combine(Folder,file);
    internal static bool IsManaged(string name)=>!string.IsNullOrWhiteSpace(name) &&
        name==Relative(Path.GetFileName(name)) && ResourceCatalog.FindModel(Path.GetFileName(name))!=null;

    internal string Resolve(string name)
    {
        if(Path.IsPathFullyQualified(name)) return name;
        return Path.Combine(root,IsManaged(name)?name:Path.GetFileName(name));
    }

    internal IEnumerable<string> Discover()
    {
        if(Directory.Exists(root))
            foreach(var file in Directory.EnumerateFiles(root,"*.gguf").Order())
                yield return Path.GetFileName(file);
        foreach(var entry in ResourceCatalog.Current.Models)
            if(File.Exists(Path.Combine(InstalledDir,entry.File))) yield return Relative(entry.File);
    }

    internal string Best(Models.Scene scene)=>ResourceCatalog.PreferredModels(scene)
        .SelectMany(file=>new[]{Resolve(file),Resolve(Relative(file))}).FirstOrDefault(File.Exists)??"";

    private static void CheckDirectory(string directory)
    {
        if(File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("此目录为链接，无法管理模型。请使用引用模式。");
    }

    internal static async Task<string> HashAsync(string file,CancellationToken token=default)
    {
        await using var stream=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read,131072,true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream,token)).ToLowerInvariant();
    }

    internal async Task<string> InstallAsync(string source,CancellationToken token)
    {
        var entry=ResourceCatalog.FindModel(Path.GetFileName(source)) ??
            throw new IOException("清单中没有这个模型，请使用引用功能。");
        if(!LocalEngine.LooksLikeModel(source)) throw new IOException("文件不是有效 GGUF。");
        if(File.Exists(Resolve(entry.File))) throw new IOException("发行包已包含同名模型，无需重复安装。");
        Directory.CreateDirectory(root);
        CheckDirectory(root);
        Directory.CreateDirectory(InstalledDir);
        CheckDirectory(InstalledDir);
        string name=Relative(entry.File);
        string dest=Resolve(name);
        if(File.Exists(dest)) throw new IOException("此模型已安装。");
        string temp=Path.Combine(InstalledDir,Guid.NewGuid().ToString("N")+".partial");
        await using var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read,131072,true);
        try
        {
            await using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None,131072,true))
                await input.CopyToAsync(output,token);
            if(await HashAsync(temp,token)!=entry.Sha256) throw new IOException("SHA-256 不匹配，未安装。");
            token.ThrowIfCancellationRequested();
            File.Move(temp,dest);
            return name;
        }
        finally { if(File.Exists(temp)) File.Delete(temp); }
    }

    internal async Task RecycleAsync(string name)
    {
        if(!IsManaged(name)) throw new IOException("仅能移除通过以太安装的模型。");
        CheckDirectory(root);
        CheckDirectory(InstalledDir);
        string path=Resolve(name);
        if(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) ||
            await HashAsync(path)!=ResourceCatalog.FindModel(Path.GetFileName(path))!.Sha256)
            throw new IOException("文件已变更，未执行移除。");
        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path,
            Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
            Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin,
            Microsoft.VisualBasic.FileIO.UICancelOption.ThrowException);
    }
}
