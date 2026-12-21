using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Ether.Services;
using Microsoft.Win32;

namespace Ether.Views;

public partial class MainWindow
{
    private readonly StorageManager _storage = StorageManager.Current;
    private readonly DispatcherTimer _historySaveTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _cacheTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _historyDirty;
    private bool _historyHealthy = true;

    private bool TryStorage(Action operation)
    {
        try { operation(); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            StatusBarLeftText.Text = "存储操作失败";
            SpaceText.Text = ex.Message;
            return false;
        }
    }

    private void InitStorage(bool preview)
    {
        ApplyPrivacy();
        if (preview) return;
        _historySaveTimer.Tick += (_,_) => FlushHistory();
        _cacheTimer.Tick += (_,_) => { _cacheTimer.Stop(); TrimStorage(false); };
        LoadHistory();
        TrimStorage(false);
        RefreshLibraryState();
    }

    private void ApplyPrivacy()
    {
        ContextCheck.IsEnabled = !_settings.PrivacyMode;
        TranslateCacheCheck.IsEnabled = !_settings.PrivacyMode;
        SaveHistoryCheck.IsEnabled = !_settings.PrivacyMode;
        HistoryDays.IsEnabled = !_settings.PrivacyMode && _settings.SaveHistory;
        SpeechService.PrivatePlayback = _settings.PrivacyMode;
        SpeechService.CacheBudget = StorageManager.SpeechBudget(_settings.CacheLimitMb);
    }

    private void LoadHistory()
    {
        _historyHealthy = TryStorage(() => {
            foreach (var entry in _storage.LoadHistory(_settings,out _historyDirty)) _historyItems.Add(entry);
        });
    }

    private bool FlushHistory()
    {
        _historySaveTimer.Stop();
        if(!_historyHealthy)return false;
        if(!_historyDirty || !_settings.SaveHistory || _settings.PrivacyMode)return true;
        if(!TryStorage(()=>_storage.SaveHistory(_historyItems,_settings)))return false;
        _historyDirty=false;
        return true;
    }

    private void QueueHistoryWrite()
    {
        if(!_settings.SaveHistory || !_historyHealthy || _settings.PrivacyMode)return;
        _historyDirty=true;
        if(!_historySaveTimer.IsEnabled)_historySaveTimer.Start();
    }

    private void StorageChanged(object sender,RoutedEventArgs e)
    {
        if (_isInitializingUi) return;
        bool privacy = PrivateCheck.IsChecked == true;
        bool changed = privacy != _settings.PrivacyMode;
        bool wasSaving = _settings.SaveHistory;
        if (changed || (wasSaving && SaveHistoryCheck.IsChecked != true)) FlushHistory();
        _settings.PrivacyMode = privacy;
        if(changed)RefreshBooks();
        if(changed)
        {
            if(privacy)
            {
                _recentCaptions.Clear();
                ForgetClearedText();
                ForgetRemovedWord();
                HistorySearchBox.Clear();
                VocabSearchBox.Clear();
                _glmTestCancel?.Cancel();
                if(_settings.OnlineEnabled)LeaveCloud();
                CloudGateway.CancelAll();
            }
            ShowCloudStatus();
            RefreshHomeControls();
        }
        _settings.CacheTranslations = TranslateCacheCheck.IsChecked == true;
        _settings.SaveHistory = SaveHistoryCheck.IsChecked == true;
        _settings.HistoryDays = (int)HistoryDays.Value;
        _settings.CacheLimitMb = (int)CacheSize.Value;
        if (changed)
        {
            _=ReleaseWorkerAsync();
            SyncMonitorInput();
            RefreshActiveSubtitle();
            UpdateLocalLlmBoxVisualState();
            SpeechService.StopAllAudio();
            _historyItems.Clear();
            _lastClipboardText = "";
        }
        if (!privacy && (changed || (!wasSaving && _settings.SaveHistory)))
        {
            _historyItems.Clear();
            LoadHistory();
        }
        ApplyPrivacy();
        if(sender is System.Windows.Controls.Slider)_=_settingsStorage.SaveSoonAsync(_settings);
        else _settingsStorage.Save(_settings);
        _cacheTimer.Stop();
        _cacheTimer.Start();
    }

    private void RefreshSpace_Click(object sender,RoutedEventArgs e) => ShowSpace();

    private int _spaceRequest;
    private readonly SemaphoreSlim _spaceQueue=new(1,1);
    private void ShowSpace()=>RefreshSpace(false,false);

    private async void RefreshSpace(bool trim,bool clear)
    {
        int request=++_spaceRequest;
        int limit=_settings.CacheLimitMb;
        ProfilePath.Text=(AppPaths.LocalAppDataDir==AppPaths.PortableRoot?"便携 · ":"数据 · ")+AppPaths.LocalAppDataDir;
        if(_settingsStorage.LoadIssue is {} warning)ProfilePath.Text=warning+"\n"+ProfilePath.Text;
        if(clear)CleanCacheButton.IsEnabled=false;
        SpaceText.Text=clear?"正在清理缓存…":"正在统计占用…";
        await _spaceQueue.WaitAsync();
        try
        {
            if(_isExplicitExit || (!trim && request!=_spaceRequest))return;
            var (freed,usage)=await Task.Run(()=>
            {
                long released=trim?_storage.Trim(limit,clear):0L;
                return (released,_storage.Inspect());
            });
            if(_isExplicitExit)return;
            string Size(long n)=>$"{n/(double)StorageManager.MB:0.##} MB";
            if(clear)StatusBarLeftText.Text=$"已释放 {Size(freed)}";
            if(request==_spaceRequest)
                SpaceText.Text=$"语音 {Size(usage.Speech)}    翻译 {Size(usage.Translation)}    历史 {Size(usage.History)}\n可清理 {Size(usage.Speech+usage.Translation)}";
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if(request==_spaceRequest)SpaceText.Text="无法读取缓存 · "+ex.Message;
            if(clear)StatusBarLeftText.Text="清理缓存失败";
        }
        finally
        {
            _spaceQueue.Release();
            if(clear)CleanCacheButton.IsEnabled=true;
        }
    }

    private void TrimStorage(bool clear)
    {
        if (!clear && _settings.SaveHistory && !_settings.PrivacyMode && _historyHealthy)
        {
            var cutoff = DateTime.Now.AddDays(-_settings.HistoryDays);
            foreach(var item in _historyItems.Where(i=>i.Timestamp<cutoff).ToArray())
                _historyDirty |= _historyItems.Remove(item);
            if(_historyDirty)FlushHistory();
        }
        RefreshSpace(true,clear);
    }

    private void Clean_Click(object sender,RoutedEventArgs e) => TrimStorage(true);

    private void Migrate_Click(object sender,RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择目标父目录，将新建 EtherData" };
        if (dialog.ShowDialog(this) == true)
            ChangeStorage(Path.Combine(dialog.FolderName,"EtherData"),false);
    }

    private void SwitchStorage_Click(object sender,RoutedEventArgs e) =>
        ChangeStorage(AppPaths.LocalAppDataDir == AppPaths.PortableRoot ? AppPaths.StandardRoot : AppPaths.PortableRoot,true);

    private void ChangeStorage(string destination,bool switchMode)
    {
        bool existing = false;
        if (!TryStorage(() => existing = Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any())) return;
        string action = existing && switchMode ? "切换到此目录原有的用户数据，不合并当前数据。" :
            "复制并校验设置、生词、已保存历史和自定义词库。缓存不迁移。";
        if (!Confirm("变更存储位置？", $"{action}\n{destination}\n\n原目录保留。完成后退出以太，下次启动生效。", "确认并退出")) return;
        if (!_historyHealthy)
        {
            NotifyUser("无法读取当前历史文件，请先备份或处理该文件。");
            return;
        }
        if(_vocabStorage.LoadIssue!=null || !FlushHistory() || !_settingsStorage.TrySave(_settings))
        {
            StatusBarLeftText.Text="数据未能完整保存，已取消迁移";
            return;
        }
        if (TryStorage(() => {
            if (!existing || !switchMode) _storage.CopyProfile(destination);
            string value = destination == AppPaths.PortableRoot ? "portable" :
                destination == AppPaths.StandardRoot ? "standard" : destination;
            StorageManager.Write(AppPaths.LocationFile,value);
        })) ExitApplication();
    }
}
