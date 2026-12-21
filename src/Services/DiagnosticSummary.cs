using System.Runtime.InteropServices;
using System.Text;

namespace Ether.Services;

// Explicit allowlist. No settings, environment variables, paths, endpoints, logs or input history.
internal static class DiagnosticSummary
{
    internal static async Task<string> CreateAsync()
    {
        var s=new StringBuilder();
        s.AppendLine($"Ether {typeof(App).Assembly.GetName().Version} · Windows {Environment.OSVersion.Version} · {RuntimeInformation.ProcessArchitecture}");
        s.AppendLine($"{RuntimeInformation.FrameworkDescription} · {Environment.ProcessorCount} logical processors · memory limit {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes/1048576} MiB");
        var modules=await Task.Run(()=>OfflineModules.InspectAsync(AppPaths.DataDir,false,default));
        foreach(var module in modules)s.AppendLine($"{module.Module.Title} · {module.Label} · {module.Bytes/1048576} MiB");
        s.AppendLine($"本地 GGUF 数量 {LocalEngine.Library.Discover().Count()} · 资源为大小检查，未计算哈希");
        return s.ToString();
    }
}
