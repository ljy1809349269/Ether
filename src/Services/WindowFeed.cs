using System.Runtime.InteropServices;
using Ether.Models;

namespace Ether.Services;

// Only used when a third-party capture tool obscures the user-selected region.
// All native resources are owned by one serialized worker, never by the dispatcher.
internal sealed class WindowFeed(PhysicalRect area,ScreenCaptureService.MonitorTarget target):IDisposable
{
    [DllImport("EtherCapture.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern nint OpenRegion(nint handle,int width,int height);
    [DllImport("EtherCapture.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern int ReadRegion(nint handle,int x,int y,[Out] byte[] output);
    [DllImport("EtherCapture.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static extern void CloseRegion(nint handle);
    [DllImport("EtherCapture.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    internal static extern int CheckRegion();

    private nint _capture;
    private volatile bool _failed;
    private long _received;
    private volatile bool _closed;
    private readonly SemaphoreSlim _gate=new(1);
    private byte[]? _buffer;

    // Only the monitor may return a frame it did NOT submit for recognition.
    // Native reads may outlive WaitAsync. Transfer the spare exactly once so
    // neither the fallback nor a timed-out read can mutate another frame.
    private byte[]? _unused;
    internal void ReturnUnused(CapturedScreenFrame frame)
    {
        if (!_closed && frame.Width == area.Width && frame.Height == area.Height &&
            frame.BgraPixels.Length <= 8 * 1024 * 1024)
            Interlocked.Exchange(ref _unused, frame.BgraPixels);
    }

    private byte[]? TakeUnused() => Interlocked.Exchange(ref _unused, null);

    public void Dispose()
    {
        if(_closed)return;
        _closed=true;
        TakeUnused();
        _=Task.Run(async ()=>{
            await _gate.WaitAsync();
            try{if(_capture!=0)CloseRegion(_capture);_capture=0;_buffer=null;}
            finally{_gate.Release();}
        });
    }

    private (CapturedScreenFrame? Frame,bool Fallback) Poll()
    {
        try{
            if(_closed || !ScreenCaptureService.StillSelected(area,target))return (null,false);
            if(_failed)return (null,true);
            if(_capture==0)_capture=OpenRegion(target.Handle,area.Width,area.Height);
            if(_capture==0){_failed=true;return (null,true);}
            _buffer??=TakeUnused() ?? new byte[checked(area.Width*area.Height*4)];
            int code=ReadRegion(_capture,area.X,area.Y,_buffer);
            if(code<0){_failed=true;CloseRegion(_capture);_capture=0;return (null,true);}
            if(code==0)return (null,_received==0 || Environment.TickCount64-_received>800);
            if(!ScreenCaptureService.StillSelected(area,target))return (null,false);
            var signature=ScreenCaptureService.ComputeFrameSignature(_buffer,area.Width,area.Height);
            if(signature.Max()-signature.Min()<10 && signature.Max()<16)return (null,true);
            for(int i=3;i<_buffer.Length;i+=4)_buffer[i]=255;
            var frame=new CapturedScreenFrame(area.Width,area.Height,_buffer,signature);
            _buffer=null;
            _received=Environment.TickCount64;
            return (frame,false);
        }catch(Exception ex) when(ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException){
            _failed=true;return (null,true);
        }finally{_gate.Release();}
    }
    internal async Task<CapturedScreenFrame?> Sample()
    {
        if(_closed)return null;
        if(!_failed && _gate.Wait(0)){
            try{
                var result=await Task.Run(Poll).WaitAsync(TimeSpan.FromMilliseconds(85)).ConfigureAwait(false);
                if(!result.Fallback || _closed)return result.Frame;
            }catch(TimeoutException){}
        }
        return _closed?null:await ScreenCaptureService.DuringOverlay(area,target,TakeUnused()).ConfigureAwait(false);
    }
}

// Cover transitions must not discard a real subtitle change. Keep the window feed
// for a short grace period when the desktop is still frozen after dismissal.
internal sealed class CoverState
{
    private long _lastCover;
    internal bool Active {get;private set;}
    internal bool Update(bool cover,bool desktopChanged,long now)
    {
        if(cover){Active=true;_lastCover=now;}
        else if(Active && (desktopChanged || now-_lastCover>=1500))Active=false;
        return Active;
    }
}
