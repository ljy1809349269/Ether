using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Ether.Services;

public static class Win32Interop
{
    public const int WmHotkey = 0x0312;
    public const int WmClipboardUpdate = 0x031D;
    public const int WmNull = 0x0000;
    public const int WmCommand = 0x0111;
    public const int WmLButtonDown = 0x0201;
    public const int WmLButtonUp = 0x0202;
    public const int WmLButtonDblClk = 0x0203;
    public const int WmRButtonDown = 0x0204;
    public const int WmRButtonUp = 0x0205;
    public const int WmMouseWheel = 0x020A;
    public const int WmContextMenu = 0x007B;

    public const int WhMouseLl = 14;

    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModNoRepeat = 0x4000;

    public const uint VkD = 0x44;
    public const uint VkQ = 0x51;
    public const uint VkS = 0x53;
    public const uint VkM = 0x4D;

    private const int VkMenuInt = 0x12; // Alt
    private const int VkLMenuInt = 0xA4;
    private const int VkRMenuInt = 0xA5;
    private const int VkQInt = 0x51;
    private const int VkDInt = 0x44;
    private const ushort VkLControlU = 0xA2;
    private const ushort VkLMenuU = 0xA4;
    private const ushort VkRMenuU = 0xA5;
    private const ushort VkCU = 0x43;

    private const uint InputKeyboard = 1;
    private const uint KeyeventfKeyup = 0x0002;

    private const int GwlExstyle = -20;
    private const int GwlStyle = -16;
    private const int WsCaption = 0x00C00000;
    private const int WsThickFrame = 0x00040000;

    // A RenderTargetBitmap does not include the native caption drawn by DWM.
    internal static void CheckCustomFrame(IntPtr hwnd,bool resizable)
    {
        int style=GetWindowLong(hwnd,GwlStyle);
        if(style==0 || (style & WsCaption)==WsCaption || ((style & WsThickFrame)!=0)!=resizable)
            throw new InvalidOperationException($"自绘窗口仍有系统标题栏或缩放边框不匹配 (0x{style:X8})");
    }
    private const int WsExTransparent = 0x00000020;
    private const int WsExNoActivate = 0x08000000;

    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmsbtTransientWindow = 3; // Real GPU Acrylic frosted blur

    public const uint Srccopy = 0x00CC0020;
    public const uint DibRgbColors = 0;

    public const uint NimAdd = 0x00000000;
    public const uint NimModify = 0x00000001;
    public const uint NimDelete = 0x00000002;
    public const uint NimSetVersion = 0x00000004;

    public const uint NifMessage = 0x00000001;
    public const uint NifIcon = 0x00000002;
    public const uint NifTip = 0x00000004;
    public const uint NifInfo = 0x00000010;
    public const uint NiifInfo = 0x00000001;
    public const uint NotifyIconVersion4 = 4;

    public const uint MfString = 0x00000000;
    public const uint MfSeparator = 0x00000800;
    public const uint TpmLeftAlign = 0x0000;
    public const uint TpmBottomAlign = 0x0020;
    public const uint TpmRightButton = 0x0002;
    public const uint TpmReturnCmd = 0x0100;

    [StructLayout(LayoutKind.Sequential)]
    public struct PointNative
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RectNative
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MsLlHookStruct
    {
        public PointNative pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    public delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput mi;
        [FieldOffset(0)] public KeybdInput ki;
        [FieldOffset(0)] public HardwareInput hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeybdInput
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HardwareInput
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int cxLeftWidth;
        public int cxRightWidth;
        public int cyTopHeight;
        public int cyBottomHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BitmapInfoHeader
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BitmapInfo
    {
        public BitmapInfoHeader bmiHeader;
        public uint bmiColors0;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct IconInfo
    {
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct NotifyIconData
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out PointNative lpPoint);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    public static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    [DllImport("user32.dll")]
    public static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll")]
    public static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    public static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll")]
    public static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest, IntPtr hdcSrc, int xSrc, int ySrc, uint rop);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfo pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, IntPtr lpBits);

    [DllImport("user32.dll")]
    public static extern IntPtr CreateIconIndirect(ref IconInfo piconinfo);

    [DllImport("user32.dll")]
    public static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool AppendMenu(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string lpNewItem);

    [DllImport("user32.dll")]
    public static extern uint TrackPopupMenuEx(IntPtr hMenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    public static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern bool Shell_NotifyIcon(uint dwMessage, ref NotifyIconData lpData);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern IntPtr WindowFromPoint(PointNative Point);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RectNative lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, Input[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);

    internal static void ApplyChromeTheme(IntPtr hWnd)
    {
        int dark=Appearance.LightMode?0:1;
        DwmSetWindowAttribute(hWnd,DwmwaUseImmersiveDarkMode,ref dark,sizeof(int));
    }

    public static void EnableWin11AcrylicGlass(IntPtr hWnd)
    {
        try
        {
            ApplyChromeTheme(hWnd);

            int round = DwmwcpRound;
            DwmSetWindowAttribute(hWnd, DwmwaWindowCornerPreference, ref round, sizeof(int));

            int backdrop = DwmsbtTransientWindow;
            DwmSetWindowAttribute(hWnd, DwmwaSystemBackdropType, ref backdrop, sizeof(int));

            var margins = new Margins
            {
                cxLeftWidth = -1,
                cxRightWidth = -1,
                cyTopHeight = -1,
                cyBottomHeight = -1
            };
            DwmExtendFrameIntoClientArea(hWnd, ref margins);
        }
        catch
        {
            // Fallback silently on Win10 or restricted environments
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(PointNative point, uint flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public RectNative Monitor, Work;
        public int Flags;
    }

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    internal static (int X,int Y) PlaceInWorkArea(RectNative work, int x, int y, int width, int height, double scale)
    {
        int gap = (int)Math.Round(12 * scale);
        static int Fit(int anchor,int size,int min,int max,int gap)
        {
            int preferred = anchor + gap + size <= max ? anchor + gap : anchor - gap - size;
            return Math.Clamp(preferred,min,Math.Max(min,max-size));
        }
        return (Fit(x,width,work.Left,work.Right,gap), Fit(y,height,work.Top,work.Bottom,gap));
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd,uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect(ref RectNative rect,uint flags);

    internal static DisplayBounds DisplayFor(Models.PhysicalRect pixels)
    {
        var rect=new RectNative {Left=pixels.X,Top=pixels.Y,Right=pixels.X+pixels.Width,Bottom=pixels.Y+pixels.Height};
        return Describe(MonitorFromRect(ref rect,2));
    }

    internal static DisplayBounds DisplayOf(IntPtr hwnd)=>Describe(MonitorFromWindow(hwnd,2));

    private static DisplayBounds Describe(IntPtr monitor)
    {
        var info=new MonitorInfo{Size=Marshal.SizeOf<MonitorInfo>()};
        if(GetMonitorInfo(monitor,ref info))
            return new DisplayBounds(info.Work,GetPointDpiScale(info.Monitor.Left,info.Monitor.Top));
        var work=System.Windows.SystemParameters.WorkArea;
        double scale=GetSystemDpiScale();
        return new DisplayBounds(new RectNative{Left=(int)(work.Left*scale),Top=(int)(work.Top*scale),
            Right=(int)(work.Right*scale),Bottom=(int)(work.Bottom*scale)},scale);
    }

    // Never activate or change Z order when correcting a DPI-dependent window rectangle.
    internal static void SetPixelBounds(IntPtr hwnd,int x,int y,int width=0,int height=0)
    {
        bool moveOnly=width<=0 || height<=0;
        if(hwnd==IntPtr.Zero || !GetWindowRect(hwnd,out var old))return;
        if(x==old.Left && y==old.Top && (moveOnly || width==old.Right-x && height==old.Bottom-y))return;
        SetWindowPos(hwnd,IntPtr.Zero,x,y,width,height,0x0004u|0x0010u|(moveOnly?1u:0u));
    }

    internal static double WorkHeightAt(double pixelX,double pixelY)
    {
        int x=(int)Math.Round(pixelX),y=(int)Math.Round(pixelY);
        var monitor=MonitorFromPoint(new PointNative{X=x,Y=y},2);
        var info=new MonitorInfo{Size=Marshal.SizeOf<MonitorInfo>()};
        return GetMonitorInfo(monitor,ref info)
            ?(info.Work.Bottom-info.Work.Top)/GetPointDpiScale(x,y)
            :System.Windows.SystemParameters.WorkArea.Height;
    }

    public static void PlaceNear(IntPtr handle, double pixelX, double pixelY)
    {
        int x = (int)Math.Round(pixelX), y = (int)Math.Round(pixelY);
        var monitor = MonitorFromPoint(new PointNative { X=x, Y=y },2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor,ref info)) return;
        double scale = GetPointDpiScale(x,y);
        // A DPI transition can resize the window during the first move.
        for (int i=0; i<2 && GetWindowRect(handle,out var r); i++)
        {
            var pos = PlaceInWorkArea(info.Work,x,y,r.Right-r.Left,r.Bottom-r.Top,scale);
            if (pos.X == r.Left && pos.Y == r.Top) break;
            SetWindowPos(handle,IntPtr.Zero,pos.X,pos.Y,0,0,0x0001 | 0x0004 | 0x0010);
        }
    }

    public static double GetPointDpiScale(int x, int y)
    {
        try
        {
            var monitor = MonitorFromPoint(new PointNative { X = x, Y = y }, 2);
            if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 && dpi > 0)
                return dpi / 96.0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        return GetSystemDpiScale();
    }

    public static double GetSystemDpiScale()
    {
        try
        {
            uint dpi = GetDpiForSystem();
            return dpi >= 96 ? dpi / 96.0 : 1.0;
        }
        catch
        {
            return 1.0;
        }
    }

    internal static bool SetClickThrough(IntPtr hWnd,bool enabled)
    {
        int exStyle = GetWindowLong(hWnd, GwlExstyle);
        SetWindowLong(hWnd,GwlExstyle,enabled?exStyle|WsExTransparent:exStyle&~WsExTransparent);
        return (GetWindowLong(hWnd,GwlExstyle)&WsExTransparent)!=0;
    }

    public static void MakeNoActivate(IntPtr hWnd)
    {
        int exStyle = GetWindowLong(hWnd, GwlExstyle);
        SetWindowLong(hWnd, GwlExstyle, exStyle | WsExNoActivate);
    }

    public static void BringWindowTopmost(IntPtr hWnd, bool activate)
    {
        uint flags = SwpNoSize | SwpNoMove | SwpShowWindow;
        if (!activate)
            flags |= SwpNoActivate;
        SetWindowPos(hWnd, HwndTopmost, 0, 0, 0, 0, flags);
    }

    private static readonly HashSet<string> TerminalProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "pwsh", "windowsterminal", "conhost", "mintty", "alacritty", "wezterm-gui"
    };

    public static bool IsForegroundTerminalProcess()
    {
        try
        {
            var fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            GetWindowThreadProcessId(fg, out uint pid);
            if (pid == 0) return false;
            using var proc = Process.GetProcessById((int)pid);
            return TerminalProcessNames.Contains(proc.ProcessName);
        }
        catch
        {
            return false;
        }
    }


    /// <summary>
    /// Modern Win32 SendInput Ctrl+C with hardware scan codes.
    /// Wait for the configured selection chord to be released before copying.
    /// </summary>
    internal static int SelectionTriggerKey=VkQInt;
    public static bool TrySendCtrlC(nint target, uint sequence)
    {
        int[] keys = { VkMenuInt, SelectionTriggerKey, 0x10, 0x11, 0x43, 0x5B, 0x5C };
        for (int i = 0; keys.Any(key => (GetAsyncKeyState(key) & 0x8000) != 0); i++)
        {
            if (i >= 45 || GetForegroundWindow() != target) return false;
            Thread.Sleep(15);
        }
        var inputs = new[] {
            MakeKeyInput(VkLControlU, false), MakeKeyInput(VkCU, false),
            MakeKeyInput(VkCU, true), MakeKeyInput(VkLControlU, true)
        };
        return GetForegroundWindow() == target && GetClipboardSequenceNumber() == sequence &&
            SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) == inputs.Length;
    }

    [DllImport("user32.dll")]
    internal static extern nint GetClipboardOwner();

    private static Input MakeKeyInput(ushort vk, bool keyUp) => new()
    {
        type = InputKeyboard,
        u = new InputUnion
        {
            ki = new KeybdInput
            {
                wVk = vk,
                wScan = (ushort)MapVirtualKey(vk, 0),
                dwFlags = keyUp ? KeyeventfKeyup : 0,
                time = 0,
                dwExtraInfo = UIntPtr.Zero
            }
        }
    };
}
