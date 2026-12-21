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
    private void TriggerAutoReadIfEnabled(string sourceText)
    {
        if (!_settings.AutoReadAloudEnabled || _settings.AutoReadTranslated || string.IsNullOrWhiteSpace(sourceText))return;
        _reading.Begin(1);
        _ = SpeechService.SpeakContinuousAsync(sourceText,"auto");
    }

    private void OnSpeakingStateChanged(bool isSpeaking)
    {
        Dispatcher.BeginInvoke(() =>
        {

            bool srcActive = isSpeaking && _reading.Mode == 1;
            bool transActive = isSpeaking && _reading.Mode == 2;
            bool vocabActive = isSpeaking && _reading.Mode == 3;

            MainReadSourceLabel.Text = srcActive ? "停止" : "读原文";
            MainReadSourceIcon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,srcActive ? "IosGreenBrush" : "TextSecondaryBrush");

            MainReadTransLabel.Text = transActive ? "停止" : "读译文";
            MainReadTransIcon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,transActive ? "IosGreenBrush" : "TextSecondaryBrush");

            VocabReadAllBtn.Content = vocabActive ? "停止连读" : "连读生词";
            VocabReadAllBtn.IsEnabled=vocabActive || !_vocabView.IsEmpty;
        });
    }

    private int _speechRequest;
    private async void MainReadSourceBtn_Click(object sender, RoutedEventArgs e)
    {
        if (SpeechService.IsSpeaking && _reading.Mode == 1)
        {
            ++_speechRequest;
            SpeechService.StopAllAudio();
            StatusBarLeftText.Text = "已停止朗读";
            return;
        }

        var text = MainInputBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(text)) return;

        int request=++_speechRequest;
        _reading.Begin(1);
        var outcome = await SpeechService.SpeakContinuousAsync(text, "auto", (cur, total) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if(request==_speechRequest && _reading.Mode==1)StatusBarLeftText.Text = total > 1 ? $"正在连读原文第 {cur}/{total} 段…" : "正在连读原文…";
            });
        });

        if(request!=_speechRequest)return;
        StatusBarLeftText.Text = !string.IsNullOrEmpty(outcome.Hint)
            ? outcome.Hint
            : (outcome.Spoke ? "原文连读完成" : "未能朗读原文");
    }

    private async void MainReadTransBtn_Click(object sender, RoutedEventArgs e)
    {
        if (SpeechService.IsSpeaking && _reading.Mode == 2)
        {
            ++_speechRequest;
            SpeechService.StopAllAudio();
            StatusBarLeftText.Text = "已停止朗读";
            return;
        }

        var cleaned = SpeechService.CleanForTranslatedSpeech(MainTranslationText.Text);
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            StatusBarLeftText.Text = "当前没有可朗读的译文";
            return;
        }

        string targetLang = _session.SpeechLanguage;

        int request=++_speechRequest;
        _reading.Begin(2);
        var outcome = await SpeechService.SpeakContinuousAsync(cleaned, targetLang, (cur, total) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if(request==_speechRequest && _reading.Mode==2)StatusBarLeftText.Text = total > 1 ? $"正在连读译文第 {cur}/{total} 段…" : "正在连读译文…";
            });
        });

        if(request!=_speechRequest)return;
        StatusBarLeftText.Text = !string.IsNullOrEmpty(outcome.Hint)
            ? outcome.Hint
            : (outcome.Spoke ? "译文连读完成" : "未能朗读译文");
    }

    private async void VocabReadAllBtn_Click(object sender, RoutedEventArgs e)
    {
        if (SpeechService.IsSpeaking && _reading.Mode == 3)
        {
            ++_speechRequest;
            SpeechService.StopAllAudio();
            StatusBarLeftText.Text = "已停止生词连读";
            return;
        }

        var items = VisibleWords()
            .Select(v => (
                Text: v.Language == "jp" && !string.IsNullOrWhiteSpace(v.Reading) ? v.Reading : v.Headword,
                Lang: v.Language,
                Label: v.Headword))
            .ToList();

        if (items.Count == 0)
        {
            StatusBarLeftText.Text = "当前没有可连读的生词";
            return;
        }

        int request=++_speechRequest;
        _reading.Begin(3);
        var outcome = await SpeechService.SpeakListContinuousAsync(items, (cur, total, label) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if(request==_speechRequest && _reading.Mode==3)StatusBarLeftText.Text = $"正在连读生词 ({cur}/{total}): {label}";
            });
        });

        if(request!=_speechRequest)return;
        StatusBarLeftText.Text = !string.IsNullOrEmpty(outcome.Hint)
            ? outcome.Hint
            : (outcome.Spoke ? $"已完成 {items.Count} 个生词连读" : "生词连读中断");
    }

    private async void MainSpeakWordBtn_Click(object sender, RoutedEventArgs e)
    {
        var entry = _selectedMainToken?.Entry;
        var label = entry?.Headword ?? _selectedMainToken?.Surface ?? MainInputBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(label)) return;

        var lang = entry?.Language ?? (_dict.Stats.HasSqliteDb ? OfflineDictionaryService.DetectLanguage(label) switch
        {
            SourceLanguage.Japanese => "jp",
            SourceLanguage.English => "en",
            SourceLanguage.Chinese => "zh",
            _ => "auto"
        } : "auto");

        var textToSpeak = lang == "jp" && !string.IsNullOrWhiteSpace(entry?.Reading)
            ? entry.Reading
            : label;

        StatusBarLeftText.Text = $"正在朗读: {label}...";
        ReadingSessionController.Reset();
        var outcome = await SpeechService.SpeakAsync(textToSpeak, lang);
        StatusBarLeftText.Text = !string.IsNullOrEmpty(outcome.Hint)
            ? outcome.Hint
            : (outcome.Spoke ? $"已朗读: {label}" : "朗读未成功");
    }

    private async void TryVoice_Click(object sender,RoutedEventArgs e)
    {
        if(SpeechService.IsSpeaking){SpeechService.StopAllAudio();return;}
        AccentSample.Text="今日はいい天気ですね。";
        void Show(string value){ if(value.Length>0) AccentSample.Text="今日はいい天気ですね。  "+value; }
        SpeechService.Pronunciation+=Show;
        try
        {
            var result=await SpeechService.SpeakAsync("今日はいい天気ですね。","jp");
            if(result.Hint!=null) AccentSample.Text=result.Hint;
        }
        finally { SpeechService.Pronunciation-=Show; }
    }

    private void Speaker_Click(object sender,RoutedEventArgs e)
    {
        if(sender is not RadioButton { DataContext: ViewModels.VoiceOption {Available:true} option }) return;
        SpeechService.Speaker=_settings.JapaneseSpeaker=option.Id;
        _settingsStorage.Save(_settings);
        StatusBarLeftText.Text=$"下次朗读使用 {option.Label}";
    }

    private void SpeechOptionsChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializingUi) return;
        SpeechService.Rate=_settings.SpeechRate=Math.Round(RateSlider.Value,2);
        SpeechService.SentenceRepeats=_settings.SentenceRepeats=(int)RepeatLine.Value;
        SpeechService.PassageRepeats=_settings.PassageRepeats=(int)RepeatPassage.Value;
        SpeechService.ShadowSeconds=_settings.ShadowSeconds=(int)ShadowDelay.Value;
        SpeechService.Volume = _settings.SpeechVolume = (int)VoiceVolume.Value;
        _=_settingsStorage.SaveSoonAsync(_settings);
        StatusBarLeftText.Text = $"朗读 {SpeechService.Rate:0.##}× · 音量 {SpeechService.Volume}% · 下次播放生效";
    }

    private void AutoReadTarget_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializingUi || AutoReadTransRadio is null) return;
        _settings.AutoReadTranslated = AutoReadTransRadio.IsChecked == true;
        _settingsStorage.Save(_settings);
        StatusBarLeftText.Text = _settings.AutoReadTranslated
            ? "自动朗读目标已切换为：翻译后译文"
            : "自动朗读目标已切换为：原文";
    }
}
