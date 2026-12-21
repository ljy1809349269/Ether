using System.IO;
using System.Windows;
using System.Windows.Controls;
using Ether.Models;
using Ether.Services;
using Microsoft.Data.Sqlite;

namespace Ether.Views;

public partial class StudyWindow : Window
{
    private readonly OfflineDictionaryService _dictionary;
    private int _request;
    private Button? _currentCategory;

    private void ResetResults(Button? category = null)
    {
        ++_request;
        _voice?.Cancel();
        if (_currentCategory != null)
        {
            _currentCategory.ClearValue(BackgroundProperty);
            _currentCategory.ClearValue(ForegroundProperty);
        }
        _currentCategory = category;
        if (category != null)
        {
            category.SetResourceReference(BackgroundProperty, "SelectedFill");
            category.SetResourceReference(ForegroundProperty, "IosBlueBrush");
        }
        Terms.ItemsSource = Examples.ItemsSource = null;
        Scroller.ScrollToTop();
    }
    private CancellationTokenSource? _voice;
    internal StudyWindow(OfflineDictionaryService dictionary,string text,string? lang,AppSettings settings)
    {
        InitializeComponent();
        ToolWindowLayout.Attach(this, WindowBody);
        _dictionary=dictionary;
        SearchButton.ToolTip="搜索例句 · "+EtherShortcuts.Get(settings,EtherShortcuts.SearchStudy);
        PreviewKeyDown+=(_,e)=>{
            if (e.Key == System.Windows.Input.Key.ImeProcessed ||
                e.OriginalSource is System.Windows.Controls.Primitives.ButtonBase ||
                !EtherShortcuts.Hit(settings, EtherShortcuts.SearchStudy, e)) return;
            e.Handled=true;
            if(!e.IsRepeat)Search_Click(this,e);
        };
        Query.Text=text;
        (lang switch { "jp"=>Japanese,"en"=>English,"zh"=>Chinese,_=>OfflineDictionaryService.DetectLanguage(text) switch {
            SourceLanguage.English=>English,SourceLanguage.Chinese=>Chinese,_=>Japanese } }).IsChecked=true;
        foreach (var category in SpecialtyLexicon.Terms.Select(t=>t.Category).Distinct())
        {
            var b=new Button { Content=category,Style=(Style)FindResource("IosMicroChipButtonStyle"),Margin=new Thickness(0,0,6,5) };
            b.Click+=(_,_)=>{
                ResetResults(b);
                var rows=SpecialtyLexicon.Terms.Where(t=>t.Category==category).ToArray();
                Terms.ItemsSource=rows;
                Message.Text=$"{category} · {rows.Length} 组";
            };
            Categories.Children.Add(b);
        }
        void InvalidateResults(object sender,RoutedEventArgs e)
        {
            ResetResults();
            Message.Text=string.IsNullOrWhiteSpace(Query.Text)?"输入词语查例句，或选择上方分类。":"点击搜索查看例句";
        }
        Query.TextChanged+=InvalidateResults;
        Japanese.Checked+=Search_Click;
        English.Checked+=Search_Click;
        Chinese.Checked+=Search_Click;
        Loaded+=(_,_)=> { Query.Focus(); Query.SelectAll(); Search_Click(this,new RoutedEventArgs()); };
        Closed+=(_,_)=> { _request++; _voice?.Cancel(); _voice?.Dispose(); };
    }

    private async void Search_Click(object sender,RoutedEventArgs e)
    {
        ResetResults();
        int request = _request;
        string text=Query.Text.Trim();
        string lang=Japanese.IsChecked==true ? "jp" : English.IsChecked==true ? "en" : "zh";
        if (text.Length == 0) { Message.Text="输入词语查例句，或选择上方分类。";return; }
        Terms.ItemsSource=SpecialtyLexicon.Terms.Where(t=>t.Matches(text)).Take(40).ToArray();
        try
        {
            Message.Text="查询中…";
            var (display,examples)=await Task.Run(()=>
            {
                var src=lang=="jp"?SourceLanguage.Japanese:lang=="en"?SourceLanguage.English:SourceLanguage.Chinese;
                string preview=_dictionary.Translate(text,language:src).LiteralPreview;
                return (preview,ExampleLibrary.Search(text,lang));
            });
            if (request!=_request) return;
            bool curated=SpecialtyLexicon.Find(text,lang)!=null;
            string summary = !File.Exists(ExampleLibrary.PathName) ? "未安装双语例句包" :
                examples.Count == 0 ? "未找到双语例句，试试缩短关键词或切换语言" : $"双语例句 · {examples.Count} 条";
            Message.Text=curated ? summary : $"{display}\n{summary}";
            Examples.ItemsSource=examples;
        }
        catch(Exception ex) when (ex is IOException or SqliteException or UnauthorizedAccessException)
        { if(request==_request) Message.Text="例句库无法读取，请检查资源包。"; }
    }

    private async void Speak_Click(object sender,RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: StudyExample sample }) return;
        _voice?.Cancel();
        _voice?.Dispose();
        _voice=new();
        ReadingSessionController.Reset();
        await SpeechService.SpeakAsync(sample.Source,sample.Code,_voice.Token);
    }
}
