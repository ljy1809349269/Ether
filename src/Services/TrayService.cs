using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using SkiaSharp;

namespace Ether.Services;

/// <summary>
/// Pure Win32 Shell_NotifyIcon tray host + SkiaSharp icon generator.
/// Zero System.Windows.Forms / System.Drawing dependency for minimal background RAM.
/// </summary>
public sealed class TrayService : IDisposable
{
    private bool _monitoring;
    internal bool Monitoring
    {
        get=>_monitoring;
        set
        {
            if(_disposed || value==_monitoring)return;
            _monitoring=value;
            var icon=CreateBaseNotifyData();
            icon.uFlags=Win32Interop.NifTip;
            icon.szTip=TrayHint;
            Win32Interop.Shell_NotifyIcon(Win32Interop.NimModify,ref icon);
        }
    }
    internal bool Available{get;private set;}
    private bool _paused;
    internal bool Paused
    {
        get=>_paused;
        set
        {
            if(_disposed || _paused==value)return;
            _paused=value;
            if(!Monitoring)return;
            var icon=CreateBaseNotifyData();
            icon.uFlags=Win32Interop.NifTip;
            icon.szTip=TrayHint;
            Win32Interop.Shell_NotifyIcon(Win32Interop.NimModify,ref icon);
        }
    }
    private string TrayHint=>Monitoring && Paused?"以太 Ether · 字幕已暂停，右键可继续":Monitoring?"以太 Ether · 字幕监控已开启，右键可停止":"以太 Ether · 中日英翻译";
    internal string SnipLabel="Alt+S",MonitorLabel="Alt+M";
    private const uint TrayIconId = 1001;
    private const uint WmTrayCallback = 0x8064;
    private const uint CmdShowMain = 2001;
    private const uint CmdSnipOcr = 2002;
    private const uint CmdToggleMonitor = 2003;
    private const uint CmdExit = 2004,CmdPause=2005;
    private readonly Action _togglePause;

    private readonly Action _onShowMain;
    private readonly Action _onSnipOcr;
    private readonly Action _onToggleMonitor;
    private readonly Action _onExit;

    private readonly HwndSource _messageWindow;
    private readonly IntPtr _hIcon;
    private readonly uint _taskbarCreatedMsg;
    private bool _disposed;

    public TrayService(
        Action onShowMain,
        Action onSnipOcr,
        Action onToggleMonitor,
        Action onExit,Action togglePause)
    {
        _onShowMain = onShowMain;
        _onSnipOcr = onSnipOcr;
        _onToggleMonitor = onToggleMonitor;
        _onExit = onExit;
        _togglePause=togglePause;

        var hwParams = new HwndSourceParameters("EtherTrayHost")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };
        _messageWindow = new HwndSource(hwParams);
        _messageWindow.AddHook(WndProc);

        _taskbarCreatedMsg = Win32Interop.RegisterWindowMessage("TaskbarCreated");
        _hIcon = LoadTrayIcon();

        AddTrayIcon();
    }

    public void ShowBalloon(string title, string text)
    {
        if (_disposed) return;

        var nid = CreateBaseNotifyData();
        nid.uFlags = Win32Interop.NifInfo;
        nid.szInfoTitle = Truncate(title, 63);
        nid.szInfo = Truncate(text, 255);
        nid.dwInfoFlags = Win32Interop.NiifInfo;
        Win32Interop.Shell_NotifyIcon(Win32Interop.NimModify, ref nid);
    }

    private void AddTrayIcon()
    {
        var nid = CreateBaseNotifyData();
        nid.uFlags = Win32Interop.NifMessage | Win32Interop.NifIcon | Win32Interop.NifTip;
        nid.uCallbackMessage = WmTrayCallback;
        nid.hIcon = _hIcon;
        nid.szTip = TrayHint;
        Available=Win32Interop.Shell_NotifyIcon(Win32Interop.NimAdd, ref nid);
    }

    private Win32Interop.NotifyIconData CreateBaseNotifyData() => new()
    {
        cbSize = Marshal.SizeOf<Win32Interop.NotifyIconData>(),
        hWnd = _messageWindow.Handle,
        uID = TrayIconId,
        szTip = string.Empty,
        szInfo = string.Empty,
        szInfoTitle = string.Empty
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreatedMsg != 0 && msg == (int)_taskbarCreatedMsg)
        {
            AddTrayIcon();
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == (int)WmTrayCallback)
        {
            int mouseMsg = unchecked((int)(long)lParam) & 0xFFFF;
            if (mouseMsg == Win32Interop.WmLButtonUp)
            {
                handled = true;
                _onShowMain();
            }
            else if (mouseMsg == Win32Interop.WmRButtonUp || mouseMsg == Win32Interop.WmContextMenu)
            {
                handled = true;
                ShowContextMenu();
            }
        }

        return IntPtr.Zero;
    }

    private void ShowContextMenu()
    {
        IntPtr menu = Win32Interop.CreatePopupMenu();
        if (menu == IntPtr.Zero) return;

        try
        {
            Win32Interop.AppendMenu(menu, Win32Interop.MfString, (UIntPtr)CmdShowMain, "显示主窗口");
            Win32Interop.AppendMenu(menu, Win32Interop.MfString, (UIntPtr)CmdSnipOcr, $"截图翻译 ({SnipLabel})");
            if(Monitoring)Win32Interop.AppendMenu(menu,Win32Interop.MfString,(UIntPtr)CmdPause,Paused?"继续字幕监控":"暂停字幕监控");
            Win32Interop.AppendMenu(menu, Win32Interop.MfString, (UIntPtr)CmdToggleMonitor, $"{(Monitoring?"停止字幕监控":"开始字幕监控")} ({MonitorLabel})");
            Win32Interop.AppendMenu(menu, Win32Interop.MfSeparator, UIntPtr.Zero, string.Empty);
            Win32Interop.AppendMenu(menu, Win32Interop.MfString, (UIntPtr)CmdExit, "退出以太 Ether");

            Win32Interop.GetCursorPos(out var pt);
            Win32Interop.SetForegroundWindow(_messageWindow.Handle);

            uint cmd = Win32Interop.TrackPopupMenuEx(
                menu,
                Win32Interop.TpmLeftAlign | Win32Interop.TpmBottomAlign | Win32Interop.TpmRightButton | Win32Interop.TpmReturnCmd,
                pt.X,
                pt.Y,
                _messageWindow.Handle,
                IntPtr.Zero);

            Win32Interop.PostMessage(_messageWindow.Handle, Win32Interop.WmNull, IntPtr.Zero, IntPtr.Zero);

            switch (cmd)
            {
                case CmdShowMain: _onShowMain(); break;
                case CmdSnipOcr: _onSnipOcr(); break;
                case CmdToggleMonitor: _onToggleMonitor(); break;
                case CmdPause: _togglePause(); break;
                case CmdExit: _onExit(); break;
            }
        }
        finally
        {
            Win32Interop.DestroyMenu(menu);
        }
    }

    private static IntPtr LoadTrayIcon()
    {
        try
        {
            var streamInfo = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/Icons/tray_icon.png", UriKind.Absolute));
            if (streamInfo?.Stream is Stream stream)
            {
                using (stream)
                using (var decoded = SKBitmap.Decode(stream))
                {
                    if (decoded != null)
                    {
                        const int size = 32;
                        using var scaled = new SKBitmap(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul));
                        using (var canvas = new SKCanvas(scaled))
                        {
                            canvas.Clear(SKColors.Transparent);
                            using var img = SKImage.FromBitmap(decoded);
                            using var paint = new SKPaint { IsAntialias = true };
                            canvas.DrawImage(img, new SKRect(0, 0, size, size), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
                        }
                        var handle = CreateHIconFromBitmap(scaled);
                        if (handle != IntPtr.Zero) return handle;
                    }
                }
            }
        }
        catch { }
        return BuildSkiaTrayIcon();
    }

    private static IntPtr BuildSkiaTrayIcon()
    {
        const int size = 32;
        using var bmp = new SKBitmap(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.Transparent);

            using var shader = SKShader.CreateLinearGradient(
                new SKPoint(2, 2),
                new SKPoint(30, 30),
                [new SKColor(10, 132, 255), new SKColor(100, 210, 255)],
                SKShaderTileMode.Clamp);
            using var bgPaint = new SKPaint { IsAntialias = true, Shader = shader };
            canvas.DrawRoundRect(new SKRoundRect(new SKRect(2, 2, 30, 30), 7, 7), bgPaint);

            using var typeface = SKTypeface.FromFamilyName("Microsoft YaHei UI", SKFontStyle.Bold)
                                 ?? SKTypeface.Default;
            using var font = new SKFont(typeface, 17f);
            using var textPaint = new SKPaint { IsAntialias = true, Color = SKColors.White };
            canvas.DrawText("E", 16f, 22f, SKTextAlign.Center, font, textPaint);
        }

        return CreateHIconFromBitmap(bmp);
    }

    private static IntPtr CreateHIconFromBitmap(SKBitmap bmp)
    {
        int size = bmp.Width;
        IntPtr memDc = Win32Interop.CreateCompatibleDC(IntPtr.Zero);
        IntPtr colorBmp = IntPtr.Zero;
        IntPtr maskBmp = IntPtr.Zero;
        try
        {
            var bmi = new Win32Interop.BitmapInfo
            {
                bmiHeader = new Win32Interop.BitmapInfoHeader
                {
                    biSize = (uint)Marshal.SizeOf<Win32Interop.BitmapInfoHeader>(),
                    biWidth = size,
                    biHeight = -size,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };

            colorBmp = Win32Interop.CreateDIBSection(memDc, ref bmi, Win32Interop.DibRgbColors, out IntPtr bitsPtr, IntPtr.Zero, 0);
            if (colorBmp != IntPtr.Zero && bitsPtr != IntPtr.Zero)
            {
                var pixels = bmp.Bytes;
                Marshal.Copy(pixels, 0, bitsPtr, pixels.Length);
            }

            maskBmp = Win32Interop.CreateBitmap(size, size, 1, 1, IntPtr.Zero);
            var iconInfo = new Win32Interop.IconInfo
            {
                fIcon = true,
                xHotspot = 0,
                yHotspot = 0,
                hbmColor = colorBmp,
                hbmMask = maskBmp
            };
            return Win32Interop.CreateIconIndirect(ref iconInfo);
        }
        finally
        {
            if (colorBmp != IntPtr.Zero) Win32Interop.DeleteObject(colorBmp);
            if (maskBmp != IntPtr.Zero) Win32Interop.DeleteObject(maskBmp);
            if (memDc != IntPtr.Zero) Win32Interop.DeleteDC(memDc);
        }
    }

    private static string Truncate(string s, int maxLen) =>
        string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= maxLen ? s : s[..maxLen]);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var nid = CreateBaseNotifyData();
        Win32Interop.Shell_NotifyIcon(Win32Interop.NimDelete, ref nid);
        if (_hIcon != IntPtr.Zero)
            Win32Interop.DestroyIcon(_hIcon);
        _messageWindow.RemoveHook(WndProc);
        _messageWindow.Dispose();
    }
}
