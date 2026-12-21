using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;
using System.IO;
using System.Text;

namespace Ether.Services;

// One Japanese dialogue balloon per crop. Caller serializes access with the OCR lock.
internal sealed class MangaReader : IDisposable
{
    private readonly InferenceSession encoder,decoder;
    private readonly string[] tokens;
    private static string Model(string name)=>Path.Combine(AppPaths.OcrModelsDir,name);
    internal static readonly string[] Files=["encoder_model_quantized.onnx","decoder_model_quantized.onnx","manga-vocab.txt"];
    internal static bool Installed=>Files.All(f=>File.Exists(Model(f)));
    internal MangaReader()
    {
        tokens=File.ReadAllLines(Model(Files[2]));
        if(tokens.Length!=6144)throw new InvalidDataException("漫画识别字表不完整");
        using var opts=new SessionOptions{EnableMemoryPattern=false,EnableCpuMemArena=false,IntraOpNumThreads=Math.Clamp(Environment.ProcessorCount/2,1,4)};
        encoder=new InferenceSession(Model(Files[0]),opts);
        try { decoder=new InferenceSession(Model(Files[1]),opts); }
        catch {encoder.Dispose();throw;}
    }

    internal string Read(SKBitmap image,CancellationToken ct,bool invert=false,int limit=96)
    {
        const int n=224;
        using var scaled=image.Resize(new SKImageInfo(n,n),new SKSamplingOptions(SKFilterMode.Linear));
        var pixels=scaled.Pixels;
        var data=new float[3*n*n];
        int dark=0,light=0;
        for(int i=0;i<pixels.Length;i++)
        {
            var p=pixels[i];
            float y=(p.Red*.299f+p.Green*.587f+p.Blue*.114f)/127.5f-1;
            if(invert)y=-y;
            if(y<-.25f)dark++;
            if(y>.25f)light++;
            data[i]=data[i+n*n]=data[i+2*n*n]=y;
        }
        if(Math.Min(dark,light)<150)return "";
        ct.ThrowIfCancellationRequested();
        using var states=encoder.Run([NamedOnnxValue.CreateFromTensor("pixel_values",new DenseTensor<float>(data,[1,3,n,n]))]);
        var hidden=NamedOnnxValue.CreateFromTensor("encoder_hidden_states",states.First().AsTensor<float>());
        var ids=new List<long>{2};
        var output=new StringBuilder();
        while(ids.Count<=limit)
        {
            ct.ThrowIfCancellationRequested();
            var input=NamedOnnxValue.CreateFromTensor("input_ids",new DenseTensor<long>(ids.ToArray(),[1,ids.Count]));
            using var result=decoder.Run([input,hidden]);
            var logits=result.First().AsTensor<float>().ToDenseTensor().Buffer.Span[^tokens.Length..];
            int best=0;
            for(int j=1;j<logits.Length;j++)if(logits[j]>logits[best])best=j;
            if(best==2 && ids.Count==1){ ids.Add(best); continue; }
            if(best==3)return output.ToString().Trim();
            if(best<5 || tokens[best].StartsWith("<unused",StringComparison.Ordinal))return "";
            ids.Add(best);
            output.Append(tokens[best]);
        }
        return "";
    }
    public void Dispose(){decoder.Dispose();encoder.Dispose();}
}