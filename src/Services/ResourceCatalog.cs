using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ether.Models;

namespace Ether.Services;

internal sealed record ModelInfo(string File,string Sha256,string? Edition,int Rank,long Bytes=0);
internal sealed record SpeakerInfo(int Id,string File,string Label,string Credit);
internal sealed record ResourceCatalog(ModelInfo[] Models,SpeakerInfo[] Voices,ScenePolicy[] Scenes,string[] WebApps)
{
    internal static ResourceCatalog Current { get; }=Load();
    private static ResourceCatalog Load()
    {
        using var stream=typeof(ResourceCatalog).Assembly.GetManifestResourceStream("catalog.json")
            ?? throw new InvalidDataException("资源清单缺失");
        var data=JsonSerializer.Deserialize<ResourceCatalog>(stream,new JsonSerializerOptions
            { Converters={new JsonStringEnumConverter()} })!;
        data.Validate();
        return data;
    }

    internal void Validate()
    {
        bool BadFile(string name,string ext)=>Path.GetFileName(name)!=name || !name.EndsWith(ext,StringComparison.OrdinalIgnoreCase);
        if(Models.Select(m=>m.File).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=Models.Length ||
           Models.Any(m=>BadFile(m.File,".gguf") || m.Sha256.Length!=64 || !m.Sha256.All(Uri.IsHexDigit)) ||
           new[]{"Standard","Pro"}.Any(e=>Models.Count(m=>m.Edition==e)!=1))
            throw new InvalidDataException("模型清单无效");
        if(Voices.Length==0 || Voices.Select(v=>v.Id).Distinct().Count()!=Voices.Length ||
           Voices.Any(v=>v.Id<=0 || BadFile(v.File,".vvm") || string.IsNullOrWhiteSpace(v.Credit)))
            throw new InvalidDataException("音色清单无效");
        if(!Scenes.Select(s=>s.Id).Order().SequenceEqual(Enum.GetValues<Scene>()) ||
            Scenes.Any(s=>s.Id!=Scene.Quick && (s.MaxTokens<=0 || string.IsNullOrWhiteSpace(s.Prompt))))
            throw new InvalidDataException("场景清单无效");
    }

    internal static ModelInfo? FindModel(string name)=>Current.Models.FirstOrDefault(m=>
        string.Equals(m.File,name,StringComparison.OrdinalIgnoreCase));
    internal static IEnumerable<string> PreferredModels(Scene scene)=>Current.Models
        .OrderByDescending(m=>m.Edition=="Standard" && (scene is Scene.Game or Scene.Quick))
        .ThenBy(m=>m.Rank).Select(m=>m.File);
    internal static SpeakerInfo? Speaker(int id)=>Current.Voices.FirstOrDefault(s=>s.Id==id);
}
