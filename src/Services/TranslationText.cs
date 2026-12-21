using System.Text;
using System.IO;
using System.Text.RegularExpressions;

namespace Ether.Services;

// Validate non-linguistic spans and glossary substitutions before returning a translation.
internal sealed class TranslationText
{
    private readonly List<string> _values = [];
    private static readonly Regex Reserved = new(@"⟦\d+⟧|https?://[^\s，。！？、<>「」]+|\x60[^\x60\r\n]+\x60|(?:[a-zA-Z]:\\|(?<![\p{L}\p{N}])/)[\w.\\/-]+|<lora:[^>\r\n]+>|\([^()\n]+:[0-9]+(?:\.[0-9]+)?\)|\{[\w.:-]+\}|%[sdif]|(?<!\w)[@#][\w]+|\b[a-zA-Z0-9]+(?:_[a-zA-Z0-9]+)+\b|\b[\w.-]+\.(?:safetensors|ckpt|gguf|onnx)\b|(?<![A-Za-z0-9])(?:ComfyUI|LoRA|SDXL|ControlNet|CLIP|VAE)(?![A-Za-z0-9])",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(250));
    private static readonly Regex Marker = new(@"⟦(\d+)⟧");
    internal string Text { get; }
    internal bool HasReserved { get; }
    internal bool Protected => _values.Count>0;
    internal bool HasWords => Marker.Replace(Text,"").Any(char.IsLetterOrDigit);

    internal TranslationText(string source,string glossary,string language)
    {
        var terms = ParseTerms(glossary,language).Where(t => source.Contains(t.Key,StringComparison.Ordinal))
            .OrderByDescending(t=>t.Key.Length).Take(128).ToArray();
        var result = new StringBuilder();
        int at=0;
        void Mask(string value)
        {
            result.Append('⟦').Append(_values.Count).Append('⟧');
            _values.Add(value);
        }
        void Plain(int end)
        {
            while (at<end)
            {
                var term=terms.FirstOrDefault(t => at+t.Key.Length<=end &&
                    source.AsSpan(at,t.Key.Length).SequenceEqual(t.Key) &&
                    (!char.IsAsciiLetterOrDigit(t.Key[0]) || at==0 || !char.IsAsciiLetterOrDigit(source[at-1])) &&
                    (!char.IsAsciiLetterOrDigit(t.Key[^1]) || at+t.Key.Length==source.Length || !char.IsAsciiLetterOrDigit(source[at+t.Key.Length])));
                if(term.Key==null) result.Append(source[at++]);
                else { Mask(term.Value); at+=term.Key.Length; }
            }
        }
        foreach (Match m in Reserved.Matches(source))
        {
            HasReserved=true;
            Plain(m.Index);
            Mask(m.Value);
            at=m.Index+m.Length;
        }
        Plain(source.Length);
        Text=result.ToString();
    }

    internal static Dictionary<string,string> ParseTerms(string glossary,string language)
    {
        var terms=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach (var row in glossary.Split('\n',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries))
        {
            var pair=row.Split('=',2,StringSplitOptions.TrimEntries);
            if(pair.Length!=2 || pair[1].Length is 0 or >128) continue;
            string key=pair[0];
            if(key.Length>3 && key[2]==':' && key[..2] is "ja" or "zh" or "en")
            {
                if (!key.StartsWith(language+":",StringComparison.Ordinal)) continue;
                key=key[3..].Trim();
            }
            if(key.Length is >0 and <=128) terms[key]=pair[1];
        }
        return terms;
    }

    internal string Restore(string result)
    {
        result=Regex.Replace(result,@"(⟦\d+⟧) +(?=[一-鿿ぁ-ヺ])|(?<=[一-鿿ぁ-ヺ]) +(⟦\d+⟧)",m=>{
            var marker=m.Value.Trim();
            if (int.TryParse(marker[1..^1],out var index) && index<_values.Count && _values[index].All(c=> c is >= '一' and <= '鿿' or >= 'ぁ' and <= 'ヺ')) return marker;
            return m.Value;
        });
        var seen=new HashSet<int>();
        var text=Marker.Replace(result,m=>{
            if(!int.TryParse(m.Groups[1].Value,out int id) || id>=_values.Count || !seen.Add(id))
                throw new InvalidDataException("模型改变了标记，请缩短段落重试");
            return _values[id];
        });
        if (seen.Count!=_values.Count) throw new InvalidDataException("译文遗漏术语或格式标记");
        return text;
    }
}
