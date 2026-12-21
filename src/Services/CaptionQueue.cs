namespace Ether.Services;

// Dispatcher-owned. Only the quality mode queues stable captions across line changes.
internal sealed class CaptionQueue
{
    private readonly SemaphoreSlim _gate=new(1,1);
    private CancellationTokenSource? _active;
    private string _text="";
    private long _began;
    private bool _finishing;

    // Keep at most two waiting captions behind one active request. Drop the
    // oldest queued caption under pressure and never retain video frames.
    private readonly List<(string Text,CancellationTokenSource Token,TaskCompletionSource Ready)> _waiting=[];

    internal void Advance(string next,bool force,bool quality=false)
    {
        if(force){Cancel();return;}
        foreach(var item in _waiting.ToArray())
            if(IsRevision(item.Text,next))item.Token.Cancel();
            else if(item.Ready.TrySetResult())
                item.Token.CancelAfter(6500); // Only superseded lines expire in the queue.
        if(_active==null)return;
        if(Environment.TickCount64-_began>(quality?10000:3500) || IsRevision(_text,next))
            _active.Cancel();
        else if(!_finishing)
        {
            _finishing=true;
            _active.CancelAfter(quality?7000:1100);
        }
    }

    internal static bool IsRevision(string a,string b)
    {
        static string Key(string s)=>string.Concat(s.Normalize(System.Text.NormalizationForm.FormKC).Where(char.IsLetterOrDigit));
        string first=Key(a),second=Key(b);
        if(first.Length==0 || second.Length==0)return true;
        int common=0;
        while(common<Math.Min(first.Length,second.Length) && first[common]==second[common])common++;
        // Shared greetings or sentence endings alone do not imply a revision.
        if(first==second)return true;
        if(common!=Math.Min(first.Length,second.Length))return false;
        var shorter=first.Length<second.Length?a:b;
        return !SubtitleText.HasStop(shorter);
    }

    internal void Cancel()
    {
        foreach(var item in _waiting.ToArray())item.Token.Cancel();
        _active?.Cancel();
    }

    internal async Task<TranslationOutcome?> RunAsync(string text,CancellationToken line,CancellationToken session,
        Func<CancellationToken,Task<TranslationOutcome>> translate,bool quality=false,int settleMs=0)
    {
        line.ThrowIfCancellationRequested();
        using var queued=CancellationTokenSource.CreateLinkedTokenSource(session);
        var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if(quality)
        {
            if(_waiting.Count>=2)
            {
                var oldest=_waiting[0];
                _waiting.RemoveAt(0);
                oldest.Token.Cancel();
            }
            _waiting.Add((text,queued,ready));
            // Never drop the newest stable caption while a cold model is loading.
            // The active request has its own deadline and the session owns cancellation.
        }
        try
        {
            if(quality && settleMs>0)
            {
                // The UI token only owns the current preview. Revisions and stop
                // cancel the queued token, a new line releases the timer early.
                try {await ready.Task.WaitAsync(TimeSpan.FromMilliseconds(settleMs),queued.Token);}
                catch(TimeoutException) { }
            }
            await _gate.WaitAsync(quality?queued.Token:line);
        }
        finally {_waiting.Remove((text,queued,ready));}
        try
        {
            (quality?queued.Token:line).ThrowIfCancellationRequested();
            session.ThrowIfCancellationRequested();
            using var active=CancellationTokenSource.CreateLinkedTokenSource(session);
            _active=active;
            _finishing=false;
            _text=text;
            _began=Environment.TickCount64;
            var result=await translate(active.Token);
            return active.IsCancellationRequested ? null : result;
        }
        finally
        {
            _active=null;
            _text="";
            _gate.Release();
        }
    }
}
