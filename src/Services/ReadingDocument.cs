using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkiaSharp;

namespace Ether.Services;

internal sealed record ReadingPage(string Body,string? Heading);
internal sealed record PreparedReading(List<ReadingPage> Pages,string Key);
internal static class ReadingDocument
{
    internal static PreparedReading Prepare(string body,bool track) =>
        new(Split(body),track && body.Length>0?Key(body):"");

    internal static PreparedReading OpenText(string path,bool track) => Prepare(LoadText(path),track);

    internal static string Key(string body) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
    internal static string LoadText(string path)
    {
        if (new FileInfo(path).Length>16*1024*1024) throw new IOException("文件超过 16 MB，请按章节分别打开。");
        using var reader=new StreamReader(path,new UTF8Encoding(false,true),true);
        return reader.ReadToEnd();
    }

    private static readonly Regex Chapter = new(@"^(?:#{1,4}\s+|第\s*[零〇一二三四五六七八九十百千万0-9０-９]+\s*[章节章話话幕巻卷部回篇]|chapter\s+\w+|prologue\b|epilogue\b|序章|終章|终章|あとがき|プロローグ|エピローグ)",RegexOptions.IgnoreCase);
    // Prefer a whole sentence including its closing quotes. Do not split a
    // decimal at the dot or leave a low surrogate at the next page's start.
    internal static int PassageBreak(ReadOnlySpan<char> text,int max)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(max,2);
        if(text.Length<=max)return text.Length;
        int soft=0;
        for(int i=max-1;i>=max/2;i--)
        {
            char c=text[i];
            if(c is '。' or '！' or '？' or '!' or '?' or '\n' or '」' or '』' or '”' ||
               c=='.' && !char.IsDigit(text[i+1]))
            {
                int end=i+1;
                while(end<max && "」』】）”’！？!?".Contains(text[end]))end++;
                if(!"」』】）”’！？!?".Contains(text[end]))return end;
            }
            else if(soft==0 && (char.IsWhiteSpace(c) || "、，；;".Contains(c)))soft=i+1;
        }
        if(soft!=0)return soft;
        int at=max;
        if("」』】）”’".Contains(text[at]))
        {
            while(at>max/2 && "。！？!?」』】）”’".Contains(text[at-1]))at--;
            if(at>max/2 && at>2)at--;
        }
        return char.IsHighSurrogate(text[at-1])?at-1:at;
    }

    internal static List<ReadingPage> Split(string text,int max=450)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(max,16);
        List<ReadingPage> pages=[];
        var buffer=new StringBuilder();
        string? heading=null;
        void Emit()
        {
            if (buffer.Length==0) return;
            pages.Add(new(buffer.ToString().TrimEnd(),heading));
            buffer.Clear();
            heading=null;
        }
        using var input=new StringReader(text);
        while(input.ReadLine() is {} raw)
        {
            string line=raw.TrimEnd();
            if (line.Length==0)
            {
                if (buffer.Length>0 && buffer.Length<max) buffer.Append('\n');
                continue;
            }
            if (line.Length<=96 && Chapter.IsMatch(line.TrimStart()))
            {
                Emit();
                heading=line.Trim().TrimStart('#').TrimStart();
            }
            if (buffer.Length>0 && buffer.Length+line.Length+1>max) Emit();
            for(int at=0;at<line.Length;)
            {
                int count=PassageBreak(line.AsSpan(at),max);
                if (buffer.Length>0) buffer.Append('\n');
                buffer.Append(line,at,count);
                at+=count;
                if (at<line.Length) Emit();
            }
        }
        Emit();
        return pages;
    }

    internal static void ValidateSize(int width,int height)
    {
        if (width<1 || height<1 || (long)width*height>32_000_000 || width>16384 || height>16384)
            throw new IOException("图片尺寸无效或过大，请将长图分段打开（上限 3200 万像素）。");
    }

    internal static BitmapSource LoadImage(string path)
    {
        using var file=File.OpenRead(path);
        using var codec=SKCodec.Create(file) ?? throw new IOException("无法解码图片");
        ValidateSize(codec.Info.Width,codec.Info.Height);
        using var bitmap=SKBitmap.Decode(codec,new SKImageInfo(codec.Info.Width,codec.Info.Height,SKColorType.Bgra8888,SKAlphaType.Premul))
            ?? throw new IOException("图片数据不完整");
        var result=BitmapSource.Create(bitmap.Width,bitmap.Height,96,96,PixelFormats.Pbgra32,null,
            bitmap.GetPixels(),bitmap.ByteCount,bitmap.RowBytes);
        result.Freeze();
        return result;
    }

    // Copy the requested pixels straight into the OCR bitmap. Only frozen sources
    // may cross the WPF dispatcher boundary.
    internal static SKBitmap OcrCrop(BitmapSource source,Int32Rect area)
    {
        ValidateSize(area.Width,area.Height);
        if(area.X<0 || area.Y<0 || area.X>source.PixelWidth-area.Width || area.Y>source.PixelHeight-area.Height)
            throw new ArgumentOutOfRangeException(nameof(area));
        var pixels=source.Format==PixelFormats.Pbgra32?source:
            new FormatConvertedBitmap(source,PixelFormats.Pbgra32,null,0);
        var bitmap=new SKBitmap(new SKImageInfo(area.Width,area.Height,SKColorType.Bgra8888,SKAlphaType.Premul));
        try
        {
            pixels.CopyPixels(area,bitmap.GetPixels(),bitmap.ByteCount,bitmap.RowBytes);
            return bitmap;
        }
        catch { bitmap.Dispose();throw; }
    }

    internal static Int32Rect Crop(Rect box,double width,double height,int pixelsX,int pixelsY)
    {
        var area=Rect.Intersect(box,new Rect(0,0,width,height));
        if (area.IsEmpty || area.Width<3 || area.Height<3 || width<=0 || height<=0) return Int32Rect.Empty;
        int left=(int)Math.Floor(area.Left/width*pixelsX);
        int top=(int)Math.Floor(area.Top/height*pixelsY);
        int right=Math.Min(pixelsX,(int)Math.Ceiling(area.Right/width*pixelsX));
        int bottom=Math.Min(pixelsY,(int)Math.Ceiling(area.Bottom/height*pixelsY));
        return new Int32Rect(left,top,right-left,bottom-top);
    }
}

internal sealed class PageState
{
    public int Index { get; set; }
    public SortedSet<int> Bookmarks { get; set; } = new();
    public DateTime UpdatedUtc { get; set; }
}

internal sealed class ReadingProgress(string root)
{
    private string FileName => Path.Combine(root,"reading.json");
    private Dictionary<string,PageState> Load()
    {
        try
        {
            var items=JsonSerializer.Deserialize<Dictionary<string,PageState>>(File.ReadAllText(FileName));
            if(items is null || items.Values.Any(v=>v is null))throw new JsonException("阅读记录格式异常");
            return items;
        }
        catch(Exception ex) when(ex is FileNotFoundException or DirectoryNotFoundException){return [];}
    }
    internal PageState Read(string key,bool privacy)
    {
        if (privacy || key.Length==0) return new();
        return Load().GetValueOrDefault(key) ?? new();
    }
    internal void Save(string key,PageState state,bool privacy)
    {
        if (privacy || key.Length==0) return;
        var all=Load();
        state.UpdatedUtc=DateTime.UtcNow;
        all[key]=state;
        foreach(var item in all.Where(x=>x.Value.Bookmarks is null or {Count:0}).OrderByDescending(x=>x.Value.UpdatedUtc).Skip(200).ToList())
            all.Remove(item.Key);
        StorageManager.Write(FileName,JsonSerializer.Serialize(all));
    }
}
