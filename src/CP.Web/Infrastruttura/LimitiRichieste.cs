using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace CP.Web.Infrastruttura;

/// <summary>
/// Limiti per indirizzo IP sulle pagine di accesso, come nel vecchio portale: oltre al blocco dell'account dopo 5 password
/// sbagliate (Identity), al massimo 30 tentativi di login ogni 15 minuti e 10 richieste di recupero password all'ora.
/// </summary>
public static class LimitiRichieste
{
    public const string Accesso = nameof(Accesso);
    public const string Recupero = nameof(Recupero);
    /// <summary>Questionario pubblico della landing Revolut: 30 verifiche ogni 15 minuti per indirizzo.</summary>
    public const string Questionario = nameof(Questionario);
    /// <summary>Link di tracciamento: 60 clic al minuto per indirizzo, perché nessuno gonfi i conteggi.</summary>
    public const string Link = nameof(Link);

    public static IServiceCollection AddLimitiRichieste(this IServiceCollection services) =>
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = async (contesto, ct) =>
            {
                contesto.HttpContext.Response.ContentType = "text/plain; charset=utf-8";
                await contesto.HttpContext.Response.WriteAsync("Troppi tentativi da questo indirizzo: riprova tra qualche minuto.", ct);
            };
            o.AddPolicy(Accesso, http => PerIp(http, 30, TimeSpan.FromMinutes(15)));
            o.AddPolicy(Recupero, http => PerIp(http, 10, TimeSpan.FromHours(1)));
            o.AddPolicy(Questionario, http => PerIp(http, 30, TimeSpan.FromMinutes(15)));
            o.AddPolicy(Link, http => PerIp(http, 60, TimeSpan.FromMinutes(1)));
        });

    private static RateLimitPartition<string> PerIp(HttpContext http, int permessi, TimeSpan finestra) =>
        RateLimitPartition.GetFixedWindowLimiter(http.Connection.RemoteIpAddress?.ToString() ?? "sconosciuto",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = permessi, Window = finestra, QueueLimit = 0 });
}
