namespace Ether.Services;

// The caller can retain this result safely across awaits and other translations.
internal sealed record TranslationOutcome(string? Text,string? Model,string? Error=null,
    string? FallbackReason=null,string? Review=null)
{
    internal static readonly TranslationOutcome Empty=new(null,null);
    internal string? ModelLabel=>FallbackReason!=null && Model!=null ? Model+" · 回退" : Model;
    internal string? Message=>FallbackReason==null ? Error :
        string.IsNullOrWhiteSpace(Text) ? FallbackReason+"，本地回退失败"+(Error==null?"":" · "+Error)
            : FallbackReason+"，已回退本地";
}
