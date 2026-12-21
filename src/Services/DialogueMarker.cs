using SkiaSharp;

namespace Ether.Services;

internal static class DialogueMarker
{
    // A next-line icon has three vertically separated, parallel V strokes.
    // Test the same profile in five columns and require a clear margin.
    internal static void Clear(Span<SKColor> pixels,int width,int height)
    {
        if(height>540 || width<96 || height<24)return;
        int bright=0;
        for(int i=0;i<pixels.Length;i+=257)if(pixels[i].Red>128)bright++;
        bool light=bright>pixels.Length/514;
        var mask=System.Buffers.ArrayPool<byte>.Shared.Rent(pixels.Length);
        try
        {
        for(int i=0;i<pixels.Length;i++)mask[i]=(byte)((light?pixels[i].Red<78:pixels[i].Red>178)?1:0);
        bool Ink(int x,int y)=>mask[y*width+x]!=0;
        int Next(int x,int y,bool ink,int limit)
        {
            while(y<limit && Ink(x,y)==ink)y++;
            return y;
        }
        bool Profile(int x,int start,int step)
        {
            int tol=Math.Max(2,step/4);
            for(int k=0;k<3;k++)
            {
                int y=start+step*k;
                if(!Ink(x,y+tol) && !Ink(x,y+tol-1))return false;
                if(Ink(x,y-tol-1) && Ink(x,y-tol-2))return false;
            }
            return true;
        }
        for(int x=20;x<width-20;x++)
        for(int y=8;y<height-12;y++)
        {
            if(!Ink(x,y)||Ink(x,y-1)||Ink(x,y-2))continue;
            int limit=Math.Min(height,y+32);
            int end=Next(x,y,true,limit);
            if(end-y<2 || end-y>14)continue;
            int step=Next(x,end,false,limit)-y;
            if(step<6 || step>=27 || step<=end-y+1 || x<step*3 || x+step*3>=width ||
               y<step*2 || y+step*3>=height)continue;
            if(!Profile(x,y,step) || !Profile(x-step,y-step*2/3,step) ||
               !Profile(x+step,y-step*2/3,step) || !Profile(x-step/2,y-step/3,step) ||
               !Profile(x+step/2,y-step/3,step))continue;
            bool clear=true;
            for(int yy=y-step*3/2;yy<y+step*3;yy++)
                if(Ink(x-2*step,yy)||Ink(x+2*step,yy)){clear=false;break;}
            if(!clear)continue;
            for(int yy=y-step*3/2;yy<y+step*3;yy++)
                pixels.Slice(yy*width+x-2*step,4*step).Fill(pixels[yy*width+x+step*2]);
            return;
        }
        }
        finally {System.Buffers.ArrayPool<byte>.Shared.Return(mask,true);}
    }
}
