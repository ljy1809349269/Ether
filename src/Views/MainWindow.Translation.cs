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
    private string _homeStatus="就绪";
    private string HomeStatus
    {
        set { _homeStatus=value; if(_currentTab==0 && _settings.Scene==Scene.Auto)StatusBarLeftText.Text=value; }
    }

    private TranslationResult? _displayedLookup;
    private DisplayedTranslation? CurrentTranslation()
    {
        if(!MainCopyBtn.IsEnabled || _displayedLookup is not {} result ||
            result.SourceText!=MainInputBox.Text.Trim() || string.IsNullOrWhiteSpace(MainTranslationText.Text))return null;
        return new(result,MainTranslationText.Text,MainDirectionText.Content?.ToString()??result.DirectionLabel);
    }

    private Scene? _capturedScene;
    private void SetCapturedText(string text, ScenePolicy policy)
    {
        _replaySource=null;
        _homeSource=SourceLanguage.Auto;
        _homeChinese=false;
        MainInputBox.Text = text;
        _capturedScene = policy.Id;
        _inputDebounceTimer.Stop();
        // The popup owns this request. Reuse both its dictionary and model results.
        ClearResult();
        _waitingCapture=_mirrorActive=true;
        RetryHome.Visibility=Visibility.Visible;
    }

    private string? _mainFallback;
    private bool _waitingCapture,_dictionaryPending,_mirrorActive;

    private void OutputReady(bool ready)
    {
        MainReadTransBtn.IsEnabled=MainCopyBtn.IsEnabled=ready;
        PopOutHome.IsEnabled=ready && _displayedLookup!=null;
        _copyResetTimer.Stop();
        MainCopyIcon.Visibility=Visibility.Visible;
        MainCopyFeedback.Visibility=Visibility.Collapsed;
    }

    private void SetRetryAction(bool busy)
    {
        RetryHome.Content=busy?"取消":"重译";
        UpdateRetryHint(busy);
    }

    private void UpdateRetryHint(bool busy)
    {
        var shortcut=EtherShortcuts.Get(_settings,EtherShortcuts.Retry);
        RetryHome.ToolTip=(busy?"停止本次翻译":"跳过缓存重新翻译")+(shortcut==default?"":" · "+shortcut);
    }

    private void CancelMainRequest()
    {
        SetRetryAction(false);
        _session.CancelRefinement();
        _waitingCapture=_mirrorActive=false;
        if(_dictionaryPending)
        {
            _dictionaryPending=false;
            MainTranslationText.Text="查词已取消，可点击重译";
            HomeStatus="已取消查词";
        }
        if(_mainFallback!=null)
        {
            MainTranslationText.Text=_mainFallback;
            MainDirectionText.Content="词典预览 ▾";
            OutputReady(!string.IsNullOrWhiteSpace(_mainFallback));
            _mainFallback=null;
            HomeStatus="已停止翻译，显示词典结果";
        }
        if(Translating.Visibility==Visibility.Visible){++_pulseId;SetPulse(false);}
    }

    private void RetryFromNotice()
    {
        if (TranslationWorkspace.IsVisible && !string.IsNullOrWhiteSpace(MainInputBox.Text) &&
            _mainFallback == null && !_dictionaryPending) RefreshHomeText(true);
    }

    private void ClearResult()
    {
        if (_noticeAction == RetryFromNotice) HideNotice();
        CancelMainRequest();
        if(_reading.Mode is 1 or 2){++_speechRequest;SpeechService.StopAllAudio();}
        _displayedLookup=null;
        OutputReady(false);
        MainDirectionText.IsEnabled=false;
        MainDirectionText.Content="译文";
        _lockedMainToken=null;
        InspectMainToken(null);
        ResetMainTokens();
        MainTranslationScroll.ScrollToHome();
        MainTranslationText.Text="正在查词…";
    }

    private void MainInputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if(_inputDebounceTimer==null)return;
        _replaySource=null;
        ForgetClearedText();
        MainReadSourceBtn.IsEnabled=!string.IsNullOrWhiteSpace(MainInputBox.Text);
        _capturedScene=null;
        _inputDebounceTimer.Stop();
        ClearResult();
        if(string.IsNullOrWhiteSpace(MainInputBox.Text))
        {
            _session.Context.Clear();
            HomeStatus="就绪";
            RenderMainTranslation("");
            return;
        }
        HomeStatus="正在查词…";
        RetryHome.Visibility=Visibility.Visible;
        HomeExamples.Visibility=Visibility.Collapsed;
        _inputDebounceTimer.Start();
    }

    private void CaptureInterrupted()
    {
        if(!_waitingCapture)return;
        _waitingCapture=_mirrorActive=false;
        MainTranslationText.Text="查词已取消，可点击重译";
        HomeStatus="已取消查词";
    }

    private void MirrorCapture(string text,TranslationResult result,string display,bool complete,string? model)
    {
        if(!_mirrorActive || _capturedScene==null || MainInputBox.Text!=text)return;
        if(!complete)
        {
            _waitingCapture=false;
            _session.Accept(result);
            RenderMainTranslation(text,(result,display));
        }
        else
        {
            _mirrorActive=false;
            if (model!=null)
            {
                MainDirectionText.Content = ScenePolicy.ModelDirection(result.DetectedLanguage, result.ZhTarget,model);
                string note=ScenePolicy.ReviewNote(result.DetectedLanguage,text,display);
                HomeStatus=note.Length>0?note:model+" 翻译完成";
            }
            MainTranslationText.Text=display;
            OutputReady(!string.IsNullOrWhiteSpace(display));
            if(_settings.AutoReadTranslated && _settings.AutoReadAloudEnabled)
            {
                var spoken=SpeechService.CleanForTranslatedSpeech(display);
                if(!string.IsNullOrWhiteSpace(spoken))
                {
                    _reading.Begin(2);
                    _=SpeechService.SpeakContinuousAsync(spoken,result.DetectedLanguage==SourceLanguage.Chinese
                        ?(_session.Target==ChineseTargetLanguage.English?"en":"jp"):"zh");
                }
            }
        }
    }

    private async void RenderMainTranslation(string inputText,(TranslationResult Result,string Display)? captured=null,bool force=false,bool submit=false,HistoryItem? history=null,bool dictionaryOnly=false)
    {
        _inputDebounceTimer.Stop();
        if(captured==null)CancelMainRequest();
        var source=history?.Source??HomeHint(inputText);
        var target=history?.Target??_session.Target;
        TranslationResult res;
        string display;
        if(captured is {} mirror)(res,display)=mirror;
        else if((IsLoaded || submit) && !string.IsNullOrWhiteSpace(inputText))
        {
            ClearResult();
            RetryHome.Visibility=Visibility.Visible;
            _dictionaryPending=true;
            SetRetryAction(true);
            var token=_session.StartRefinement();
            var scene=_capturedScene??Scene.Auto;
            try
            {
                res=await Task.Run(()=>_dict.Translate(inputText,target,scene,source,token),token);
                if(token.IsCancellationRequested || inputText!=MainInputBox.Text)return;
                _dictionaryPending=false;
                SetRetryAction(false);
                _session.Accept(res);
                display=_settings.LocalLlmPreviewEnabled && !string.IsNullOrWhiteSpace(res.LocalLlmPreview)
                    ?res.LocalLlmPreview:res.LiteralPreview;
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested){return;}
            catch(Exception ex){
                if(!token.IsCancellationRequested)
                {
                    _dictionaryPending=false;
                    SetRetryAction(false);
                    MainTranslationText.Text="查词失败，请点击重译";
                    HomeStatus="查词失败 · "+ex.Message;
                }
                return;
            }
        }
        else
        {
            if(history?.Target is {} restored)_session.Target=restored;
            (res,display)=_session.Translate(_dict,inputText,_settings.LocalLlmPreviewEnabled,_capturedScene??Scene.Auto,source);
        }
        if(history!=null && !string.IsNullOrWhiteSpace(history.PreviewText))display=history.PreviewText;
        _mainLanguage=res.DetectedLanguage;
        _lockedMainToken=null;
        MainDirectionText.Content = !string.IsNullOrWhiteSpace(res.LocalLlmPreview) && display==res.LocalLlmPreview
            ?ScenePolicy.ModelDirection(res.DetectedLanguage,res.ZhTarget,"示例译文"):res.DirectionLabel+" ▾";

        MainDirectionText.IsEnabled=!string.IsNullOrWhiteSpace(inputText);
        if(!MainDirectionText.IsEnabled)MainDirectionText.Content="译文";
        RetryHome.Visibility=MainDirectionText.IsEnabled?Visibility.Visible:Visibility.Collapsed;
        RefreshHomeControls();

        if(Translating.Visibility==Visibility.Visible) SetPulse(false);
        MainTranslationText.Text = string.IsNullOrWhiteSpace(display)
            ? (string.IsNullOrWhiteSpace(inputText)?"":"暂无译文")
            : display;

        _displayedLookup=res;
        OutputReady(MainDirectionText.IsEnabled && !string.IsNullOrWhiteSpace(display));
        if(history!=null)
        {
            var review=history.Review??ScenePolicy.ReviewNote(res.DetectedLanguage,inputText,display);
            HomeStatus=review.Length>0?review:"历史记录 · 点击重译使用当前模型";
            if(!string.IsNullOrWhiteSpace(history.PreviewText))MainDirectionText.Content=ScenePolicy.ModelDirection(res.DetectedLanguage,res.ZhTarget,review.Length>0?"待核对":"历史译文");
        }
        else if(MainDirectionText.IsEnabled) HomeStatus=res.IsTruncated?"词典仅预览开头，点「阅读」可查看整页":"已查词";
        UpdateTranslationHeight();
        MainTranslationScroll.ScrollToHome();
        ResetMainTokens();
        RenderTokenList(res);

        if(submit && !string.IsNullOrWhiteSpace(inputText))RecordHistory("查词",inputText,MainTranslationText.Text,res.DetectedLanguage,res.ZhTarget);
        if (!dictionaryOnly && history==null && captured==null && (force || !ScenePolicy.IsWord(res)) && _settings.LocalLlmEnabled && !string.IsNullOrWhiteSpace(inputText))
        {
            var token = _session.StartRefinement();
            _ = RefineMainWithLocalLlmAsync(inputText, res.DetectedLanguage, _session.Target, token,force,submit);
        }
    }

    private const int CollapsedWordCount = 24;
    private TranslationResult? _tokenResult;
    private int _collapsedChildren;

    private void TranslationLayout_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTranslationHeight();

    private bool _readingFocus;
    private bool? _studyOpen;
    private bool _longText;
    private void FocusReading_Click(object sender,RoutedEventArgs e)
    {
        _readingFocus=!_readingFocus;
        RefreshReadingLayout();
    }

    private void StudyToggle_Click(object sender,RoutedEventArgs e)
    {
        _studyOpen=MainTokensScroll.Visibility!=Visibility.Visible;
        RefreshReadingLayout();
    }

    private void RefreshReadingLayout()
    {
        var text=MainInputBox.Text;
        bool empty=string.IsNullOrWhiteSpace(text);
        bool longText=text.Length>76 || text.Count(ch=>ch=='\n')>=3;
        if(empty || longText!=_longText)_studyOpen=null;
        _longText=longText;
        if(empty)_readingFocus=false;
        bool compact=HomeView.ActualHeight is >0 and <465;
        ExampleMark.Visibility=HomeView.ActualHeight is >0 and <490?Visibility.Collapsed:Visibility.Visible;
        bool open=!empty && !_readingFocus && (_studyOpen??(!longText && !compact));
        FocusReading.Visibility=empty?Visibility.Collapsed:Visibility.Visible;
        FocusReading.Content=_readingFocus?"退出专注":"专注阅读";
        bool overflow=!_readingFocus && open && HomeView.ActualHeight is >0 and <408;
        SourceActions.Visibility=overflow?Visibility.Collapsed:Visibility.Visible;
        SourceMenu.Visibility=overflow?Visibility.Visible:Visibility.Collapsed;
        SceneStrip.Visibility=_readingFocus && _settings.Scene==Scene.Auto?Visibility.Collapsed:Visibility.Visible;
        QuickTools.Visibility=_readingFocus || (open && HomeView.ActualHeight is >0 and <433)?
            Visibility.Collapsed:Visibility.Visible;
        StudyHeader.Visibility=empty || _readingFocus?Visibility.Collapsed:Visibility.Visible;
        StudyBackground.Visibility=StudyHeader.Visibility;
        StudyHeader.Margin=new Thickness(0,overflow?18:compact?22:27,0,compact?2:5);
        MainTokensScroll.Margin=new Thickness(0,0,0,compact?1:8);
        Grid.SetRowSpan(TranslationSurface,StudyHeader.Visibility==Visibility.Visible?2:5);
        StudyLabel.Text=open?"拆词学习  ▴":"拆词学习  ▾";
        if(_tokenResult is {} words && MainTokensPanel.Children.Count>_collapsedChildren)
            TokenToggle.Content=open?"收起词块":"查看全部词块";
        StudyToggle.ToolTip=open?"收起拆词和释义":"展开拆词和释义";
        HomeInspector.Visibility=MainTokensScroll.Visibility=open?Visibility.Visible:Visibility.Collapsed;
        var line=(double)FindResource("ReadingLine");
        var inputLines=_readingFocus?Math.Clamp(Math.Floor(HomeView.ActualHeight*.30/line),2,10):
            compact?1:longText && !open?3:2;
        MainInputBox.Height=Math.Ceiling(line*inputLines)+6;
        var rows=TranslationLayout.RowDefinitions;
        rows[1].Height=open || empty?GridLength.Auto:new GridLength(1,GridUnitType.Star);
        rows[3].Height=open || empty?new GridLength(1,GridUnitType.Star):GridLength.Auto;
        UpdateTranslationHeight();
    }

    private void UpdateTranslationHeight()
    {
        if(TryFindResource("ReadingLine") is not double line)return;
        if(MainTokensScroll.Visibility!=Visibility.Visible)
        {
            MainTranslationScroll.MaxHeight=double.PositiveInfinity;
            return;
        }
        var rows=TranslationLayout.RowDefinitions;
        var available=TranslationLayout.ActualHeight;
        double reserved=Math.Max(30,rows[0].ActualHeight)+Math.Max(48,rows[4].ActualHeight)+105;
        double lines=available>0?Math.Clamp(Math.Floor((available-reserved)/line),1,5):3;
        MainTranslationScroll.MaxHeight=Math.Ceiling(line*lines);
    }

    private void ResetMainTokens()
    {
        _tokenResult = null;
        TokenToggle.Visibility = Visibility.Collapsed;
        MainTokensPanel.Children.Clear();
        MainTokensScroll.ScrollToHome();
        _chips.Reset();
    }

    private void ToggleMainTokens(object sender, RoutedEventArgs e)
    {
        if (_tokenResult is not { } res) return;
        if (MainTokensPanel.Children.Count > _collapsedChildren && MainTokensScroll.Visibility==Visibility.Visible)
        {
            var previous = _lockedMainToken;
            ResetMainTokens();
            RenderTokenList(res, previous);
            return;
        }

        _studyOpen=true;
        RefreshReadingLayout();
        if(MainTokensPanel.Children.Count>_collapsedChildren)return;
        // The collapsed panel has exactly one child for each consumed segment.
        foreach (var tok in res.Tokens.Skip(_collapsedChildren))
            AddMainToken(tok);
        if (res.IsTruncated) MainTokensPanel.Children.Add(TokenChipController.Truncated(false));
        TokenToggle.Content = "收起词块";
    }

    private Border? AddMainToken(TokenSegment tok)
    {
        if (tok.IsPunctuationOrSpace)
        {
            MainTokensPanel.Children.Add(TokenChipController.Punctuation(tok.Surface, false));
            return null;
        }
        var chip = _chips.Build(this, tok, InspectMainToken, LockMainToken, compact: false);
        MainTokensPanel.Children.Add(chip);
        return chip;
    }

    private void RenderTokenList(TranslationResult res, TokenSegment? previous = null)
    {
        int total = res.Tokens.Count(t => !t.IsPunctuationOrSpace);
        if (total > CollapsedWordCount)
        {
            _tokenResult = res;
            TokenToggle.Visibility = Visibility.Visible;
            TokenToggle.Content = res.IsTruncated ? $"展开前 {total} 词" : $"展开全部 {total} 词";
        }
        int shown = 0;
        _lockedMainToken = null;
        TokenSegment? firstKnown = null;
        Border? firstChip = null;

        foreach (var tok in res.Tokens)
        {
            if (_tokenResult != null && shown == CollapsedWordCount) break;
            var chip = AddMainToken(tok);
            if (chip == null) continue;
            shown++;
            if ((firstKnown == null && tok.IsKnown) || ReferenceEquals(tok, previous))
            {
                firstKnown = tok;
                firstChip = chip;
            }
        }
        _collapsedChildren = MainTokensPanel.Children.Count;

        if (res.IsTruncated && shown == total)
        {
            MainTokensPanel.Children.Add(TokenChipController.Truncated(false));
        }

        if (firstKnown is not null && firstChip is not null)
            LockMainToken(firstKnown, firstChip);
        else
            InspectMainToken(res.Tokens.FirstOrDefault(t => !t.IsPunctuationOrSpace));

    }

    private int _pulseId;
    private void SetPulse(bool visible)
    {
        Translating.Visibility=visible ? Visibility.Visible:Visibility.Collapsed;
        for(int i=0;i<Translating.Children.Count;i++)
        {
            var dot=Translating.Children[i];
            dot.BeginAnimation(OpacityProperty,null);
            if(visible && Appearance.MotionEnabled)
                dot.BeginAnimation(OpacityProperty,new DoubleAnimation(.24,1,TimeSpan.FromMilliseconds(420)){
                    BeginTime=TimeSpan.FromMilliseconds(i*140),AutoReverse=true,RepeatBehavior=RepeatBehavior.Forever,
                    EasingFunction=new SineEase{EasingMode=EasingMode.EaseInOut}});
        }
    }

    private async Task RefineMainWithLocalLlmAsync(
        string text,
        SourceLanguage lang,
        ChineseTargetLanguage zhTarget,
        CancellationToken ct,bool force,bool submit)
    {
        var scene=ScenePolicy.ForTranslation(_capturedScene ?? Scene.Auto,text);
        if (_settings.PrivacyMode && !_settings.UseBundledModel) return;
        string original = MainTranslationText.Text;
        _mainFallback=original;
        SetRetryAction(true);
        MainDirectionText.Content="正在翻译整句…";
        OutputReady(false);
        HomeStatus = CloudGateway.Active(_settings)?CloudGateway.Selected(_settings).Provider+" 翻译中…":"本地翻译中…";
        try { await Task.Delay(230,ct); } catch (OperationCanceledException) { return; }
        bool finished = false;
        var progress = new Progress<string>(part =>
        {
            if (!finished && !ct.IsCancellationRequested && MainInputBox.Text.Trim()==text.Trim() && part.Length>0)
            {
                MainDirectionText.Content="整句翻译中…";
                MainTranslationText.Text = part;
            }
        });
        int pulse=++_pulseId;
        SetPulse(true);
        var stage=new Progress<string>(label=>
        {
            if(finished || ct.IsCancellationRequested || pulse!=_pulseId)return;
            string detail=label.StartsWith("加载")?"正在"+label+"…":label+"中…";
            MainDirectionText.Content=detail;
            HomeStatus=detail;
        });
        TranslationOutcome outcome;
        try { outcome=await LocalLlmService.TranslateAsync(text,lang,zhTarget,_settings,ct,scene,progress,_session.Context,force:force,route:HomeRoute(lang),stage:stage); }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){return;}
        catch(Exception ex)
        {
            if(!ct.IsCancellationRequested)
            {
                MainTranslationText.Text=original;
                MainDirectionText.Content=ScenePolicy.ModelDirection(lang,zhTarget,"词典预览");
                HomeStatus="翻译失败，显示词典结果 · "+ex.Message;
                if(TranslationWorkspace.IsVisible)NotifyUser("已显示词典结果，整句服务暂不可用","重试",RetryFromNotice);
            }
            return;
        }
        finally
        {
            finished=true;
            if(pulse==_pulseId)SetPulse(false);
            if(!ct.IsCancellationRequested){_mainFallback=null;SetRetryAction(false);OutputReady(true);}
        }
        if (!ct.IsCancellationRequested && MainInputBox.Text.Trim()==text.Trim())
        {
            var (llm,name)=(outcome.Text,outcome.ModelLabel);
            if(string.IsNullOrWhiteSpace(llm))MainDirectionText.Content=ScenePolicy.ModelDirection(lang,zhTarget,"词典预览");
            if (!string.IsNullOrWhiteSpace(llm)) MainDirectionText.Content = ScenePolicy.ModelDirection(lang, zhTarget,name);
            MainTranslationText.Text=string.IsNullOrWhiteSpace(llm)?original:llm;
            if((submit || force) && !string.IsNullOrWhiteSpace(llm))
                UpdateHistoryTranslation(text,llm,lang,zhTarget,outcome.Review);
            HomeStatus = string.IsNullOrWhiteSpace(llm) ? (outcome.Message ?? "已显示词典结果") :
                (outcome.Review??ScenePolicy.ReviewNote(lang,text,llm)) is {Length:>0} note ? note : (outcome.Message??name+" 翻译完成");
            if ((submit || force) && string.IsNullOrWhiteSpace(llm) && TranslationWorkspace.IsVisible &&
                !_settings.UseBundledModel && !_settings.PrivacyMode && outcome.Message is { Length: > 0 } issue)
                NotifyUser($"{issue}。当前为词典预览", "重试", RetryFromNotice);
        }
    }

    private void LockMainToken(TokenSegment tok, Border chip)
    {
        _chips.Lock(chip);
        _lockedMainToken = tok;
        InspectMainToken(tok);
    }

    private void InspectMainToken(TokenSegment? tok)
    {
        _selectedMainToken = tok;
        RefreshMainStar();

        if (tok is null)
        {
            InspectHeadwordText.Text = "—";
            InspectReadingText.Text = string.Empty;
            InspectMetaText.Text = string.Empty;
            InspectMeaningText.Text = "鼠标悬停词块即可查看假名/音标与释义";
            MainSaveWordBtn.IsEnabled = false;
            MainSpeakWordBtn.IsEnabled = false;
            MainCopyWordBtn.IsEnabled = false;
            return;
        }

        InspectHeadwordText.Text = tok.Entry?.Headword ?? tok.Surface;
        InspectReadingText.Text = tok.Entry is not null && !string.IsNullOrWhiteSpace(tok.Entry.Reading)
            ? $"[{tok.DisplayReading}]"
            : string.Empty;
        var deinf = string.IsNullOrWhiteSpace(tok.DeinflectionNote) ? "" : $" · 还原: {tok.DeinflectionNote}";
        var tags = tok.Entry is not null && !string.IsNullOrWhiteSpace(tok.Entry.DomainTag) && tok.Entry.Language == "en"
            ? $" ({tok.Entry.DomainTag})"
            : string.Empty;
        InspectMetaText.Text = tok.Entry is not null ? $"· {tok.Entry.Pos}{tags}{deinf}" : "· 未收录";
        InspectMeaningText.Text = tok.DisplayMeaning;
        MainSaveWordBtn.IsEnabled = tok.Entry is not null;
        MainSpeakWordBtn.IsEnabled = true;
        MainCopyWordBtn.IsEnabled = true;
    }
}
