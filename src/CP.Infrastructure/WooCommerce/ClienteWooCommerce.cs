using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace CP.Infrastructure.WooCommerce;

public sealed class ErroreWooCommerce(string messaggio, HttpStatusCode? stato = null, Exception? causa = null) : Exception(messaggio, causa)
{
    public HttpStatusCode? Stato { get; } = stato;
    /// <summary>Corpo della risposta d'errore (es. il JSON <c>{code, message}</c> di WordPress).</summary>
    public string? Dettaglio { get; init; }
}

/// <summary>API REST di WooCommerce (<c>/wp-json/wc/v3/…</c>) con le credenziali della sezione "WooCommerce".</summary>
public interface IClienteWooCommerce
{
    bool Configurato { get; }
    /// <summary>Una risorsa (es. <c>customers/12</c>).</summary>
    Task<JsonElement> LeggiAsync(string percorso, CancellationToken ct = default);
    /// <summary>Tutte le pagine di un elenco (100 per pagina), seguendo l'header <c>X-WP-TotalPages</c>.</summary>
    Task<List<JsonElement>> TuttiAsync(string percorso, CancellationToken ct = default);
    /// <summary>Totale di un elenco dall'header <c>X-WP-Total</c> (per la verifica della connessione).</summary>
    Task<int> ContaAsync(string percorso, CancellationToken ct = default);
    Task<JsonElement> ScriviAsync(HttpMethod metodo, string percorso, object corpo, CancellationToken ct = default);
    /// <summary>Eliminazione definitiva (<c>force=true</c>); una risorsa già sparita non è un errore.</summary>
    Task EliminaAsync(string percorso, CancellationToken ct = default);
}

/// <summary>
/// Limite comune a tutte le richieste verso WooCommerce, come nel vecchio portale: al massimo 2 insieme e almeno 250 ms tra
/// una partenza e l'altra, per non sovraccaricare il negozio.
/// </summary>
internal sealed class LimitatoreWooCommerce
{
    private readonly SemaphoreSlim _posti = new(2, 2);
    private readonly SemaphoreSlim _partenza = new(1, 1);
    private DateTime _ultimaPartenza = DateTime.MinValue;

    public async Task<T> EseguiAsync<T>(Func<Task<T>> richiesta, CancellationToken ct)
    {
        await _posti.WaitAsync(ct);
        try
        {
            await _partenza.WaitAsync(ct);
            try
            {
                var attesa = _ultimaPartenza.AddMilliseconds(250) - DateTime.UtcNow;
                if (attesa > TimeSpan.Zero) await Task.Delay(attesa, ct);
                _ultimaPartenza = DateTime.UtcNow;
            }
            finally { _partenza.Release(); }
            return await richiesta();
        }
        finally { _posti.Release(); }
    }
}

/// <summary>
/// Client di WooCommerce. Le letture si ritentano fino a 2 volte sugli errori temporanei (408, 425, 429, 5xx) rispettando
/// <c>Retry-After</c> (al massimo 10 secondi); le scritture no, per non creare doppioni.
/// </summary>
internal sealed class ClienteWooCommerce(HttpClient http, IOptions<OpzioniWooCommerce> opzioni, LimitatoreWooCommerce limitatore) : IClienteWooCommerce
{
    private static readonly HashSet<HttpStatusCode> Temporanei =
        [HttpStatusCode.RequestTimeout, (HttpStatusCode)425, HttpStatusCode.TooManyRequests, HttpStatusCode.InternalServerError,
         HttpStatusCode.BadGateway, HttpStatusCode.ServiceUnavailable, HttpStatusCode.GatewayTimeout];

    private readonly OpzioniWooCommerce _o = opzioni.Value;

    public bool Configurato => _o.Configurato;

    public async Task<JsonElement> LeggiAsync(string percorso, CancellationToken ct = default)
    {
        using var r = await InviaAsync(HttpMethod.Get, percorso, null, ritenta: true, ct);
        return await Json(r, ct);
    }

    public async Task<List<JsonElement>> TuttiAsync(string percorso, CancellationToken ct = default)
    {
        var tutti = new List<JsonElement>();
        for (var pagina = 1; ; pagina++)
        {
            using var r = await InviaAsync(HttpMethod.Get, $"{percorso}{(percorso.Contains('?') ? '&' : '?')}per_page=100&page={pagina}", null, true, ct);
            var dati = await Json(r, ct);
            if (dati.ValueKind == JsonValueKind.Array) tutti.AddRange(dati.EnumerateArray().Select(e => e.Clone()));
            var pagine = r.Headers.TryGetValues("X-WP-TotalPages", out var v) && int.TryParse(v.FirstOrDefault(), out var n) ? n : 1;
            if (pagina >= pagine) return tutti;
        }
    }

    public async Task<int> ContaAsync(string percorso, CancellationToken ct = default)
    {
        using var r = await InviaAsync(HttpMethod.Get, $"{percorso}{(percorso.Contains('?') ? '&' : '?')}per_page=1", null, true, ct);
        return r.Headers.TryGetValues("X-WP-Total", out var v) && int.TryParse(v.FirstOrDefault(), out var n) ? n : 0;
    }

    public async Task<JsonElement> ScriviAsync(HttpMethod metodo, string percorso, object corpo, CancellationToken ct = default)
    {
        using var r = await InviaAsync(metodo, percorso, corpo, ritenta: false, ct);
        return await Json(r, ct);
    }

    public async Task EliminaAsync(string percorso, CancellationToken ct = default)
    {
        try
        {
            using var _ = await InviaAsync(HttpMethod.Delete, $"{percorso}{(percorso.Contains('?') ? '&' : '?')}force=true", null, ritenta: false, ct);
        }
        catch (ErroreWooCommerce ex) when (ex.Stato == HttpStatusCode.NotFound) { }
    }

    private Task<HttpResponseMessage> InviaAsync(HttpMethod metodo, string percorso, object? corpo, bool ritenta, CancellationToken ct) =>
        limitatore.EseguiAsync(async () =>
        {
            if (!Configurato) throw new ErroreWooCommerce("WooCommerce non è configurato.");
            var tentativi = ritenta ? 3 : 1;
            for (var tentativo = 0; ; tentativo++)
            {
                using var richiesta = new HttpRequestMessage(metodo, $"{_o.Url!.TrimEnd('/')}/wp-json/wc/v3/{percorso.TrimStart('/')}");
                richiesta.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_o.ChiaveConsumatore}:{_o.SegretoConsumatore}")));
                richiesta.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                if (corpo is not null) richiesta.Content = JsonContent.Create(corpo);
                HttpResponseMessage risposta;
                try { risposta = await http.SendAsync(richiesta, ct); }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
                {
                    if (tentativo + 1 < tentativi) { await Task.Delay(500 * (tentativo + 1), ct); continue; }
                    throw new ErroreWooCommerce("WooCommerce non raggiungibile o tempo scaduto.", causa: ex);
                }
                if (risposta.IsSuccessStatusCode) return risposta;
                if (tentativo + 1 < tentativi && Temporanei.Contains(risposta.StatusCode))
                {
                    var attesa = risposta.Headers.RetryAfter?.Delta is { } d ? TimeSpan.FromMilliseconds(Math.Min(d.TotalMilliseconds, 10_000)) : TimeSpan.FromMilliseconds(500 * (tentativo + 1));
                    risposta.Dispose();
                    await Task.Delay(attesa, ct);
                    continue;
                }
                var dettaglio = await risposta.Content.ReadAsStringAsync(ct);
                var stato = risposta.StatusCode;
                risposta.Dispose();
                throw new ErroreWooCommerce($"WooCommerce {(int)stato}: {(dettaglio.Length > 500 ? dettaglio[..500] : dettaglio)}", stato) { Dettaglio = dettaglio };
            }
        }, ct);

    private static async Task<JsonElement> Json(HttpResponseMessage r, CancellationToken ct)
    {
        try { return (await r.Content.ReadFromJsonAsync<JsonElement>(ct)).Clone(); }
        catch (JsonException ex) { throw new ErroreWooCommerce("Risposta di WooCommerce non valida.", causa: ex); }
    }
}
