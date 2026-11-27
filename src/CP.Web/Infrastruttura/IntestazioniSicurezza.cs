namespace CP.Web.Infrastruttura;

/// <summary>
/// Intestazioni di sicurezza su ogni risposta, come nel vecchio portale: niente iframe da altri siti, niente
/// interpretazione del tipo di file, script e stili solo da questo sito (più i caratteri di Google Fonts del tema).
/// Gli script nelle pagine sono ancora inline, come in ConsulensHr: per questo 'unsafe-inline'.
/// </summary>
public static class IntestazioniSicurezza
{
    private const string Csp =
        "default-src 'self'; " +
        "script-src 'self' 'unsafe-inline'; " +
        "style-src 'self' 'unsafe-inline' https://fonts.googleapis.com; " +
        "font-src 'self' data: https://fonts.gstatic.com; " +
        "img-src 'self' data:; " +
        "connect-src 'self'; " +
        "frame-ancestors 'none'; form-action 'self'; base-uri 'self'; object-src 'none'";

    public static IApplicationBuilder UseIntestazioniSicurezza(this IApplicationBuilder app) =>
        app.Use(async (contesto, prossimo) =>
        {
            var h = contesto.Response.Headers;
            h["Content-Security-Policy"] = Csp;
            h["X-Content-Type-Options"] = "nosniff";
            h["X-Frame-Options"] = "DENY";
            h["Referrer-Policy"] = "strict-origin-when-cross-origin";
            h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=()";
            h["Cross-Origin-Opener-Policy"] = "same-origin";
            await prossimo();
        });
}
