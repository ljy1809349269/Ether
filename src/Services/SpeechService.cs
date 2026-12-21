using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;

namespace Ether.Services;

public sealed record SpeechOutcome(bool Spoke, string? Hint);

public record SpeechRange(string Text, int Start, int Length);

public static partial class SpeechService
{
    private const int SvsFlagsAsync = 1;
    private const int SvsFPurgeBeforeSpeak = 2;
    private const int SrseIsSpeaking = 2;
    private const string MciAlias = "ether_tts";

    private static readonly object Sync = new();

    private static object? _spVoice;
    private static bool _comUnavailable;
    private static Dictionary<string, object>? _voicesByPrefix;
    private static CancellationTokenSource? _activeSpeechCts;
    private static long _speechGeneration;
    private static volatile bool _isSpeaking;

    public static event Action<bool>? SpeakingStateChanged;
    public static bool IsSpeaking => _isSpeaking;
    public static string TtsCacheDir { get; internal set; } = Path.Combine(AppPaths.LocalAppDataDir, "tts_cache");

    public static string CleanForTranslatedSpeech(string? text)
    {
        var s = (text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(s))
            return string.Empty;

        // Ignore UI placeholder hint texts like "（输入日文、英文或中文...）"
        if (s.StartsWith('（') && s.EndsWith('）'))
            return string.Empty;

        // Strip bracketed ruby readings in ZH->JP output (e.g. "冒険[ぼうけん]" -> "冒険")
        s = BracketReadingRegex().Replace(s, "");
        return MultiWhitespaceRegex().Replace(s, " ").Trim();
    }

    [GeneratedRegex(@"\[[^\]]+\]")]
    private static partial Regex BracketReadingRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiWhitespaceRegex();

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern uint mciSendString(string command, StringBuilder? returnValue, int returnLength, IntPtr winHandle);

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern bool mciGetErrorString(uint errorCode, StringBuilder errorText, int errorTextSize);


    internal static long CacheBudget { get; set; } = 200 * StorageManager.MB;
    internal static bool PrivatePlayback { get; set; }
    internal static int Speaker,ShadowSeconds,SentenceRepeats=1,PassageRepeats=1;
    internal static event Action<string>? Pronunciation;
    internal static string DisplayAccent(string kana)=>kana.Replace("_","").Replace("'","ꜜ").Replace("/","　");
    public static double Rate { get; set; } = 1;
    public static int Volume { get; set; } = 100;
    public static event Action<SpeechRange?>? CurrentSentenceChanged;

    public static Task<SpeechOutcome> SpeakAsync(string? text, string languageHint = "auto",
        CancellationToken externalCt = default) => SpeakContinuousAsync(text, languageHint, null, externalCt);

    public static Task<SpeechOutcome> SpeakContinuousAsync(string? text, string languageHint = "auto",
        Action<int,int>? onChunkProgress = null, CancellationToken externalCt = default)
    {
        var lang = ResolveLcidPrefix(text ?? "", languageHint);
        var chunks = SplitIntoSpeechChunks(text ?? "");
        return ReadAsync(chunks.Select(c => (c, lang, c)).ToList(),
            (i,n,_) => onChunkProgress?.Invoke(i,n), externalCt, text);
    }

    public static Task<SpeechOutcome> SpeakListContinuousAsync(
        IReadOnlyList<(string Text, string Lang, string Label)> items,
        Action<int,int,string>? onItemProgress = null, CancellationToken externalCt = default)
        => ReadAsync(items.Select(i => (i.Text, ResolveLcidPrefix(i.Text,i.Lang), i.Label)).ToList(),
            onItemProgress, externalCt);

    private static async Task<SpeechOutcome> ReadAsync(
        List<(string Text, string Lang, string Label)> items,
        Action<int,int,string>? progress, CancellationToken externalCt, string? original = null)
    {
        if (items.Count == 0) return new(false, "没有可朗读的内容");
        var (gen, ct) = StartNewSession(externalCt, true);
        StopMciAsync();
        PurgeNativeSapi();
        CurrentSentenceChanged?.Invoke(null);
        try
        {
            int rounds=items.Any(x=>x.Lang=="411")?Math.Clamp(PassageRepeats,1,5):1;
            for(int round=0;round<rounds;round++)
            {
            int offset = 0;
            for (int i = 0; i < items.Count; i++)
            {
                var (text, lang, label) = items[i];
                foreach (var sentence in SplitIntoSpeechChunks(text))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!sentence.Any(char.IsLetterOrDigit)) continue;
                    byte[]? privateAudio = null;
                    string? wavePath=null;
                    string accent="";
                    int speaker=Speaker;
                    if(lang=="411" && LearningVoice.Available(speaker))
                    {
                        var clip=await Task.Run(()=>LearningVoice.Render(sentence,speaker,Rate,Volume,ct),ct);
                        ct.ThrowIfCancellationRequested();
                        privateAudio=clip.Wave;
                        accent=DisplayAccent(clip.Accent);
                    }
                    else if (lang == "411" && PrivatePlayback)
                    {
                        privateAudio = await Task.Run(() => JapaneseVoice.SynthesizeAsync(sentence,Rate,Volume,ct),ct);
                        ct.ThrowIfCancellationRequested();
                    }
                    else if (lang == "411")
                    {
                        var rate = Rate;
                        var volume = Volume;
                        var path = await Task.Run(() => JapaneseVoice.RenderAsync(sentence, rate, volume, TtsCacheDir, ct), ct);
                        ct.ThrowIfCancellationRequested();
                        wavePath=path;
                    }
                    var full = original ?? text;
                    int index = full.IndexOf(sentence,original is null ? 0 : offset,StringComparison.Ordinal);
                    int repeats=lang=="411"?Math.Clamp(SentenceRepeats,1,5):1;
                    for(int repeat=0;repeat<repeats;repeat++)
                    {
                    ct.ThrowIfCancellationRequested();
                    if(wavePath!=null)
                    {
                        var result=PlayMciInternal(wavePath);
                        if(!result.Ok)return new(false,result.ErrorMessage);
                    }
                    else if(lang!="411" && !TrySpeakWithNativeSapi(sentence,lang) && !TrySpeakWithDefaultSapi(sentence))
                        return new(false,"系统语音组件不可用");
                    Pronunciation?.Invoke(accent);
                    if (index >= 0)
                    {
                        CurrentSentenceChanged?.Invoke(new(full,index,sentence.Length));
                        offset = index + sentence.Length;
                    }
                    progress?.Invoke(i+1,items.Count,label);
                    if (privateAudio != null)
                    {
                        using var memory = new MemoryStream(privateAudio,false);
                        using var player = new System.Media.SoundPlayer(memory);
                        using var registration = ct.Register(player.Stop);
                        await Task.Run(player.PlaySync,ct);
                    }
                    else if (lang == "411") await WaitForMciFinishedAsync(ct);
                    else await WaitForSapiFinishedAsync(ct);
                    ct.ThrowIfCancellationRequested();
                    if(lang=="411" && ShadowSeconds>0)
                        await Task.Delay(Math.Clamp(ShadowSeconds,1,10)*1000,ct);
                    CurrentSentenceChanged?.Invoke(null);
                    }
                }
            }
            }
            return new(true,null);
        }
        catch (OperationCanceledException) { return new(false,null); }
        catch (Exception e) { return new(false,ct.IsCancellationRequested ? null : $"离线朗读失败 · {e.Message}"); }
        finally
        {
            if (gen == _speechGeneration)
            {
                StopMciAsync();
                PurgeNativeSapi();
                CurrentSentenceChanged?.Invoke(null);
                Pronunciation?.Invoke("");
                EndSessionIfCurrent(gen);
            }
        }
    }

    public static List<string> SplitIntoSpeechChunks(string text, int maxChunkLen = 140)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxChunkLen);
        var chunks = new List<string>();
        for (int start=0; start<text.Length;)
        {
            int end=start;
            while (end<text.Length && end-start<maxChunkLen)
            {
                char c=text[end++];
                if (c=='.' && end<text.Length && char.IsDigit(text[end])) continue;
                if (!"。！？!?.\r\n".Contains(c)) continue;
                while (end<text.Length && end-start<maxChunkLen && "。！？!?.」』”’）".Contains(text[end])) end++;
                break;
            }
            if (end<text.Length && char.IsSurrogatePair(text,end-1))
                end += end-start==1 ? 1 : -1;
            var chunk=text[start..end].Trim();
            if (chunk.Length>0) chunks.Add(chunk);
            start=end;
        }
        return chunks;
    }

    internal static void TrimSpeechCache(string directory, string keep, long budget = 200L * 1024 * 1024)
    {
        try
        {
            var dir = new DirectoryInfo(directory);
            if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
            var files = dir.EnumerateFiles("jp_*.*")
                .Where(f => !f.Attributes.HasFlag(FileAttributes.ReparsePoint))
                .Where(f => Regex.IsMatch(f.Name, "^jp_[a-f0-9]{24}[.](mp3|wav)$"))
                .OrderBy(f => f.LastWriteTimeUtc).ToList();
            long total = files.Sum(f => f.Length);
            foreach (var file in files)
            {
                if (total <= budget) break;
                if (file.FullName.Equals(keep, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    long size = file.Length;
                    file.Delete();
                    total -= size;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static bool VerifyMciCanOpenWave(string filePath, out string detail)
    {
        const string probeAlias = "ether_probe";
        mciSendString($"close {probeAlias}", null, 0, IntPtr.Zero);

        uint openErr = mciSendString($"open \"{filePath}\" type waveaudio alias {probeAlias}", null, 0, IntPtr.Zero);
        if (openErr != 0)
        {
            detail = $"MCI open err={openErr}: {GetMciError(openErr)}";
            return false;
        }

        try
        {
            var sb = new StringBuilder(64);
            uint lenErr = mciSendString($"status {probeAlias} length", sb, sb.Capacity, IntPtr.Zero);
            if (lenErr != 0 || !long.TryParse(sb.ToString().Trim(), out long ms) || ms <= 100)
            {
                detail = $"MCI length err={lenErr}, val='{sb}'";
                return false;
            }

            detail = $"len={ms}ms";
            return true;
        }
        finally
        {
            mciSendString($"close {probeAlias}", null, 0, IntPtr.Zero);
        }
    }

    public static void StopAllAudio()
    {
        lock (Sync)
        {
            _speechGeneration++;
            _activeSpeechCts?.Cancel();
            _activeSpeechCts?.Dispose();
            _activeSpeechCts = null;
        }
        PurgeNativeSapi();
        StopMciAsync();
        Pronunciation?.Invoke("");
        CurrentSentenceChanged?.Invoke(null);
        SetSpeakingState(false);
    }

    private static (long Generation, CancellationToken Token) StartNewSession(CancellationToken externalCt, bool markSpeaking)
    {
        CancellationTokenSource cts;
        long gen;
        lock (Sync)
        {
            gen = ++_speechGeneration;
            _activeSpeechCts?.Cancel();
            _activeSpeechCts?.Dispose();
            cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
            _activeSpeechCts = cts;
        }

        if (markSpeaking)
            SetSpeakingState(true);
        else
            SetSpeakingState(false);

        return (gen, cts.Token);
    }

    private static void EndSessionIfCurrent(long gen)
    {
        bool isCurrent;
        lock (Sync)
        {
            isCurrent = gen == _speechGeneration;
        }
        if (isCurrent)
            SetSpeakingState(false);
    }

    private static void SetSpeakingState(bool value)
    {
        if (!_isSpeaking && !value) return;
        _isSpeaking = value;
        SpeakingStateChanged?.Invoke(value);
    }

    private static async Task WaitForMciFinishedAsync(CancellationToken ct)
    {
        // Give MCI a short initial tick to transition from "stopped" to "playing"
        await Task.Delay(60, ct).ConfigureAwait(false);
        while (!ct.IsCancellationRequested)
        {
            string mode = await GetMciModeOnUiThreadAsync().ConfigureAwait(false);
            if (!string.Equals(mode, "playing", StringComparison.OrdinalIgnoreCase))
                break;
            await Task.Delay(80, ct).ConfigureAwait(false);
        }
    }

    private static async Task<string> GetMciModeOnUiThreadAsync()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
            return QueryMciModeInternal();

        return await dispatcher.InvokeAsync(QueryMciModeInternal).Task.ConfigureAwait(false);
    }

    private static string QueryMciModeInternal()
    {
        var sb = new StringBuilder(32);
        uint err = mciSendString($"status {MciAlias} mode", sb, sb.Capacity, IntPtr.Zero);
        return err == 0 ? sb.ToString().Trim() : string.Empty;
    }

    private static async Task WaitForSapiFinishedAsync(CancellationToken ct)
    {
        await Task.Delay(60, ct).ConfigureAwait(false);
        while (!ct.IsCancellationRequested)
        {
            if (!IsSapiCurrentlySpeaking())
                break;
            await Task.Delay(80, ct).ConfigureAwait(false);
        }
    }

    private static bool IsSapiCurrentlySpeaking()
    {
        lock (Sync)
        {
            if (_spVoice is null) return false;
            try
            {
                var status = _spVoice.GetType().InvokeMember("Status", BindingFlags.GetProperty, null, _spVoice, null);
                if (status is null) return false;
                int state = Convert.ToInt32(status.GetType().InvokeMember("RunningState", BindingFlags.GetProperty, null, status, null));
                return state == SrseIsSpeaking;
            }
            catch
            {
                return false;
            }
        }
    }

    private static (bool Ok, string? ErrorMessage) PlayMciInternal(string filePath)
    {
        mciSendString($"stop {MciAlias}", null, 0, IntPtr.Zero);
        mciSendString($"close {MciAlias}", null, 0, IntPtr.Zero);

        uint openErr = mciSendString($"open \"{filePath}\" type waveaudio alias {MciAlias}", null, 0, IntPtr.Zero);
        if (openErr != 0)
            return (false, $"音频打开失败({openErr}): {GetMciError(openErr)}");

        uint playErr = mciSendString($"play {MciAlias} from 0", null, 0, IntPtr.Zero);
        if (playErr != 0)
        {
            mciSendString($"close {MciAlias}", null, 0, IntPtr.Zero);
            return (false, $"音频播放失败({playErr}): {GetMciError(playErr)}");
        }

        return (true, null);
    }

    private static void StopMciAsync()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            mciSendString($"stop {MciAlias}", null, 0, IntPtr.Zero);
            mciSendString($"close {MciAlias}", null, 0, IntPtr.Zero);
            return;
        }

        dispatcher.BeginInvoke(() =>
        {
            mciSendString($"stop {MciAlias}", null, 0, IntPtr.Zero);
            mciSendString($"close {MciAlias}", null, 0, IntPtr.Zero);
        });
    }

    private static string GetMciError(uint err)
    {
        var buf = new StringBuilder(256);
        return mciGetErrorString(err, buf, buf.Capacity) ? buf.ToString().Trim() : "未知 MCI 错误";
    }

    private static bool TrySpeakWithNativeSapi(string clean, string langPrefix)
    {
        lock (Sync)
        {
            if (!EnsureSapiInitializedUnsafe())
                return false;

            if (_voicesByPrefix is null || !_voicesByPrefix.TryGetValue(langPrefix, out var targetVoice))
                return false;

            try
            {
                _spVoice!.GetType().InvokeMember(
                    "Voice",
                    BindingFlags.SetProperty,
                    null,
                    _spVoice,
                    [targetVoice]);

                ApplyVoiceSettings();
                _spVoice.GetType().InvokeMember(
                    "Speak",
                    BindingFlags.InvokeMethod,
                    null,
                    _spVoice,
                    [clean, SvsFlagsAsync | SvsFPurgeBeforeSpeak]);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    private static bool TrySpeakWithDefaultSapi(string clean)
    {
        lock (Sync)
        {
            if (!EnsureSapiInitializedUnsafe())
                return false;

            try
            {
                ApplyVoiceSettings();
                _spVoice!.GetType().InvokeMember(
                    "Speak",
                    BindingFlags.InvokeMethod,
                    null,
                    _spVoice,
                    [clean, SvsFlagsAsync | SvsFPurgeBeforeSpeak]);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    private static void ApplyVoiceSettings()
    {
        var type = _spVoice!.GetType();
        type.InvokeMember("Rate", BindingFlags.SetProperty, null, _spVoice, [Rate < 1 ? -2 : Rate > 1 ? 2 : 0]);
        type.InvokeMember("Volume", BindingFlags.SetProperty, null, _spVoice, [Volume]);
    }

    private static void PurgeNativeSapi()
    {
        lock (Sync)
        {
            if (_spVoice is null) return;
            try
            {
                _spVoice.GetType().InvokeMember(
                    "Speak",
                    BindingFlags.InvokeMethod,
                    null,
                    _spVoice,
                    [string.Empty, SvsFlagsAsync | SvsFPurgeBeforeSpeak]);
            }
            catch { }
        }
    }

    private static bool EnsureSapiInitializedUnsafe()
    {
        if (_comUnavailable) return false;
        if (_spVoice is not null) return true;

        try
        {
            var voiceType = Type.GetTypeFromProgID("SAPI.SpVoice");
            if (voiceType is null)
            {
                _comUnavailable = true;
                return false;
            }
            _spVoice = Activator.CreateInstance(voiceType);
            if (_spVoice is null)
            {
                _comUnavailable = true;
                return false;
            }
            IndexVoicesUnsafe();
            return true;
        }
        catch
        {
            _comUnavailable = true;
            return false;
        }
    }

    private static void IndexVoicesUnsafe()
    {
        _voicesByPrefix = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        if (_spVoice is null) return;

        try
        {
            var voices = _spVoice.GetType().InvokeMember("GetVoices", BindingFlags.InvokeMethod, null, _spVoice, null);
            AddVoiceCollectionUnsafe(voices);

            var catType = Type.GetTypeFromProgID("SAPI.SpObjectTokenCategory");
            if (catType is not null)
            {
                var cat = Activator.CreateInstance(catType);
                if (cat is not null)
                {
                    catType.InvokeMember(
                        "SetId",
                        BindingFlags.InvokeMethod,
                        null,
                        cat,
                        [@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Speech_OneCore\Voices", false]);
                    var oneCoreVoices = catType.InvokeMember("EnumerateTokens", BindingFlags.InvokeMethod, null, cat, null);
                    AddVoiceCollectionUnsafe(oneCoreVoices);
                }
            }
        }
        catch
        {
            // Keep existing SAPI voices cleanly
        }
    }

    private static void AddVoiceCollectionUnsafe(object? voices)
    {
        if (voices is null || _voicesByPrefix is null) return;

        int count = Convert.ToInt32(voices.GetType().InvokeMember("Count", BindingFlags.GetProperty, null, voices, null));
        for (int i = 0; i < count; i++)
        {
            var token = voices.GetType().InvokeMember("Item", BindingFlags.InvokeMethod, null, voices, [i]);
            if (token is null) continue;

            var langHex = token.GetType().InvokeMember("GetAttribute", BindingFlags.InvokeMethod, null, token, ["Language"]) as string;
            if (string.IsNullOrEmpty(langHex)) continue;

            if (langHex.Contains("411", StringComparison.OrdinalIgnoreCase))
                _voicesByPrefix.TryAdd("411", token);
            else if (langHex.Contains("409", StringComparison.OrdinalIgnoreCase) || langHex.Contains("809", StringComparison.OrdinalIgnoreCase))
                _voicesByPrefix.TryAdd("409", token);
            else if (langHex.Contains("804", StringComparison.OrdinalIgnoreCase) || langHex.Contains("404", StringComparison.OrdinalIgnoreCase))
                _voicesByPrefix.TryAdd("804", token);
        }
    }

    private static string ResolveLcidPrefix(string text, string hint)
    {
        if (hint.StartsWith("ja", StringComparison.OrdinalIgnoreCase) || hint.Equals("jp", StringComparison.OrdinalIgnoreCase)) return "411";
        if (hint.Equals("en", StringComparison.OrdinalIgnoreCase)) return "409";
        if (hint.Equals("zh", StringComparison.OrdinalIgnoreCase)) return "804";

        bool hasKana = text.Any(c => (c >= '\u3040' && c <= '\u309F') || (c >= '\u30A0' && c <= '\u30FF'));
        if (hasKana) return "411";

        int ascii = text.Count(char.IsAsciiLetter);
        int han = text.Count(c => c >= '\u4E00' && c <= '\u9FFF');
        if (ascii > han) return "409";
        if (han > 0) return "804";
        return "411";
    }
}
