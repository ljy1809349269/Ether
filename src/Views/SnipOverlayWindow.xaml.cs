using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using Ether.Models;
using Ether.Services;

namespace Ether.Views;

public sealed record SnipResult(PhysicalRect PhysicalRect, OcrLayoutMode LayoutMode)
{
    internal ScreenCaptureService.MonitorTarget? Anchor {get;init;}
}

public partial class SnipOverlayWindow : Window
{
    private Point _startPoint;
    private bool _isDragging;

    public SnipResult? Result { get; private set; }

    public SnipOverlayWindow(OcrLayoutMode initialMode, string? customHint = null, bool startInAutoMode = true)
    {
        InitializeComponent();

        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;
        // The desktop is frozen asynchronously before ShowDialog. Escape via
        // Alt+Tab must also release mouse capture and the modal overlay.
        Deactivated+=(_,_)=>Dispatcher.InvokeAsync(()=>{
            if(IsVisible && !IsActive && DialogResult==null)CancelAndClose();
        });
        // One frozen bitmap spans the physical desktop, including monitors with different scales.
        SourceInitialized+=(_,_)=>FitSnapshot();
        Loaded+=(_,_)=>{FitSnapshot();PlaceTools();};
        TopToolbar.SizeChanged+=(_,_)=>{if(IsLoaded)PlaceTools();};
        SizeChanged+=(_,_)=>{
            GuideV.Y2=ActualHeight;
            GuideH.X2=ActualWidth;
            if(!_isDragging)PlaceMask(DimTop,0,0,ActualWidth,ActualHeight);
        };

        foreach(var mask in new[]{DimTop,DimLeft,DimRight,DimBottom})
        {
            mask.Width=mask.Height=1;
            mask.RenderTransform=new MatrixTransform();
        }
        PlaceMask(DimTop,0,0,Width,Height);

        if (startInAutoMode)
            RadioAuto.IsChecked = true;
        else if (initialMode == OcrLayoutMode.VerticalManga)
            RadioVertical.IsChecked = true;
        else
            RadioHorizontal.IsChecked = true;

        if (!string.IsNullOrWhiteSpace(customHint))
            HintTitleText.Text = customHint;

        // No full-desktop opacity animation. Coalesce high-frequency pointer input.
        Opacity = 1;
        Closed += (_, _) => System.Windows.Media.CompositionTarget.Rendering -= DrawPending;
        GuideV.Y2=Height;
        GuideH.X2=Width;
        GuideV.RenderTransform=_vertical;
        GuideH.RenderTransform=_horizontal;

        KeyDown += OnKeyDown;
        MouseLeftButtonDown += OnMouseLeftButtonDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseLeftButtonUp;
        LostMouseCapture+=(_,_)=>{if(_isDragging && !IsMouseCaptured && IsVisible)CancelAndClose();};
        MouseRightButtonDown += (_, _) => CancelAndClose();
    }

    // A per-pixel-alpha (layered) window spanning every monitor is read back from the GPU and pushed
    // through UpdateLayeredWindow on every frame, which made dragging the selection crawl. Show a frozen
    // desktop snapshot in an ordinary opaque window instead; fall back to transparency only if capture fails.
    internal bool KeepSelection { get; init; }
    internal Task<CapturedScreenFrame?>? SelectionFrame { get; private set; }
    private int _screenX, _screenY, _screenWidth, _screenHeight;
    private void FitSnapshot()=>Win32Interop.SetPixelBounds(
        new System.Windows.Interop.WindowInteropHelper(this).Handle,_screenX,_screenY,_screenWidth,_screenHeight);

    // Read only the selection from the frozen BGRA image displayed while dragging.
    // Never retain the full desktop in the last-snip or monitoring-area cache.
    internal static CapturedScreenFrame? CropSelection(BitmapSource image,int originX,int originY,PhysicalRect area)
    {
        int left=area.X-originX,top=area.Y-originY;
        if(left<0 || top<0 || area.Width<=0 || area.Height<=0 ||
           left>image.PixelWidth-area.Width || top>image.PixelHeight-area.Height ||
           image.Format!=PixelFormats.Bgra32)return null;
        byte[] pixels=new byte[checked(area.Width*area.Height*4)];
        image.CopyPixels(new Int32Rect(left,top,area.Width,area.Height),pixels,area.Width*4,0);
        return new CapturedScreenFrame(area.Width,area.Height,pixels,
            ScreenCaptureService.ComputeFrameSignature(pixels,area.Width,area.Height));
    }

    internal async Task PrepareDesktopAsync()
    {
        int x = GetSystemMetrics(76), y = GetSystemMetrics(77), w = GetSystemMetrics(78), h = GetSystemMetrics(79);
        (_screenX,_screenY,_screenWidth,_screenHeight)=(x,y,w,h);
        BitmapSource? snapshot=null;
        try
        {
            snapshot=await Task.Run(()=>ScreenCaptureService.CaptureRegion(new PhysicalRect(x,y,w,h))?.CreatePreviewBitmapSource());
        }
        catch(Exception ex) when(ex is OutOfMemoryException or InvalidOperationException or ArgumentException or OverflowException) { }
        if(snapshot is null)
        {
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            return;
        }
        var brush = new ImageBrush(snapshot) { Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.NearestNeighbor);
        brush.Freeze();
        Background = brush;
        Closed += (_, _) => Background = null;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    private Shortcut _cancel=Shortcut.Parse("Esc");
    internal void SetCancelShortcut(AppSettings settings)
    {
        _cancel=EtherShortcuts.Get(settings,EtherShortcuts.CancelSnip);
        CancelHint.Text=_cancel==default?"右键取消":_cancel+" 取消";
    }

    private void CancelSelection_Click(object sender,RoutedEventArgs e)=>CancelAndClose();

    private Rect _activeScreen;
    private Rect ScreenWorkArea(int x,int y)
    {
        var work=Win32Interop.DisplayFor(new PhysicalRect(x,y,1,1)).Work;
        return new Rect(PointFromScreen(new Point(work.Left,work.Top)),PointFromScreen(new Point(work.Right,work.Bottom)));
    }

    private void PlaceTools()
    {
        if(!IsVisible)return;
        if(!Win32Interop.GetCursorPos(out var point)){point.X=_screenX+1;point.Y=_screenY+1;}
        _activeScreen=ScreenWorkArea(point.X,point.Y);
        var cursor=PointFromScreen(new Point(point.X,point.Y));
        double width=TopToolbar.ActualWidth,height=TopToolbar.ActualHeight;
        double x=_activeScreen.Left+Math.Max(0,(_activeScreen.Width-width)/2);
        double y=cursor.Y<_activeScreen.Top+height+36
            ?Math.Max(_activeScreen.Top,_activeScreen.Bottom-height-20):_activeScreen.Top+20;
        TopToolbar.RenderTransform=new TranslateTransform(Math.Round(x),Math.Round(y));
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (_cancel.Matches(e))
            CancelAndClose();
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement fe && IsInsideToolbar(fe))
            return;

        _startPoint = e.GetPosition(RootGrid);
        if(!_activeScreen.Contains(_startPoint))
        {
            var p=PointToScreen(_startPoint);
            _activeScreen=ScreenWorkArea((int)p.X,(int)p.Y);
        }
        _pending=_startPoint;
        if(!Mouse.Capture(this)){CancelAndClose();return;}
        _isDragging = true;
        TopToolbar.Visibility=Visibility.Hidden;

        SelectionBorder.Visibility = Visibility.Visible;
        SizeBadge.Visibility = Visibility.Visible;
        DimLeft.Visibility = Visibility.Visible;
        DimRight.Visibility = Visibility.Visible;
        DimBottom.Visibility = Visibility.Visible;
        UpdateSelectionVisual(_startPoint, _startPoint);
    }

    private readonly System.Windows.Media.TranslateTransform _vertical=new(), _horizontal=new();
    private Point _pending;
    private bool _queued;
    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        QueuePointer(e.GetPosition(RootGrid));
    }

    private void QueuePointer(Point point)
    {
        _pending=point;
        if(_queued)return;
        _queued=true;
        System.Windows.Media.CompositionTarget.Rendering+=DrawPending;
    }

    private void DrawPending(object? sender, EventArgs e)
    {
        System.Windows.Media.CompositionTarget.Rendering-=DrawPending;
        _queued=false;
        GuideV.Visibility=GuideH.Visibility=Visibility.Visible;
        _vertical.X=Math.Round(_pending.X);
        _horizontal.Y=Math.Round(_pending.Y);
        if(_isDragging)UpdateSelectionVisual(_startPoint,_pending);
    }

    private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging = false;
        Mouse.Capture(null);

        CompleteSelection(e.GetPosition(RootGrid));
    }

    private void CompleteSelection(Point endPoint)
    {
        var dipRect = MakeNormalizedRect(_startPoint, endPoint);

        if (dipRect.Width < 12 || dipRect.Height < 12)
        {
            // An accidental click should not force the user to launch capture again.
            DimLeft.Visibility=DimRight.Visibility=DimBottom.Visibility=Visibility.Collapsed;
            SelectionBorder.Visibility=SizeBadge.Visibility=Visibility.Collapsed;
            PlaceMask(DimTop,0,0,ActualWidth,ActualHeight);
            TopToolbar.Visibility=Visibility.Visible;
            HintTitleText.Text="选区太小，请拖动重新框选";
            return;
        }

        var topLeftScreen = PointToScreen(new Point(dipRect.Left, dipRect.Top));
        var bottomRightScreen = PointToScreen(new Point(dipRect.Right, dipRect.Bottom));

        var phys = new PhysicalRect(
            (int)Math.Round(topLeftScreen.X),
            (int)Math.Round(topLeftScreen.Y),
            Math.Max(1, (int)Math.Round(bottomRightScreen.X - topLeftScreen.X)),
            Math.Max(1, (int)Math.Round(bottomRightScreen.Y - topLeftScreen.Y)));

        var mode = ResolveLayoutMode(dipRect);
        if(KeepSelection && Background is ImageBrush { ImageSource: BitmapSource snapshot })
        {
            int originX=_screenX,originY=_screenY;
            SelectionFrame=Task.Run(()=>{
                try{return CropSelection(snapshot,originX,originY,phys);}
                catch(Exception ex) when(ex is InvalidOperationException or ArgumentException or OutOfMemoryException or OverflowException)
                {return null;}
            });
        }
        Result = new SnipResult(phys, mode);
        DialogResult = true;
    }

    private OcrLayoutMode ResolveLayoutMode(Rect rect)
    {
        if (RadioVertical.IsChecked == true)
            return OcrLayoutMode.VerticalManga;
        if (RadioHorizontal.IsChecked == true)
            return OcrLayoutMode.Horizontal;

        // Smart Auto-Orientation: tall slim regions are Japanese vertical manga bubbles
        bool isTallPortrait = rect.Height >= 70 && rect.Height > rect.Width * 1.25;
        return isTallPortrait ? OcrLayoutMode.VerticalManga : OcrLayoutMode.Horizontal;
    }

    private static void PlaceMask(FrameworkElement element,double x,double y,double w,double h)
    {
        ((MatrixTransform)element.RenderTransform).Matrix=new Matrix(Math.Max(0,w),0,0,Math.Max(0,h),x,y);
    }

    private void UpdateSelectionVisual(Point p1, Point p2)
    {
        var rect = MakeNormalizedRect(p1, p2);

        PlaceMask(DimTop,0,0,ActualWidth,rect.Top);
        PlaceMask(DimBottom,0,rect.Bottom,ActualWidth,ActualHeight-rect.Bottom);
        PlaceMask(DimLeft,0,rect.Top,rect.Left,rect.Height);
        PlaceMask(DimRight,rect.Right,rect.Top,ActualWidth-rect.Right,rect.Height);

        Canvas.SetLeft(SelectionBorder, rect.Left);
        Canvas.SetTop(SelectionBorder, rect.Top);
        SelectionBorder.Width = rect.Width;
        SelectionBorder.Height = rect.Height;

        var resolved = ResolveLayoutMode(rect);
        string modeTag = RadioAuto.IsChecked == true
            ? (resolved == OcrLayoutMode.VerticalManga ? "自动→竖排漫画" : "自动→横排")
            : (resolved == OcrLayoutMode.VerticalManga ? "竖排漫画" : "横排");

        var dpi=VisualTreeHelper.GetDpi(this);
        SizeBadgeText.Text = $"{Math.Round(rect.Width*dpi.DpiScaleX)} × {Math.Round(rect.Height*dpi.DpiScaleY)}  ·  {modeTag}";
        var room=_activeScreen.IsEmpty || _activeScreen.Width<=0?new Rect(0,0,ActualWidth,ActualHeight):_activeScreen;
        double w=Math.Max(188,SizeBadge.ActualWidth),h=Math.Max(24,SizeBadge.ActualHeight);
        double x=Math.Clamp(rect.Left,room.Left,Math.Max(room.Left,room.Right-w-3));
        double y=rect.Top>=room.Top+h+5?rect.Top-h-4:rect.Bottom+5;
        Canvas.SetLeft(SizeBadge,x);
        Canvas.SetTop(SizeBadge,Math.Clamp(y,room.Top,Math.Max(room.Top,room.Bottom-h-3)));
    }

    private static Rect MakeNormalizedRect(Point a, Point b)
    {
        double x = Math.Min(a.X, b.X);
        double y = Math.Min(a.Y, b.Y);
        double w = Math.Abs(a.X - b.X);
        double h = Math.Abs(a.Y - b.Y);
        return new Rect(x, y, w, h);
    }

    private static bool IsInsideToolbar(FrameworkElement fe)
    {
        DependencyObject? cur = fe;
        while (cur is not null)
        {
            if (cur is Border b && b.Name == "TopToolbar") return true;
            cur = LogicalTreeHelper.GetParent(cur) ?? System.Windows.Media.VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void CancelAndClose()
    {
        _isDragging = false;
        if(IsMouseCaptured)ReleaseMouseCapture();
        Result = null;
        DialogResult = false;
    }
}
