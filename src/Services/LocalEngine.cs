using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Ether.Models;
using Microsoft.Win32.SafeHandles;

namespace Ether.Services;

// A single loopback-only worker. Hold Gate from model selection through response consumption.
internal static class LocalEngine
{
    internal static string EngineDir => Path.Combine(AppPaths.DataDir,"engine");
    internal static string ModelDir => Path.Combine(AppPaths.DataDir,"models");
    internal static string Executable => Path.Combine(EngineDir,"llama-server.exe");
    private static readonly SemaphoreSlim Gate = new(1,1);
    private static readonly object Sync = new();
    private static readonly HttpClient Probe = new(new HttpClientHandler { UseProxy=false,AllowAutoRedirect=false }) { Timeout=TimeSpan.FromSeconds(1) };
    private static Process? _worker;
    private static SafeFileHandle? _job;
    private static string? _identity;
    private static Uri? _endpoint;
    private static string _key = "";
    private static readonly Timer Idle = new(_ => {
        if (!Gate.Wait(0)) return;
        try { if (Environment.TickCount64 - _lastUse >= _idleMs) Stop(); }
        finally { Gate.Release(); }
    },null,Timeout.Infinite,Timeout.Infinite);
    private static long _lastUse, _idleMs,_useNumber;
    private static bool _monitorUse;
    private static int _generation;
    // Never take the process lock on the dispatcher. Publishing a transition
    // invalidates old admissions immediately, even during a slow process exit.
    private static readonly object Lifecycle=new();
    private static Task _transition=Task.CompletedTask;

    private static async Task<int> EnterAsync(CancellationToken ct)
    {
        Task transition;
        int generation;
        lock(Lifecycle)
        {
            transition=_transition;
            generation=Volatile.Read(ref _generation);
        }
        await transition.WaitAsync(ct).ConfigureAwait(false);
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        if(generation==Volatile.Read(ref _generation))return generation;
        Gate.Release();
        throw new OperationCanceledException();
    }

    // Invalidate requests admitted under the previous configuration. An
    // idle worker can be reused: both backends check model, device and thread
    // identity at the next admission. Never wait on the dispatcher.
    internal static Task ReconfigureAsync()
    {
        lock(Lifecycle)
        {
            if(!_transition.IsCompleted || !Gate.Wait(0))return StopAsync();
            try { Interlocked.Increment(ref _generation); }
            finally { Gate.Release(); }
            return Task.CompletedTask;
        }
    }

    // Shutdown must precede draining the gate: an interrupted worker may be
    // blocking a read. Maintenance runs exclusively before the next admission.
    internal static Task StopAsync(Func<Task>? maintenance=null)
    {
        lock(Lifecycle)
        {
            Interlocked.Increment(ref _generation);
            var prior=_transition;
            var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _transition=ready.Task;
            return Task.Run(async ()=>
            {
                try
                {
                    await prior.ConfigureAwait(false);
                    lock(Sync)
                    {
                        Idle.Change(Timeout.Infinite,Timeout.Infinite);
                        Shutdown();
                    }
                    await Gate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        Idle.Change(Timeout.Infinite,Timeout.Infinite);
                        if(maintenance!=null)await maintenance().ConfigureAwait(false);
                    }
                    finally {Gate.Release();}
                }
                finally {ready.TrySetResult();}
            });
        }
    }

    internal static string State { get; private set; } = "未加载";
    internal static bool Running { get { lock (Sync) return _worker is { HasExited:false }; } }
    internal static bool BusyOrRunning
    {
        get
        {
            if(!Monitor.TryEnter(Sync))return true;
            try {return _worker is { HasExited:false };}
            finally {Monitor.Exit(Sync);}
        }
    }

    internal static ModelLibrary Library { get; }=new(ModelDir);
    internal const string LiveModel="HY-MT1.5-1.8B-Q4_K_M.gguf";
    internal static string ResolveModel(AppSettings s,Scene scene,bool live=false)
    {
        if(!string.IsNullOrWhiteSpace(s.ModelPath))return Library.Resolve(s.ModelPath);
        if(live && scene==Scene.Game && s.BalancedSubtitles)
        {
            if(s.QualitySubtitles)return Library.Best(Scene.Novel);
            var file=Library.Resolve(LiveModel);
            if(File.Exists(file))return file;
            var installed=Library.Resolve(Path.Combine("installed",LiveModel));
            if(File.Exists(installed))return installed;
        }
        return Library.Best(scene);
    }

    internal static int WorkerThreads(int requested,int logical,bool compactGame)=>
        Math.Clamp(requested>0?requested:compactGame?Math.Min(4,logical/3):Math.Min(6,logical/2),1,logical);

    internal static bool LooksLikeModel(string file)
    {
        if (!file.EndsWith(".gguf",StringComparison.OrdinalIgnoreCase) || !File.Exists(file)) return false;
        using var stream = File.OpenRead(file);
        Span<byte> header = stackalloc byte[8];
        return stream.Read(header)==8 && header[..4].SequenceEqual("GGUF"u8) &&
            BitConverter.ToUInt32(header[4..]) is 2 or 3 && stream.Length > 1024*1024;
    }

    internal static async Task<T> UseAsync<T>(AppSettings settings,Scene scene,string model,
        Func<Uri,string,CancellationToken,Task<T>> operation,CancellationToken ct,bool monitoring=false,IProgress<string>? stage=null)
    {
        int generation=await EnterAsync(ct).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            Interlocked.Increment(ref _useNumber);
            _monitorUse=monitoring;
            Idle.Change(Timeout.Infinite,Timeout.Infinite);
            if (generation != Volatile.Read(ref _generation)) throw new OperationCanceledException();
            if (!LooksLikeModel(model) || !File.Exists(Executable)) throw new IOException("缺少可用 GGUF 或推理引擎");
            bool gpu = settings.Device == "GPU" || (settings.Device == "Auto" && scene != Scene.Game);
            string? previous = _identity;
            if (gpu && settings.Device == "Auto" && Running && previous?.StartsWith(model+"|",StringComparison.OrdinalIgnoreCase)==true)
                gpu = previous.Contains("|True|",StringComparison.Ordinal);
            else if (gpu && settings.Device == "Auto")
            {
                long? free = await FreeGpuMbAsync(ct).ConfigureAwait(false);
                gpu = free.HasValue && free.Value > new FileInfo(model).Length/1048576 + 1536;
            }
            // Smaller live models need fewer workers. Keep throughput for long 4B dialogue.
            var compactGame = monitoring && scene==Scene.Game && new FileInfo(model).Length < 2L*1024*1024*1024;
            var threads = WorkerThreads(settings.Threads,Environment.ProcessorCount,compactGame);
            try { await EnsureReady(model,gpu,threads,generation,ct,monitoring,stage).ConfigureAwait(false); }
            catch (Exception ex) when (gpu && settings.Device=="Auto" && !ct.IsCancellationRequested && ex is IOException or TimeoutException)
            {
                await EnsureReady(model,false,threads,generation,ct,monitoring,stage).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            Uri uri;
            string key;
            lock (Sync)
            {
                if (generation!=_generation || _endpoint is null) throw new OperationCanceledException();
                uri = _endpoint;
                key = _key;
            }
            var result=await operation(uri,key,ct).ConfigureAwait(false);
            if(generation!=Volatile.Read(ref _generation))throw new OperationCanceledException();
            return result;
        }
        finally
        {
            _lastUse = Environment.TickCount64;
            _idleMs = Math.Clamp(settings.IdleMinutes,1,30)*60000L;
            Idle.Change(_idleMs,1000);
            Gate.Release();
        }
    }

    private static Process Launch(ProcessStartInfo start)
    {
        _job = CreateJobObject(IntPtr.Zero,null);
        var limits = new JobLimits { Flags=0x2000 };
        if (_job.IsInvalid || !SetInformationJobObject(_job,9,ref limits,Marshal.SizeOf<JobLimits>()))
            throw new IOException("无法初始化进程生命周期管理");
        _worker = Process.Start(start) ?? throw new IOException("无法启动模型");
        if (!AssignProcessToJobObject(_job,_worker.Handle)) throw new IOException("无法管理模型进程");
        return _worker;
    }

    internal static (int Pid,long Bytes) Usage()
    {
        lock (Sync)
        {
            try { if (_worker is { HasExited:false } p) { p.Refresh(); return (p.Id,p.WorkingSet64); } }
            catch (Exception e) when(e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            return (0,0);
        }
    }

    // Both backends use the same gate, Windows job and idle timer. Always consume a full reply,
    // even when the caller has moved on, so a stale line cannot become the next translation.
    internal static async Task<string?> UseMangaAsync(AppSettings settings,string text,CancellationToken ct,bool monitoring=false,IProgress<string>? stage=null)
    {
        int generation=await EnterAsync(ct).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        Process? worker=null;
        bool starting=false;
        try
        {
            Interlocked.Increment(ref _useNumber);
            _monitorUse=monitoring;
            Idle.Change(Timeout.Infinite,Timeout.Infinite);
            int threads=WorkerThreads(settings.Threads,Environment.ProcessorCount,false);
            string id="JManga|"+threads;
            lock(Sync)
            {
                if (generation!=_generation) throw new OperationCanceledException();
                if (_identity!=id || !Running)
                {
                    Shutdown();
                    ct.ThrowIfCancellationRequested();
                    starting=true;
                    State="JManga · 加载中";
                    stage?.Report("加载 JManga");
                    var start=new ProcessStartInfo(ModelRouter.Python)
                    {
                        WorkingDirectory=ModelRouter.Runtime, UseShellExecute=false,CreateNoWindow=true,
                        RedirectStandardInput=true,RedirectStandardOutput=true,
                        StandardInputEncoding=new System.Text.UTF8Encoding(false),
                        StandardOutputEncoding=System.Text.Encoding.UTF8,
                        ArgumentList={"-I","-B","-X","utf8",Path.Combine(ModelRouter.Runtime,"worker.py"),ModelRouter.Root,threads.ToString()}
                    };
                    try { Launch(start); _identity=id; }
                    catch { Shutdown(); throw; }
                }
                worker=_worker!;
            }
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(45));
            // Drain a normal late response. A wedged pipe must not block a new
            // caption until the full inference timeout. A failed read always
            // discards the worker, never its place in the response stream.
            // Allow an interrupted cold start to finish once, even when subtitles
            // change faster than the backend loads.
            int grace=starting?12000:1800;
            using var abandon=ct.Register(()=>timeout.CancelAfter(grace));
            await worker.StandardInput.WriteLineAsync(System.Text.Json.JsonSerializer.Serialize(text).AsMemory(),timeout.Token).ConfigureAwait(false);
            string? line=await worker.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            if (line==null) throw new IOException("JManga 未能加载，检查模型包与运行库");
            string? value=System.Text.Json.JsonSerializer.Deserialize<string>(line);
            lock (Sync)
            {
                if(generation!=Volatile.Read(ref _generation))throw new OperationCanceledException();
                State=$"JManga · CPU · {threads} 线程";
            }
            return ct.IsCancellationRequested ? null : value;
        }
        catch
        {
            lock(Sync) if (worker!=null && ReferenceEquals(worker,_worker)) Shutdown();
            if(generation!=Volatile.Read(ref _generation))throw new OperationCanceledException();
            throw;
        }
        finally
        {
            _lastUse=Environment.TickCount64;
            _idleMs=Math.Clamp(settings.IdleMinutes,1,30)*60000L;
            Idle.Change(_idleMs,1000);
            Gate.Release();
        }
    }

    internal static async Task<long?> FreeGpuMbAsync(CancellationToken ct,int pid=0)
    {
        var app = Path.Combine(Environment.SystemDirectory,"nvidia-smi.exe");
        if (!File.Exists(app)) return null;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(app) {
                ArgumentList = { pid==0?"--query-gpu=memory.free":"--query-compute-apps=pid,used_memory","--format=csv,noheader,nounits" },
                UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true
            });
            if (process == null) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(3000);
            using var stop = timeout.Token.Register(() => {
                try { if (!process.HasExited) process.Kill(); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            });
            var lines=(await process.StandardOutput.ReadToEndAsync(timeout.Token).ConfigureAwait(false)).Split('\n');
            var line=pid==0 ? lines[0] : lines.Select(l=>l.Split(',')).FirstOrDefault(v=>v.Length==2 && v[0].Trim()==pid.ToString())?[1];
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return long.TryParse(line,out var free) ? free : null;
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or OperationCanceledException) { return null; }
    }

    private static async Task EnsureReady(string model,bool gpu,int threads,int generation,CancellationToken ct,bool monitoring,IProgress<string>? stage)
    {
        var id = $"{model}|{File.GetLastWriteTimeUtc(model).Ticks}|{gpu}|{threads}";
        Process worker;
        string key;
        Uri endpoint;
        lock (Sync)
        {
            if (generation != _generation) throw new OperationCanceledException();
            if (_identity == id && Running) return;
            Shutdown();
            ct.ThrowIfCancellationRequested();
            using var socket = new TcpListener(IPAddress.Loopback,0);
            socket.Start();
            int port = ((IPEndPoint)socket.LocalEndpoint).Port;
            socket.Stop();
            endpoint = new Uri($"http://127.0.0.1:{port}/v1/chat/completions");
            key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var start = new ProcessStartInfo(Executable)
            {
                UseShellExecute=false, CreateNoWindow=true, WorkingDirectory=EngineDir,
                ArgumentList = { "--offline","--host","127.0.0.1","--port",port.ToString(),
                    "--no-webui","--no-slots","--log-disable","--parallel","1","--no-warmup",
                    "--cache-ram","0","--batch-size","512","--ubatch-size","128",
                    "--reasoning","off","--ctx-size","4096","--threads",threads.ToString(),
                    "--threads-batch",threads.ToString(),"--poll","0","--poll-batch","0",
                    "-ngl",gpu ? "auto" : "0","--alias","ether","--model",model }
            };
            foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("LLAMA_ARG_",StringComparison.OrdinalIgnoreCase)).ToList())
                start.Environment.Remove(name);
            start.Environment["LLAMA_API_KEY"] = key;
            if (!gpu) { start.ArgumentList.Add("--device"); start.ArgumentList.Add("none"); }
            State = "正在加载";
            stage?.Report("加载 "+ModelRouter.Label(model));
            try
            {
                worker = Launch(start);
            }
            catch { Shutdown(); throw; }
        }
        try
        {
            // Changing captions can cancel the first line faster than the model
            // can boot. Only readiness probes may outlive that line. A stop or
            // reconfiguration still invalidates the generation immediately.
            using var grace=new CancellationTokenSource();
            using var cancellation=monitoring ? ct.Register(()=>grace.CancelAfter(6000)) : default;
            if(monitoring)ct=grace.Token;
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromSeconds(90))
            {
                ct.ThrowIfCancellationRequested();
                lock (Sync)
                {
                    if (generation != _generation) throw new OperationCanceledException();
                    if (worker.HasExited) throw new IOException($"模型加载失败 ({worker.ExitCode})");
                }
                try
                {
                    using var check = new HttpRequestMessage(HttpMethod.Get,new Uri(endpoint,"/v1/models"));
                    check.Headers.Authorization = new AuthenticationHeaderValue("Bearer",key);
                    using var response = await Probe.SendAsync(check,ct).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode)
                    {
                        using var test = await Probe.GetAsync(new Uri(endpoint,"/v1/models"),ct).ConfigureAwait(false);
                        if (test.StatusCode != HttpStatusCode.Unauthorized) throw new IOException("本机模型接口未启用访问验证");
                        lock (Sync)
                        {
                            if (generation!=_generation || worker.HasExited) throw new OperationCanceledException();
                            _endpoint=endpoint; _key=key; _identity=id;
                            stage?.Report("翻译");
                            State = $"{(gpu ? "GPU 优先" : "CPU")} · {Path.GetFileNameWithoutExtension(model)}";
                        }
                        return;
                    }
                }
                catch (HttpRequestException) { }
                catch (TaskCanceledException) when (!ct.IsCancellationRequested) { }
                await Task.Delay(180,ct).ConfigureAwait(false);
            }
            throw new TimeoutException("加载模型超时");
        }
        catch { lock (Sync) Shutdown(); throw; }
    }

    // Only unload if no caller has reused the worker during the grace period.
    internal static async Task ReleaseAfterMonitorAsync()
    {
        var stoppedAt=Interlocked.Read(ref _useNumber);
        await Task.Delay(6500).ConfigureAwait(false);
        if(Interlocked.Read(ref _useNumber)!=stoppedAt || !await Gate.WaitAsync(12500).ConfigureAwait(false))return;
        try
        {
            if(_monitorUse && _useNumber==stoppedAt && Running)Stop();
        }
        finally {Gate.Release();}
    }

    internal static void Stop()
    {
        lock (Sync) { Idle.Change(Timeout.Infinite,Timeout.Infinite); Interlocked.Increment(ref _generation); Shutdown(); }
    }

    private static void Shutdown()
    {
        _job?.Dispose(); _job=null;
        if (_worker != null)
        {
            try { if (!_worker.HasExited && !_worker.WaitForExit(1200)) _worker.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            _worker.Dispose();
            _worker=null;
        }
        _identity=null; _key=""; _endpoint=null;
        State="未加载";
    }

    // JOBOBJECT_EXTENDED_LIMIT_INFORMATION layout on win-x64.
    [StructLayout(LayoutKind.Explicit, Size=144)]
    private struct JobLimits { [FieldOffset(16)] public uint Flags; }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attrs,string? name);
    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(SafeFileHandle job,int info,ref JobLimits limits,int size);
    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job,IntPtr process);
}
