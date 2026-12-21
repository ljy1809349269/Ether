using Ether.Services;

namespace Ether.ViewModels;

internal sealed record VoiceOption(int Id,string Label,bool Available,bool Selected);
internal sealed class VoiceSettingsViewModel
{
    public VoiceOption[] Options { get; }
    public string Credit { get; }
    public int ActiveId { get; }

    internal VoiceSettingsViewModel(int preferred, Func<int,bool> installed)
    {
        var voices=ResourceCatalog.Current.Voices;
        var available=voices.Where(v=>installed(v.Id)).ToArray();
        ActiveId=available.Any(v=>v.Id==preferred)?preferred:0;
        Options=voices.Select(v=>new VoiceOption(v.Id,v.Label,available.Contains(v),ActiveId==v.Id))
            .Append(new(0,"轻量 · Mei",true,ActiveId==0)).ToArray();
        Credit=available.Length==0?"未安装语音扩展，使用轻量语音":
            string.Join(" · ",available.Select(v=>v.Credit))+"  ｜  ꜜ 表示预测降调，供参考";
        if(preferred!=0 && ActiveId==0 && available.Length>0)
            Credit+="  ·  首选音色不可用，暂用 Mei";
    }
}
