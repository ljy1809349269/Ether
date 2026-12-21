using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Ether.Services;

internal static class JapaneseVoice
{
    internal static async Task<string> RenderAsync(string text, double rate, int volume, string cache, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var speed = rate.ToString(CultureInfo.InvariantCulture);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"mei1/{speed}/{volume}/{text}"));
        Directory.CreateDirectory(cache);
        var path = Path.Combine(cache, $"jp_{Convert.ToHexString(hash)[..24].ToLowerInvariant()}.wav");
        if (File.Exists(path) && new FileInfo(path).Length > 44)
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            return path;
        }
        var data = await SynthesizeAsync(text,rate,volume,ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllBytesAsync(temp,data,ct).ConfigureAwait(false);
            File.Move(temp,path,true);
        }
        finally { File.Delete(temp); }
        SpeechService.TrimSpeechCache(cache,path,SpeechService.CacheBudget);
        return path;
    }

    internal static async Task<byte[]> SynthesizeAsync(string text,double rate,int volume,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var speed = rate.ToString(CultureInfo.InvariantCulture);
        var dir = Path.Combine(AppPaths.DataDir, "tts");
        var start = new ProcessStartInfo(Path.Combine(dir,"open_jtalk.exe"))
        {
            WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, StandardInputEncoding = new UTF8Encoding(false),
            RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "-x", ".", "-m", "mei_normal.htsvoice", "-r", speed,
                "-g", (20 * Math.Log10(Math.Max(1,volume)/100d)).ToString(CultureInfo.InvariantCulture) }
        };
        using var proc = Process.Start(start) ?? throw new IOException("无法启动 Open JTalk");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        using var stop = timeout.Token.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        var errors = proc.StandardError.ReadToEndAsync();
        using var audio = new MemoryStream();
        var copy = proc.StandardOutput.BaseStream.CopyToAsync(audio);
        await proc.StandardInput.WriteLineAsync(text.Replace('\r',' ').Replace('\n',' ')).ConfigureAwait(false);
        proc.StandardInput.Close();
        await Task.WhenAll(copy,errors,proc.WaitForExitAsync()).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (timeout.IsCancellationRequested) throw new TimeoutException("日语合成超时");
        var data = audio.ToArray();
        if (proc.ExitCode != 0 || data.Length <= 44 || !data.AsSpan(0,4).SequenceEqual("RIFF"u8)
            || !data.AsSpan(8,4).SequenceEqual("WAVE"u8))
            throw new IOException("日语音频生成失败，请检查 data/tts 中的词典和声库");
        if (volume == 0) Array.Clear(data,44,data.Length-44);
        return data;
    }
}
