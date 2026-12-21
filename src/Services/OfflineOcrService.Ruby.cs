using SkiaSharp;
namespace Ether.Services;

public sealed partial class OfflineOcrService
{
    // Detect short, sparse annotation bands just above full-sized text on a flat background.
    // Work on a copy, preserving the original preview and avoiding colour-key assumptions.
    private static SKBitmap? WithoutRuby(SKBitmap src,CancellationToken ct)
    {
        int w=src.Width,h=src.Height;
        if((long)w*h>1800000 || w<130)return null;
        using var map=src.PeekPixels();
        if(map.ColorType!=SKColorType.Bgra8888)return null;
        ReadOnlySpan<SKColor> px=map.RowBytes==w*4?map.GetPixelSpan<SKColor>():src.Pixels;
        int stride=w;
        static int Gray(SKColor c)=>(c.Red+2*c.Green+c.Blue)/4;
        var samples=new List<SKColor>();
        for(int y=0;y<h;y+=Math.Max(1,h/14))
        for(int x=0;x<w;x+=Math.Max(1,w/32))samples.Add(px[y*stride+x]);
        var bg=samples.OrderBy(Gray).ElementAt(samples.Count/2);
        int lum=Gray(bg);
        if(samples.Count(c=>Math.Abs(Gray(c)-lum)<=16)<samples.Count*.65)return null;
        var bands=new List<(int Start,int Height,int Ink)>();
        int start=-1,total=0;
        for(int y=0;y<=h;y++){
            ct.ThrowIfCancellationRequested();
            int ink=0;
            if(y<h)for(int x=0;x<w;x++)if(Math.Abs(Gray(px[y*stride+x])-lum)>65)ink++;
            if(ink>=Math.Max(2,w/200)){
                if(start<0)start=y;
                total+=ink;
            }else if(start>=0){
                if(y-start>=3)bands.Add((start,y-start,total));
                start=-1;total=0;
            }
        }
        SKBitmap? clean=null;
        for(int i=1;i<bands.Count;i++){
            var ruby=bands[i-1];var line=bands[i];
            int gap=line.Start-ruby.Start-ruby.Height;
            if(line.Height<12 || ruby.Height<line.Height*.22 || ruby.Height>line.Height*.67 ||
               gap>line.Height*.36 || ruby.Ink>line.Ink*.52 || line.Ink<line.Height*4)continue;
            clean??=src.Copy();
            var dest=System.Runtime.InteropServices.MemoryMarshal.Cast<byte,SKColor>(clean.GetPixelSpan());
            int top=Math.Max(i>1?bands[i-2].Start+bands[i-2].Height:0,ruby.Start-2);
            for(int y=top;y<line.Start;y++)dest.Slice(y*(clean.RowBytes/4),w).Fill(bg);
        }
        return clean;
    }
}
