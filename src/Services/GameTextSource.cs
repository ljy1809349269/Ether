using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Ether.Models;
using Microsoft.Win32.SafeHandles;

namespace Ether.Services;

// One explicit target. Both inputs deliver public dialogue events, no polling.
internal sealed class GameTextSource : IDisposable
{
    private const uint NameChanged=0x800C, Shown=0x8002;
    private readonly uint _pid;
    private PhysicalRect _area;
    internal void MoveArea(PhysicalRect area)=>Volatile.Write(ref _area,area);
    private readonly Action<string> _receive;
    private readonly Callback _callback;
    private readonly CancellationTokenSource _stop=new();
    private readonly nint _changed,_shown;
    private readonly Task _listener;
    private bool _closed;
    internal static SourceLanguage LanguageHint(string text,OcrLanguageMode mode)
    {
        // Unmarked Han dialogue is ambiguous. Respect the selected game language.
        if(text.Any(c=>c is >= '\u3040' and <= '\u30ff') ||
           !text.Any(c=>c is >= '\u3400' and <= '\u9fff'))return SourceLanguage.Auto;
        return mode==OcrLanguageMode.JapaneseEnglish?SourceLanguage.Japanese:SourceLanguage.Chinese;
    }

    internal static string PipeName(uint pid)=>"KotoLens.Dialogue."+pid;

    internal GameTextSource(uint pid,PhysicalRect area,Action<string> receive)
    {
        if(pid==0 || pid==Environment.ProcessId)throw new ArgumentException("请选择游戏窗口");
        _pid=pid;
        _area=area;
        _receive=receive;
        _callback=OnEvent;
        var pipe=new NamedPipeServerStream(PipeName(pid),PipeDirection.In,1,
            PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
        _changed=SetWinEventHook(NameChanged,NameChanged,0,_callback,pid,0,2);
        _shown=SetWinEventHook(Shown,Shown,0,_callback,pid,0,2);
        _listener=Task.Run(()=>Listen(pipe,_stop.Token));
    }

    private async Task Listen(NamedPipeServerStream pipe,CancellationToken stop)
    {
        using(pipe)
        {
            var data=new byte[4801];
            var utf8=new UTF8Encoding(false,true);
            while(!stop.IsCancellationRequested)
            {
                try
                {
                    await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
                    if(!GetNamedPipeClientProcessId(pipe.SafePipeHandle,out var sender) || sender!=_pid)continue;
                    using var timeout=CancellationTokenSource.CreateLinkedTokenSource(stop);
                    timeout.CancelAfter(1000);
                    int total=0;
                    while(total<data.Length)
                    {
                        int read=await pipe.ReadAsync(data.AsMemory(total),timeout.Token).ConfigureAwait(false);
                        if(read==0)break;
                        total+=read;
                    }
                    if(total is >0 and <=4800 && !stop.IsCancellationRequested)
                    {
                        string text=utf8.GetString(data,0,total);
                        if(text.Length<=1200)_receive(text);
                    }
                }
                catch(OperationCanceledException) { }
                catch(DecoderFallbackException) { }
                catch(IOException) { }
                finally
                {
                    try {pipe.Disconnect();}
                    catch(InvalidOperationException) { }
                    catch(IOException) { }
                }
            }
        }
    }

    private void OnEvent(nint hook,uint kind,nint hwnd,int obj,int child,uint thread,uint time)
    {
        if(_closed || hwnd==0 || child!=0 || (obj!=0 && obj!=-4))return;
        Win32Interop.GetWindowThreadProcessId(hwnd,out var pid);
        var region=Volatile.Read(ref _area);
        if(pid!=_pid || !IsWindowVisible(hwnd) || !GetWindowRect(hwnd,out var r) ||
           r.Right<=region.X || r.Left>=region.X+region.Width ||
           r.Bottom<=region.Y || r.Top>=region.Y+region.Height)return;
        var name=new StringBuilder(32);
        if(GetClassName(hwnd,name,name.Capacity)==0 ||
           !name.ToString().Equals("Static",StringComparison.OrdinalIgnoreCase))return;
        var text=new StringBuilder(1202);
        if(SendMessageTimeout(hwnd,13,text.Capacity,text,2,25,out var count)!=0 &&
           count>0 && count<=1200)_receive(text.ToString());
    }

    public void Dispose()
    {
        if(_closed)return;
        _closed=true;
        if(_changed!=0)UnhookWinEvent(_changed);
        if(_shown!=0)UnhookWinEvent(_shown);
        _stop.Cancel();
        _=_listener.ContinueWith(_=>_stop.Dispose(),TaskScheduler.Default);
    }

    private delegate void Callback(nint hook,uint kind,nint window,int obj,int child,uint thread,uint time);
    [StructLayout(LayoutKind.Sequential)] private struct Bounds {public int Left,Top,Right,Bottom;}
    [DllImport("user32")] private static extern nint SetWinEventHook(uint min,uint max,nint module,Callback cb,uint pid,uint tid,uint flags);
    [DllImport("user32")] private static extern bool UnhookWinEvent(nint handle);
    [DllImport("user32")] private static extern bool IsWindowVisible(nint h);
    [DllImport("user32")] private static extern bool GetWindowRect(nint h,out Bounds rect);
    [DllImport("user32",CharSet=CharSet.Unicode)] private static extern int GetClassName(nint h,StringBuilder str,int size);
    [DllImport("user32",CharSet=CharSet.Unicode)] private static extern nint SendMessageTimeout(nint h,uint msg,nint size,StringBuilder str,uint flags,uint ms,out nuint result);
    [DllImport("kernel32")] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out uint pid);
}
