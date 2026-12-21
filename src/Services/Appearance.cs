using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Ether.Models;
using Microsoft.Win32;

namespace Ether.Services;

public static class Appearance
{
    public static readonly DependencyProperty AnimateProperty = DependencyProperty.RegisterAttached(
        "Animate", typeof(bool), typeof(Appearance), new FrameworkPropertyMetadata(true,FrameworkPropertyMetadataOptions.Inherits));
    public static bool GetAnimate(DependencyObject o) => (bool)o.GetValue(AnimateProperty);
    public static void SetAnimate(DependencyObject o,bool value) => o.SetValue(AnimateProperty,value);

    internal static void ApplyMotion(Window window) =>
        SetAnimate(window,MotionEnabled && window is not (Views.SubtitleBarWindow or Views.MonitorFrameWindow));

    // Text line spacing on unscaled reading surfaces should land on whole device pixels.
    internal static double PixelHeight(double dip,double scale)=>Math.Round(dip*scale)/scale;

    internal static bool Reduced { get; private set; }
    internal static bool MotionEnabled => !Reduced && SystemParameters.ClientAreaAnimation;
    internal static TimeSpan Motion(int milliseconds) =>
        MotionEnabled ? TimeSpan.FromMilliseconds(milliseconds) : TimeSpan.Zero;

    internal static bool IsLight(string theme, bool systemLight) =>
        theme == "Light" || (theme == "System" && systemLight);

    private static bool SystemIsLight()
    {
        try
        {
            return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme",1) is not 0;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    internal static bool LightMode { get; private set; }

    private static readonly Lazy<BitmapImage> CursorDarkIcon = new(() => LoadFrozenIcon("tile_cursor.png"));
    private static readonly Lazy<BitmapImage> CursorLightIcon = new(() => LoadFrozenIcon("tile_cursor_light.png"));
    private static readonly Lazy<BitmapImage> SubtitleDarkIcon = new(() => LoadFrozenIcon("tile_subtitle.png"));
    private static readonly Lazy<BitmapImage> SubtitleLightIcon = new(() => LoadFrozenIcon("tile_subtitle_light.png"));

    private static BitmapImage LoadFrozenIcon(string fileName)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.UriSource = new Uri($"pack://application:,,,/Assets/Icons/{fileName}", UriKind.Absolute);
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    internal static void UpdatePopup(double opacity)
    {
        var color=LightMode?Color.FromRgb(242,242,247):Color.FromRgb(20,20,22);
        color.A=(byte)Math.Round(255*Math.Clamp(opacity,.55,1));
        var brush=new SolidColorBrush(color);
        brush.Freeze();
        Application.Current.Resources["PopupSurface"]=brush;
    }

    internal static void Apply(AppSettings settings)
    {
        bool light = IsLight(settings.Theme,settings.Theme == "System" && SystemIsLight());
        LightMode=light;
        var glyph=Geometry.Parse(light?"M20 15A9 9 0 0 1 9 3a9 9 0 1 0 11 12Z":
            "M12 2v2m0 16v2M2 12h2m16 0h2M5 5l1 1m12 12 1 1M5 19l1-1M18 6l1-1M17 12a5 5 0 1 1-10 0 5 5 0 0 1 10 0");
        glyph.Freeze();
        Application.Current.Resources["AppearanceGlyph"]=glyph;
        UpdatePopup(settings.PopupOpacity);
        Reduced = settings.ReduceMotion;
        foreach (Window window in Application.Current.Windows)
        {
            ApplyMotion(window);
            if(window is Views.MainWindow or Views.PopupOverlayWindow)
            {
                var handle=new System.Windows.Interop.WindowInteropHelper(window).Handle;
                if(handle!=IntPtr.Zero) Win32Interop.ApplyChromeTheme(handle);
            }
        }
        var resources = Application.Current.Resources;
        void Set(string key, string dark, string pale)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#" + (light ? pale : dark)));
            brush.Freeze();
            resources[key] = brush;
        }
        var alpha = (Math.Clamp(settings.GlassOpacity,75,100)*255/100).ToString("X2");
        Set("IosGlassTintBrush",alpha+"101012",alpha+"F2F2F7");
        Set("PopupHeader","EB101012","F5F2F2F7");
        Set("IosHeaderTintBrush","66151518","B2FFFFFF");
        Set("IosCardFillBrush","F51C1C1E","FAFFFFFF");
        Set("IosWellFillBrush","FF2C2C2E","F2F2F7");
        Set("IosCardHoverBrush","25FFFFFF","16080812");
        Set("IosHairlineBrush","29FFFFFF","253C3C43");
        Set("TextPrimaryBrush","F2F3F7","17171B");
        Set("TextSecondaryBrush","C9C9D0","51515A");
        Set("TextTertiaryBrush","AFAFB8","666670");
        Set("DockGlass","F02B2B30","F7FFFFFF");
        Set("MenuSurface","252529","FEFEFF");
        Set("StopFill","B03748","B32639");
        Set("SegmentTrack","FF333338","FFE6E6EB");
        Set("SegmentThumb","FF55555A","FFFFFFFF");
        Set("SwitchTrack","49494C","C8C8CF");
        Set("StudySurface","2C2C2E","F2F2F7");
        Set("IosAmberBrush","F2BD68","8C5100");
        Set("IosGreenBrush","5CE2BC","00765F");
        Set("IosRedBrush","FF8681","AE2B33");
        switch (settings.Accent)
        {
            case "Violet": Set("IosBlueBrush","BDA9FF","5C39AF"); break;
            case "Mint": Set("IosBlueBrush","5CE2BC","00765F"); break;
            default: Set("IosBlueBrush","93BBFF","1757B6"); break;
        }
        var accent=((SolidColorBrush)resources["IosBlueBrush"]).Color;
        void Tint(string key,byte amount)
        {
            var brush=new SolidColorBrush(Color.FromArgb(amount,accent.R,accent.G,accent.B));
            brush.Freeze();
            resources[key]=brush;
        }
        Tint("TokenBorder",0);
        Tint("TokenSelection",light?(byte)30:(byte)50);
        Tint("TokenHover",light?(byte)44:(byte)58);
        Tint("SelectedFill",light?(byte)29:(byte)45);
        Tint("SoftFill",light?(byte)14:(byte)19);
        Set("IosSpecularBorderBrush","1CFFFFFF","0A34343A");
        Set("PrimaryFill",settings.Accent switch {"Mint"=>"087662","Violet"=>"7550C7",_=>"3467D2"},
            settings.Accent switch {"Mint"=>"087662","Violet"=>"6741BE",_=>"265DCA"});
        resources["ReadingSize"] = (double)Math.Clamp(settings.ReadingSize,13,21);
        resources["ReadingLine"] = (double)Math.Clamp(settings.ReadingSize,13,21)*1.55;
        resources["TileCursorIcon"] = (light ? CursorLightIcon : CursorDarkIcon).Value;
        resources["TileSubtitleIcon"] = (light ? SubtitleLightIcon : SubtitleDarkIcon).Value;
    }
}
