using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ether.Models;

namespace Ether.Services;

internal sealed class StorageManager(string root)
{
    internal static StorageManager Current { get; }=new(AppPaths.LocalAppDataDir);
    internal const long MB = 1024*1024;
    private readonly object _cacheLock=new();
    private int _remainingEntries;
    private long _remainingBytes,_lastBudget,_recheckAt;
    private long _clearEpoch;
    internal long ClearEpoch=>Interlocked.Read(ref _clearEpoch);
    internal string HistoryPath => Path.Combine(root,"history.json");
    internal string SpeechDir => Path.Combine(root,"tts_cache");
    internal string TranslationDir => Path.Combine(root,"translations");
    private static readonly Regex Audio = new(@"^jp_[a-f0-9]{24}\.(?:wav|mp3)$");
    private static readonly Regex Translation = new(@"^tr_[a-f0-9]{64}\.json$");
    internal const int MinCacheMb=100,MaxCacheMb=500;
    private static long CacheShare(int limit,int parts,int ceiling)=>
        Math.Min(ceiling,Math.Clamp(limit,MinCacheMb,MaxCacheMb)*parts/3)*MB;
    internal static long SpeechBudget(int limit)=>CacheShare(limit,2,200);
    internal static long TranslationBudget(int limit)=>CacheShare(limit,1,100);

    internal static void Write(string path,string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.WriteAllText(temp,content);
            File.Move(temp,path,true);
        }
        finally { File.Delete(temp); }
    }

    private static IEnumerable<FileInfo> Files(string directory,Regex names)
    {
        var dir = new DirectoryInfo(directory);
        if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return [];
        return dir.EnumerateFiles().Where(f => names.IsMatch(f.Name) && !f.Attributes.HasFlag(FileAttributes.ReparsePoint));
    }

    internal (long Speech,long Translation,long History) Inspect()
    {
        lock(_cacheLock)return (Files(SpeechDir,Audio).Sum(f => f.Length),Files(TranslationDir,Translation).Sum(f=>f.Length),
            File.Exists(HistoryPath) ? new FileInfo(HistoryPath).Length : 0);
    }

    private string TranslationPath(string key)
    {
        var id = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        return Path.Combine(TranslationDir,$"tr_{id}.json");
    }

    internal string? ReadTranslation(string key,AppSettings settings)
    {
        if (settings.PrivacyMode || !settings.CacheTranslations) return null;
        try
        {
            var file = new FileInfo(TranslationPath(key));
            if (!file.Exists || file.Length > MB || file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-30) ||
                file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
            var value = JsonSerializer.Deserialize<string>(File.ReadAllText(file.FullName));
            file.LastWriteTimeUtc = DateTime.UtcNow;
            return value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal void SaveTranslation(string key,string text,AppSettings settings,long? epoch=null)
    {
        if (settings.PrivacyMode || !settings.CacheTranslations || string.IsNullOrWhiteSpace(text)) return;
        try
        {
            string data = JsonSerializer.Serialize(text);
            if (data.Length > MB) return;
            lock(_cacheLock)
            {
                if(settings.PrivacyMode || !settings.CacheTranslations || (epoch.HasValue && epoch.Value!=ClearEpoch))return;
                Write(TranslationPath(key),data);
                long budget=TranslationBudget(settings.CacheLimitMb);
                // Count overwrites as new entries. This can only trigger an earlier recount.
                _remainingBytes-=Math.Max(4096,System.Text.Encoding.UTF8.GetByteCount(data));
                if(--_remainingEntries<0 || _remainingBytes<0 || budget!=_lastBudget || Environment.TickCount64>=_recheckAt)
                    TrimLocked(settings.CacheLimitMb,false,translationOnly:true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal long Trim(int limit,bool clear=false)
    {
        lock(_cacheLock)
        {
            if(clear)Interlocked.Increment(ref _clearEpoch);
            return TrimLocked(limit,clear,translationOnly:false);
        }
    }

    private long TrimLocked(int limit,bool clear,bool translationOnly)
    {
        long released=0;
        _remainingEntries=0;
        (int Count,long Bytes) Reduce(IEnumerable<FileInfo> files,long budget,int days)
        {
            long total = 0;
            int count = 0;
            var cutoff=DateTime.UtcNow.AddDays(-days);
            var ordered=files.OrderByDescending(f=>f.LastWriteTimeUtc).ToArray();
            // After reaching the limit leave a small margin for subsequent translations.
            // This keeps long sessions from re-sorting the directory on every sentence.
            int maxEntries=4096;
            if(translationOnly)
            {
                if(ordered.Length>maxEntries)maxEntries-=32;
                if(ordered.Sum(f=>Math.Max(4096,f.Length))>budget)budget-=256*1024;
            }
            foreach (var f in ordered)
            {
                if (!clear && count < maxEntries && total+Math.Max(4096,f.Length) <= budget && f.LastWriteTimeUtc>=cutoff)
                { total+=Math.Max(4096,f.Length); count++; continue; }
                try { long size = f.Length; f.Delete(); released+=size; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    count++;
                    total+=Math.Max(4096,f.Length);
                }
            }
            return (count,total);
        }
        if(!translationOnly)Reduce(Files(SpeechDir,Audio),SpeechBudget(limit),90);
        long budget=TranslationBudget(limit);
        var used=Reduce(Files(TranslationDir,Translation),budget,30);
        _remainingEntries=4096-used.Count;
        _remainingBytes=budget-used.Bytes;
        _lastBudget=budget;
        _recheckAt=Environment.TickCount64+60_000;
        return released;
    }

    internal List<HistoryItem> LoadHistory(AppSettings settings) => LoadHistory(settings,out _);

    internal List<HistoryItem> LoadHistory(AppSettings settings,out bool trimmed)
    {
        trimmed=false;
        if(!settings.SaveHistory || settings.PrivacyMode)return [];
        try
        {
            using var stream=File.OpenRead(HistoryPath);
            if(stream.Length>50*MB)throw new IOException("历史文件超出 50 MB 限制");
            var items=JsonSerializer.Deserialize<List<HistoryItem>>(stream);
            if(items is null || items.Any(i=>i is null || i.SourceText is null || i.PreviewText is null))
                throw new JsonException("历史记录格式异常，已保护原文件");
            var recent=Recent(items,settings).ToList();
            trimmed=recent.Count!=items.Count;
            return recent;
        }
        catch(Exception ex) when(ex is FileNotFoundException or DirectoryNotFoundException){return [];}
    }

    private static IEnumerable<HistoryItem> Recent(IEnumerable<HistoryItem> items, AppSettings settings)
    {
        var earliest = DateTime.Now.AddDays(-Math.Clamp(settings.HistoryDays,1,365));
        return items.Where(i => i != null && i.Timestamp>=earliest).Take(500);
    }

    internal void SaveHistory(IEnumerable<HistoryItem> items, AppSettings settings)
    {
        if (settings.PrivacyMode || !settings.SaveHistory) return;
        var list = Recent(items,settings).ToList();
        var data = JsonSerializer.Serialize(list);
        while (data.Length > 50*MB && list.Count>0)
        {
            list.RemoveRange(list.Count/2,list.Count-list.Count/2);
            data = JsonSerializer.Serialize(list);
        }
        Write(HistoryPath,data);
    }

    // Only copy durable application data. Never merge a different user's existing profile.
    internal void CopyProfile(string destination)
    {
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        if (Directory.Exists(target) && (Directory.EnumerateFileSystemEntries(target).Any() ||
            File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint)))
            throw new IOException("目标数据目录不为空或为链接，请选择新的空目录。");
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (target.Equals(source,StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith(source+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            throw new IOException("请选择当前数据目录以外的位置。");
        Directory.CreateDirectory(target);
        void Copy(string file)
        {
            if (!File.Exists(file)) return;
            if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("请先手动处理用户数据中的链接文件");
            var to = Path.Combine(target,Path.GetRelativePath(root,file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file,to,false);
            using var a = File.OpenRead(file);
            using var b = File.OpenRead(to);
            if (!SHA256.HashData(a).SequenceEqual(SHA256.HashData(b))) throw new IOException("数据校验失败");
        }
        foreach (var name in new[]{"settings.json","history.json","vocab.json","reading.json"}) Copy(Path.Combine(root,name));
        var user = Path.Combine(root,"user_dicts");
        if (Directory.Exists(user))
        {
            if (File.GetAttributes(user).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("无法自动迁移链接词库");
            foreach (var f in Directory.EnumerateFiles(user)) Copy(f);
        }
    }
}
