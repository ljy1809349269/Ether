using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Ether.Services;

internal static class LearningVoice
{
    private const string Lib="voicevox_core";
    private static readonly string Root=Path.Combine(AppPaths.DataDir,"voicevox");
    private static readonly object Gate=new();
    private static nint synth;
    private static readonly HashSet<string> Loaded=[];
    internal static bool Available(int id)=>IsInstalled(Root,id);
    internal static bool IsInstalled(string root,int id)=>ResourceCatalog.Speaker(id) is {} voice &&
        new[]{"voicevox_core.dll","voicevox_onnxruntime.dll",voice.File}
        .All(f=>new FileInfo(Path.Combine(root,f)) is {Exists:true,Length:>0});
    static LearningVoice()
    {
        NativeLibrary.SetDllImportResolver(typeof(LearningVoice).Assembly,(name,_,_)=>name==Lib?NativeLibrary.Load(Path.Combine(Root,Lib+".dll")):0);
    }
    [DllImport(Lib)] static extern int voicevox_onnxruntime_load_once([MarshalAs(UnmanagedType.LPUTF8Str)]string path,out nint ort);
    [DllImport(Lib)] static extern int voicevox_open_jtalk_rc_new([MarshalAs(UnmanagedType.LPUTF8Str)]string path,out nint dict);
    [DllImport(Lib)] static extern void voicevox_open_jtalk_rc_delete(nint dict);
    [DllImport(Lib)] static extern int voicevox_synthesizer_new(nint ort,nint dict,Options opts,out nint result);
    [StructLayout(LayoutKind.Sequential)] struct Options { public int Mode; public ushort Threads; }
    [DllImport(Lib)] static extern int voicevox_voice_model_file_open([MarshalAs(UnmanagedType.LPUTF8Str)]string path,out nint model);
    [DllImport(Lib)] static extern void voicevox_voice_model_file_delete(nint model);
    [DllImport(Lib)] static extern int voicevox_synthesizer_load_voice_model(nint s,nint model,int options);
    [DllImport(Lib)] static extern int voicevox_synthesizer_create_audio_query(nint s,[MarshalAs(UnmanagedType.LPUTF8Str)]string text,int id,out nint json);
    [DllImport(Lib)] static extern void voicevox_string_free(nint json);
    [DllImport(Lib)] static extern int voicevox_synthesizer_synthesis(nint s,[MarshalAs(UnmanagedType.LPUTF8Str)]string json,int id,byte upspeak,out nuint length,out nint wav);
    [DllImport(Lib)] static extern void voicevox_bytes_free(nint wav);
    [DllImport(Lib)] static extern nint voicevox_error_result_to_message(int code);
    static void Check(int code)
    {
        if(code!=0) throw new IOException($"VOICEVOX {code} · "+Marshal.PtrToStringUTF8(voicevox_error_result_to_message(code)));
    }

    internal static (byte[] Wave,string Accent) Render(string text,int id,double rate,int volume,CancellationToken ct)
    {
        lock(Gate)
        {
            ct.ThrowIfCancellationRequested();
            var voice=ResourceCatalog.Speaker(id) ?? throw new ArgumentOutOfRangeException(nameof(id));
            if(synth==0)
            {
                Check(voicevox_onnxruntime_load_once(Path.Combine(Root,"voicevox_onnxruntime.dll"),out var ort));
                Check(voicevox_open_jtalk_rc_new(Path.Combine(AppPaths.DataDir,"tts"),out var dict));
                try { Check(voicevox_synthesizer_new(ort,dict,new Options{Mode=1,Threads=3},out var created)); synth=created; }
                finally { voicevox_open_jtalk_rc_delete(dict); }
            }
            if(!Loaded.Contains(voice.File))
            {
                Check(voicevox_voice_model_file_open(Path.Combine(Root,voice.File),out var model));
                try { Check(voicevox_synthesizer_load_voice_model(synth,model,0)); Loaded.Add(voice.File); }
                finally { voicevox_voice_model_file_delete(model); }
            }
            ct.ThrowIfCancellationRequested();
            Check(voicevox_synthesizer_create_audio_query(synth,text,id,out var json));
            JsonNode q;
            try { q=JsonNode.Parse(Marshal.PtrToStringUTF8(json)!)!; }
            finally { voicevox_string_free(json); }
            q["speedScale"]=Math.Clamp(rate,.5,1.5);
            q["volumeScale"]=Math.Clamp(volume,0,100)/100d;
            ct.ThrowIfCancellationRequested();
            Check(voicevox_synthesizer_synthesis(synth,q.ToJsonString(),id,1,out var size,out var wav));
            try
            {
                ct.ThrowIfCancellationRequested();
                var result=new byte[checked((int)size)];
                Marshal.Copy(wav,result,0,result.Length);
                return (result,q["kana"]?.ToString()??"");
            }
            finally { voicevox_bytes_free(wav); }
        }
    }
}
