using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using CP.Domain.Coupons;
using CP.Infrastructure.Persistence;
using CP.Infrastructure.WooCommerce;
using Microsoft.EntityFrameworkCore;

namespace CP.Web.Infrastruttura;

/// <summary>
/// Senza il connettore PHP (fase 10c): le attribuzioni e le decorrenze degli abbonamenti che il connettore aggiungeva agli
/// ordini (<c>consulens_subscription_attributions</c> e <c>consulens_commission_periods</c>, <c>commission-period.php</c>)
/// le ricava il portale dalle API di WooCommerce Subscriptions, con le stesse regole. Un ordine che le ha già (connettore
/// attivo) resta com'è.
/// </summary>
public sealed class AbbonamentiWoo(AppDbContext db, IClienteWooCommerce woo)
{
    /// <summary>Gli ordini creati da un abbonamento (rinnovo, cambio di piano, nuova sottoscrizione) lo indicano in questi meta.</summary>
    internal static readonly string[] MetaAbbonamento = ["_subscription_renewal", "_subscription_switch", "_subscription_resubscribe"];
    private const string MetaAttribuzione = ServizioAttribuzioni.MetaAttribuzione;
    private const string MetaPeriodo = "_consulens_period_at";

    /// <summary>
    /// L'ordine con attribuzioni e decorrenze dei suoi abbonamenti. Gli abbonamenti si trovano dai meta dell'ordine e, se
    /// l'ordine può essere il primo di un abbonamento che conta (ha un coupon partner o il portale ne ha già la vendita), per
    /// ordine padre. Un ordine senza abbonamenti resta com'è.
    /// </summary>
    public async Task<JsonElement> ArricchisciAsync(JsonElement ordine, CancellationToken ct = default)
    {
        if (ordine.ValueKind != JsonValueKind.Object || !woo.Configurato
            || ordine.TryGetProperty("consulens_commission_periods", out _) || ordine.TryGetProperty("consulens_subscription_attributions", out _))
            return ordine;
        var id = CampagneNative.Lungo(ordine, "id");
        if (id <= 0) return ordine;

        var abbonamenti = new Dictionary<long, JsonElement>();
        foreach (var idAbbonamento in IdAbbonamenti(ordine))
        {
            try { abbonamenti[idAbbonamento] = await woo.LeggiAsync($"subscriptions/{idAbbonamento}", ct); }
            catch (ErroreWooCommerce ex) when (ex.Stato == HttpStatusCode.NotFound) { } // abbonamento eliminato
        }
        if (await PuoEssereIlPrimoAsync(ordine, id, ct))
            foreach (var s in await woo.TuttiAsync($"subscriptions?parent={id}&status=any", ct))
                if (CampagneNative.Lungo(s, "id") is > 0 and var idAbbonamento) abbonamenti.TryAdd(idAbbonamento, s);
        if (abbonamenti.Count == 0) return ordine;

        var attribuzioni = new JsonArray();
        var periodi = new JsonArray();
        foreach (var (idAbbonamento, abbonamento) in abbonamenti.OrderBy(a => a.Key))
        {
            var idPrimo = CampagneNative.Lungo(abbonamento, "parent_id");
            if (idPrimo <= 0) continue;
            JsonElement primo;
            if (idPrimo == id) primo = ordine;
            else
            {
                try { primo = await woo.LeggiAsync($"orders/{idPrimo}", ct); }
                catch (ErroreWooCommerce ex) when (ex.Stato == HttpStatusCode.NotFound) { continue; }
            }
            foreach (var a in await AttribuzioniAsync(idAbbonamento, idPrimo, abbonamento, primo, ct)) attribuzioni.Add(a);
            foreach (var p in Periodi(ordine, id, abbonamento, idPrimo, primo)) periodi.Add(p);
        }
        var o = JsonNode.Parse(ordine.GetRawText())!.AsObject();
        o["consulens_subscription_attributions"] = attribuzioni;
        o["consulens_commission_periods"] = periodi;
        return JsonSerializer.SerializeToElement(o);
    }

    internal static IEnumerable<long> IdAbbonamenti(JsonElement ordine) =>
        ordine.TryGetProperty("meta_data", out var meta) && meta.ValueKind == JsonValueKind.Array
            ? meta.EnumerateArray().Where(m => MetaAbbonamento.Contains(LetturaVendite.Testo(m, "key")))
                .Select(m => long.TryParse(LetturaVendite.Testo(m, "value"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
                .Where(n => n > 0).Distinct()
            : [];

    /// <summary>
    /// Cercare gli abbonamenti di cui l'ordine è il primo costa una chiamata: si fa solo se l'ordine può contare, cioè ha un
    /// coupon partner o il portale ne ha già la vendita (per esempio dopo un collegamento manuale).
    /// </summary>
    private async Task<bool> PuoEssereIlPrimoAsync(JsonElement ordine, long id, CancellationToken ct)
    {
        var codici = CampagneNative.Codici(ordine).Select(c => c.ToUpperInvariant()).Distinct().ToList();
        if (codici.Count > 0 && await db.Coupon.AnyAsync(c => codici.Contains(c.Codice) && c.Affiliato, ct)) return true;
        var idTesto = id.ToString(CultureInfo.InvariantCulture);
        return await db.Vendite.AnyAsync(v => v.Piattaforma == Piattaforma.WooCommerce && v.IdEsterno == idTesto, ct);
    }

    /// <summary>
    /// Come <c>consulens_portal_subscription_attributions</c>: il collegamento manuale salvato sull'abbonamento per quel primo
    /// ordine; altrimenti il coupon partner indicato dal collegamento o, senza collegamento, quelli del primo ordine.
    /// </summary>
    private async Task<List<JsonObject>> AttribuzioniAsync(long idAbbonamento, long idPrimo, JsonElement abbonamento, JsonElement primo, CancellationToken ct)
    {
        var legame = Meta(abbonamento, MetaAttribuzione) is { ValueKind: JsonValueKind.Object } l ? l : (JsonElement?)null;
        var perQuestoPrimo = legame is { } x && CampagneNative.Lungo(x, "firstOrderId") == idPrimo;
        if (perQuestoPrimo && CampagneNative.Lungo(legame!.Value, "version") == 2
            && legame.Value.TryGetProperty("manualAttribution", out var manuale) && manuale.ValueKind == JsonValueKind.Object
            && LetturaVendite.Testo(manuale, "primaryCollaboratorId") is { Length: > 0 })
            return [new JsonObject
            {
                ["subscriptionId"] = idAbbonamento, ["firstOrderId"] = idPrimo,
                ["couponCode"] = LetturaVendite.Testo(legame.Value, "couponCode") ?? "", ["manualAttribution"] = JsonNode.Parse(manuale.GetRawText()),
            }];
        var codici = (perQuestoPrimo ? [LetturaVendite.Testo(legame!.Value, "couponCode") ?? ""] : CampagneNative.Codici(primo))
            .Where(c => c.Length > 0).ToList();
        var maiuscoli = codici.Select(c => c.ToUpperInvariant()).ToList();
        var partner = maiuscoli.Count == 0 ? []
            : await db.Coupon.AsNoTracking().Where(c => maiuscoli.Contains(c.Codice) && c.Affiliato).Select(c => c.Codice).ToListAsync(ct);
        var attribuzioni = codici.Where(c => partner.Contains(c.ToUpperInvariant()))
            .Select(c => new JsonObject { ["subscriptionId"] = idAbbonamento, ["firstOrderId"] = idPrimo, ["couponCode"] = c }).ToList();
        // Un abbonamento nato dal link di tracciamento, senza coupon partner: i rinnovi vanno con il coupon del link.
        if (attribuzioni.Count == 0 && !perQuestoPrimo && LinkTracciamento.SlugDaOrdine(primo) is { } slug
            && await LinkTracciamento.CouponAsync(db, slug, ct) is { } delLink)
            attribuzioni.Add(new JsonObject { ["subscriptionId"] = idAbbonamento, ["firstOrderId"] = idPrimo, ["couponCode"] = delLink.Codice });
        return attribuzioni;
    }

    /// <summary>
    /// Come <c>consulens_portal_commission_periods</c>: una voce per prodotto dell'abbonamento, con la decorrenza (creazione
    /// del primo ordine) e il periodo pagato dall'ordine. Per il primo ordine il periodo è la decorrenza; per un rinnovo è la
    /// data in programma annotata sull'ordine (<c>_consulens_period_at</c>, prima dal connettore, ora dal plugin minimo).
    /// Se manca (rinnovi di prima di entrambi) la si ricava dal calendario dell'abbonamento: la scadenza (inizio + n periodi) più vicina alla creazione dell'ordine, che
    /// WooCommerce Subscriptions crea alla scadenza (o poco prima, se il cliente rinnova in anticipo). Solo fatturazione
    /// mensile, trimestrale o annuale, come il connettore.
    /// </summary>
    internal static IEnumerable<JsonObject> Periodi(JsonElement ordine, long id, JsonElement abbonamento, long idPrimo, JsonElement primo)
    {
        var intervallo = int.TryParse(LetturaVendite.Testo(abbonamento, "billing_interval"), out var i) ? i : 0;
        var mesi = LetturaVendite.Testo(abbonamento, "billing_period") switch { "year" => 12 * intervallo, "month" => intervallo, _ => 0 };
        if (mesi is not (1 or 3 or 12)) yield break;
        var inizio = Data(LetturaVendite.Testo(primo, "date_created_gmt"));
        var decorrenza = inizio is { } d ? Iso(d) : "";
        var periodo = idPrimo == id ? decorrenza
            : Meta(ordine, MetaPeriodo) is { ValueKind: JsonValueKind.String } m && m.GetString() is { Length: > 0 } annotato ? annotato
            : Scadenza(Data(LetturaVendite.Testo(abbonamento, "start_date_gmt")), Data(LetturaVendite.Testo(ordine, "date_created_gmt")), mesi) is { } s ? Iso(s)
            : "";
        if (!abbonamento.TryGetProperty("line_items", out var righe) || righe.ValueKind != JsonValueKind.Array) yield break;
        foreach (var r in righe.EnumerateArray())
            yield return new JsonObject
            {
                ["productId"] = CampagneNative.Lungo(r, "product_id"), ["variationId"] = CampagneNative.Lungo(r, "variation_id"),
                ["months"] = mesi, ["startedAt"] = decorrenza, ["periodAt"] = periodo,
            };
    }

    /// <summary>La scadenza del calendario (inizio + n periodi, n ≥ 1) più vicina alla creazione dell'ordine di rinnovo.</summary>
    internal static DateTime? Scadenza(DateTime? inizio, DateTime? creato, int mesi)
    {
        if (inizio is not { } a || creato is not { } c) return null;
        var periodi = Math.Max(1, (int)Math.Round((c - a).TotalDays / (mesi * 365.2425 / 12), MidpointRounding.AwayFromZero));
        return a.AddMonths(periodi * mesi);
    }

    private static JsonElement? Meta(JsonElement e, string chiave)
    {
        if (!e.TryGetProperty("meta_data", out var meta) || meta.ValueKind != JsonValueKind.Array) return null;
        foreach (var m in meta.EnumerateArray())
            if (LetturaVendite.Testo(m, "key") == chiave && m.TryGetProperty("value", out var v)) return v;
        return null;
    }

    /// <summary>Le date GMT di WooCommerce (senza fuso, o con Z) come UTC.</summary>
    private static DateTime? Data(string? t) =>
        !string.IsNullOrWhiteSpace(t) && DateTime.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d)
            ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : null;

    private static string Iso(DateTime d) => d.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
