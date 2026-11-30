using System.Text.Json;
using System.Text.Json.Nodes;
using CP.Domain.Campagne;
using CP.Domain.Common;
using CP.Domain.Coupons;
using CP.Infrastructure.Persistence;
using CP.Infrastructure.WooCommerce;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CP.Web.Infrastruttura;

/// <summary>
/// Quali eventi di WooCommerce il portale salva. Senza il filtro del connettore PHP (<c>consulens_portal_filter_webhook</c>)
/// WooCommerce manda tutti gli ordini: si tengono solo quelli che riguardano il portale, gli altri si scartano all'arrivo
/// senza conservarne nulla (contengono i dati di clienti che col portale non hanno a che fare).
/// </summary>
public sealed class FiltroWebhookWoo(AppDbContext db, ServizioCampagne campagne)
{
    /// <summary>
    /// Un ordine si salva se il portale ha già la sua vendita, se ha un coupon partner, se porta l'attribuzione del connettore
    /// (finché c'è il plugin), se viene da un abbonamento (rinnovo) o se riguarda un codice di una campagna. I coupon dei codici delle campagne li crea il portale
    /// stesso: i loro eventi non servono. Gli altri eventi si salvano come prima.
    /// </summary>
    public async Task<bool> DaSalvareAsync(string argomento, JsonElement corpo, CancellationToken ct = default)
    {
        if (argomento.StartsWith("coupon.", StringComparison.Ordinal))
            return LetturaVendite.Testo(corpo, "code") is not { } codice || !CodiciCampagna.Valido(codice) || !codice.Trim().StartsWith("REV-", StringComparison.OrdinalIgnoreCase);
        if (!argomento.StartsWith("order.", StringComparison.Ordinal) || corpo.ValueKind != JsonValueKind.Object) return true;

        var id = LetturaVendite.Testo(corpo, "id");
        if (id is not null && await db.Vendite.AnyAsync(v => v.Piattaforma == Piattaforma.WooCommerce && v.IdEsterno == id, ct)) return true;
        if (corpo.TryGetProperty("consulens_subscription_attributions", out var a) && a.ValueKind == JsonValueKind.Array && a.GetArrayLength() > 0) return true;
        // Un rinnovo può contare per l'abbonamento (coupon del primo ordine o collegamento manuale) anche senza coupon: lo
        // decide l'elaborazione leggendo l'abbonamento, e se non conta il contenuto si svuota subito.
        if (AbbonamentiWoo.IdAbbonamenti(corpo).Any()) return true;
        // Arrivato dal link di tracciamento di un collaboratore: vale come il suo coupon.
        if (LinkTracciamento.SlugDaOrdine(corpo) is not null) return true;
        if (corpo.TryGetProperty("meta_data", out var meta) && meta.ValueKind == JsonValueKind.Array
            && meta.EnumerateArray().Any(m => LetturaVendite.Testo(m, "key") == "_consulens_coupon_code" && LetturaVendite.Testo(m, "value") is { Length: > 0 }))
            return true;
        var codici = CampagneNative.Codici(corpo).Select(c => c.ToUpperInvariant()).Distinct().ToList();
        if (codici.Count > 0 && await db.Coupon.AnyAsync(c => codici.Contains(c.Codice) && c.Affiliato, ct)) return true;
        return (await campagne.CodiciDellOrdineAsync(corpo, modifica: false, ct)).Count > 0;
    }
}

/// <summary>Un webhook del negozio per un argomento: quello che usa il portale e lo stato in cui si trova.</summary>
public sealed record WebhookNegozio(string Argomento, long? Id, string Stato, string? Indirizzo, bool IndirizzoGiusto, int Doppioni)
{
    public bool InOrdine => Id is not null && Stato == "active" && IndirizzoGiusto && Doppioni == 0;
}

/// <summary>
/// I webhook di WooCommerce verso il portale, creati e tenuti in ordine dal portale con le API (prima li creava il connettore
/// PHP, <c>consulens_portal_configure_webhooks</c>). Sono intestati all'utente della chiave API. Quelli già creati dal
/// connettore si riconoscono dal nome e si aggiornano invece di crearne altri.
/// </summary>
public sealed class WebhookWooCommerce(IClienteWooCommerce woo, IOptions<OpzioniWooCommerce> opzioni)
{
    public const string Prefisso = "Consulens Portal - ";
    public static readonly string[] Argomenti = ["order.created", "order.updated", "coupon.created", "coupon.updated", "coupon.deleted"];

    /// <summary>
    /// L'indirizzo a cui WooCommerce deve consegnare: <c>WooCommerce:IndirizzoWebhook</c>, altrimenti quello del portale come
    /// lo si sta usando. HTTPS, oppure HTTP solo per un portale sul computer stesso (negozio di prova).
    /// </summary>
    public string Indirizzo(string portale) =>
        (string.IsNullOrWhiteSpace(opzioni.Value.IndirizzoWebhook) ? $"{portale.TrimEnd('/')}/api/webhooks/woocommerce" : opzioni.Value.IndirizzoWebhook.Trim());

    public static bool IndirizzoValido(string indirizzo) =>
        Uri.TryCreate(indirizzo, UriKind.Absolute, out var u) && u.UserInfo.Length == 0 && u.Query.Length == 0 && u.Fragment.Length == 0
        && (u.Scheme == Uri.UriSchemeHttps || (u.Scheme == Uri.UriSchemeHttp && u.IsLoopback))
        && u.AbsolutePath.EndsWith("/api/webhooks/woocommerce", StringComparison.Ordinal);

    /// <summary>Lo stato dei webhook del portale nel negozio, un elemento per argomento.</summary>
    public async Task<IReadOnlyList<WebhookNegozio>> StatoAsync(string indirizzo, CancellationToken ct = default)
    {
        var nostri = await NostriAsync(indirizzo, ct);
        return Argomenti.Select(a =>
        {
            var w = nostri.GetValueOrDefault(a) ?? [];
            var primo = w.FirstOrDefault();
            return primo.ValueKind == JsonValueKind.Object
                ? new WebhookNegozio(a, Lungo(primo, "id"), Testo(primo, "status") ?? "", Testo(primo, "delivery_url"), Uguale(Testo(primo, "delivery_url"), indirizzo), w.Count - 1)
                : new WebhookNegozio(a, null, "mancante", null, false, 0);
        }).ToList();
    }

    /// <summary>
    /// Crea i webhook che mancano e riporta gli altri attivi, con l'indirizzo e il segreto del portale; i doppioni dello
    /// stesso argomento si mettono in pausa (in pausa non consegnano, ma restano nel negozio). Ripeterlo è sicuro.
    /// </summary>
    public async Task<(int Creati, int Aggiornati, int InPausa)> AllineaAsync(string indirizzo, CancellationToken ct = default)
    {
        if (!woo.Configurato) throw new DomainException("WooCommerce non è configurato.");
        var segreto = opzioni.Value.SegretoWebhook;
        if (string.IsNullOrWhiteSpace(segreto) || segreto.Length < 16) throw new DomainException("Imposta WooCommerce:SegretoWebhook (almeno 16 caratteri) prima di creare i webhook.");
        if (!IndirizzoValido(indirizzo)) throw new DomainException($"Indirizzo dei webhook non valido: {indirizzo}. Serve HTTPS (HTTP solo sul computer stesso) e il percorso /api/webhooks/woocommerce.");
        var nostri = await NostriAsync(indirizzo, ct);
        int creati = 0, aggiornati = 0, inPausa = 0;
        foreach (var argomento in Argomenti)
        {
            var w = nostri.GetValueOrDefault(argomento) ?? [];
            var dati = new JsonObject { ["name"] = Prefisso + argomento, ["status"] = "active", ["delivery_url"] = indirizzo, ["secret"] = segreto };
            if (w.Count == 0)
            {
                dati["topic"] = argomento;
                await woo.ScriviAsync(HttpMethod.Post, "webhooks", dati, ct);
                creati++;
                continue;
            }
            await woo.ScriviAsync(HttpMethod.Put, $"webhooks/{Lungo(w[0], "id")}", dati, ct);
            aggiornati++;
            foreach (var doppione in w.Skip(1).Where(x => Testo(x, "status") == "active"))
            {
                await woo.ScriviAsync(HttpMethod.Put, $"webhooks/{Lungo(doppione, "id")}", new JsonObject { ["status"] = "paused" }, ct);
                inPausa++;
            }
        }
        return (creati, aggiornati, inPausa);
    }

    /// <summary>
    /// I webhook del portale per argomento: chiamati "Consulens Portal - …" o che consegnano a <paramref name="indirizzo"/>.
    /// Prima quello che consegna già all'indirizzo giusto, poi gli attivi, poi il più vecchio.
    /// </summary>
    private async Task<Dictionary<string, List<JsonElement>>> NostriAsync(string indirizzo, CancellationToken ct) =>
        (await woo.TuttiAsync("webhooks?orderby=id&order=asc", ct))
            .Where(w => (Testo(w, "name") ?? "").StartsWith(Prefisso.TrimEnd(), StringComparison.Ordinal) || Uguale(Testo(w, "delivery_url"), indirizzo))
            .GroupBy(w => Testo(w, "topic") ?? "")
            .ToDictionary(g => g.Key, g => g.OrderByDescending(w => Uguale(Testo(w, "delivery_url"), indirizzo))
                .ThenByDescending(w => Testo(w, "status") == "active").ThenBy(w => Lungo(w, "id")).ToList());

    private static bool Uguale(string? a, string b) => string.Equals(a?.TrimEnd('/'), b.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    private static string? Testo(JsonElement e, string nome) => LetturaVendite.Testo(e, nome);

    private static long Lungo(JsonElement e, string nome) => CampagneNative.Lungo(e, nome);
}
