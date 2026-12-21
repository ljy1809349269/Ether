using SkiaSharp;
namespace Ether.Services;

// Partition detected text strips into dialogue blocks before decoding each crop.
internal static class MangaPage
{
    internal static List<SKRectI> Group(IEnumerable<SKRectI> strips,int pageWidth=0,int pageHeight=0)
    {
        var groups=new List<SKRectI>();
        foreach(var b in strips.OrderByDescending(x=>x.Height))
        {
            if(b.Height<24 || b.Width<7 || b.Width>b.Height*1.05)continue;
            // A narrow outer margin spanning multiple panels is usually a publisher sidebar.
            // Letting it join the row bands merges every panel into one right-to-left row.
            if(pageWidth>0 && pageHeight>0 && b.Height>pageHeight*.58 && b.Height>b.Width*12 &&
               (b.Right<pageWidth*.13 || b.Left>pageWidth*.87))continue;
            var box=b;
            for(int i=groups.Count-1;i>=0;i--)
            {
                var a=groups[i];
                int dx=Math.Max(a.Left,box.Left)-Math.Min(a.Right,box.Right);
                int dy=Math.Max(a.Top,box.Top)-Math.Min(a.Bottom,box.Bottom);
                double unit=Math.Min(b.Width,a.Width);
                if(dx<unit*.35 && dy<-Math.Min(a.Height,box.Height)*.28 ||
                    dx<-unit*.42 && dy<unit*.26)
                {
                    box=new(Math.Min(a.Left,box.Left),Math.Min(a.Top,box.Top),
                        Math.Max(a.Right,box.Right),Math.Max(a.Bottom,box.Bottom));
                    groups.RemoveAt(i);
                }
            }
            groups.Add(box);
        }
        var bands=new List<List<SKRectI>>();
        foreach(var b in groups.Where(x=>x.Width>=24 || x.Height>=105).OrderBy(x=>x.Top))
        {
            var band=bands.LastOrDefault();
            if(band==null || b.Top>=band.Max(x=>x.Bottom)-Math.Min(b.Height,band.Max(x=>x.Height))*.16)
                bands.Add([b]);
            else band.Add(b);
        }
        return bands.SelectMany(row=>row.OrderByDescending(r=>r.Right)).ToList();
    }
}