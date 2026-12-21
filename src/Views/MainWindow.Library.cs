using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Ether.Models;
using Ether.Services;
using Microsoft.Win32;

namespace Ether.Views;

public partial class MainWindow
{
    private void UpdateHistoryTranslation(string text,string final,SourceLanguage source,ChineseTargetLanguage? target,string? review=null)
    {
        if(_settings.PrivacyMode)return;
        var key=text.Trim();
        var entry=_historyItems.FirstOrDefault(x=>x.Matches(key,source,target));
        if(entry==null)return;
        review??=ScenePolicy.ReviewNote(source,key,final);
        if(entry.PreviewText==final && entry.Review==review)return;
        _historyItems[_historyItems.IndexOf(entry)]=new HistoryItem{
            Source=source,Target=target,Timestamp=entry.Timestamp,SourceMode=entry.SourceMode,SourceText=key,PreviewText=final,Review=review};
        QueueHistoryWrite();
    }

    private void RecordHistory(string mode, string sourceText, string previewText,SourceLanguage source=SourceLanguage.Auto,ChineseTargetLanguage? target=null,string? review=null)
    {
        if (_settings.PrivacyMode) return;
        var cleanSrc = (sourceText ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleanSrc)) return;

        if (_historyItems.Count > 0 && _historyItems[0].Matches(cleanSrc,source,target))
        {
            if(!string.IsNullOrWhiteSpace(previewText))UpdateHistoryTranslation(cleanSrc,previewText,source,target,review);
            return;
        }

        _historyItems.Insert(0, new HistoryItem
        {
            Source=source,Target=target,Timestamp = DateTime.Now,
            SourceMode = mode,
            SourceText = cleanSrc,
            Review=review??ScenePolicy.ReviewNote(source,cleanSrc,previewText),
            PreviewText = previewText
        });
        while (_historyItems.Count > (_settings.SaveHistory ? 500 : 50))
            _historyItems.RemoveAt(_historyItems.Count - 1);
        QueueHistoryWrite();
    }

    private bool IsSaved(TokenSegment? token) => token?.Entry is {} entry &&
        _vocabItems.Any(v=>v.Language==entry.Language && v.Headword==entry.Headword && v.Reading==entry.Reading);

    private void RefreshMainStar()
    {
        bool saved=IsSaved(_selectedMainToken);
        if(saved)MainSaveStarPath.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,"IosAmberBrush");
        else MainSaveStarPath.Fill=Brushes.Transparent;
        MainSaveWordBtn.ToolTip=saved?"已收藏":"加入生词本";
    }

    private void SaveVocabItem(VocabItem item)
    {
        if(_vocabStorage.LoadIssue is {} error){StatusBarLeftText.Text=error;return;}
        if (!_vocabItems.Any(v => v.Language == item.Language && v.Headword == item.Headword && v.Reading == item.Reading))
        {
            if(!TryStorage(()=>_vocabStorage.Save(_vocabItems.Prepend(item))))return;
            _vocabItems.Insert(0, item);
            RefreshVocabHeader();
            StatusBarLeftText.Text = $"已收藏: {item.Headword}";
        }
        else
        {
            StatusBarLeftText.Text = $"生词本已有: {item.Headword}";
        }
    }

    private void RefreshVocabHeader()
    {
        RefreshMainStar();
        _popupWindow?.RefreshStar();
        _monitorPopup?.RefreshStar();
        NavVocabText.Text = $"生词 {_vocabItems.Count}";
        RefreshLibraryState();
    }

    private void MainCopyWordBtn_Click(object sender, RoutedEventArgs e)
    {
        var word = _selectedMainToken?.Entry?.Headword ?? _selectedMainToken?.Surface ?? string.Empty;
        var reading = _selectedMainToken?.Entry?.Reading;
        var payload = !string.IsNullOrWhiteSpace(reading) && reading != word
            ? $"{word} [{reading}]"
            : word;
        if (!string.IsNullOrWhiteSpace(payload))
        {
            if(!TrySetClipboardText(payload)){StatusBarLeftText.Text="剪贴板忙，请重试";return;}
            StatusBarLeftText.Text = $"已复制: {payload}";
        }
    }

    private void SetMainTarget(ChineseTargetLanguage target)
    {
        _homeChinese=false;
        _session.Target=target;
        _settings.DefaultZhTarget = _session.Target;
        _settingsStorage.Save(_settings);
        RenderMainTranslation(MainInputBox.Text);
    }

    private void MainSaveWordBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMainToken?.Entry is null) return;
        var entry = _selectedMainToken.Entry;
        SaveVocabItem(new VocabItem
        {
            Headword = entry.Headword,
            Reading = entry.Reading,
            Romaji = entry.Romaji,
            Pos = entry.Pos,
            MeaningZh = entry.MeaningZh,
            ExampleContext = MainInputBox.Text.Trim(),
            Language = entry.Language,
            SavedAt = DateTime.Now
        });
        RefreshMainStar();
    }

    private void ExportVocabCsv_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Filter = "CSV 文件 (*.csv)|*.csv",
            FileName = $"ether_vocab_{DateTime.Now:yyyyMMdd}.csv"
        };
        if (dlg.ShowDialog() == true)
        {
            var items=VisibleWords();
            if(items.Count==0 || !TryStorage(()=>_vocabStorage.ExportCsv(dlg.FileName,items)))return;
            StatusBarLeftText.Text=$"已导出 {items.Count} 词 · {Path.GetFileName(dlg.FileName)}";
        }
    }

    private void ExportVocabAnki_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Filter = "Anki 制表符卡片 (*.txt)|*.txt",
            FileName = $"ether_anki_{DateTime.Now:yyyyMMdd}.txt"
        };
        if (dlg.ShowDialog() == true)
        {
            var items=VisibleWords();
            if(items.Count==0 || !TryStorage(()=>_vocabStorage.ExportAnkiTsv(dlg.FileName,items)))return;
            StatusBarLeftText.Text=$"已导出 {items.Count} 张卡片 · {Path.GetFileName(dlg.FileName)}";
        }
    }

    private async void SpeakSelectedVocab_Click(object sender, RoutedEventArgs e)
    {
        if (VocabListBox.SelectedItem is VocabItem item)
        {
            var speakText = item.Language == "jp" && !string.IsNullOrWhiteSpace(item.Reading)
                ? item.Reading
                : item.Headword;
            StatusBarLeftText.Text = $"正在朗读: {item.Headword}...";
            ReadingSessionController.Reset();
            var outcome = await SpeechService.SpeakAsync(speakText, item.Language);
            StatusBarLeftText.Text = !string.IsNullOrEmpty(outcome.Hint)
                ? outcome.Hint
                : (outcome.Spoke ? $"已朗读: {item.Headword}" : "朗读未成功");
        }
    }

    private bool FilterVocabItem(object obj)
    {
        if (obj is not VocabItem item) return false;
        var q = VocabSearchBox?.Text.Trim();
        if (string.IsNullOrEmpty(q)) return true;

        return item.Headword.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               item.Reading.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               item.Romaji?.Contains(q, StringComparison.OrdinalIgnoreCase)==true ||
               item.MeaningZh.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private List<VocabItem> VisibleWords()=>_vocabView.Cast<VocabItem>().ToList();

    private bool FilterHistoryItem(object obj)
    {
        if(obj is not HistoryItem item)return false;
        var query=HistorySearchBox.Text.Trim();
        return query.Length==0 || item.SourceText.Contains(query,StringComparison.OrdinalIgnoreCase) ||
            item.PreviewText.Contains(query,StringComparison.OrdinalIgnoreCase) ||
            item.SourceLabel.Contains(query,StringComparison.OrdinalIgnoreCase);
    }

    private void LibrarySearchChanged(object sender,TextChangedEventArgs e)
    {
        if(_historyView==null || _vocabView==null)return;
        var history=sender==HistorySearchBox;
        var list=history?HistoryListBox:VocabListBox;
        list.SelectedItem=null;
        (history?_historyView:_vocabView).Refresh();
        if(list.HasItems)list.ScrollIntoView(list.Items[0]);
        RefreshLibraryState();
    }

    private void RefreshLibraryState()
    {
        bool filteringHistory=!string.IsNullOrWhiteSpace(HistorySearchBox.Text);
        bool filteringWords=!string.IsNullOrWhiteSpace(VocabSearchBox.Text);
        int histories=((CollectionView)_historyView).Count,words=((CollectionView)_vocabView).Count;
        HistoryCountTitle.Text=filteringHistory?$"匹配 {histories} / {_historyItems.Count} 条":$"最近翻译 · {histories} 条";
        VocabCountTitle.Text=filteringWords?$"匹配 {words} / {_vocabItems.Count}":"生词本 · "+words;
        HistoryEmpty.Text=_settings.PrivacyMode?"隐私模式下不会记录翻译":
            !_historyHealthy?"历史记录读取失败，原文件已保留":
            filteringHistory?"没有找到匹配记录，试试其他关键词":"最近的翻译记录会显示在这里";
        VocabEmpty.Text=_vocabStorage.LoadIssue??(filteringWords?"没有找到匹配的生词，试试其他关键词":"点击词语旁的星标，即可收藏生词");
        VocabReadAllBtn.IsEnabled=words>0 || (_reading.Mode==3 && SpeechService.IsSpeaking);
        if(_currentTab==1)
            ClearHistoryButton.IsEnabled=_historyItems.Count!=0 || (!_settings.PrivacyMode && File.Exists(_storage.HistoryPath));
    }

    private void ClearHistory_Click(object sender,RoutedEventArgs e)
    {
        bool disk=File.Exists(_storage.HistoryPath);
        string question = disk ? "将删除当前列表和磁盘上的全部历史记录。" : $"将清空本次使用中的全部 {_historyItems.Count} 条记录。";
        if (!string.IsNullOrWhiteSpace(HistorySearchBox.Text)) question += "不匹配当前搜索的记录也会删除。";
        question += "此操作无法撤销。";
        if (!Confirm("清空全部历史？", question, "清空全部", destructive: true)) return;
        if(disk && !TryStorage(()=>File.Delete(_storage.HistoryPath)))return;
        _historyHealthy=true;
        _historyDirty=false;
        _historyItems.Clear();
        _historySaveTimer.Stop();
        HistorySearchBox.Clear();
        RefreshLibraryState();
        StatusBarLeftText.Text="已清空历史记录";
    }

    private void OpenLibraryEntry(string text,HistoryItem? history=null)
    {
        _homeSource=SourceLanguage.Auto;
        _homeChinese=false;
        _capturedScene=null;
        _session.Context.Clear();
        MainInputBox.Text=text;
        _replaySource=history is { Source:not SourceLanguage.Auto }?history.Source:null;
        ShowTask(Scene.Auto);
        SwitchNavTab(0);
        RenderMainTranslation(text,history:history);
    }

    private void OpenLibraryItem(object item)
    {
        if(item is HistoryItem history)OpenLibraryEntry(history.SourceText,history);
        else if(item is VocabItem word)
            OpenLibraryEntry(string.IsNullOrWhiteSpace(word.ExampleContext)?word.Headword:word.ExampleContext);
    }

    private void HistoryListBox_MouseUp(object sender,MouseButtonEventArgs e)
    {
        if(e.OriginalSource is DependencyObject target &&
            ItemsControl.ContainerFromElement(HistoryListBox,target) is ListBoxItem {IsSelected:true,DataContext:HistoryItem item})
        {
            e.Handled=true;
            OpenLibraryItem(item);
        }
    }

    private readonly DispatcherTimer _vocabUndoTimer=new(){Interval=TimeSpan.FromSeconds(8)};
    private (VocabItem Word,int Index)? _removedWord;
    private void ForgetRemovedWord()
    {
        _vocabUndoTimer.Stop();
        _removedWord=null;
        UndoVocab.Visibility=Visibility.Collapsed;
    }

    private void UndoVocab_Click(object sender,RoutedEventArgs e)
    {
        if(_removedWord is not {} removed)return;
        var word=removed.Word;
        if(!_vocabItems.Any(v=>v.Language==word.Language && v.Headword==word.Headword && v.Reading==word.Reading))
        {
            int index=Math.Min(removed.Index,_vocabItems.Count);
            var list=_vocabItems.ToList();
            list.Insert(index,word);
            if(!TryStorage(()=>_vocabStorage.Save(list)))return;
            _vocabItems.Insert(index,word);
            RefreshVocabHeader();
        }
        ForgetRemovedWord();
        StatusBarLeftText.Text=$"已恢复「{word.Headword}」";
    }

    private void DeleteVocab_Click(object sender, RoutedEventArgs e)
    {
        if(VocabListBox.SelectedItem is not VocabItem selected)return;
        if(!TryStorage(()=>_vocabStorage.Save(_vocabItems.Where(v=>v!=selected))))return;
        ForgetRemovedWord();
        _removedWord=(selected,_vocabItems.IndexOf(selected));
        _vocabItems.Remove(selected);
        RefreshVocabHeader();
        UndoVocab.Visibility=Visibility.Visible;
        _vocabUndoTimer.Start();
        StatusBarLeftText.Text=$"已移除「{selected.Headword}」";
    }

    private void VocabListBox_MouseDoubleClick(object sender,MouseButtonEventArgs e)
    {
        if(e.ChangedButton==MouseButton.Left && e.OriginalSource is DependencyObject target &&
            ItemsControl.ContainerFromElement(VocabListBox,target) is ListBoxItem {DataContext:VocabItem item})
            OpenLibraryItem(item);
    }
}
