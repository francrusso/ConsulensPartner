using System.Globalization;
using System.Text.Json;
using CP.Domain.Collaboratori;
using CP.Domain.Common;
using CP.Domain.Coupons;
using CP.Infrastructure.Pagamenti;
using CP.Infrastructure.Persistence;
using CP.Infrastructure.WooCommerce;
using Microsoft.EntityFrameworkCore;

namespace CP.Web.Infrastruttura;

public enum EsitoOperazione { Sincronizzato, Disattivato, Eliminato, Errore }

/// <summary>Come è andata un'operazione su una piattaforma.</summary>
public sealed record EsitoPiattaforma(Piattaforma Piattaforma, EsitoOperazione Esito, string? Errore = null)
{
    public string Testo => Esito switch
    {
        EsitoOperazione.Sincronizzato => $"{Piattaforma.Nome()}: aggiornato",
        EsitoOperazione.Disattivato => $"{Piattaforma.Nome()}: disattivato",
        EsitoOperazione.Eliminato => $"{Piattaforma.Nome()}: eliminato",
        _ => $"{Piattaforma.Nome()}: {Errore}",
    };
}

/// <summary>
/// Coupon partner, con le regole di <c>app/api/admin/coupons/route.ts</c> del vecchio portale: il coupon si salva nel portale,
/// poi si pubblica su ogni piattaforma scelta. Un errore di una piattaforma non annulla il salvataggio: resta sul collegamento
/// (con il messaggio) e il prossimo salvataggio riprova. Le piattaforme tolte vengono disattivate.
/// </summary>
public sealed class ServizioCoupon(AppDbContext db, IClienteWooCommerce woo, IClienteStripe stripe, RegistroAttivita registro,
    TimeProvider orologio, ServizioVendite vendite, ILogger<ServizioCoupon> logger)
{
    private DateTime Adesso => orologio.GetUtcNow().UtcDateTime;

    /// <summary>Crea (<paramref name="coupon"/> null) o aggiorna un coupon e lo pubblica sulle piattaforme scelte.</summary>
    public async Task<(Coupon Coupon, IReadOnlyList<EsitoPiattaforma> Esiti)> SalvaAsync(Coupon? coupon, Guid proprietarioId, DatiCoupon dati,
        CancellationToken ct = default)
    {
        var proprietario = await db.Collaboratori.FirstOrDefaultAsync(c => c.Id == proprietarioId, ct)
            ?? throw new DomainException("Collaboratore non trovato.");
        var associati = dati.Associati.Append(proprietarioId).Distinct().ToList();
        var stati = await db.Collaboratori.Where(c => associati.Contains(c.Id)).Select(c => new { c.Id, c.Attivo }).ToListAsync(ct);
        if (stati.Count != associati.Count) throw new DomainException("Uno dei collaboratori associati non esiste.");
        var beneficiari = dati.Beneficiari == BeneficiariCoupon.TuttiGliAssociati ? associati : dati.BeneficiariScelti;
        if (stati.Any(s => beneficiari.Contains(s.Id) && !s.Attivo))
            throw new DomainException("I collaboratori che ricevono retrocessioni devono essere attivi.");
        var codice = Coupon.NormalizzaCodice(dati.Codice);
        var id = coupon?.Id ?? Guid.Empty;
        if (await db.Coupon.AnyAsync(c => c.Codice == codice && c.Id != id, ct)) throw new DomainException($"Il coupon {codice} esiste già nel portale.");

        var prima = coupon is null ? null : Fotografia(coupon);
        var nuovo = coupon is null;
        if (coupon is null) db.Coupon.Add(coupon = new Coupon(dati, proprietario, Adesso));
        else coupon.Aggiorna(dati, proprietario, Adesso);
        // Un solo coupon di segnalazione predefinito per collaboratore (A7).
        if (coupon.PredefinitoPerLead)
            foreach (var altro in await db.Coupon.Where(c => c.Id != coupon.Id && c.ProprietarioId == proprietario.Id && c.PredefinitoPerLead).ToListAsync(ct))
                altro.TogliPredefinitoPerLead(Adesso);
        foreach (var p in dati.Piattaforme) coupon.Collegamento(p);
        registro.Aggiungi(nuovo ? "coupon.creato" : "coupon.modificato", "coupon", coupon.Id.ToString(), prima, Fotografia(coupon));
        await db.SaveChangesAsync(ct);

        var esiti = new List<EsitoPiattaforma>();
        foreach (var p in dati.Piattaforme.Distinct()) esiti.Add(await PubblicaAsync(coupon, proprietario, p, ct));
        foreach (var tolto in coupon.Collegamenti.Where(c => !dati.Piattaforme.Contains(c.Piattaforma)).ToList())
        {
            var esito = await DisattivaSuAsync(tolto, ct);
            if (esito.Esito != EsitoOperazione.Errore) coupon.TogliCollegamento(tolto.Piattaforma);
            esiti.Add(esito);
        }
        await db.SaveChangesAsync(ct);
        // Proprietario, associati o beneficiari possono essere cambiati: le commissioni in attesa delle sue vendite si rifanno.
        await vendite.RicalcolaCouponAsync(coupon.Id, ct: ct);
        return (coupon, esiti);
    }

    /// <summary>
    /// Riscrive su WooCommerce tutti i coupon partner del portale già presenti nel negozio (con proprietario), prima di
    /// spegnere connettore e CCM (<c>docs/cambio-senza-php.md</c>): da quel momento WooCommerce applica solo i campi nativi,
    /// che devono rispecchiare il portale. I coupon disattivati restano scaduti. Ripeterlo è sicuro; Stripe non si tocca.
    /// </summary>
    public async Task<(int Pubblicati, int Disattivati, List<string> Errori)> RipubblicaWooCommerceAsync(CancellationToken ct = default)
    {
        var elenco = (await db.Coupon.Where(c => c.ProprietarioId != null).OrderBy(c => c.Codice).ToListAsync(ct))
            .Where(c => c.Collegamenti.Any(l => l.Piattaforma == Piattaforma.WooCommerce && l.IdEsterno != null)).ToList();
        var idProprietari = elenco.Select(c => c.ProprietarioId!.Value).Distinct().ToList();
        var proprietari = await db.Collaboratori.Where(c => idProprietari.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);
        int pubblicati = 0, disattivati = 0;
        var errori = new List<string>();
        foreach (var coupon in elenco)
        {
            var esito = coupon.Attivo
                ? await PubblicaAsync(coupon, proprietari[coupon.ProprietarioId!.Value], Piattaforma.WooCommerce, ct)
                : await DisattivaSuAsync(coupon.Collegamento(Piattaforma.WooCommerce), ct);
            if (esito.Esito == EsitoOperazione.Errore) errori.Add($"{coupon.Codice}: {esito.Errore}");
            else if (coupon.Attivo) pubblicati++;
            else disattivati++;
            await db.SaveChangesAsync(ct);
        }
        registro.Aggiungi("coupon.ripubblicati", "coupon", "woocommerce", dopo: new { pubblicati, disattivati, errori = errori.Count });
        await db.SaveChangesAsync(ct);
        return (pubblicati, disattivati, errori);
    }

    /// <summary>Impedisce nuovi utilizzi: su WooCommerce il coupon scade ieri, su Stripe il codice promozionale si disattiva.</summary>
    public async Task<IReadOnlyList<EsitoPiattaforma>> DisattivaAsync(Coupon coupon, CancellationToken ct = default)
    {
        var prima = Fotografia(coupon);
        var esiti = new List<EsitoPiattaforma>();
        foreach (var c in coupon.Collegamenti) esiti.Add(await DisattivaSuAsync(c, ct));
        coupon.Disattiva(Adesso);
        registro.Aggiungi("coupon.disattivato", "coupon", coupon.Id.ToString(), prima, Fotografia(coupon));
        await db.SaveChangesAsync(ct);
        return esiti;
    }

    /// <summary>
    /// Eliminazione definitiva, solo per un coupon senza storico (lead, vendite, utilizzi registrati sulle piattaforme). Su
    /// WooCommerce il coupon si elimina, su Stripe il codice si disattiva (Stripe non elimina i codici usati). Se una
    /// piattaforma non risponde, il coupon resta nel portale per riprovare.
    /// </summary>
    public async Task<IReadOnlyList<EsitoPiattaforma>> EliminaAsync(Coupon coupon, CancellationToken ct = default)
    {
        var lead = await db.Segnalazioni.CountAsync(s => s.CouponId == coupon.Id, ct);
        var conVendite = await db.Vendite.CountAsync(v => v.CouponId == coupon.Id, ct);
        var esterni = coupon.UtilizziEsterni;
        if (conVendite > 0 || lead > 0 || esterni > 0)
            throw new DomainException($"Il coupon non può essere eliminato perché ha uno storico collegato ({conVendite} vendite, {lead} lead"
                + $"{(esterni > 0 ? $", {esterni} utilizzi esterni" : "")}). Puoi disattivarlo per impedirne nuovi utilizzi.");

        var esiti = new List<EsitoPiattaforma>();
        foreach (var c in coupon.Collegamenti)
        {
            try
            {
                if (c.Piattaforma == Piattaforma.WooCommerce)
                {
                    if (c.IdEsterno is { } idWoo) await woo.EliminaAsync($"coupons/{idWoo}", ct);
                    esiti.Add(new EsitoPiattaforma(c.Piattaforma, EsitoOperazione.Eliminato));
                }
                else
                {
                    if (c.IdCodicePromozionale is { } idStripe) await stripe.DisattivaPromozioneAsync(idStripe, ct);
                    esiti.Add(new EsitoPiattaforma(c.Piattaforma, EsitoOperazione.Disattivato));
                }
            }
            catch (Exception ex) when (ex is ErroreWooCommerce or ErroreStripe)
            {
                c.InErrore(ex.Message);
                esiti.Add(new EsitoPiattaforma(c.Piattaforma, EsitoOperazione.Errore, ex.Message));
            }
        }
        if (esiti.Any(e => e.Esito == EsitoOperazione.Errore))
        {
            await db.SaveChangesAsync(ct);
            throw new DomainException("Eliminazione non completata: almeno una piattaforma non ha risposto correttamente. "
                + "Il coupon è rimasto nel portale per riprovare. " + string.Join("; ", esiti.Where(e => e.Esito == EsitoOperazione.Errore).Select(e => e.Testo)));
        }
        registro.Aggiungi("coupon.eliminato", "coupon", coupon.Id.ToString(), Fotografia(coupon));
        db.Coupon.Remove(coupon);
        await db.SaveChangesAsync(ct);
        return esiti;
    }

    private async Task<EsitoPiattaforma> PubblicaAsync(Coupon coupon, Collaboratore proprietario, Piattaforma piattaforma, CancellationToken ct)
    {
        var c = coupon.Collegamento(piattaforma);
        try
        {
            if (piattaforma == Piattaforma.WooCommerce)
            {
                var corpo = CorpoWooCommerce(coupon, proprietario);
                if (c.IdEsterno is null) corpo["code"] = coupon.Codice;
                var risposta = c.IdEsterno is { } idWoo
                    ? await woo.ScriviAsync(HttpMethod.Put, $"coupons/{idWoo}", corpo, ct)
                    : await woo.ScriviAsync(HttpMethod.Post, "coupons", corpo, ct);
                c.Sincronizzato(Testo(risposta, "id") ?? c.IdEsterno ?? "", null, risposta.GetRawText(), Intero(risposta, "usage_count"), Adesso);
            }
            else
            {
                var promozione = PromozioneStripe(coupon, proprietario);
                var esito = c.IdCodicePromozionale is { } vecchio
                    ? await stripe.SostituisciPromozioneAsync(vecchio, promozione, ct)
                    : await stripe.CreaPromozioneAsync(promozione, ct);
                c.Sincronizzato(esito.IdCoupon, esito.IdCodicePromozionale, esito.CodicePromozionale.ToJson(),
                    (int)esito.CodicePromozionale.TimesRedeemed, Adesso);
            }
            return new EsitoPiattaforma(piattaforma, EsitoOperazione.Sincronizzato);
        }
        catch (Exception ex) when (ex is ErroreWooCommerce or ErroreStripe)
        {
            logger.LogWarning("Coupon {Codice} non pubblicato su {Piattaforma}: {Errore}", coupon.Codice, piattaforma, ex.Message);
            c.InErrore(ex.Message);
            return new EsitoPiattaforma(piattaforma, EsitoOperazione.Errore, ex.Message);
        }
    }

    private async Task<EsitoPiattaforma> DisattivaSuAsync(CollegamentoPiattaforma c, CancellationToken ct)
    {
        try
        {
            if (c.Piattaforma == Piattaforma.WooCommerce && c.IdEsterno is { } idWoo)
            {
                var ieri = Adesso.AddDays(-1).ToString("yyyy-MM-ddTHH:mm:ss'Z'", CultureInfo.InvariantCulture);
                var risposta = await woo.ScriviAsync(HttpMethod.Put, $"coupons/{idWoo}", new Dictionary<string, object?> { ["date_expires"] = ieri }, ct);
                c.Sincronizzato(idWoo, null, risposta.GetRawText(), Intero(risposta, "usage_count"), Adesso);
            }
            else if (c.Piattaforma == Piattaforma.Stripe && c.IdCodicePromozionale is { } idStripe)
            {
                await stripe.DisattivaPromozioneAsync(idStripe, ct);
                c.Sincronizzato(c.IdEsterno ?? "", idStripe, c.Fotografia, c.UtilizziEsterni, Adesso);
            }
            return new EsitoPiattaforma(c.Piattaforma, EsitoOperazione.Disattivato);
        }
        catch (Exception ex) when (ex is ErroreWooCommerce or ErroreStripe)
        {
            c.InErrore(ex.Message);
            return new EsitoPiattaforma(c.Piattaforma, EsitoOperazione.Errore, ex.Message);
        }
    }

    /// <summary>
    /// Il coupon per WooCommerce: i campi standard più la policy che legge il connettore (<c>_consulens_*</c>) e i meta del vecchio
    /// plugin CCM (<c>_ccm_*</c>), finché il negozio lo usa. Con gli sconti per prodotto l'importo standard è il più alto.
    /// </summary>
    internal static Dictionary<string, object?> CorpoWooCommerce(Coupon c, Collaboratore proprietario)
    {
        var rinnovi = c.Durata == DurataSconto.AncheRinnovi;
        var globale = c.Modo == ModoSconto.Unico && c.TipoSconto == TipoSconto.Percentuale;
        var prodotti = c.ScontiProdotto.ToDictionary(p => p.Key.ToString(CultureInfo.InvariantCulture), p => p.Value);
        var prodottiRinnovi = c.ScontiProdottoRinnovi.ToDictionary(p => p.Key.ToString(CultureInfo.InvariantCulture), p => p.Value);
        var importo = c.Modo == ModoSconto.PerProdotto ? c.ScontiProdotto.Values.DefaultIfEmpty(0).Max() : c.Sconto;
        object Meta(string chiave, object? valore) => new { key = chiave, value = valore };
        return new Dictionary<string, object?>
        {
            ["discount_type"] = c.TipoSconto == TipoSconto.Percentuale ? "percent" : "fixed_cart",
            ["amount"] = importo.ToString("0.00", CultureInfo.InvariantCulture),
            ["description"] = $"Coupon partner {proprietario.Nome}",
            // Testo vuoto, non null: con null WooCommerce lascerebbe la scadenza di prima (per esempio quella di un coupon disattivato).
            ["date_expires"] = CampagneNative.Scadenza(c.ValidoFino),
            ["usage_limit"] = c.UtilizziMassimi,
            ["product_ids"] = c.ProdottiInclusi,
            ["excluded_product_ids"] = c.ProdottiEsclusi,
            ["individual_use"] = false,
            ["meta_data"] = new[]
            {
                Meta("_consulens_coupon_policy", c.Politica()),
                Meta("_consulens_managed_by", "portal"),
                Meta("_consulens_coupon_id", c.Id.ToString()),
                Meta("_consulens_schema_version", 1),
                Meta("_ccm_collaborator_user_id", proprietario.IdUtenteWordPress?.ToString(CultureInfo.InvariantCulture) ?? ""),
                Meta("_ccm_coupon_kind", c.TipoAffiliato),
                Meta("_ccm_coupon_type", TipoVecchioPortale(c.Tipo)),
                Meta("_ccm_is_active", "1"),
                Meta("_ccm_default_discount_percent", globale ? c.Sconto : 0),
                Meta("_ccm_product_discount_percents", prodotti),
                Meta("_ccm_initial_discount_percent", globale ? c.Sconto : 0),
                Meta("_ccm_initial_product_discount_percents", prodotti),
                Meta("_ccm_discount_phase", rinnovi ? "first_year_then_renewal" : "first_payment"),
                Meta("_ccm_renewal_start_after_months", rinnovi ? 12 : 0),
                Meta("_ccm_keep_on_renewals", rinnovi ? "1" : "0"),
                Meta("_ccm_recurring_discount_percent", rinnovi && globale ? c.ScontoRinnovi : 0),
                Meta("_ccm_recurring_product_discount_percents", rinnovi ? prodottiRinnovi : new Dictionary<string, decimal>()),
                Meta("_ccm_renewal_discount_percent", rinnovi && globale ? c.ScontoRinnovi : 0),
                Meta("_ccm_renewal_product_discount_percents", rinnovi ? prodottiRinnovi : new Dictionary<string, decimal>()),
            },
        };
    }

    /// <summary>Il codice promozionale Stripe: un solo sconto; ripetuto per 12 mesi solo se vale anche dopo il primo anno (A5).</summary>
    internal static PromozioneStripe PromozioneStripe(Coupon c, Collaboratore proprietario)
    {
        var rinnovi = c.Durata == DurataSconto.AncheRinnovi;
        var metadata = new Dictionary<string, string>
        {
            ["consulens_coupon_id"] = c.Id.ToString(),
            ["consulens_affiliate"] = "1",
            ["collaborator_id"] = proprietario.Id.ToString(),
            ["affiliate_kind"] = c.TipoAffiliato ?? Coupon.PrefissoTipo(proprietario.Tipo),
            ["coupon_type"] = TipoVecchioPortale(c.Tipo),
            ["initial_discount_amount"] = c.Sconto.ToString(CultureInfo.InvariantCulture),
            ["renewal_discount_amount"] = c.ScontoRinnovi.ToString(CultureInfo.InvariantCulture),
            ["renewal_start_after_months"] = rinnovi ? "12" : "0",
            ["renewal_discount_type"] = c.TipoSconto == TipoSconto.Percentuale ? "percent" : "fixed",
        };
        if (proprietario.IdUtenteWordPress is { } wp) metadata["wordpress_user_id"] = wp.ToString(CultureInfo.InvariantCulture);
        return new PromozioneStripe(c.Codice, c.TipoSconto == TipoSconto.Percentuale, c.Sconto, c.Valuta, rinnovi, rinnovi ? 12 : null,
            c.ValidoFino, c.UtilizziMassimi, c.ProdottiStripe, metadata);
    }

    /// <summary>Il tipo come lo scrive il vecchio portale nei meta (<c>direct</c> o <c>lead</c>).</summary>
    internal static string TipoVecchioPortale(TipoCoupon t) => t == TipoCoupon.Segnalazione ? "lead" : "direct";

    private static object Fotografia(Coupon c) => new
    {
        c.Codice, c.ProprietarioId, tipo = c.Tipo.ToString(), c.PredefinitoPerLead, tipoSconto = c.TipoSconto.ToString(), modo = c.Modo.ToString(),
        c.Sconto, c.ScontoRinnovi, c.Valuta, c.ScontiProdotto, c.ScontiProdottoRinnovi, c.ProdottiInclusi, c.ProdottiEsclusi, c.ProdottiStripe,
        durata = c.Durata.ToString(), beneficiari = c.Beneficiari.ToString(), c.UtilizziMassimi, c.ValidoFino, c.Attivo,
        associati = c.Associati.Select(a => new { a.CollaboratoreId, a.RiceveCommissione }),
        piattaforme = c.Collegamenti.Select(x => x.Piattaforma.ToString()),
    };

    internal static string? Testo(JsonElement e, string nome) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(nome, out var v)
            ? v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.Number => v.GetRawText(), _ => null }
            : null;

    internal static int Intero(JsonElement e, string nome) =>
        int.TryParse(Testo(e, nome), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
}
