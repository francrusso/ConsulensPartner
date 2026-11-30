using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CP.Domain.Common;
using CP.Domain.Coupons;
using CP.Domain.Vendite;
using CP.Infrastructure.Persistence;
using CP.Infrastructure.WooCommerce;
using Microsoft.EntityFrameworkCore;

namespace CP.Web.Infrastruttura;

/// <summary>Cosa succederà collegando l'abbonamento: da controllare prima di confermare.</summary>
public sealed record AnteprimaAttribuzione(
    long AbbonamentoId, long PrimoOrdineId, string CodiceCoupon, string? Collaboratore, IReadOnlyList<string> Rete, OrigineCliente Origine,
    int Mesi, string StatoAbbonamento, bool SostituisceEsistente, string Revisione);

public sealed record EsitoAttribuzione(AnteprimaAttribuzione Anteprima, bool Salvata, string? Avviso);

/// <summary>
/// Attribuzione di un abbonamento WooCommerce (<c>subscription-attributions/route.ts</c>): il primo ordine e i rinnovi
/// vanno al proprietario del coupon del primo ordine, oppure ai collaboratori scelti a mano. In due passi: la verifica
/// mostra l'anteprima con una revisione, la conferma scrive il meta <c>_consulens_commission_attribution</c> sull'abbonamento
/// solo se nel frattempo non è cambiato nulla. Totali, coupon e pagamenti dell'abbonamento non si toccano.
/// </summary>
public sealed class ServizioAttribuzioni(AppDbContext db, IClienteWooCommerce woo, ServizioVendite vendite, RegistroAttivita registro)
{
    public const string MetaAttribuzione = "_consulens_commission_attribution";
    private static readonly SemaphoreSlim Una = new(1, 1);

    public async Task<EsitoAttribuzione> EseguiAsync(string? abbonamento, string? primoOrdine, AttribuzioneManuale? manuale, bool conferma,
        string? revisione, CancellationToken ct = default)
    {
        if (manuale is not null)
        {
            var ids = manuale.Rete.Prepend(manuale.PrincipaleId).ToList();
            if (await db.Collaboratori.CountAsync(c => ids.Contains(c.Id) && c.Attivo, ct) != ids.Count)
                throw new DomainException("Uno dei collaboratori selezionati non esiste o è sospeso.");
        }
        long abbonamentoId, primoOrdineId;
        try { abbonamentoId = LetturaVendite.IdWoo(abbonamento?.Trim()); primoOrdineId = LetturaVendite.IdWoo(primoOrdine?.Trim()); }
        catch (DomainException) { throw new DomainException("Inserisci numeri WooCommerce validi."); }
        if (!woo.Configurato) throw new DomainException("WooCommerce non è configurato.");
        if (!await Una.WaitAsync(0, ct)) throw new DomainException("Verifica già in corso. Riprova tra pochi secondi.");
        try
        {
            var sottoscrizione = await woo.LeggiAsync($"subscriptions/{abbonamentoId}", ct);
            var ordine = await woo.LeggiAsync($"orders/{primoOrdineId}", ct);
            var mesi = Mesi(sottoscrizione, ordine);
            var codici = LetturaVendite.Ordine(ordine).CodiciCoupon.Select(c => c.Trim().ToUpperInvariant()).ToList();
            var corrispondenti = codici.Count == 0 ? [] : await db.Coupon.AsNoTracking().Where(c => codici.Contains(c.Codice) && c.Affiliato).ToListAsync(ct);
            if (manuale is null && (corrispondenti.Count != 1 || corrispondenti[0].ProprietarioId is null))
                throw new DomainException("Nessun coupon univoco associato: scegli i collaboratori manualmente.");
            var coupon = corrispondenti.Count == 1 ? corrispondenti[0] : null;
            // A7: il tipo segnalazione viene dal coupon; un codice che il portale non conosce si riconosce dal prefisso.
            var codiceLead = codici.FirstOrDefault(c => corrispondenti.FirstOrDefault(x => x.Codice == c)?.Tipo == TipoCoupon.Segnalazione
                || (corrispondenti.All(x => x.Codice != c) && Coupon.TipoDaCodice(c, null) == TipoCoupon.Segnalazione));
            if (manuale is not null && codiceLead is not null) manuale = manuale with { Origine = OrigineCliente.Lead };
            var codice = codiceLead ?? coupon?.Codice ?? "";
            var principale = manuale?.PrincipaleId ?? coupon!.ProprietarioId!.Value;

            var precedente = MetaDi(sottoscrizione);
            var manualePrecedente = precedente is { } p && p.TryGetProperty("manualAttribution", out var mp) && mp.ValueKind == JsonValueKind.Object
                ? LetturaVendite.Manuale(mp) : null;
            if (manuale is not null && manualePrecedente is not null && !manualePrecedente.Uguale(manuale))
                throw new DomainException("Esiste già un collegamento manuale diverso. Verifica le commissioni storiche prima di sostituirlo.");
            if (manuale is null && precedente is { } prec && prec.ValueKind == JsonValueKind.Object && prec.EnumerateObject().Any()
                && (LetturaVendite.Testo(prec, "firstOrderId") != primoOrdineId.ToString()
                    || !string.Equals(LetturaVendite.Testo(prec, "couponCode"), codice, StringComparison.OrdinalIgnoreCase)
                    || manualePrecedente is not null || prec.TryGetProperty("manualAttribution", out _)))
                throw new DomainException("Questo abbonamento ha già un'attribuzione diversa: verifica prima il collegamento esistente.");
            if (manuale is not null && await db.Vendite.AsNoTracking().FirstOrDefaultAsync(v => v.Piattaforma == Piattaforma.WooCommerce && v.IdEsterno == primoOrdineId.ToString(), ct) is { } vendita)
            {
                var scelti = manuale.Rete.Prepend(manuale.PrincipaleId).ToList();
                var beneficiari = await db.Commissioni.AsNoTracking().Where(k => k.VenditaId == vendita.Id).Select(k => k.BeneficiarioId).ToListAsync(ct);
                if ((vendita.CollaboratoreId is { } c && c != principale) || beneficiari.Any(b => !scelti.Contains(b)))
                    throw new DomainException("Il primo ordine ha già un'attribuzione diversa. Occorre verificare lo storico prima di cambiare o rimuovere i suoi beneficiari.");
            }

            var nomi = await db.Collaboratori.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.Nome, ct);
            var rev = Revisione(precedente, principale, manuale, codice, abbonamentoId, primoOrdineId);
            var anteprima = new AnteprimaAttribuzione(abbonamentoId, primoOrdineId, codice, nomi.GetValueOrDefault(principale),
                manuale?.Rete.Select(id => nomi.GetValueOrDefault(id, "?")).ToList() ?? [],
                manuale?.Origine ?? (coupon?.Tipo == TipoCoupon.Segnalazione || codiceLead is not null ? OrigineCliente.Lead : OrigineCliente.Diretto),
                mesi, LetturaVendite.Testo(sottoscrizione, "status") ?? "", precedente is not null && !(manualePrecedente?.Uguale(manuale) ?? manuale is null), rev);
            if (!conferma) return new EsitoAttribuzione(anteprima, false, null);
            if (revisione != rev) throw new DomainException("Il collegamento è cambiato: esegui nuovamente la verifica.");

            var valore = new JsonObject { ["firstOrderId"] = primoOrdineId, ["couponCode"] = codice, ["version"] = manuale is null ? 1 : 2 };
            if (manuale is not null) valore["manualAttribution"] = JsonManuale(manuale);
            var salvata = await woo.ScriviAsync(HttpMethod.Put, $"subscriptions/{abbonamentoId}",
                new { meta_data = new[] { new { key = MetaAttribuzione, value = valore } } }, ct);
            var scritta = MetaDi(salvata);
            if (scritta is not { } s || LetturaVendite.Testo(s, "firstOrderId") != primoOrdineId.ToString() || LetturaVendite.Testo(s, "couponCode") != codice
                || (manuale is not null && !(s.TryGetProperty("manualAttribution", out var ms) && LetturaVendite.Manuale(ms).Uguale(manuale))))
                throw new DomainException("WooCommerce non ha salvato il collegamento come previsto: verifica l'abbonamento.");
            await registro.RegistraAsync("abbonamento.attribuzione_collegata", "abbonamento", abbonamentoId.ToString(),
                new { attribuzione = precedente?.GetRawText() }, anteprima);

            string? avviso = null;
            if (manuale is not null)
            {
                // Il primo ordine si registra subito con l'attribuzione e la decorrenza dell'abbonamento.
                try { await vendite.OrdineWooAsync(Arricchito(ordine, sottoscrizione, abbonamentoId, primoOrdineId, codice, manuale, mesi), ct); }
                catch (DomainException)
                {
                    avviso = "Collegamento salvato. Il primo ordine richiede una nuova sincronizzazione o la verifica delle regole del contratto.";
                }
            }
            return new EsitoAttribuzione(anteprima, true, avviso);
        }
        finally { Una.Release(); }
    }

    /// <summary><c>validateSubscriptionPair</c>: l'ordine è il primo dell'abbonamento, fatturazione mensile, trimestrale o annuale, stessi prodotti.</summary>
    internal static int Mesi(JsonElement sottoscrizione, JsonElement ordine)
    {
        if (LetturaVendite.Testo(sottoscrizione, "parent_id") != LetturaVendite.Testo(ordine, "id"))
            throw new DomainException("L'ordine indicato non è il primo ordine di questo abbonamento.");
        var intervallo = int.TryParse(LetturaVendite.Testo(sottoscrizione, "billing_interval"), out var i) ? i : 0;
        var mesi = LetturaVendite.Testo(sottoscrizione, "billing_period") switch { "year" => 12 * intervallo, "month" => intervallo, _ => 0 };
        if (mesi is not (1 or 3 or 12)) throw new DomainException("Fatturazione non supportata: richiesta mensile, trimestrale o annuale.");
        var righeOrdine = LetturaVendite.Ordine(ordine).Righe;
        var righe = sottoscrizione.TryGetProperty("line_items", out var l) && l.ValueKind == JsonValueKind.Array ? l.EnumerateArray().ToList() : [];
        if (righe.Count == 0 || righe.Any(r => !righeOrdine.Any(o => o.ProdottoId.ToString() == LetturaVendite.Testo(r, "product_id")
                                                                       && o.VarianteId.ToString() == (LetturaVendite.Testo(r, "variation_id") ?? "0"))))
            throw new DomainException("I prodotti dell'abbonamento non corrispondono al primo ordine.");
        return mesi;
    }

    private static JsonElement? MetaDi(JsonElement e)
    {
        if (!e.TryGetProperty("meta_data", out var meta) || meta.ValueKind != JsonValueKind.Array) return null;
        foreach (var m in meta.EnumerateArray())
            if (LetturaVendite.Testo(m, "key") == MetaAttribuzione && m.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Object) return v.Clone();
        return null;
    }

    private static JsonObject JsonManuale(AttribuzioneManuale m) => new()
    {
        ["primaryCollaboratorId"] = m.PrincipaleId.ToString(),
        ["networkCollaboratorIds"] = new JsonArray(m.Rete.Select(id => (JsonNode)JsonValue.Create(id.ToString())!).ToArray()),
        ["customerOrigin"] = m.Origine == OrigineCliente.Lead ? "lead" : "direct",
    };

    private static string Revisione(JsonElement? precedente, Guid principale, AttribuzioneManuale? manuale, string codice, long abbonamento, long primo)
    {
        var testo = JsonSerializer.Serialize(new { precedente = precedente?.GetRawText(), principale, manuale = manuale is null ? null : JsonManuale(manuale).ToJsonString(), codice, abbonamento, primo });
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(testo)));
    }

    private static JsonElement Arricchito(JsonElement ordine, JsonElement sottoscrizione, long abbonamento, long primo, string codice, AttribuzioneManuale manuale, int mesi)
    {
        var o = JsonNode.Parse(ordine.GetRawText())!.AsObject();
        var creato = (LetturaVendite.Testo(ordine, "date_created_gmt") ?? "").TrimEnd('Z') + "Z";
        o["consulens_subscription_attributions"] = new JsonArray(new JsonObject
        {
            ["subscriptionId"] = abbonamento, ["firstOrderId"] = primo, ["couponCode"] = codice, ["manualAttribution"] = JsonManuale(manuale),
        });
        var righe = sottoscrizione.TryGetProperty("line_items", out var l) && l.ValueKind == JsonValueKind.Array ? l.EnumerateArray() : Enumerable.Empty<JsonElement>();
        o["consulens_commission_periods"] = new JsonArray(righe.Select(r => (JsonNode)new JsonObject
        {
            ["productId"] = int.Parse(LetturaVendite.Testo(r, "product_id") ?? "0"), ["variationId"] = int.Parse(LetturaVendite.Testo(r, "variation_id") ?? "0"),
            ["months"] = mesi, ["startedAt"] = creato, ["periodAt"] = creato,
        }).ToArray());
        return JsonSerializer.SerializeToElement(o);
    }
}
