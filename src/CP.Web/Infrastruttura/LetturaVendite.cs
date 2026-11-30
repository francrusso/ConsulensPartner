using System.Globalization;
using System.Text.Json;
using CP.Domain.Common;
using CP.Domain.Vendite;

namespace CP.Web.Infrastruttura;

/// <summary>Un ordine WooCommerce letto dal JSON delle API o del webhook (arricchito dal connettore del portale).</summary>
public sealed record OrdineWoo(
    long Id, string Stato, string Valuta, decimal Totale, decimal Sconti, string? Email, string? Nome, DateTime? PagatoIl, DateTime? CreatoIl,
    IReadOnlyList<string> CodiciCoupon, IReadOnlyList<RigaVendita> Righe, IReadOnlyList<PeriodoCommissione> Periodi,
    IReadOnlyList<AttribuzioneAbbonamento> Attribuzioni, bool MetaRinnovo)
{
    /// <summary>Somma dei totali di riga: dopo lo sconto, senza IVA, spedizione e commissioni (A3).</summary>
    public decimal BaseRighe => Righe.Sum(r => r.Totale);

    /// <summary>Rinnovo: meta <c>_subscription_renewal</c>, o un abbonamento il cui primo ordine è un altro.</summary>
    public bool Ricorrente => MetaRinnovo || Attribuzioni.Any(a => a.PrimoOrdineId != Id);

    /// <summary>Codici del coupon nelle righe e quelli ereditati dall'abbonamento, maiuscoli e senza doppioni (<c>wooAttributionCodes</c>).</summary>
    public IReadOnlyList<string> CodiciAttribuzione =>
        CodiciCoupon.Concat(Attribuzioni.Select(a => a.CodiceCoupon ?? "")).Select(c => c.Trim().ToUpperInvariant()).Where(c => c.Length > 0).Distinct().ToList();

    /// <summary>L'attribuzione manuale dell'ordine: al più una, e solo se l'ordine ha un solo abbonamento.</summary>
    public AttribuzioneAbbonamento? AttribuzioneManuale
    {
        get
        {
            var manuali = Attribuzioni.Where(a => a.Manuale is not null).ToList();
            if (manuali.Count == 0) return null;
            if (manuali.Count != 1 || Attribuzioni.Count != 1) throw new DomainException("Più attribuzioni nello stesso ordine: verifica necessaria.");
            return manuali[0];
        }
    }
}

/// <summary>Lettura dei dati delle vendite dal JSON di WooCommerce e Stripe, con i controlli del vecchio portale.</summary>
public static class LetturaVendite
{
    public static OrdineWoo Ordine(JsonElement o)
    {
        var id = IdWoo(Valore(o, "id"));
        var billing = o.TryGetProperty("billing", out var b) && b.ValueKind == JsonValueKind.Object ? b : default;
        var nome = billing.ValueKind == JsonValueKind.Object ? $"{Testo(billing, "first_name")} {Testo(billing, "last_name")}".Trim() : "";
        var codici = Elenco(o, "coupon_lines").Select(c => Testo(c, "code") ?? "").Where(c => c.Trim().Length > 0).ToList();
        var righe = Elenco(o, "line_items").Select(r => new RigaVendita(Intero(r, "product_id"), Intero(r, "variation_id"),
            Testo(r, "name") ?? "", Math.Max(1, Intero(r, "quantity")), Decimale(r, "total"))).ToList();
        var periodi = Elenco(o, "consulens_commission_periods").Select(p => new PeriodoCommissione(Intero(p, "productId"), Intero(p, "variationId"),
            Intero(p, "months"), Testo(p, "startedAt") ?? "", Testo(p, "periodAt") ?? "")).ToList();
        var attribuzioni = Elenco(o, "consulens_subscription_attributions").Select(Attribuzione).ToList();
        var rinnovo = Elenco(o, "meta_data").Any(m => Testo(m, "key") == "_subscription_renewal" && Vero(m.TryGetProperty("value", out var v) ? v : default));
        return new OrdineWoo(id, Testo(o, "status") ?? "", (Testo(o, "currency") ?? "EUR").ToUpperInvariant(), Decimale(o, "total"), Decimale(o, "discount_total"),
            billing.ValueKind == JsonValueKind.Object ? Testo(billing, "email") : null, nome.Length > 0 ? nome : null,
            DataGmt(Testo(o, "date_paid_gmt")), DataGmt(Testo(o, "date_created_gmt")), codici, righe, periodi, attribuzioni, rinnovo);
    }

    private static AttribuzioneAbbonamento Attribuzione(JsonElement a)
    {
        var abbonamento = IdWoo(Valore(a, "subscriptionId"));
        var primo = IdWoo(Valore(a, "firstOrderId"));
        var codice = Testo(a, "couponCode");
        AttribuzioneManuale? manuale = null;
        if (a.TryGetProperty("manualAttribution", out var m) && m.ValueKind == JsonValueKind.Object) manuale = Manuale(m);
        else if (string.IsNullOrWhiteSpace(codice) || codice.Length > 120) throw new DomainException("Attribuzione abbonamento non valida.");
        return new AttribuzioneAbbonamento(abbonamento, primo, codice, manuale);
    }

    /// <summary><c>parseManualAttribution</c>: principale e rete come UUID, al massimo 30, origine "lead" o "direct".</summary>
    public static AttribuzioneManuale Manuale(JsonElement m)
    {
        const string errore = "Seleziona collaboratore principale e tipo di retrocessione validi.";
        if (!Guid.TryParse(Testo(m, "primaryCollaboratorId"), out var principale)) throw new DomainException(errore);
        if (!m.TryGetProperty("networkCollaboratorIds", out var rete) || rete.ValueKind != JsonValueKind.Array || rete.GetArrayLength() > AttribuzioneManuale.MassimoRete)
            throw new DomainException(errore);
        var ids = new List<Guid>();
        foreach (var r in rete.EnumerateArray())
            ids.Add(r.ValueKind == JsonValueKind.String && Guid.TryParse(r.GetString(), out var g) ? g : throw new DomainException(errore));
        var origine = Testo(m, "customerOrigin") switch { "lead" => OrigineCliente.Lead, "direct" => OrigineCliente.Diretto, _ => throw new DomainException(errore) };
        return AttribuzioneManuale.Crea(principale, ids, origine);
    }

    /// <summary>Un numero WooCommerce positivo (niente percorsi, decimali o notazione esponenziale).</summary>
    public static long IdWoo(string? valore) =>
        valore is { Length: > 0 and <= 15 } v && v[0] != '0' && v.All(char.IsAsciiDigit) ? long.Parse(v, CultureInfo.InvariantCulture)
            : throw new DomainException("Numero WooCommerce non valido.");

    /// <summary>Il codice promozionale usato: id e, se espanso, il testo del codice.</summary>
    public static (string? Id, string? Codice) CodicePromozionale(JsonElement e)
    {
        foreach (var nome in new[] { "discounts", "discount" })
        {
            if (!e.TryGetProperty(nome, out var d)) continue;
            IEnumerable<JsonElement> sconti = d.ValueKind switch { JsonValueKind.Array => d.EnumerateArray(), JsonValueKind.Object => [d], _ => [] };
            foreach (var s in sconti)
            {
                if (s.ValueKind != JsonValueKind.Object || !s.TryGetProperty("promotion_code", out var p)) continue;
                if (p.ValueKind == JsonValueKind.String) return (p.GetString(), null);
                if (p.ValueKind == JsonValueKind.Object) return (Testo(p, "id"), Testo(p, "code"));
            }
        }
        return (null, null);
    }

    /// <summary>L'id di un campo espandibile di Stripe (testo o oggetto con <c>id</c>).</summary>
    public static string? IdEspandibile(JsonElement e, string nome) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(nome, out var v)
            ? v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.Object => Testo(v, "id"), _ => null }
            : null;

    /// <summary>L'abbonamento di una fattura: campo diretto (API vecchie) o <c>parent.subscription_details</c>.</summary>
    public static string? AbbonamentoFattura(JsonElement f) =>
        IdEspandibile(f, "subscription")
        ?? (f.TryGetProperty("parent", out var p) && p.ValueKind == JsonValueKind.Object && p.TryGetProperty("subscription_details", out var d)
            ? IdEspandibile(d, "subscription") : null);

    public static decimal Centesimi(JsonElement e, string nome) => Lungo(e, nome) / 100m;

    public static long Lungo(JsonElement e, string nome) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(nome, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    public static DateTime? DaUnix(long secondi) => secondi > 0 ? DateTimeOffset.FromUnixTimeSeconds(secondi).UtcDateTime : null;

    public static string? Testo(JsonElement e, string nome) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(nome, out var v)
            ? v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.Number => v.GetRawText(), _ => null }
            : null;

    private static string? Valore(JsonElement e, string nome) => Testo(e, nome);

    private static IEnumerable<JsonElement> Elenco(JsonElement e, string nome) =>
        e.TryGetProperty(nome, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];

    private static int Intero(JsonElement e, string nome) =>
        int.TryParse(Testo(e, nome), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private static decimal Decimale(JsonElement e, string nome) =>
        decimal.TryParse(Testo(e, nome), NumberStyles.Number, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private static bool Vero(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.String => v.GetString() is { Length: > 0 } s && s != "0",
        JsonValueKind.Number => v.GetRawText() != "0",
        JsonValueKind.Object or JsonValueKind.Array => true,
        _ => false,
    };

    /// <summary>Date GMT di WooCommerce, senza fuso: sono UTC.</summary>
    private static DateTime? DataGmt(string? t) =>
        string.IsNullOrWhiteSpace(t) ? null
            : DateTime.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d) ? d : null;
}
