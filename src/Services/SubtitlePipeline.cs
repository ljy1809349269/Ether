namespace Ether.Services;

// Runs on the dispatcher. OCR is serialized; translation has an independent
// lifetime so identical video frames never cancel an in-flight translation.
internal sealed class SubtitlePipeline<T> : IDisposable where T:class
{
    internal SubtitleSession Captions { get; }=new();
    internal CaptionQueue Translations=>Captions.Translations;
    private readonly Queue<(T Frame,bool Force,Func<T,bool,CancellationToken,Task> Recognize)> _pending=new();
    private bool _busy,_closed;
    internal CancellationToken Session=>Captions.Session;
    internal bool Recognizing=>_busy;

    // Keep the dispatcher queue and its owner, but invalidate both in-flight and
    // queued frames when recognition settings change. New frames still serialize.
    internal void ResetInput()
    {
        if(_closed)return;
        _pending.Clear();
        Captions.Reset();
    }

    internal async Task OfferAsync(T frame,bool force,Func<T,bool,CancellationToken,Task> recognize)
    {
        if(_closed)return;
        // Absorb a short burst during OCR warm-up without building a stale backlog.
        if(force)_pending.Clear();
        else if(frame is CapturedScreenFrame { BgraPixels.Length: > 8388608 })
        {
            // Keep only the newest large frame, but never discard a user's
            // queued capture because a newer automatic frame arrived.
            if(_pending.TryPeek(out var first) && first.Force)
            {
                _pending.Clear();
                _pending.Enqueue(first);
            }
            else _pending.Clear();
        }
        if(_pending.Count==2){
            var oldest=_pending.Dequeue();
            if(oldest.Force){_pending.Clear();_pending.Enqueue(oldest);}
        }
        _pending.Enqueue((frame,force,recognize));
        if(_busy)return;
        _busy=true;
        try
        {
            while(!_closed && _pending.TryDequeue(out var next))
            {
                var input=Session;
                try { await next.Recognize(next.Frame,next.Force,input); }
                catch(OperationCanceledException) when(input.IsCancellationRequested) { }
            }
        }
        finally {_busy=false;}
    }

    internal CancellationToken NextLine()=>Captions.NextLine();
    internal void CancelLine()=>Captions.CancelLine();

    public void Dispose()
    {
        if(_closed)return;
        _closed=true;
        _pending.Clear();
        Captions.Dispose();
    }
}

internal enum CaptionDecision { Ignore, Confirm, Accept, Confirmed }

internal static class SubtitleText
{
    // Ignore OCR fluctuations in pauses and sentence stops, but retain questions and negation.
    internal static bool SameCaption(string a,string b)
    {
        if(a==b)return true;
        static string Key(string s)
        {
            var normalized=s.Normalize(System.Text.NormalizationForm.FormKC);
            if(normalized.Any(char.IsDigit))return normalized;
            return string.Concat(normalized.Where(c=>!char.IsWhiteSpace(c)&&!"。.…・".Contains(c)));
        }
        var key=Key(a);
        return key.Length>0 && key==Key(b);
    }

    internal static string FromClipboard(string raw)
    {
        if(raw.Length>1200)return "";
        var lines=raw.Replace("\0","").ReplaceLineEndings("\n")
            .Split('\n',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        var result=new List<string>();
        foreach(var line in lines)
        {
            if(line.Length>=10 && result.Count>0 && line==result[^1])continue;
            result.Add(line);
        }
        return string.Join("\n",result);
    }

    // Filter whole HUD rows, never discard dialogue just because a date,
    // fraction or controller prompt appears in the same capture.
    private static readonly System.Text.RegularExpressions.Regex CounterRow=new(
        @"^(?:(?:HP|MP|SP|EXP|LV|EN|AP|TP|ST|体力|魔力)\s*[:：]?\s*\d+\s*/\s*\d+\s*)+$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase|System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static string FilterGameRows(string text)
    {
        if(!text.Any(char.IsLetter))return "";
        static bool Keep(string row)
        {
            var value=row.Normalize(System.Text.NormalizationForm.FormKC).Trim();
            if(CounterRow.IsMatch(value))return false;
            return value.Count(c=>c=='+')<3 || !value.All(c=>char.IsWhiteSpace(c) ||
                char.IsAsciiLetterOrDigit(c) || "+-/[]()".Contains(c)) ||
                value.Split(['+',' '],StringSplitOptions.RemoveEmptyEntries).Any(part=>part.Length>3);
        }
        var result=string.Join("\n",text.Split('\n').Where(Keep)).Trim();
        return result.Any(char.IsLetter)?result:"";
    }

    internal static CaptionDecision Classify(string text,string previous,string? pending,int blanks,
        bool manual,bool gameQuality,bool balanced,bool realtime)
    {
        if(manual || blanks>=2)return CaptionDecision.Accept;
        if(SameCaption(text,previous) || gameQuality && balanced && SameJapaneseText(text,previous))
            return CaptionDecision.Ignore;
        if(pending==text)return CaptionDecision.Confirmed;
        // Opposite directions, quantities and state changes can be a one-frame cue.
        static bool Both(string group,char x,char y)=>group.Contains(x) && group.Contains(y);
        if(gameQuality && realtime && text.Length==previous.Length)
        {
            for(int i=0;i<text.Length;i++)
            {
                char a=text[i],b=previous[i];
                if(a==b)continue;
                if(Both("東西南北上下左右前後",a,b) || Both("零一二三四五六七八九十百千万",a,b) ||
                    Both("開閉",a,b) || Both("進退",a,b))return CaptionDecision.Accept;
            }
        }
        if(gameQuality && realtime && (NeedsConfirmation(previous,text) || IsFlicker(previous,text)))
            return CaptionDecision.Confirm;
        return CaptionDecision.Accept;
    }

    // A single uncertain glyph gets a confirmation frame. Never silently merge
    // numbers, questions or negation. No edit-distance matrix on the UI thread.
    internal static bool IsFlicker(string previous,string incoming)
    {
        if(previous.Length<5 || incoming.Length<5 || previous.Length>140 || incoming.Length>140)return false;
        static string Letters(string value)=>string.Concat(value.Normalize(System.Text.NormalizationForm.FormKC)
            .Where(char.IsLetterOrDigit));
        string a=Letters(previous),b=Letters(incoming);
        if(!a.Any(c=>c is >= 'ぁ' and <= 'ヺ') || !b.Any(c=>c is >= 'ぁ' and <= 'ヺ'))return false;
        // Short numbers, changes of polarity, punctuation and typewriter growth matter.
        static string Meaning(string value)=>string.Concat(value.Normalize(System.Text.NormalizationForm.FormKC)
            .Where(c=>char.IsDigit(c)||"?!無否不未なぬず".Contains(c)));
        if(Meaning(previous)!=Meaning(incoming))return false;
        if(a==b)return false;
        int n=Math.Min(a.Length,b.Length);
        if(n<6 || Math.Abs(a.Length-b.Length)>n/4 || b.StartsWith(a,StringComparison.Ordinal))return false;
        if(a.StartsWith(b,StringComparison.Ordinal))return true;
        // Allow a small number of substitutions, but confirm them in another frame.
        Span<int> row=stackalloc int[b.Length+1];
        for(int j=0;j<=b.Length;j++)row[j]=j;
        for(int i=1;i<=a.Length;i++)
        {
            int diagonal=row[0];
            row[0]=i;
            for(int j=1;j<=b.Length;j++)
            {
                int above=row[j];
                row[j]=Math.Min(diagonal+(a[i-1]==b[j-1]?0:1),Math.Min(above,row[j-1])+1);
                diagonal=above;
            }
        }
        return row[b.Length]<=Math.Max(1,n/4);
    }

    internal static bool NeedsConfirmation(string oldText,string newText)
    {
        if(oldText.Length<6 || oldText.Length!=newText.Length || newText.Length>256)return false;
        int differences=0;
        for(int i=0;i<newText.Length;i++)
        {
            char a=oldText[i],b=newText[i];
            if(a==b)continue;
            const string critical="?!！？不無非未没否なぬんず";
            if(char.IsDigit(a)||char.IsDigit(b)||critical.Contains(a)||critical.Contains(b)||++differences>1)
                return false;
        }
        return differences==1;
    }

    internal static bool HasStop(string text)
    {
        var span=text.AsSpan().TrimEnd();
        return !span.IsEmpty && ("。！？!?」』".Contains(span[^1]) ||
            (span.Length>1 && span[^1]=='.' && char.IsAsciiLetter(span[^2])));
    }

    internal static int StableDelay(string text)
    {
        var clean=text.TrimEnd();
        if(HasStop(clean))return 75;
        // Allow one further sample for typewriter text, two for isolated glyphs.
        return clean.Length<=2 ? 550 : 310;
    }

    internal static bool SameJapaneseText(string a,string b)
    {
        static string Key(string s)=>string.Concat(s.Normalize(System.Text.NormalizationForm.FormKC)
            .Where(c=>!char.IsWhiteSpace(c) && !"…・。、「」『』〈〉《》<>“”.,\"".Contains(c)));
        return !a.Any(char.IsDigit) && !b.Any(char.IsDigit) && a.Length>=6 && b.Length>=6 && a.Any(c=>c is >= 'ぁ' and <= 'ヺ') && Key(a)==Key(b);
    }

    internal static int DelayMs(string text,bool manual)
    {
        if(manual || text.Length==0 || HasStop(text))return 0;
        return text.Length==1?650:310;
    }

    // ニ and こ can look identical at subtitle sizes. Restrict correction to a
    // single katakana between hiragana; leave names, numbers and other scripts intact.
    internal static string Normalize(string raw,Models.OcrLanguageMode language)
    {
        var text=raw.Trim();
        // OCR can mix ASCII and full-width numerals within the same counter.
        if(text.Any(c=>c is >= '０' and <= '９'))
            text=string.Create(text.Length,text,static (output,value)=>{
                for(int i=0;i<value.Length;i++)
                    output[i]=value[i] is >= '０' and <= '９' ? (char)(value[i]-'０'+'0') : value[i];
            });
        if(language!=Models.OcrLanguageMode.JapaneseEnglish || !text.Contains('ニ'))return text;
        static bool Hiragana(char c)=>c is >= 'ぁ' and <= 'ゖ';
        var chars=text.ToCharArray();
        for(int i=1;i<text.Length-1;i++)
            if(text[i]=='ニ' && Hiragana(text[i-1]) && Hiragana(text[i+1]))
                chars[i]='こ';
        return new string(chars);
    }
}
