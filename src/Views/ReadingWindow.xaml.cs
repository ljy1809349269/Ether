using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Ether.Models;
using Ether.Services;

namespace Ether.Views;

public partial class ReadingWindow : Window
{
    private readonly AppSettings _settings;
    private readonly OfflineDictionaryService _dictionary;
    private readonly OfflineOcrService _ocr;
    private readonly TranslationContext _context = new();
    private readonly ReadingProgress _progress = new(AppPaths.LocalAppDataDir);
    private readonly List<ReadingPage> _pages;
    private readonly string _key;
    internal int CurrentPage => _state.Index + 1;
    private readonly PageState _state=new();
    private readonly BitmapSource? _image;
    internal TranslationPicker? PickModel;
    private SourceLanguage? _language;
    private ChineseTargetLanguage _readingTarget;
    private readonly Dictionary<int,(string Text,string Language,bool Ai,SourceLanguage Source,string? Model,string? Note,string Review)> _translations=[];
    private CancellationTokenSource? _work, _voice;
    private bool _focus, _continuous;
    private int _mode;
    private double _zoom=1;
    private Point? _box, _pan;
    private Point _offset;
    private string _target="zh";
    private bool _ready;
    private Scene DocumentScene => _image!=null ? Scene.Manga : ScenePolicy.Resolve(_settings,InputKind.Document).Id;

    internal ReadingWindow(AppSettings settings,OfflineDictionaryService dictionary,OfflineOcrService ocr,
        string title,PreparedReading document,BitmapSource? image)
    {
        _saveDelay.Tick+=(_,_)=>Save();
        _settings=settings;
        _readingTarget=settings.DefaultZhTarget;
        _dictionary=dictionary;
        _ocr=ocr;
        _image=image;
        _pages=document.Pages;
        _key=settings.PrivacyMode ? "" : document.Key;
        InitializeComponent();
        ToolWindowLayout.Attach(this, WindowBody);
        var retry=EtherShortcuts.Get(settings,EtherShortcuts.Retry);
        RefreshTranslation.ToolTip="忽略当前页缓存，重新翻译 · "+retry;
        System.Windows.Automation.AutomationProperties.SetAcceleratorKey(RefreshTranslation,retry==default?"":retry.ToString());
        FocusButton.ToolTip="退出沉浸 · "+EtherShortcuts.Get(settings,EtherShortcuts.LeaveFocus);
        PictureHint.Text="拖框取词 · 右键拖动"+(settings.PictureWheel=="关闭"?"":" · "+settings.PictureWheel+" + 滚轮缩放");
        BookTitle.Text=title;
        try { _state=_progress.Read(_key,settings.PrivacyMode); }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException)
        { _key=""; Status.Text="阅读记录不可用，本次不保存进度"; }
        _state.Index=Math.Clamp(_state.Index,0,Math.Max(0,_pages.Count-1));
        _state.Bookmarks??=new();
        _state.Bookmarks.RemoveWhere(n=>n<0 || n>=_pages.Count);
        Bookmark.IsEnabled=_key!="";
        if(!Bookmark.IsEnabled)
        {
            Bookmark.ToolTip=settings.PrivacyMode?"隐私模式不记录书签":"当前内容无法保存书签";
            ToolTipService.SetShowOnDisabled(Bookmark,true);
        }
        ChapterList.IsChecked=_pages.Any(p=>p.Heading!=null) || _state.Bookmarks.Count==0;
        SavedList.IsChecked=ChapterList.IsChecked!=true;
        TextSize.Value=Math.Max(16,settings.ReadingSize);
        _ready=true;
        SourceInitialized+=(_,_)=>ApplyLayout();
        DpiChanged+=(_,e)=>ApplyLayout(e.NewDpi);
        ApplyLayout();
        SpeechHighlighter.Attach(this,Original,Translated);
        if (image!=null)
        {
            PictureCard.Visibility=ImageTools.Visibility=Visibility.Visible;
            PictureWidth.Width=new GridLength(1.4,GridUnitType.Star);
            PageImage.Source=image;
            VerticalText.IsChecked=settings.Scene==Scene.Manga ||
                (settings.Scene==Scene.Auto && image.PixelHeight>image.PixelWidth*1.25);
            ContentsButton.Visibility=Bookmark.Visibility=Visibility.Collapsed;
        }
        Original.SelectionChanged+=(_,_)=>{if(Original.SelectionLength>0 && Translated.SelectionLength>0)Translated.Select(Translated.CaretIndex,0);};
        Translated.SelectionChanged+=(_,_)=>{if(Translated.SelectionLength>0 && Original.SelectionLength>0)Original.Select(Original.CaretIndex,0);};
        Picture.LostMouseCapture+=(_,_)=>{
            if(_box==null || Picture.IsMouseCaptured)return;
            _box=null;
            Selection.Visibility=Visibility.Collapsed;
        };
        ImageScroll.LostMouseCapture+=(_,_)=>{if(!ImageScroll.IsMouseCaptured)_pan=null;};
        UpdateActions();
        Loaded+=async (_,_)=>{
            if (image!=null)
            {
                FitToWidth();
                await Recognize(new Int32Rect(0,0,image.PixelWidth,image.PixelHeight),true);
            }
            else await Navigate(_state.Index);
        };
        void OnPitch(string value)=>Dispatcher.InvokeAsync(()=>Pitch.Text=value.Length==0?"":"预测降调 ꜜ  ·  "+value);
        SpeechService.Pronunciation+=OnPitch;
        Closed+=(_,_)=>{
            SpeechService.Pronunciation-=OnPitch;
            StopWork();
            Save();
            _context.Clear();
            PageImage.Source=null;
            _translations.Clear(); UpdateReviews();
        };
        var submit=EtherShortcuts.Get(settings,EtherShortcuts.Submit);
        PageNumber.ToolTip=submit==default?"输入页码后点击跳转":$"输入页码后按 {submit} 跳转";
        PreviewKeyDown+=async (_,e)=>{
            if(ContentsPopup.IsOpen)return;
            bool Hit(string id)=>EtherShortcuts.Hit(_settings,id,e);
            if(PageNumber.IsKeyboardFocusWithin && Hit(EtherShortcuts.Submit))
            { e.Handled=true; if(!e.IsRepeat)await JumpToPage(); }
            else if(Hit(EtherShortcuts.Retry)) { e.Handled=true; if(!e.IsRepeat)await RefreshPage(); }
            else if(Hit(EtherShortcuts.LeaveFocus) && _focus) { ToggleFocus(); e.Handled=true; }
            else if(Hit(EtherShortcuts.NextPage) || Hit(EtherShortcuts.PreviousPage))
            { e.Handled=true; await Navigate(_state.Index+(Hit(EtherShortcuts.NextPage) ? 1 : -1)); }
            else if(_image!=null && (Hit(EtherShortcuts.PictureIn)||Hit(EtherShortcuts.PictureOut)))
            { e.Handled=true;ZoomAtCenter(Hit(EtherShortcuts.PictureIn)?1.2:1/1.2); }
        };
    }

    private readonly System.Windows.Threading.DispatcherTimer _saveDelay=new(){Interval=TimeSpan.FromMilliseconds(550)};
    private void Save()
    {
        _saveDelay.Stop();
        try { _progress.Save(_key,_state,_settings.PrivacyMode); }
        catch (Exception e) when(e is IOException or UnauthorizedAccessException or JsonException)
        { Status.Text="进度未写入，请检查存储位置"; }
    }
    private void UpdateActions()
    {
        bool hasPage=_pages.Count>0;
        PageJump.Visibility=_pages.Count>1?Visibility.Visible:Visibility.Collapsed;
        PageNumber.Text=(_state.Index+1).ToString();
        PageTotal.Text=$"/ {_pages.Count}";
        PreviousPage.IsEnabled=hasPage && _state.Index>0;
        NextPage.IsEnabled=hasPage && _state.Index+1<_pages.Count;
        RefreshTranslation.IsEnabled=TranslateAll.IsEnabled=PlayButton.IsEnabled=ReadTranslated.IsEnabled=hasPage;
        TranslationLabel.IsEnabled=hasPage && _language!=null;
        Mode.IsEnabled=hasPage;
        ClearBubbles.IsEnabled=hasPage || _pendingBoxes>0;
    }

    private void StopVoice()
    {
        _voice?.Cancel(); _voice?.Dispose(); _voice=null;
        PlayButton.Content="读原文"; ReadTranslated.Content="读译文";
    }

    private void StopWork(bool keepBoxes=false)
    {
        if(!keepBoxes)DiscardBoxes();
        _work?.Cancel(); _work?.Dispose(); _work=null;
        StopVoice();
        _pageTask=null;
        _continuous=false;
        if(_pendingPage)
        {
            _pendingPage=false;
            Translated.Text=_rough;
            TranslationLabel.Content=string.IsNullOrEmpty(_rough)?"尚未翻译 ▾":"词典释义 ▾";
        }
        TranslateAll.Content="连续翻译";
    }

    private bool _pendingPage;
    private string _rough="";
    private CancellationToken Start(bool keepBoxes=false)
    {
        StopWork(keepBoxes);
        _work = new();
        return _work.Token;
    }

    private void SetPage(int index)
    {
        if (index!=_state.Index && index!=_state.Index+1) _context.Clear();
        _language=OfflineDictionaryService.DetectLanguage(_pages[index].Body);
        TranslationLabel.Content="正在查词…";
        _state.Index=index;
        UpdateActions();
        Original.Text=_pages[index].Body;
        Translated.Text="";
        Original.ScrollToHome(); Translated.ScrollToHome();
        Bookmark.Content=_state.Bookmarks.Contains(index) ? "取消书签" : "添加书签";
        if(!string.IsNullOrEmpty(_key) && !_settings.PrivacyMode && !_saveDelay.IsEnabled)_saveDelay.Start();
    }

    private void SelectPageNumber(object sender,KeyboardFocusChangedEventArgs e)=>PageNumber.SelectAll();

    private async void Jump_Click(object sender,RoutedEventArgs e)=>await JumpToPage();

    private async Task JumpToPage()
    {
        if(_pages.Count<2)return;
        if(!int.TryParse(PageNumber.Text.Trim().Normalize(System.Text.NormalizationForm.FormKC),out var page) ||
            page<1 || page>_pages.Count)
        {
            Status.Text=$"请输入 1 到 {_pages.Count} 之间的页码";
            PageNumber.Focus();
            PageNumber.SelectAll();
            return;
        }
        PageNumber.Text=page.ToString();
        if(page-1==_state.Index && Original.Text.Length>0)
        {
            Status.Text=$"已在第 {page} 页，共 {_pages.Count} 页";
            return;
        }
        await Navigate(page-1);
    }

    private async Task Navigate(int requested)
    {
        if(requested<0 || requested>=_pages.Count)return;
        if(requested==_state.Index && !string.IsNullOrWhiteSpace(Original.Text))return;
        var token=Start();
        int index=requested;
        SetPage(index);
        await Translate(index,token);
    }

    private async void Refresh_Click(object sender,RoutedEventArgs e)=>await RefreshPage();

    private void ChooseModel(object sender,RoutedEventArgs e)
    {
        if(_language is not {} language || _pages.Count==0)return;
        e.Handled=true;
        async void Reload()
        {
            _translations.Clear(); UpdateReviews();
            _context.Clear();
            await RefreshPage();
        }
        PickModel?.Invoke(TranslationLabel,DocumentScene,language,Original.Text,Reload,_readingTarget,
            target=>{_readingTarget=target;Reload();});
    }

    private async Task RefreshPage()
    {
        if(_pages.Count==0 || string.IsNullOrWhiteSpace(Original.Text))return;
        int index=_state.Index;
        var token=Start();
        _translations.Remove(index); UpdateReviews(index);
        _context.Clear();
        Translated.Clear();
        TranslationLabel.Content="正在刷新…";
        Status.Text="正在重新翻译当前页…";
        await Translate(index,token,true);
    }

    private Task<string?>? _pageTask;
    private int _contextPage=-1;
    private Task<string?> Translate(int index,CancellationToken token,bool force=false)
    {
        var task=TranslateSafely(index,token,force);
        if(index==_state.Index)_pageTask=task;
        return task;
    }

    private async Task<string?> TranslateSafely(int index,CancellationToken token,bool force)
    {
        try { return await TranslateCore(index,token,force); }
        catch(Exception ex)
        {
            if(token.IsCancellationRequested)return null;
            if(index==_state.Index)
            {
                _pendingPage=false;
                Translated.Text=_rough;
                TranslationLabel.Content="翻译失败 ▾";
            }
            return Status.Text="翻译失败 · "+ex.Message;
        }
    }

    private async Task<string?> TranslateCore(int index,CancellationToken token,bool force)
    {
        var page=_pages[index];
        string position=$"{index+1} / {_pages.Count}";
        bool visible=index==_state.Index;
        if(visible){_pendingPage=true;_rough="";}
        if(force || !_translations.TryGetValue(index,out var value))
        {
            var target=_readingTarget;
            var scene=DocumentScene;
            var res=await Task.Run(()=>_dictionary.TranslatePage(page,target,scene,token),token);
            if (token.IsCancellationRequested) return null;
            string lang=res.DetectedLanguage==SourceLanguage.Chinese ? (_readingTarget==ChineseTargetLanguage.English?"en":"jp") : "zh";
            string rough=res.LiteralPreview;
            if(visible)
            {
                _rough=rough;
                _target=lang;
                _language=res.DetectedLanguage;
                TranslationLabel.Content="词典释义 ▾";
                Translated.Text=rough;
                Status.Text=$"{position}  ·  {(_settings.LocalLlmEnabled ? "翻译中…" : "词典模式")}";
            }
            bool done=false;
            IProgress<string>? stream=visible ? new Progress<string>(part=>{
                if(_pendingPage && !done && !token.IsCancellationRequested && _state.Index==index) Translated.Text=part;
            }) : null;
            // Only use context from a completed, immediately preceding page.
            if(_contextPage!=index-1 || page.Heading!=null || index==0)_context.Clear();
            _contextPage=-1;
            var outcome=await LocalLlmService.TranslateAsync(page.Body,res.DetectedLanguage,
                target,_settings,token,scene,stream,_context,force:force,stage:new Progress<string>(stage=>{
                    if(!done && !token.IsCancellationRequested && _state.Index==index)
                        Status.Text=$"{position} · {stage}…";
                }));
            done=true;
            if (token.IsCancellationRequested) return null;
            value=(outcome.Text??rough,lang,!string.IsNullOrWhiteSpace(outcome.Text),res.DetectedLanguage,
                outcome.ModelLabel,outcome.Message,outcome.Review??ScenePolicy.ReviewNote(res.DetectedLanguage,page.Body,outcome.Text??""));
            if(value.Ai && value.Review.Length==0)_contextPage=index;
            if(value.Ai || !_settings.LocalLlmEnabled || DocumentScene==Scene.Quick) { _translations[index]=value; UpdateReviews(index); }
        }
        if(visible && !token.IsCancellationRequested)
        {
            _pendingPage=false;
            _target=value.Language;
            _language=value.Source;
            var note=value.Review;
            TranslationLabel.Content=ScenePolicy.ModelDirection(value.Source,_readingTarget,note.Length>0?"待核对":value.Ai?value.Model??"AI 译文":"词典");
            Translated.Text=value.Text;
            Status.Text=position+"  ·  "+(note.Length>0?note:value.Note??(value.Ai ? (force?"已重新翻译":"已翻译") : "词典模式，长段落可开启 AI 翻译"))+ $"    ·    {EtherShortcuts.Get(_settings,EtherShortcuts.PreviousPage)} / {EtherShortcuts.Get(_settings,EtherShortcuts.NextPage)} 翻页";
        }
        return value.Note;
    }

    private readonly SortedSet<int> _reviewPages=new();
    private void UpdateReviews(int index=-1)
    {
        if(index<0)_reviewPages.Clear();
        else if(_translations.TryGetValue(index,out var page) && page.Review.Length>0)_reviewPages.Add(index);
        else _reviewPages.Remove(index);
        ReviewPages.Visibility=_reviewPages.Count==0?Visibility.Collapsed:Visibility.Visible;
        ReviewPages.Content=$"待核对 {_reviewPages.Count} 页";
    }

    private async void ReviewPages_Click(object sender,RoutedEventArgs e)
    {
        if(_reviewPages.Count==0)return;
        int next=_reviewPages.FirstOrDefault(i=>i>_state.Index,_reviewPages.Min);
        if(next==_state.Index) Status.Text=_translations[next].Review+" · 点刷新可重译";
        else await Navigate(next);
    }

    private async void TranslateAll_Click(object sender,RoutedEventArgs e)
    {
        if (_continuous) { StopWork(); Status.Text="已停止连续翻译"; return; }
        bool joinCurrent=_pendingPage && _pageTask!=null && _work!=null && _pendingBoxes==0;
        if(joinCurrent)StopVoice();
        var token=joinCurrent?_work!.Token:Start();
        _continuous=true;
        TranslateAll.Content="停止翻译";
        int first=_state.Index;
        for(int i=first;i<_pages.Count && !token.IsCancellationRequested;i++)
        {
            if(i>first && (i-first)%32==0)
            {
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                if(token.IsCancellationRequested)return;
            }
            Status.Text=$"连续翻译 {i+1} / {_pages.Count}";
            var reason=await (joinCurrent && i==first?_pageTask!:Translate(i,token));
            if(!token.IsCancellationRequested && !_translations.ContainsKey(i))
            {
                Status.Text=reason??"模型不可用，连续翻译已停止";
                _continuous=false;
                TranslateAll.Content="连续翻译";
                return;
            }
        }
        if (!token.IsCancellationRequested)
        {
            _continuous=false;
            TranslateAll.Content="连续翻译";
            Status.Text=$"本次连续翻译已处理 {_pages.Count-first} 页 · 其中 {_reviewPages.Count(i=>i>=first)} 页待核对";
        }
    }

    private bool _readingTranslation;
    private async Task Read(bool translation)
    {
        if(_voice!=null && translation==_readingTranslation){StopVoice(); Status.Text="已停止朗读"; return;}
        if(_pages.Count==0){Status.Text="请先选择文字或气泡";return;}
        _readingTranslation=translation;
        // Playing or pausing either voice must not restart a pending page request.
        bool keepCurrent=_pendingPage && _pageTask!=null && _work!=null && !_continuous && _pendingBoxes==0;
        if(keepCurrent)StopVoice();
        var token=keepCurrent?_work!.Token:Start();
        _voice=new CancellationTokenSource();
        var voiceToken=_voice.Token;
        (translation?ReadTranslated:PlayButton).Content="停止";
        ReadingSessionController.Reset();
        for(int i=_state.Index;i<_pages.Count && !voiceToken.IsCancellationRequested;i++)
        {
            bool changed=i!=_state.Index;
            if(changed)
            {
                if(keepCurrent)
                {
                    _work?.Cancel();_work?.Dispose();_work=new();
                    token=_work.Token;
                    _pendingPage=false;
                    keepCurrent=false;
                }
                SetPage(i);
            }
            if(keepCurrent && translation)await _pageTask!;
            else if(translation || _translations.ContainsKey(i))await Translate(i,token);
            else if(changed)TranslationLabel.Content="尚未翻译 ▾";
            if(token.IsCancellationRequested || voiceToken.IsCancellationRequested)return;
            var text=translation ? SpeechService.CleanForTranslatedSpeech(Translated.Text) : Original.Text;
            if(string.IsNullOrWhiteSpace(text)){StopVoice(); Status.Text="当前页没有可朗读的内容";return;}
            try
            {
                var result=await SpeechService.SpeakContinuousAsync(text,translation?_target:"auto",
                    (n,total)=>{if(!voiceToken.IsCancellationRequested)Status.Text=$"第 {i+1} 页 · 第 {n} / {total} 句";},voiceToken);
                if(voiceToken.IsCancellationRequested)return;
                if(!result.Spoke){StopVoice();Status.Text=result.Hint??"朗读失败，请检查语音设置";return;}
            }
            catch(Exception ex)
            {
                if(!voiceToken.IsCancellationRequested){StopVoice();Status.Text="朗读失败 · "+ex.Message;}
                return;
            }
        }
        if(!token.IsCancellationRequested && !voiceToken.IsCancellationRequested) { StopVoice(); Status.Text="朗读结束"; }
    }

    private async void ReadSource_Click(object sender,RoutedEventArgs e) => await Read(false);
    private async void ReadTranslation_Click(object sender,RoutedEventArgs e) => await Read(true);
    private async void Previous_Click(object sender,RoutedEventArgs e) => await Navigate(_state.Index-1);
    private async void Next_Click(object sender,RoutedEventArgs e) => await Navigate(_state.Index+1);

    private void Bookmark_Click(object sender,RoutedEventArgs e)
    {
        if(_pages.Count==0)return;
        if(!_state.Bookmarks.Add(_state.Index)) _state.Bookmarks.Remove(_state.Index);
        Bookmark.Content=_state.Bookmarks.Contains(_state.Index) ? "取消书签" : "添加书签";
        Save();
    }
    private sealed record ContentsEntry(int Index,string Label)
    {
        public int Number=>Index+1;
    }

    private void Contents_Click(object sender,RoutedEventArgs e)=>ContentsPopup.IsOpen=true;

    private void ContentsOpened(object sender,EventArgs e)
    {
        ContentsQuery.Clear();
        RefreshContents();
        ContentsCard.MaxHeight = Math.Max(160, Win32Interop.DisplayOf(new System.Windows.Interop.WindowInteropHelper(this).Handle).HeightDip - 34);
        ContentsQuery.Focus();
    }

    private void ContentsClosed(object sender,EventArgs e)
    {
        ContentsEntries.ItemsSource=null;
        ContentsQuery.Clear();
        if(IsActive)ContentsButton.Focus();
    }

    private void ContentsChanged(object sender,RoutedEventArgs e)
    {
        if(_ready && ContentsPopup.IsOpen)RefreshContents();
    }

    private void RefreshContents()
    {
        bool saved=SavedList.IsChecked==true;
        var query=ContentsQuery.Text.Trim();
        IEnumerable<int> indexes=saved?_state.Bookmarks.Order():Enumerable.Range(0,_pages.Count).Where(i=>_pages[i].Heading!=null);
        var rows=new List<ContentsEntry>();
        foreach(int i in indexes)
        {
            var page=_pages[i];
            string text=page.Heading??page.Body;
            int end=text.IndexOfAny(['\n','\r']);
            if(end>=0)text=text[..end];
            if(query.Length!=0 && !text.Contains(query,StringComparison.OrdinalIgnoreCase) && (i+1).ToString()!=query)continue;
            rows.Add(new(i,text.Length==0?$"第 {i+1} 页":text));
        }
        ContentsEntries.ItemsSource=rows;
        ContentsEmpty.Text=query.Length>0?"没有匹配的结果":!saved?"本书没有可识别的章节，可输入页码跳转。":
            _key.Length==0?"当前阅读不记录书签。":"点击「添加书签」后在这里查看。";
        ContentsEmpty.Visibility=rows.Count==0?Visibility.Visible:Visibility.Collapsed;
        if(rows.Count==0)return;
        var selected=rows.LastOrDefault(r=>r.Index<=_state.Index)??rows[0];
        ContentsEntries.SelectedItem=selected;
        ContentsEntries.ScrollIntoView(selected);
    }

    private async void ContentsPick(object sender,MouseButtonEventArgs e)
    {
        if(e.OriginalSource is not DependencyObject child ||
           ItemsControl.ContainerFromElement(ContentsEntries,child) is not ListBoxItem { DataContext:ContentsEntry item })return;
        e.Handled=true;
        ContentsPopup.IsOpen=false;
        if(item.Index!=_state.Index)await Navigate(item.Index);
    }

    private async void ContentsKey(object sender,KeyEventArgs e)
    {
        if(e.Key==Key.Escape){e.Handled=true;ContentsPopup.IsOpen=false;return;}
        if(e.Key is Key.Down or Key.Up && ContentsQuery.IsKeyboardFocusWithin && ContentsEntries.Items.Count>0)
        {
            e.Handled=true;
            var index=Math.Clamp(ContentsEntries.SelectedIndex+(e.Key==Key.Down?1:-1),0,ContentsEntries.Items.Count-1);
            ContentsEntries.SelectedIndex=index;
            ContentsEntries.ScrollIntoView(ContentsEntries.SelectedItem);
            return;
        }
        if((ContentsQuery.IsKeyboardFocusWithin || ContentsEntries.IsKeyboardFocusWithin) &&
            EtherShortcuts.Hit(_settings,EtherShortcuts.Submit,e) && ContentsEntries.SelectedItem is ContentsEntry item)
        {
            e.Handled=true;
            ContentsPopup.IsOpen=false;
            if(item.Index!=_state.Index)await Navigate(item.Index);
        }
    }

    private void Lookup_Click(object sender,RoutedEventArgs e)
    {
        string query=Original.SelectionLength>0 ? Original.SelectedText : Translated.SelectedText;
        new StudyWindow(_dictionary,query,null,_settings) { Owner=this }.ShowDialog();
    }
    private void Layout_Click(object sender,RoutedEventArgs e) =>
        LayoutTools.Visibility=LayoutTools.Visibility==Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    private void LayoutChanged(object sender,RoutedEventArgs e) { if(_ready) ApplyLayout(); }
    private void ApplyLayout(DpiScale? nextDpi=null)
    {
        var dpi=nextDpi??VisualTreeHelper.GetDpi(this);
        double font=Math.Round(TextSize.Value);
        double line=Appearance.PixelHeight(font*Leading.Value,dpi.DpiScaleY);
        foreach (var box in new[]{Original,Translated})
        {
            box.FontSize=font;
            box.Padding=new Thickness(Math.Round(Inset.Value));
            System.Windows.Documents.Block.SetLineHeight(box,line);
            if(WarmPaper.IsChecked==true) box.Foreground=Brushes.SaddleBrown;
            else box.SetResourceReference(ForegroundProperty,"TextPrimaryBrush");
        }
        if(WarmPaper.IsChecked==true)
            SourceHeading.Foreground=TranslationLabel.Foreground=Brushes.SaddleBrown;
        else
        {
            SourceHeading.SetResourceReference(ForegroundProperty,"IosBlueBrush");
            TranslationLabel.SetResourceReference(ForegroundProperty,"IosGreenBrush");
        }
        foreach (var card in new[]{OriginalCard,TranslatedCard})
        {
            if(WarmPaper.IsChecked==true) card.Background=new SolidColorBrush(Color.FromRgb(249,242,220));
            else card.SetResourceReference(Border.BackgroundProperty,"IosCardFillBrush");
        }
    }
    private void Mode_Click(object sender,RoutedEventArgs e)
    {
        string[] labels=["双语对照","只看原文","只看译文"];
        var menu=new ContextMenu{PlacementTarget=Mode,Placement=System.Windows.Controls.Primitives.PlacementMode.Top};
        foreach(int i in Enumerable.Range(0,labels.Length))
        {
            var item=new MenuItem{Header=labels[i],IsChecked=_mode==i};
            item.Click+=(_,_)=>SetReadingMode(i,labels[i]);
            menu.Items.Add(item);
        }
        Mode.ContextMenu=menu;
        menu.Closed+=(_,_)=>{if(Mode.ContextMenu==menu)Mode.ContextMenu=null;};
        menu.IsOpen=true;
    }

    private void SetReadingMode(int mode,string label)
    {
        _mode=mode;
        Mode.Content=label+" ▾";
        OriginalCard.Margin=new Thickness(0,0,mode==0?10:0,0);
        TranslatedCard.Margin=new Thickness(mode==0?10:0,0,0,0);
        SourceWidth.Width=new GridLength(_mode==2?0:1,GridUnitType.Star);
        TargetWidth.Width=new GridLength(_mode==1?0:1,GridUnitType.Star);
        OriginalCard.Visibility=_mode==2?Visibility.Collapsed:Visibility.Visible;
        TranslatedCard.Visibility=_mode==1?Visibility.Collapsed:Visibility.Visible;
    }
    private void Focus_Click(object sender,RoutedEventArgs e)=>ToggleFocus();
    private WindowState _beforeFocus;
    private void ToggleFocus()
    {
        if(!_focus)_beforeFocus=WindowState;
        _focus=!_focus;
        WindowStyle=_focus?WindowStyle.None:WindowStyle.SingleBorderWindow;
        WindowState=_focus?WindowState.Maximized:_beforeFocus;
        Navigation.Visibility=_focus?Visibility.Collapsed:Visibility.Visible;
        FocusButton.Content=_focus?"退出沉浸":"沉浸";
    }
}
