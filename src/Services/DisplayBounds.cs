using Ether.Models;

namespace Ether.Services;

// Desktop coordinates are physical pixels. Only local WPF distances use DIPs.
internal readonly record struct DisplayBounds(Win32Interop.RectNative Work,double Scale)
{
    internal int Pixels(double dip)=>(int)Math.Round(dip*Scale);
    internal double WidthDip=>(Work.Right-Work.Left)/Scale;
    internal double HeightDip=>(Work.Bottom-Work.Top)/Scale;

    internal (int X,int Y) Fit(int x,int y,int width,int height,int inset=0)
    {
        static int Clamp(int p,int size,int low,int high,int gap)
        {
            gap=Math.Min(gap,Math.Max(0,(high-low-size)/2));
            return Math.Clamp(p,low+gap,Math.Max(low+gap,high-size-gap));
        }
        return (Clamp(x,width,Work.Left,Work.Right,inset),Clamp(y,height,Work.Top,Work.Bottom,inset));
    }

    internal (int X,int Y) Subtitle(PhysicalRect area,int width,int height)
    {
        int margin=Pixels(8), gap=Pixels(12), tools=Pixels(36);
        bool toolsBelow=area.Y-Work.Top<tools;
        int above=area.Y-height-(toolsBelow?gap:tools);
        int below=area.Y+area.Height+(toolsBelow?tools:gap);
        int x=area.X+(area.Width-width)/2;
        if(above>=Work.Top+margin)return Fit(x,above,width,height,margin);
        if(below+height<=Work.Bottom-margin)return Fit(x,below,width,height,margin);
        int y=area.Y+(area.Height-height)/2;
        int right=area.X+area.Width+gap,left=area.X-width-gap;
        if(right+width<=Work.Right-margin)return Fit(right,y,width,height,margin);
        if(left>=Work.Left+margin)return Fit(left,y,width,height,margin);
        return Fit(x,area.Y-Work.Top>Work.Bottom-area.Y-area.Height?above:below,width,height,margin);
    }
}
