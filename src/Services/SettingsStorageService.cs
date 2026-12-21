using System.IO;
using System.Text.Json;
using Ether.Models;

namespace Ether.Services;

public sealed class SettingsStorageService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _settingsPath;

    public SettingsStorageService(string? customPath = null)
    {
        _settingsPath = customPath ?? AppPaths.SettingsPath;
    }

    internal string? LoadIssue { get; private set; }

    public AppSettings Load()
    {
        LoadIssue=null;
        try
        {
            using var document=JsonDocument.Parse(File.ReadAllText(_settingsPath));
            var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object || root.EnumerateObject().Any(p=>p.Value.ValueKind==JsonValueKind.Null))
                throw new JsonException();
            var settings=root.Deserialize<AppSettings>(JsonOptions) ?? throw new JsonException();
            if(settings.ExtraModels.Contains(null!) || settings.ModelRoutes.ContainsValue(null!) || settings.Shortcuts.ContainsValue(null!))
                throw new JsonException();
            settings.RecentDocuments=settings.RememberDocuments ? settings.RecentDocuments
                .Where(book=>book!=null && !string.IsNullOrWhiteSpace(book.Path) && Path.IsPathFullyQualified(book.Path) && book.Page>=1 && book.Count>=book.Page)
                .Take(5).ToList():[];
            settings.HistoryDays=Math.Clamp(settings.HistoryDays,1,365);
            settings.CacheLimitMb=Math.Clamp(settings.CacheLimitMb,StorageManager.MinCacheMb,StorageManager.MaxCacheMb);
            settings.ReadingSize=Math.Clamp(settings.ReadingSize,13,21);
            settings.GlassOpacity=Math.Clamp(settings.GlassOpacity,75,100);
            return settings;
        }
        catch(Exception ex) when(ex is FileNotFoundException or DirectoryNotFoundException){return new();}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LoadIssue="设置读取失败，当前更改仅本次有效。请检查 settings.json 后重启";
            return new AppSettings { PrivacyMode=true, MouseSelectionEnabled=false, GuideCompleted=true };
        }
    }

    public void Save(AppSettings settings)=>TrySave(settings);

    private readonly object _writeLock=new();
    private int _revision;

    // Snapshot on the dispatcher. A delayed write may never overwrite a newer
    // save (including the final synchronous save when the application exits).
    internal async Task SaveSoonAsync(AppSettings settings)
    {
        int revision=Interlocked.Increment(ref _revision);
        var snapshot=settings.Snapshot();
        await Task.Delay(120).ConfigureAwait(false);
        if(revision==Volatile.Read(ref _revision))TryWrite(snapshot,revision);
    }

    internal bool TrySave(AppSettings settings)=>TryWrite(settings,Interlocked.Increment(ref _revision));

    private bool TryWrite(AppSettings settings,int revision)
    {
        try
        {
            if(LoadIssue!=null)return false;
            var json=JsonSerializer.Serialize(settings,JsonOptions);
            lock(_writeLock)
            {
                if(revision!=Volatile.Read(ref _revision))return false;
                StorageManager.Write(_settingsPath,json);
                return true;
            }
        }
        catch
        {
            return false;
        }
    }
}
