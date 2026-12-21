using System.Diagnostics;
using System.Net.Http;
using Ether.Models;

namespace Ether.Services;

internal static class GlmBench
{
    static readonly string[] Samples=[
        "橋を渡るな！　敵はまだ向こう岸にいるぞ。",
        "鍵を拾ったら、東門ではなく西門に向かえ。",
        "あと十秒だ。仲間が戻るまで扉を開けるな。",
        "薬を使わずにボスを倒せば、報酬が二倍になる。",
        "駅に着いたときには、最終列車はもう出た後だった。改札の向こうで手を振っていたのは、昨日町を出たはずの姉だった。",
        "母は手紙を読まなかったのではない。何度も読み返したせいで、紙の折り目が白くなっていた。私にだけは、そのことを隠していたのだ。",
        "雨がやんでも、彼は傘を閉じようとしなかった。肩が触れるほど近くを歩ける理由が、ひとつ減ってしまうからだ。"
    ];

    public static async Task Run(bool online,Action<string> log,CancellationToken ct)
    {
        log("内置日译中样本 · 不使用译文缓存 · 含模型加载时间");
        var s=new AppSettings{UseBundledModel=true,LocalLlmEnabled=true,Device="CPU"};
        bool cloud=online;
        for(int i=0;i<Samples.Length;i++)
        {
            var live=i<4;
            var scene=live?Scene.Game:Scene.Novel;
            log($"{scene} {i+1}  {Samples[i]}");
            for(int j=cloud?1:0;j>=0;j--)
            {
                ct.ThrowIfCancellationRequested();
                s.GlmEnabled=j==1;
                string name=j==1?CloudGateway.Glm.NameFor(s):"本地 CPU";
                var watch=Stopwatch.StartNew();
                var result=await LocalLlmService.TranslateAsync(Samples[i],SourceLanguage.Japanese,
                    ChineseTargetLanguage.Japanese,s,ct,scene,live:live,force:true,fallback:false).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                log($"{result.ModelLabel??name}  {watch.ElapsedMilliseconds} ms  {result.Text??result.Message??"无结果"}");
                if(j==1 && CloudGateway.Glm.Remaining>0){cloud=false;log("暂停在线对比 · "+CloudGateway.Glm.Status);}
            }
        }
        log("测试结束");
    }

    sealed class Limited:HttpMessageHandler
    {
        public int Calls;
        public bool Success,Valid,Offline,Truncated;
        public string? GoogleModel;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
        {
            Calls++;
            if(Offline)throw new HttpRequestException("test offline");
            if(Truncated)return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK){
                Content=new StringContent("""{"choices":[{"finish_reason":"length","message":{"content":"未完成"}}]}""")});
            if(Success){
                using var payload=System.Text.Json.JsonDocument.Parse(req.Content!.ReadAsStringAsync(ct).GetAwaiter().GetResult());
                var root=payload.RootElement;
                Valid=req.Headers.Authorization?.Scheme=="Bearer" && req.Method==HttpMethod.Post &&
                    !root.GetRawText().Contains("mock.token") && !root.GetProperty("stream").GetBoolean() &&
                    (GoogleModel!=null ? req.RequestUri?.AbsoluteUri=="https://generativelanguage.googleapis.com/v1beta/openai/chat/completions" &&
                        req.Headers.Authorization.Parameter=="google.mock.token" && root.GetProperty("model").GetString()==GoogleModel &&
                        root.GetProperty("reasoning_effort").GetString()==(GoogleModel.Contains("lite")?"minimal":"low") &&
                        !root.TryGetProperty("thinking",out _)
                        : req.RequestUri==CloudGateway.Glm.Endpoint && req.Headers.Authorization.Parameter=="mock.token" &&
                          root.GetProperty("model").GetString()=="glm-4.7-flash");
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK){
                    Content=new StringContent("""{"choices":[{"finish_reason":"stop","message":{"content":"别过桥！敌人还在对岸！"}}]}""")});
            }
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests){Content=new StringContent("{}")});
        }
    }
    internal static async Task CheckConcurrentResults()
    {
        using var client=new HttpClient(new Limited{Success=true});
        var gateway=new CloudGateway(client,()=>"mock.token");
        var s=new AppSettings{UseBundledModel=true,LocalLlmEnabled=true,GlmEnabled=true,CacheTranslations=false};
        var engine=CloudGateway.Glm.NameFor(s);
        using var rejectingClient=new HttpClient(new Limited());
        var rejecting=new CloudGateway(rejectingClient,()=>"mock.token");
        Task<TranslationOutcome> Probe(CloudGateway api)=>Task.Run(()=>LocalLlmService.TranslateAsync(
            Samples[0],SourceLanguage.Japanese,ChineseTargetLanguage.Japanese,s,default,Scene.Game,
            live:true,force:true,gateway:api,fallback:false));
        var outcomes=await Task.WhenAll(Probe(gateway),Probe(rejecting));
        if(outcomes[0].Text!="别过桥！敌人还在对岸！" || outcomes[0].Error!=null ||
           outcomes[0].Model!=engine || outcomes[1].Text!=null || string.IsNullOrEmpty(outcomes[1].Error) ||
           outcomes[1].Model!=null)throw new InvalidOperationException("Concurrent results leaked");
    }

    internal static async Task TestFallback()
    {
        var handler=new Limited();
        using var client=new HttpClient(handler);
        var gateway=new CloudGateway(client,()=>"mock.token");
        var s=new AppSettings{UseBundledModel=true,LocalLlmEnabled=true,GlmEnabled=true,Device="CPU"};
        string engine="";
        async Task<string?> Send()
        {
            var outcome=await LocalLlmService.TranslateAsync(Samples[0],SourceLanguage.Japanese,ChineseTargetLanguage.Japanese,
                s,default,Scene.Game,live:true,force:true,gateway:gateway,fallback:true);
            engine=outcome.ModelLabel??"";
            return outcome.Text;
        }
        for(int i=0;i<2;i++){
            engine="";
            if(string.IsNullOrEmpty(await Send()) || !engine.Contains("回退") || handler.Calls!=1 || gateway.Remaining==0)
                throw new InvalidOperationException($"429 fallback {engine} {handler.Calls} {gateway.Status}");
        }
        s.PrivacyMode=true;
        gateway.Cancel(true);
        if(await Send()!=null || handler.Calls!=1)throw new InvalidOperationException("privacy");
        handler.Success=true;
        s.PrivacyMode=false;
        if(await Send()!="别过桥！敌人还在对岸！" || !handler.Valid || engine!=CloudGateway.Glm.NameFor(s))
            throw new InvalidOperationException("GLM contract");
        await CheckConcurrentResults();
        Console.WriteLine("429 + cooldown + privacy + mock GLM + independent outcomes OK");
        await TestGemini();
        await TestCustom();
    }

    sealed class CustomHandler : HttpMessageHandler
    {
        internal List<string> Calls { get; }=[];
        internal bool Limited;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            using var body=System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var doc=body.RootElement;
            if(request.RequestUri?.AbsoluteUri!="https://test.invalid/v1/chat/completions" ||
                request.Headers.Authorization?.ToString()!="Bearer custom.mock.token" ||
                doc.GetProperty("stream").GetBoolean() || doc.GetProperty("messages").GetArrayLength()<2 ||
                doc.TryGetProperty("thinking",out _) || doc.TryGetProperty("reasoning_effort",out _) ||
                doc.GetRawText().Contains("mock.token"))throw new InvalidOperationException("custom request");
            Calls.Add(doc.GetProperty("model").GetString()!);
            if(Limited)return new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK){
                Content=new StringContent("""{"choices":[{"finish_reason":"stop","message":{"content":"不要过桥！敌人还在对岸！"}}]}""")};
        }
    }

    private static async Task TestCustom()
    {
        Uri endpoint=new("https://test.invalid/v1/chat/completions");
        foreach(var input in new[]{"https://test.invalid","https://test.invalid/v1/",endpoint.AbsoluteUri})
            if(CustomApi.Normalize(input)!=endpoint)throw new InvalidOperationException("custom endpoint");
        foreach(var bad in new[]{"http://test.invalid","https://127.0.0.1","https://a:b@test.invalid","https://test.invalid?key=x","https://test.invalid/path#secret"})
            if(CustomApi.Normalize(bad)!=null)throw new InvalidOperationException("invalid endpoint");
        var models=CustomApi.Models("alpha/one，beta:2\nalpha/one");
        if(!models.SequenceEqual(new[]{"alpha/one","beta:2"}))throw new InvalidOperationException("custom models");
        string file=System.IO.Path.Combine(System.IO.Path.GetTempPath(),Guid.NewGuid().ToString("N")+".dpapi");
        var key=new CloudKey(file,endpoint);
        try
        {
            key.Save("custom.mock.token");
            var handler=new CustomHandler();
            using var client=new HttpClient(handler);
            var gateway=new CloudGateway(client,()=>throw new InvalidOperationException(),readBoundKey:uri=>new CloudKey(file,uri).Load());
            var s=new AppSettings{CustomApiEndpoint=endpoint.AbsoluteUri,CustomApiModels=string.Join(",",models),CustomApiEnabled=true,
                LocalLlmEnabled=true,UseBundledModel=true,CacheTranslations=false,Device="CPU"};
            string name="";
            async Task<string?> Send(bool fallback=false)
            {
                var outcome=await LocalLlmService.TranslateAsync(Samples[0],SourceLanguage.Japanese,ChineseTargetLanguage.Japanese,
                    s,default,Scene.Game,live:true,force:true,gateway:gateway,fallback:fallback);
                name=outcome.ModelLabel??"";
                return outcome.Text;
            }
            foreach(string model in models)
            {
                s.CustomApiModel=model;
                if(await Send()!="不要过桥！敌人还在对岸！" || name!=model)throw new InvalidOperationException("custom response");
            }
            if(!handler.Calls.SequenceEqual(models))throw new InvalidOperationException("custom switch");
            s.CustomApiEndpoint="https://other.invalid/v1";
            if(await Send()!=null || handler.Calls.Count!=2)throw new InvalidOperationException("key scope");
            s.CustomApiEndpoint=endpoint.AbsoluteUri;
            s.PrivacyMode=true;
            if(await Send()!=null || handler.Calls.Count!=2)throw new InvalidOperationException("custom privacy");
            s.PrivacyMode=false;
            handler.Limited=true;
            if(string.IsNullOrEmpty(await Send(true)) || !name.Contains("回退") || handler.Calls.Count!=3)
                throw new InvalidOperationException("custom fallback");
            Console.WriteLine("Custom API mock OK: URL, models, DPAPI scope, payload, auth, switching, privacy, offline fallback");
        }
        finally{key.Remove();}
    }

    private static async Task TestGemini()
    {
        string file=System.IO.Path.Combine(System.IO.Path.GetTempPath(),Guid.NewGuid().ToString("N"));
        var key=new CloudKey(file+".key");
        var budget=new RequestBudget(file);
        try
        {
            key.Save("google.mock.token");
            if(key.Load()!="google.mock.token" || System.IO.File.ReadAllText(file+".key").Contains("mock.token"))
                throw new InvalidOperationException("Google key encryption");
            var handler=new Limited{Success=true};
            using var client=new HttpClient(handler);
            var gateway=new CloudGateway(client,key.Load,true,budget);
            var s=new AppSettings{UseBundledModel=true,LocalLlmEnabled=true,GeminiEnabled=true,Device="CPU",CacheTranslations=false};
            if(gateway.ModelFor(s)!="gemini-4-hydrogen" ||
               !gateway.Payload(gateway.ModelFor(s),[],1024,false).Contains("\"reasoning_effort\":\"medium\""))
                throw new InvalidOperationException("Hydrogen default");
            Console.WriteLine("Default Gemini 4 Hydrogen / medium OK");
            string name="";
            async Task<string?> Send(bool fallback=false)
            {
                var outcome=await LocalLlmService.TranslateAsync(Samples[0],SourceLanguage.Japanese,ChineseTargetLanguage.Japanese,
                    s,default,Scene.Game,live:true,force:true,gateway:gateway,fallback:fallback);
                name=outcome.ModelLabel??"";
                return outcome.Text;
            }
            foreach(var (tier,id) in new[]{("carbon","gemini-4-carbon"),("hydrogen","gemini-4-hydrogen"),("lite","gemini-3.1-flash-lite")})
            {
                s.GeminiTier=tier;
                handler.GoogleModel=id;
                if(await Send()!="别过桥！敌人还在对岸！" || !handler.Valid || name!=gateway.NameFor(s))
                    throw new InvalidOperationException("Gemini contract "+tier);
            }
            s.PrivacyMode=true;
            if(await Send()!=null || handler.Calls!=3)throw new InvalidOperationException("Gemini privacy");
            s.PrivacyMode=false;
            s.GlmEnabled=true;
            if(await Send()!=null || handler.Calls!=3 || CloudGateway.Active(s))throw new InvalidOperationException("mixed provider");
            s.GlmEnabled=false;
            handler.Truncated=true;
            if(await Send()!=null)throw new InvalidOperationException("truncated");
            handler.Truncated=handler.Success=false;
            if(string.IsNullOrEmpty(await Send(true)) || !name.Contains("回退") || await Send()!=null || handler.Calls!=5)
                throw new InvalidOperationException("Gemini 429");
            gateway.Cancel(true);
            handler.Offline=true;
            if(string.IsNullOrEmpty(await Send(true)) || !name.Contains("回退") || handler.Calls!=6 || budget.Today!=6)
                throw new InvalidOperationException("Google offline");
            gateway.Cancel(true);
            handler.Offline=false;
            handler.Success=true;
            System.IO.File.WriteAllText(file,DateTime.Now.ToString("yyyyMMdd",System.Globalization.CultureInfo.InvariantCulture)+":100");
            if(string.IsNullOrEmpty(await Send(true)) || !name.Contains("回退") || handler.Calls!=6 || budget.Today!=100)
                throw new InvalidOperationException("Google daily ceiling");
            s.GeminiDailyLimit=500;
            if(await Send()==null || handler.Calls!=7 || budget.Today!=101)throw new InvalidOperationException("Gemini limit adjustment");
            System.IO.File.WriteAllText(file,"20200101:999");
            if(await Send()==null || budget.Today!=1)throw new InvalidOperationException("Gemini date rollover");
            var previous=gateway.Session;
            gateway.Cancel();
            if(!previous.IsCancellationRequested || !CloudKey.LooksSensitive("AIza"+new string('a',35)))throw new InvalidOperationException("Gemini cancellation");
            Console.WriteLine("Gemini mock OK: 3 models, DPAPI, auth, isolation, privacy, truncation, 429, offline, quota, rollover, cancellation");
        }
        finally{key.Remove();System.IO.File.Delete(file);}
    }
}
