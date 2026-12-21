using Ether.Models;
using RapidOcrNet;
using SkiaSharp;
using System.IO;
using System.Text;

namespace Ether.Services;

public sealed partial class OfflineOcrService
{
    private string RecoverLongLine(SKBitmap src,RapidOcr engine,RapidOcrOptions options,string original,CancellationToken ct)
    {
        int w=src.Width,h=src.Height;
        if(h<8 || original.Length>=w/6 || original.Contains('\n'))return original;
        var pixels=src.Pixels;
        var grey=Array.ConvertAll(pixels,c=>(byte)((c.Red+2*c.Green+c.Blue)/4));
        int average=(int)grey.Average(v=>(double)v);
        // Ignore narrow UI borders that extend through the whole capture.
        int x0=0,x1=w;
        bool Border(int x)=>Enumerable.Range(0,h).Count(y=>Math.Abs(grey[y*w+x]-average)>38)>=h*.76;
        for(int x=0;x<Math.Min(w/24,h/2);x++){
            if(Border(x))x0=x+1;
            if(Border(w-1-x))x1=w-1-x;
        }
        bool invert=average<128;
        int Ink(int x,int y)=>x<x0 || x>=x1?0:invert?grey[y*w+x]-average:average-grey[y*w+x];
        var rows=new int[h];
        for(int y=0;y<h;y++)
        for(int x=0;x<w;x++)if(Ink(x,y)>38)rows[y]++;
        // Exclude window edges and reject multi-line or textured captures.
        bool TextRow(int count)=>count>Math.Max(3,w/65) && count<w*.8;
        int top=Array.FindIndex(rows,TextRow),bottom=Array.FindLastIndex(rows,TextRow);
        int size=bottom-top+1;

        if(top<0 || size<6 || size>h*.94 || size>64 ||
            rows.Skip(top).Take(size).Count(TextRow)<size*.85)return original;
        var density=new int[w];
        for(int x=0;x<w;x++)
        for(int y=top;y<=bottom;y++)if(Ink(x,y)>38)density[x]++;
        int left=Array.FindIndex(density,n=>n>0 && n<size);
        int end=Array.FindLastIndex(density,n=>n>0 && n<size)+1;
        int width=end-left;

        if(left<0 || width<14*size || (size>14 && original.Length*size>=width*.83) ||
            density.Count(n=>n>0)<width*.44)return original;
        int count=Math.Clamp((int)Math.Round(width/(11.5*size)),2,9);
        var pp=new StringBuilder();
        var pieces=new List<SKBitmap>();
        string fallback=original;
        try
        {
            int start=left;
            for(int i=1;i<=count;i++)
            {
                ct.ThrowIfCancellationRequested();
                int cut=end;
                if(i<count)
                {
                    int target=left+i*(width/count-size/2);
                    cut=Enumerable.Range(target-size,size*2+1)
                        .OrderBy(x=>Math.Min(density[x-1],density[x])*size+Math.Abs(target-x)).First();
                }
                int a=start,b=cut;
                while(a<b && density[a]==0)a++;
                while(b>a && density[b-1]==0)b--;
                if(b-a<size*2)return original;
                int pad=Math.Max(1,(int)Math.Round(size*.28));
                var tile=new SKBitmap(b-a+pad*2,size+2*Math.Max(2,(int)Math.Round(size*.44)));
                pieces.Add(tile);
                using var canvas=new SKCanvas(tile);
                canvas.Clear(invert?SKColors.Black:SKColors.White);
                canvas.DrawBitmap(src,new SKRect(a,top,b,bottom+1),new SKRect(pad,(tile.Height-size)/2,pad+b-a,(tile.Height+size)/2));
                using var scaled=tile.Resize(new SKImageInfo(tile.Width*32/size,tile.Height*32/size),new SKSamplingOptions(SKFilterMode.Linear));
                var raw=engine.Detect(scaled,options with{DoAngle=false},ct);
                pp.Append(AssembleText(raw,OcrLayoutMode.Horizontal,false).Replace("\n",""));
                start=cut;
            }
            var baseline=pp.ToString();
            if((baseline.Length<=original.Length && (size>14 || baseline.Length<original.Length*.8)) || baseline.Count(IsJapanese)<baseline.Length*.55 ||
                !baseline.Any(c=>c is >= 'ぁ' and <= 'ヺ'))return original;
            if(baseline.Length>original.Length)fallback=baseline;
            if(!_readerFailed && MangaReader.Installed && size<=36 && count<=6)
            {
                var improved=new StringBuilder();
                foreach(var tile in pieces)
                {
                    var part=ReadBubble(tile,ct,invert,24);
                    if(part.Length==0 || part.Contains("..."))return fallback;
                    improved.Append(part);
                }
                var candidate=improved.ToString();
                var pool=baseline.ToList();
                if(candidate.Length>=baseline.Length*.84 && candidate.Length<=baseline.Length*1.3 &&
                   candidate.Count(c=>pool.Remove(c))>=candidate.Length*.58 &&
                   baseline.Where(char.IsDigit).SequenceEqual(candidate.Where(char.IsDigit)))return candidate;
            }
            return fallback;
        }
        catch(Exception ex) when(ex is Microsoft.ML.OnnxRuntime.OnnxRuntimeException or IOException or InvalidDataException)
        {return fallback;}
        finally{foreach(var tile in pieces)tile.Dispose();}
    }
}
