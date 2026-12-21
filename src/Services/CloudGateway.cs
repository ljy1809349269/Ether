using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ether.Models;

namespace Ether.Services;

internal sealed class CloudKey(string fileName,Uri? boundEndpoint=null)
{
    private readonly byte[]? _entropy=boundEndpoint==null?null:Encoding.UTF8.GetBytes(boundEndpoint.AbsoluteUri);
    internal static readonly string Folder=Path.Combine(Path.GetDirectoryName(AppPaths.StandardRoot)!,"Ether");
    internal static readonly CloudKey Glm=new(Path.Combine(Folder,"glm.dpapi"));
    internal static readonly CloudKey Gemini=new(Path.Combine(Folder,"gemini.dpapi"));
    private string FileName=>fileName;
    internal static bool LooksSensitive(string text)
    {
        var value=text.Trim();
        return value.Length>=25 && (value.StartsWith("AIza",StringComparison.Ordinal) ||
            value.StartsWith("AQ.",StringComparison.Ordinal) || value.StartsWith("sk-",StringComparison.Ordinal) ||
            (value.Length<=512 && !value.Any(char.IsWhiteSpace) && value.Any(char.IsDigit) && value.Any(char.IsAsciiLetter) &&
             value.All(c=>char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')));
    }
    internal bool Exists=>File.Exists(FileName);
    internal string Load()
    {
        if(!Exists)return "";
        var bytes=ProtectedData.Unprotect(Convert.FromBase64String(File.ReadAllText(FileName)),_entropy,DataProtectionScope.CurrentUser);
        try{return Encoding.UTF8.GetString(bytes);}
        finally{CryptographicOperations.ZeroMemory(bytes);}
    }
    internal void Save(string value)
    {
        if(value.Length<(_entropy==null?12:1) || value.Length>2048 || value.Any(c=>c<'!' || c>'~'))throw new ArgumentException("请粘贴完整的 API Key");
        var bytes=Encoding.UTF8.GetBytes(value);
        try{StorageManager.Write(FileName,Convert.ToBase64String(ProtectedData.Protect(bytes,_entropy,DataProtectionScope.CurrentUser)));}
        finally{CryptographicOperations.ZeroMemory(bytes);}
    }
    internal void Remove()=>File.Delete(FileName);
}

// Count attempted calls before sending. The local counter never contains text or keys.
internal sealed class RequestBudget(string path)
{
    private static readonly object Sync=new();
    private static string DateKey=>DateTime.Now.ToString("yyyyMMdd",System.Globalization.CultureInfo.InvariantCulture);
    private int Count(string today)
    {
        if(!File.Exists(path))return 0;
        var parts=File.ReadAllText(path).Split(':');
        if(parts.Length!=2 || !int.TryParse(parts[0],out _) || !int.TryParse(parts[1],out int n) || n<0)
            throw new IOException("请求计数异常");
        return parts[0]==today?n:0;
    }
    private (string Day,int Sent)? _cache;
    internal int Today
    {
        get
        {
            lock(Sync)
            {
                var date=DateKey;
                if(_cache is {} cached && cached.Day==date)return cached.Sent;
                int count=Count(date);
                _cache=(date,count);
                return count;
            }
        }
    }
    internal bool Reserve(int limit)
    {
        lock(Sync)
        {
            var day=DateKey;
            int n=Count(day);
            _cache=(day,n);
            if(n>=limit)return false;
            StorageManager.Write(path,$"{day}:{n+1}");
            _cache=(day,n+1);
            return true;
        }
    }
}

internal static class CustomApi
{
    internal static string KeyPath=>Path.Combine(CloudKey.Folder,"custom-api.dpapi");
    internal static CloudKey Key(Uri endpoint)=>new(KeyPath,endpoint);
    internal static Uri? Normalize(string? address)
    {
        string raw=address?.Trim()??"";
        if(raw.Length is 0 or >2048 || raw.Any(char.IsWhiteSpace) || raw.IndexOfAny(['?','#','\\','@'])>=0 ||
            !Uri.TryCreate(raw,UriKind.Absolute,out var uri) || uri.Scheme!=Uri.UriSchemeHttps ||
            uri.IsLoopback || uri.Host.Length==0 || uri.UserInfo.Length>0 || uri.Port==0)return null;
        string path=uri.AbsolutePath.TrimEnd('/');
        if(path.Length==0)path="/v1";
        if(!path.EndsWith("/chat/completions",StringComparison.OrdinalIgnoreCase))path+="/chat/completions";
        return Uri.TryCreate(uri.GetLeftPart(UriPartial.Authority)+path,UriKind.Absolute,out var result)?result:null;
    }

    internal static string[] Models(string? input)
    {
        var names=(input??"").Split([',','，','\r','\n'],StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal).ToArray();
        if(names.Any(id=>id.Length>160 || id.Any(c=>char.IsWhiteSpace(c)||char.IsControl(c)) ||
            id.StartsWith("sk-",StringComparison.OrdinalIgnoreCase) || id.StartsWith("AIza",StringComparison.Ordinal) ||
            id.Contains("://")))return [];
        return names;
    }
    internal static bool Configured(AppSettings settings)
    {
        var uri=Normalize(settings.CustomApiEndpoint);
        if(uri==null || !Models(settings.CustomApiModels).Contains(settings.CustomApiModel))return false;
        try{return Key(uri).Load().Length>0;}
        catch(Exception){return false;}
    }
}

internal sealed class CloudGateway(HttpClient client,Func<string> readKey,bool google=false,RequestBudget? budget=null,
    Func<Uri,string>? readBoundKey=null)
{
    internal bool Google=>google;
    internal bool IsCustom=>readBoundKey!=null;
    internal string ModelFor(AppSettings s)=>IsCustom?s.CustomApiModel:!Google?"glm-4.7-flash":s.GeminiTier switch
    {
        "carbon"=>"gemini-4-carbon", "lite"=>"gemini-3.1-flash-lite", _=>"gemini-4-hydrogen"
    };
    internal string NameFor(AppSettings s)=>IsCustom?s.CustomApiModel:!Google?"GLM-4.7-Flash":s.GeminiTier switch
    {
        "carbon"=>"Gemini 4 Carbon", "lite"=>"Gemini 3.1 Flash-Lite", _=>"Gemini 4 Hydrogen"
    };
    internal string Provider=>IsCustom?"自定义 API":Google?"Google":"智谱";
    internal Uri Endpoint { get; }=new(google?"https://generativelanguage.googleapis.com/v1beta/openai/chat/completions"
        :"https://open.bigmodel.cn/api/paas/v4/chat/completions");
    internal Uri EndpointFor(AppSettings s)=>IsCustom?
        CustomApi.Normalize(s.CustomApiEndpoint)??throw new IOException("请检查自定义 API 地址"):Endpoint;
    private static HttpClient CreateClient(bool systemProxy)=>new(new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false,UseProxy=systemProxy})
        {Timeout=Timeout.InfiniteTimeSpan,MaxResponseContentBufferSize=2*1024*1024};
    internal static readonly CloudGateway Glm=new(CreateClient(false),CloudKey.Glm.Load);
    internal static readonly RequestBudget Daily=new(Path.Combine(CloudKey.Folder,"gemini.daily"));
    internal static readonly CloudGateway Gemini=new(CreateClient(true),CloudKey.Gemini.Load,true,Daily);
    internal static readonly CloudGateway Custom=new(CreateClient(true),()=>"",readBoundKey:uri=>CustomApi.Key(uri).Load());
    internal static CloudGateway Selected(AppSettings s)=>s.CustomApiEnabled?Custom:s.GeminiEnabled?Gemini:Glm;
    internal static void CancelAll(){Glm.Cancel();Gemini.Cancel();Custom.Cancel();}
    internal static bool Active(AppSettings s)=>s.OnlineEnabled && s.LocalLlmEnabled && s.UseBundledModel && !s.PrivacyMode;
    internal bool Matches(AppSettings s)=>Active(s) && Google==s.GeminiEnabled && IsCustom==s.CustomApiEnabled;
    internal static int DailyLimit(AppSettings s)=>s.GeminiDailyLimit is 100 or 500 or 2000?s.GeminiDailyLimit:100;
    internal string Payload(string model,List<object> messages,int maxTokens,bool live)
    {
        if(IsCustom)return JsonSerializer.Serialize(new {model,stream=false,messages});
        if(!Google)return JsonSerializer.Serialize(new {model,thinking=new {type="disabled"},temperature=0.1,max_tokens=maxTokens,stream=false,messages});
        // Gemini includes reasoning in the output limit. Reserve space for the actual translation.
        bool lite=model=="gemini-3.1-flash-lite";
        string effort=lite?"minimal":live?"low":"medium";
        return JsonSerializer.Serialize(new {model,reasoning_effort=effort,
            max_tokens=maxTokens+(lite?256:live?1024:4096),stream=false,messages});
    }
    private readonly SemaphoreSlim _gate=new(1,1);
    private readonly object _sync=new();
    private CancellationTokenSource _session=new();
    private long _until;
    private string _reason="";
    internal int Remaining=>Math.Max(0,(int)Math.Ceiling((Interlocked.Read(ref _until)-Environment.TickCount64)/1000d));
    internal string Status=>Remaining>0?$"{_reason} · {Remaining} 秒后重试":"";
    internal CancellationToken Session {get{lock(_sync)return _session.Token;}}
    internal void Cancel(bool newKey=false)
    {
        CancellationTokenSource previous;
        lock(_sync){previous=_session;_session=new();if(newKey)Interlocked.Exchange(ref _until,0);}
        previous.Cancel();
        previous.Dispose();
    }
    private IOException Pause(string reason,double seconds)
    {
        _reason=reason;
        Interlocked.Exchange(ref _until,Environment.TickCount64+(long)(1000*Math.Clamp(seconds,1,86400)));
        return new IOException(reason);
    }
    internal async Task<string> Send(Uri endpoint,string payload,bool live,CancellationToken ct,int dailyLimit)
    {
        if(Remaining>0)throw new IOException(_reason);
        // Even an uncontended slot must leave WPF before DPAPI and quota I/O.
        if(!await _gate.WaitAsync(live?100:10000,ct).ConfigureAwait(ConfigureAwaitOptions.ForceYielding))throw new IOException(Provider+"繁忙");
        try
        {
            ct.ThrowIfCancellationRequested();
            if(Remaining>0)throw new IOException(_reason);
            string secret;
            if(!IsCustom && endpoint!=Endpoint)throw new IOException("请求地址与服务不匹配");
            try{secret=readBoundKey!=null?readBoundKey(endpoint):readKey();}catch(Exception){throw new IOException("密钥不可用");}
            if(string.IsNullOrWhiteSpace(secret))throw new IOException("未保存密钥");
            using var request=new HttpRequestMessage(HttpMethod.Post,endpoint){Content=new StringContent(payload,Encoding.UTF8,"application/json")};
            request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",secret);
            ct.ThrowIfCancellationRequested();
            if(Google)
            {
                bool reserved;
                try {reserved=budget!=null && budget.Reserve(dailyLimit);}
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){throw new IOException("无法记录 Google 请求次数，已暂停调用");}
                if(!reserved)throw new IOException("Google 今日请求已达本机上限");
            }
            using var response=await client.SendAsync(request,ct).ConfigureAwait(false);
            var raw=await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var wait=response.Headers.RetryAfter;
            double? after=wait?.Delta?.TotalSeconds ?? (wait?.Date-DateTimeOffset.UtcNow)?.TotalSeconds;
            int status=(int)response.StatusCode;
            string code="";
            if(!response.IsSuccessStatusCode || raw.Contains("\"error\"",StringComparison.Ordinal))
            {
                try{
                    using var error=JsonDocument.Parse(raw);
                    if(error.RootElement.TryGetProperty("error",out var obj) && obj.TryGetProperty("code",out var c))code=c.ToString();
                }catch(JsonException){}
                if(IsCustom && status is 400 or 404)throw Pause($"请检查自定义 API 地址和模型名 ({status})",15);
                if(Google && status==404)throw Pause("Google 项目不可用此模型，请检查模型权限或换一档",60);
                if(Google && status==400)throw Pause("Google 请求无效，请检查密钥、项目结算和模型支持",30);
                if(status==429 || code is "1302" or "1303" or "1305")throw Pause(Provider+"限流",after??30);
                if(status is 401 or 403 || code.StartsWith("100",StringComparison.Ordinal))throw Pause("密钥或权限异常",60);
                if(status>=500)throw Pause(Provider+"服务异常",after??15);
                if(!response.IsSuccessStatusCode || code!="")throw new IOException($"{Provider}请求失败 ({status})");
            }
            using var doc=JsonDocument.Parse(raw);
            if(!doc.RootElement.TryGetProperty("choices",out var choices) || choices.ValueKind!=JsonValueKind.Array || choices.GetArrayLength()==0)
                throw new IOException(Provider+"未返回译文");
            var choice=choices[0];
            if(!choice.TryGetProperty("finish_reason",out var reason) || reason.GetString()!="stop")
                throw new IOException(Provider+"译文不完整");
            return choice.GetProperty("message").GetProperty("content").GetString()?.Trim()??"";
        }
        catch(HttpRequestException){throw Pause("无法连接"+Provider,12);}
        finally{_gate.Release();}
    }
}
