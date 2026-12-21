using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Ether.Models;
using SkiaSharp;

namespace Ether.Services;

public sealed class CapturedScreenFrame
{
    public int Width { get; }
    public int Height { get; }
    public byte[] BgraPixels { get; }
    public byte[] Signature { get; }

    public CapturedScreenFrame(int width, int height, byte[] bgraPixels, byte[] signature)
    {
        Width = width;
        Height = height;
        BgraPixels = bgraPixels;
        Signature = signature;
    }

    /// <summary>
    /// Zero-PNG-reencoding WPF BitmapSource created lazily only when preview UI needs it.
    /// </summary>
    public BitmapSource CreatePreviewBitmapSource()
    {
        var source = BitmapSource.Create(
            Width,
            Height,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            BgraPixels,
            Width * 4);
        source.Freeze();
        return source;
    }

    /// <summary>
    /// Zero-PNG-reencoding SkiaSharp bitmap created directly from BGRA DIB pixels for ONNX OCR.
    /// </summary>
    public SKBitmap CreateSkBitmap()
    {
        var bmp = new SKBitmap(new SKImageInfo(Width, Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        Marshal.Copy(BgraPixels, 0, bmp.GetPixels(), BgraPixels.Length);
        return bmp;
    }
}

/// <summary>
/// Pure Win32 GDI BitBlt -> DIBSection capture with zero GDI+/WinForms/PNG overhead.
/// </summary>
public static class ScreenCaptureService
{
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd,uint flags);
    [DllImport("user32.dll")] private static extern nint SendMessageTimeoutW(nint hwnd,uint msg,nint dc,nint flags,uint options,uint timeout,out nint result);
    [DllImport("user32.dll")] private static extern bool PrintWindow(nint hwnd,nint dc,uint flags);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd,out Win32Interop.RectNative rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd,ref Win32Interop.PointNative origin);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("gdi32.dll")] private static extern int IntersectClipRect(nint dc,int left,int top,int right,int bottom);

    // Store the original selection in client pixels. Always scale its two edges
    // from the initial bounds so repeated resizes do not accumulate rounding error.
    internal sealed record MonitorTarget(nint Handle,uint Process,int X,int Y,
        PhysicalRect Selection,int ClientWidth,int ClientHeight)
    {
        internal PhysicalRect? Project(int left,int top,int width,int height)
        {
            if(width<=0 || height<=0 || ClientWidth<=0 || ClientHeight<=0)return null;
            static int Edge(int v,int length,int original)=>(int)(((long)v*length+original/2)/original);
            var box=Selection;
            int x=Edge(box.X,width,ClientWidth),y=Edge(box.Y,height,ClientHeight);
            int w=Edge(box.X+box.Width,width,ClientWidth)-x;
            int h=Edge(box.Y+box.Height,height,ClientHeight)-y;
            if(w<4 || h<4 || x<0 || y<0 || x+w>width || y+h>height || (long)w*h>32000000)return null;
            return new PhysicalRect(left+x,top+y,w,h);
        }

        internal string BlockedReason()
        {
            Win32Interop.GetWindowThreadProcessId(Handle,out var pid);
            if(pid==0 || pid!=Process)return "窗口已关闭";
            if(IsIconic(Handle))return "窗口最小化";
            if(!IsWindowVisible(Handle))return "窗口已隐藏";
            return "区域已失效";
        }

        internal PhysicalRect? Locate(out MonitorTarget current)
        {
            current=this;
            Win32Interop.GetWindowThreadProcessId(Handle,out var pid);
            var origin=new Win32Interop.PointNative();
            if(pid!=Process || IsIconic(Handle) || !IsWindowVisible(Handle) ||
                !ClientToScreen(Handle,ref origin) || !GetClientRect(Handle,out var client))return null;
            var rect=Project(origin.X,origin.Y,client.Right,client.Bottom);
            if(rect!=null && (X!=rect.X-origin.X || Y!=rect.Y-origin.Y))
                current=this with{X=rect.X-origin.X,Y=rect.Y-origin.Y};
            return rect;
        }
    }
    internal static MonitorTarget? TargetAt(PhysicalRect area)
    {
        var child=Win32Interop.WindowFromPoint(new Win32Interop.PointNative{X=area.X+area.Width/2,Y=area.Y+area.Height/2});
        var hwnd=GetAncestor(child,2);
        if(hwnd==0)return null;
        foreach(int x1 in new[]{area.X,area.X+area.Width-1})
        foreach(int y1 in new[]{area.Y,area.Y+area.Height-1})
            if(GetAncestor(Win32Interop.WindowFromPoint(new Win32Interop.PointNative{X=x1,Y=y1}),2)!=hwnd)return null;
        Win32Interop.GetWindowThreadProcessId(hwnd,out var pid);
        var origin=new Win32Interop.PointNative();
        if(pid==0 || !IsWindowVisible(hwnd) || IsIconic(hwnd) || !ClientToScreen(hwnd,ref origin) ||
            !GetClientRect(hwnd,out var bounds))return null;
        int x=area.X-origin.X,y=area.Y-origin.Y;
        if(x<0 || y<0 || x+area.Width>bounds.Right || y+area.Height>bounds.Bottom)return null;
        return new MonitorTarget(hwnd,pid,x,y,new PhysicalRect(x,y,area.Width,area.Height),bounds.Right,bounds.Bottom);
    }

    internal static bool StillSelected(PhysicalRect rect,MonitorTarget target)
    {
        return target.Locate(out var projected)==rect && projected.X==target.X && projected.Y==target.Y;
    }

    // Never queue unbounded work behind an unresponsive window. Only render the
    // client rectangle originally selected and discard the result on timeout.
    private static int _printing;
    internal static async Task<CapturedScreenFrame?> DuringOverlay(PhysicalRect rect,MonitorTarget? target,byte[]? spare=null)
    {
        if(target==null || Interlocked.Exchange(ref _printing,1)!=0)return null;
        var render=Task.Run(()=>{
            try{
                if(!StillSelected(rect,target))return null;
                return CaptureCore(rect,target,spare);
            }
            finally{Volatile.Write(ref _printing,0);}
        });
        try{return await render.WaitAsync(TimeSpan.FromMilliseconds(140));}
        catch(TimeoutException){return null;}
    }

    public static CapturedScreenFrame? CaptureRegion(PhysicalRect rect)=>CaptureCore(rect,null);
    internal static CapturedScreenFrame? CaptureSample(PhysicalRect rect,byte[]? spare)=>
        CaptureCore(rect,null,spare,monitor:true);

    internal static byte[] CopyDesktopPixels(nint source,int size,byte[]? spare)
    {
        var pixels=spare?.Length==size?spare:new byte[size];
        Marshal.Copy(source,pixels,0,size);
        return pixels;
    }

    internal static void MakeOpaque(byte[] pixels)
    {
        for(int i=3;i<pixels.Length;i+=4)pixels[i]=255;
    }

    private static CapturedScreenFrame? CaptureCore(PhysicalRect rect,MonitorTarget? target,byte[]? spare=null,bool monitor=false)
    {
        if (rect.Width < 4 || rect.Height < 4)
            return null;

        IntPtr screenDc = IntPtr.Zero;
        IntPtr memDc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;

        try
        {
            screenDc = Win32Interop.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero)
                return null;

            memDc = Win32Interop.CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero)
                return null;

            // PrintWindow can reset the DC origin. Keep native client coordinates
            // and clip the render; copy only the selected rows into managed memory.
            int left=target?.X??0,top=target?.Y??0;
            int stride=checked(left+rect.Width),rows=checked(top+rect.Height);
            if(target!=null && (long)stride*rows>12000000)return null;
            var bmi = new Win32Interop.BitmapInfo
            {
                bmiHeader = new Win32Interop.BitmapInfoHeader
                {
                    biSize = (uint)Marshal.SizeOf<Win32Interop.BitmapInfoHeader>(),
                    biWidth = stride,
                    biHeight = -rows, // Top-down DIB matches WPF & SkiaSharp row order
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0 // BI_RGB
                }
            };

            hBitmap = Win32Interop.CreateDIBSection(memDc, ref bmi, Win32Interop.DibRgbColors, out IntPtr bitsPtr, IntPtr.Zero, 0);
            if (hBitmap == IntPtr.Zero || bitsPtr == IntPtr.Zero)
                return null;

            oldBitmap = Win32Interop.SelectObject(memDc, hBitmap);
            int byteCount=checked(rect.Width*rect.Height*4);
            if(target!=null)
            {
                // A restored window can still return its minimized title tile from
                // PrintWindow, which has high contrast but no client content.
                // Ask for WM_PRINTCLIENT first, then try the full render fallback.
                if(IntersectClipRect(memDc,left,top,stride,rows)<=1 || !StillSelected(rect,target))return null;
                var data=spare?.Length==byteCount?spare:new byte[byteCount];
                CapturedScreenFrame? ReadClient()
                {
                    CopyClientRegion(bitsPtr,data,stride,left,top,rect.Width,rect.Height);
                    var sample=ComputeFrameSignature(data,rect.Width,rect.Height);
                    if(sample.Max()-sample.Min()<16 || !StillSelected(rect,target))return null;
                    MakeOpaque(data);
                    return new CapturedScreenFrame(rect.Width,rect.Height,data,sample);
                }
                if(SendMessageTimeoutW(target.Handle,0x0318,memDc,4,2,70,out _)==0)return null;
                if(ReadClient() is {} client)return client;
                if(!StillSelected(rect,target) || !PrintWindow(target.Handle,memDc,3))return null;
                return ReadClient();
            }

            if(!Win32Interop.BitBlt(memDc,0,0,rect.Width,rect.Height,screenDc,rect.X,rect.Y,Win32Interop.Srccopy))
                return null;
            var pixels=CopyDesktopPixels(bitsPtr,byteCount,spare);
            // The frame-difference check reads RGB only. Skip alpha for unchanged frames.
            if(!monitor)MakeOpaque(pixels);
            var sig=ComputeFrameSignature(pixels,rect.Width,rect.Height);
            return new CapturedScreenFrame(rect.Width, rect.Height, pixels, sig);
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero && memDc != IntPtr.Zero)
                Win32Interop.SelectObject(memDc, oldBitmap);
            if (hBitmap != IntPtr.Zero)
                Win32Interop.DeleteObject(hBitmap);
            if (memDc != IntPtr.Zero)
                Win32Interop.DeleteDC(memDc);
            if (screenDc != IntPtr.Zero)
                Win32Interop.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    internal static void CopyClientRegion(nint bits,byte[] pixels,int stride,int left,int top,int width,int height)
    {
        int bytes=checked(width*4);
        for(int y=0;y<height;y++)
            Marshal.Copy(bits+checked(((top+y)*stride+left)*4),pixels,checked(y*bytes),bytes);
    }

    public static byte[] ComputeFrameSignature(byte[] bgraPixels, int width, int height)
    {
        const int gridW = 96;
        const int gridH = 32;
        var sig = new byte[gridW * gridH];
        int stride = width * 4;

        int idx = 0;
        for (int gy = 0; gy < gridH; gy++)
        {
            int py = Math.Min(height - 1, (gy * height) / gridH);
            int rowOffset = py * stride;
            for (int gx = 0; gx < gridW; gx++)
            {
                int px = Math.Min(width - 1, (gx * width) / gridW);
                int offset = rowOffset + px * 4;
                byte b = bgraPixels[offset];
                byte g = bgraPixels[offset + 1];
                byte r = bgraPixels[offset + 2];
                sig[idx++] = (byte)((r * 30 + g * 59 + b * 11) / 100);
            }
        }
        return sig;
    }

    // Common screenshot tools present a darkened copy of the desktop during selection.
    // Compare against the last accepted frame, never against the overlay itself.
    internal static bool IsDimmedCopy(byte[]? previous,byte[] current)
    {
        if(previous==null || previous.Length!=current.Length || current.Length==0)return false;
        long energy=0,dot=0;int lo=255,hi=0;
        for(int i=0;i<previous.Length;i++){
            int a=previous[i];
            lo=Math.Min(lo,a);hi=Math.Max(hi,a);
            energy+=a*a;dot+=a*current[i];
        }
        if(hi-lo<45 || energy==0)return false;
        double scale=(double)dot/energy;
        if(scale is <.2 or >.93)return false;
        int mismatches=0;
        for(int i=0;i<current.Length;i++)
            if(Math.Abs(current[i]-previous[i]*scale)>7 && ++mismatches>current.Length*.012)return false;
        return true;
    }

    internal enum RegionState { Desktop, CaptureTool, Obscured }

    // Match the selected top-level client, not the foreground process. A user
    // working on another display must not interrupt an unobscured game.
    internal static RegionState CheckRegion(PhysicalRect area,MonitorTarget? target,bool protect)
    {
        if(target==null || !protect)
            return Covered(area)?RegionState.CaptureTool:RegionState.Desktop;
        if(!StillSelected(area,target))return RegionState.Obscured;
        int right=area.X+area.Width-1,bottom=area.Y+area.Height-1;
        Span<(int X,int Y)> points=stackalloc (int,int)[]{
            (area.X+area.Width/2,area.Y+area.Height/2),(area.X,area.Y),
            (right,area.Y),(area.X,bottom),(right,bottom)};
        foreach(var (x,y) in points)
        {
            var root=GetAncestor(Win32Interop.WindowFromPoint(new Win32Interop.PointNative{X=x,Y=y}),2);
            if(root==target.Handle)continue;
            if(root==0)return RegionState.Obscured;
            Win32Interop.GetWindowThreadProcessId(root,out var owner);
            return owner==Environment.ProcessId || IsCaptureProcess(owner)?RegionState.CaptureTool:RegionState.Obscured;
        }
        return RegionState.Desktop;
    }

    internal static bool Covered(PhysicalRect area)
    {
        var center=Win32Interop.WindowFromPoint(new Win32Interop.PointNative{
            X=area.X+area.Width/2,Y=area.Y+area.Height/2});
        if(center==0)return false;
        Win32Interop.GetWindowThreadProcessId(center,out var pid);
        return IsCaptureProcess(pid);
    }

    private static bool IsCaptureProcess(uint pid)
    {
        if(pid==0 || pid==Environment.ProcessId)return false;
        try{
            using var owner=System.Diagnostics.Process.GetProcessById((int)pid);
            return IsTool(owner.ProcessName.ToLowerInvariant());
        }catch(Exception ex) when(ex is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception){return false;}
    }
    private static bool IsTool(string? app)=>app is "screenclippinghost" or "snippingtool" or "snipaste" or
        "sharex" or "pixpin" or "greenshot" or "flameshot" or "lightshot" or "fscapture";

    internal static bool CaptureOverlay(PhysicalRect? area=null)
    {
        var window=Win32Interop.GetForegroundWindow();
        if(!Win32Interop.GetWindowRect(window,out var rect))return false;
        if(area!=null && (rect.Left>area.X || rect.Top>area.Y || rect.Right<area.X+area.Width ||
            rect.Bottom<area.Y+area.Height))return false;
        if(area!=null){
            var atCenter=Win32Interop.WindowFromPoint(new Win32Interop.PointNative{
                X=area.X+area.Width/2,Y=area.Y+area.Height/2});
            Win32Interop.GetWindowThreadProcessId(atCenter,out var coveredBy);
            Win32Interop.GetWindowThreadProcessId(window,out var front);
            if(coveredBy!=front)return false;
        }
        return IsTool(ScenePolicy.Foreground());
    }

    // A single changed word can be lost in the mean over a wide subtitle region.
    internal static bool SubtitleChanged(byte[]? previous,byte[] current)
    {
        if(previous==null || previous.Length!=current.Length)return true;
        int strong=0;
        for(int i=0;i<current.Length;i++)
            if(Math.Abs(current[i]-previous[i])>=48 && ++strong>=5)return true;
        return HasSignificantChange(previous,current);
    }

    public static bool HasSignificantChange(byte[]? previous, byte[] current, double avgDiffThreshold = 6.5)
    {
        if (previous is null || previous.Length != current.Length)
            return true;

        long totalDiff = 0;
        for (int i = 0; i < current.Length; i++)
            totalDiff += Math.Abs(current[i] - previous[i]);

        double avgDiff = (double)totalDiff / current.Length;
        return avgDiff >= avgDiffThreshold;
    }
}
