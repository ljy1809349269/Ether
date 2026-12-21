using Ether.Models;

namespace Ether.Services;

// One transcript per view or document. Epochs invalidate late replies.
public sealed class TranslationContext
{
    internal sealed record Turn(string Source,string Target);
    private readonly List<Turn> _turns = [];
    private readonly object _sync = new();
    private long _epoch;
    private string _scope = "";
    private long _last;
    internal (long Epoch,Turn[] Previous) Begin(string scope,string source,Scene scene,bool enabled)
    {
        lock (_sync)
        {
            if (!enabled || scope!=_scope || Environment.TickCount64 - _last > 600000)
            {
                _scope=scope;
                _turns.Clear();
            }
            long epoch=++_epoch;
            if (!enabled) return (epoch,[]);
            int remaining = scene switch { Scene.Game => 4, Scene.Manga => 6, Scene.Novel => 8, _ => 2 };
            int budget = scene==Scene.Novel ? 1150 : 550;
            var result = new List<Turn>();
            for(int i=_turns.Count-1;i>=0 && remaining>0;i--)
            {
                var turn = _turns[i];
                if (source.StartsWith(turn.Source,StringComparison.Ordinal) ||
                    turn.Source.StartsWith(source,StringComparison.Ordinal)) continue;
                if(scene==Scene.Novel && result.Count==0 && turn.Source.Length+turn.Target.Length>budget)
                {
                    // Fit an aligned tail instead of losing the entire previous
                    // passage. Never pair unrelated sentences after a merge.
                    static string[] Sentences(string s)=>System.Text.RegularExpressions.Regex.Split(s,@"(?<=[。！？!?])|(?<=\.)\s+|\n+")
                        .Where(x=>x.Any(char.IsLetterOrDigit)).ToArray();
                    var a=Sentences(turn.Source);
                    var b=Sentences(turn.Target);
                    if(a.Length!=b.Length)break;
                    int start=a.Length;
                    while(start>0 && a[start-1].Length+b[start-1].Length+2<=budget)
                    {
                        start--;
                        budget-=a[start].Length+b[start].Length+2;
                    }
                    if(start<a.Length)result.Add(new(string.Join(" ",a[start..]),string.Join(" ",b[start..])));
                    break;
                }
                budget-=turn.Source.Length+turn.Target.Length;
                if (budget<0) break;
                result.Add(turn);
                remaining--;
            }
            result.Reverse();
            return (epoch,result.ToArray());
        }
    }

    internal void Commit(long epoch,string source,string target)
    {
        lock(_sync)
        {
            if (epoch!=_epoch || string.IsNullOrWhiteSpace(target)) return;
            if (_turns.Count>0 && (source.StartsWith(_turns[^1].Source,StringComparison.Ordinal)
                || _turns[^1].Source.StartsWith(source,StringComparison.Ordinal))) _turns.RemoveAt(_turns.Count-1);
            _turns.Add(new(source,target));
            if (_turns.Count>8) _turns.RemoveAt(0);
            _last=Environment.TickCount64;
        }
    }

    // The JManga decoder consumes one standalone caption at a time. Keep a
    // bounded in-memory result set only for the life of this view/session.
    private readonly Dictionary<string,string> _captions=new(StringComparer.Ordinal);
    private readonly Queue<string> _insertionOrder=[];
    private long _captionEpoch,_clearEpoch=-1;
    private string _terms="";

    internal (long Epoch,string? Hit) Caption(string text,string terms,long cleared,bool force)
    {
        lock(_sync)
        {
            if(_clearEpoch!=cleared || _terms!=terms)
            {
                ClearCaptions();
                _clearEpoch=cleared;
                _terms=terms;
            }
            if(force)
            {
                // Do not reuse an old answer if a forced refresh fails.
                _captionEpoch++;
                if(_captions.ContainsKey(text))_captions[text]="";
            }
            return (_captionEpoch,force?null:_captions.GetValueOrDefault(text));
        }
    }

    internal void RememberCaption(long epoch,string text,string value)
    {
        lock(_sync)
        {
            if(epoch!=_captionEpoch || value.Length is 0 or >512 || text.Length>240)return;
            if(!_captions.ContainsKey(text))
            {
                if(_insertionOrder.Count>=64)_captions.Remove(_insertionOrder.Dequeue());
                _insertionOrder.Enqueue(text);
            }
            _captions[text]=value;
        }
    }

    private void ClearCaptions()
    {
        _captions.Clear();
        _insertionOrder.Clear();
        _terms="";
        _captionEpoch++;
    }

    public void Clear()
    {
        lock (_sync) { _epoch++; _turns.Clear(); _scope=""; ClearCaptions(); }
    }
}
