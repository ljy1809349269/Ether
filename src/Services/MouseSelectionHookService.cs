using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Ether.Services;

/// <summary>
/// Global WH_MOUSE_LL listener that detects mouse drag-selection or double-click word-selection
/// outside Ether, while filtering out window moves/resizes and clicks inside our own windows.
/// The hook lives on a dedicated message-loop thread: Windows calls a low-level hook synchronously
/// for every mouse event system-wide, so hosting it on the busy WPF UI thread made the whole
/// desktop cursor stutter whenever the UI was rendering or translating.
/// </summary>
public sealed class MouseSelectionHookService : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly int _currentPid = Environment.ProcessId;
    private readonly Func<bool> _shouldPause;
    private readonly Win32Interop.LowLevelMouseProc _hookProc;
    private IntPtr _hookHandle;
    private Thread? _hookThread;
    private volatile uint _hookThreadId;
    private volatile bool _running;

    private bool _trackingDown;
    private Win32Interop.PointNative _downPt;
    private long _downTickMs;
    private IntPtr _downForegroundHwnd;
    private Win32Interop.RectNative _downForegroundRect;
    private bool _hasDownRect;

    private long _lastClickUpTickMs;
    private Win32Interop.PointNative _lastClickUpPt;

    public event Action<int, int>? SelectionGestureDetected;
    public event Action? OutsideInteractionDetected;

    public MouseSelectionHookService(Dispatcher dispatcher, Func<bool> shouldPause)
    {
        _dispatcher = dispatcher;
        _shouldPause = shouldPause;
        _hookProc = HookCallback;
    }

    public bool IsRunning => _running;

    public bool Start()
    {
        if (_running)
            return true;

        using var ready = new ManualResetEventSlim(false);
        bool installed = false;
        var thread = new Thread(() =>
        {
            _hookThreadId = GetCurrentThreadId();
            // Create the thread message queue before anyone posts WM_QUIT to it.
            PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
            using (var curProc = Process.GetCurrentProcess())
            using (var curMod = curProc.MainModule)
            {
                IntPtr hMod = Win32Interop.GetModuleHandle(curMod?.ModuleName);
                _hookHandle = Win32Interop.SetWindowsHookEx(Win32Interop.WhMouseLl, _hookProc, hMod, 0);
            }
            installed = _hookHandle != IntPtr.Zero;
            _running = installed;
            ready.Set();
            if (!installed) return;
            try
            {
                while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }
            }
            finally
            {
                Win32Interop.UnhookWindowsHookEx(_hookHandle);
                _hookHandle = IntPtr.Zero;
                _trackingDown = false;
                _running = false;
            }
        })
        {
            IsBackground = true,
            Name = "Ether mouse selection hook",
            Priority = ThreadPriority.AboveNormal
        };
        thread.Start();
        ready.Wait(TimeSpan.FromSeconds(3));
        if (installed) _hookThread = thread;
        return installed;
    }

    public void Stop()
    {
        var thread = _hookThread;
        if (thread == null)
            return;
        _hookThread = null;
        PostThreadMessage(_hookThreadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
        if (thread.ManagedThreadId != Environment.CurrentManagedThreadId)
            thread.Join(TimeSpan.FromSeconds(1));
    }

    private const uint WmQuit = 0x0012;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("user32.dll")] private static extern int GetMessage(out NativeMessage msg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out NativeMessage msg, IntPtr hWnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref NativeMessage msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref NativeMessage msg);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (wParam == Win32Interop.WmLButtonDown || wParam == Win32Interop.WmLButtonUp ||
            wParam == Win32Interop.WmRButtonDown || wParam == Win32Interop.WmMouseWheel) && !_shouldPause())
        {
            int msg = wParam.ToInt32();
            var info = Marshal.PtrToStructure<Win32Interop.MsLlHookStruct>(lParam);

            if (msg == Win32Interop.WmLButtonDown)
            {
                if (!IsPointInOwnProcess(info.pt))
                {
                    _trackingDown = true;
                    _downPt = info.pt;
                    _downTickMs = Environment.TickCount64;
                    _downForegroundHwnd = Win32Interop.GetForegroundWindow();
                    _hasDownRect = _downForegroundHwnd != IntPtr.Zero &&
                                   Win32Interop.GetWindowRect(_downForegroundHwnd, out _downForegroundRect);

                    _dispatcher.BeginInvoke(OutsideInteractionDetected);
                }
                else
                {
                    _trackingDown = false;
                }
            }
            else if (msg == Win32Interop.WmLButtonUp)
            {
                if (_trackingDown)
                {
                    _trackingDown = false;
                    long now = Environment.TickCount64;
                    long elapsed = now - _downTickMs;

                    if (!IsWindowMovedOrResized())
                    {
                        double dx = info.pt.X - _downPt.X;
                        double dy = info.pt.Y - _downPt.Y;
                        double dist = Math.Sqrt(dx * dx + dy * dy);

                        bool isDragSelection = dist >= 12.0 && elapsed is >= 60 and <= 8000;

                        double clickDeltaX = info.pt.X - _lastClickUpPt.X;
                        double clickDeltaY = info.pt.Y - _lastClickUpPt.Y;
                        double doubleClickMove = Math.Sqrt(clickDeltaX * clickDeltaX + clickDeltaY * clickDeltaY);
                        bool isDoubleClick = dist < 6.0 &&
                                             (now - _lastClickUpTickMs) is >= 35 and <= 460 &&
                                             doubleClickMove <= 8.0 &&
                                             !IsPointInOwnProcess(info.pt);

                        _lastClickUpTickMs = now;
                        _lastClickUpPt = info.pt;

                        if (isDragSelection || isDoubleClick)
                        {
                            int px = info.pt.X;
                            int py = info.pt.Y;
                            // A snipping overlay can disappear on mouse-up. Never copy from the
                            // unrelated foreground window that is revealed underneath.
                            var owner=_downForegroundHwnd;
                            _dispatcher.BeginInvoke(() =>{
                                if(owner!=IntPtr.Zero && owner==Win32Interop.GetForegroundWindow())
                                    SelectionGestureDetected?.Invoke(px,py);
                            });
                        }
                    }
                }
            }
            else if (msg == Win32Interop.WmRButtonDown || msg == Win32Interop.WmMouseWheel)
            {
                if (!IsPointInOwnProcess(info.pt))
                    _dispatcher.BeginInvoke(OutsideInteractionDetected);
            }
        }

        return Win32Interop.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    private bool IsPointInOwnProcess(Win32Interop.PointNative pt)
    {
        IntPtr hwnd = Win32Interop.WindowFromPoint(pt);
        if (hwnd == IntPtr.Zero) return false;
        Win32Interop.GetWindowThreadProcessId(hwnd, out uint pid);
        return pid == (uint)_currentPid;
    }

    private bool IsWindowMovedOrResized()
    {
        if (!_hasDownRect || _downForegroundHwnd == IntPtr.Zero)
            return false;
        if (!Win32Interop.GetWindowRect(_downForegroundHwnd, out var upRect))
            return false;

        return Math.Abs(upRect.Left - _downForegroundRect.Left) > 2 ||
               Math.Abs(upRect.Top - _downForegroundRect.Top) > 2 ||
               Math.Abs((upRect.Right - upRect.Left) - (_downForegroundRect.Right - _downForegroundRect.Left)) > 2 ||
               Math.Abs((upRect.Bottom - upRect.Top) - (_downForegroundRect.Bottom - _downForegroundRect.Top)) > 2;
    }

    public void Dispose()
    {
        Stop();
    }
}
