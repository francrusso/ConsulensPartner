using System.Globalization;
using System.Text.Json;
using CP.Domain.Collaboratori;
using CP.Domain.Common;
using CP.Domain.Coupons;
using CP.Infrastructure.Pagamenti;
using CP.Infrastructure.Persistence;
using CP.Infrastructure.WooCommerce;
using Microsoft.EntityFrameworkCore;
using Stripe;
using Coupon = CP.Domain.Coupons.Coupon;

namespace CP.Web.Infrastruttura;

public enum AmbitoSincronizzazione { Tutto, Coupon, Collaboratori, Vendite }

public sealed class RisultatoPiattaforma
{
    public int Importati { get; set; }
    public int Aggiornati { get; set; }
    public List<string> Errori { get; } = [];
}

public sealed class RisultatoCoupon
{
    public RisultatoPiattaforma WooCommerce { get; } = new();
    public RisultatoPiattaforma Stripe { get; } = new();
}

public sealed class RisultatoCollaboratori
{
    public int Creati { get; set; }
    public int Collegati { get; set; }
    public int CouponAssegnati { get; set; }
    public List<string> Errori { get; } = [];
}

public sealed record RisultatoSincronizzazione(RisultatoCoupon? Coupon, RisultatoCollaboratori? Collaboratori,
    (RisultatoVendite WooCommerce, RisultatoVendite Stripe)? Vendite = null);

/// <summary>Una sola sincronizzazione alla volta, come nel vecchio portale (le due insieme si pesterebbero i piedi).</summary>
public sealed class BloccoSincronizzazione
{
    private readonly SemaphoreSlim _blocco = new(1, 1);

    public AmbitoSincronizzazione? InCorso { get; private set; }

    /// <summary>Il permesso di partire, o null se un'altra sincronizzazione è in corso. Rilasciarlo alla fine (using).</summary>
    public IDisposable? Prova(AmbitoSincronizzazione ambito)
    {
        if (!_blocco.Wait(0)) return null;
        InCorso = ambito;
        return new Rilascio(this);
    }

    private sealed class Rilascio(BloccoSincronizzazione b) : IDisposable
    {
        private int _fatto;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _fatto, 1) == 1) return;
            b.InCorso = null;
            b._blocco.Release();
        }
    }
}

/// <summary>
/// Importa nel portale i coupon partner di WooCommerce e Stripe (<c>sync-coupons.ts</c>) e i collaboratori proprietari dei
/// coupon del vecchio plugin (<c>sync-collaborators.ts</c>). I coupon governati dal portale non cambiano: si aggiornano solo
/// i collegamenti e le fotografie (id, utilizzi). Gli altri coupon del negozio non entrano.
/// </summary>
public sealed class SincronizzazioneIntegrazioni(AppDbContext db, IClienteWooCommerce woo, IClienteStripe stripe, BloccoSincronizzazione blocco,
    RegistroAttivita registro, TimeProvider orologio, ServizioVendite vendite, ILogger<SincronizzazioneIntegrazioni> logger)
{
    private DateTime Adesso => orologio.GetUtcNow().UtcDateTime;

    /// <summary>Esegue l'ambito scelto; null se è già in corso un'altra sincronizzazione.</summary>
    public async Task<RisultatoSincronizzazione?> EseguiAsync(AmbitoSincronizzazione ambito, CancellationToken ct = default)
    {
        using var permesso = blocco.Prova(ambito);
        if (permesso is null) return null;
        var coupon = ambito is AmbitoSincronizzazione.Tutto or AmbitoSincronizzazione.Coupon ? await CouponAsync(ct) : null;
        var collaboratori = ambito is AmbitoSincronizzazione.Tutto or AmbitoSincronizzazione.Collaboratori ? await CollaboratoriAsync(ct) : null;
        var venduto = ambito is AmbitoSincronizzazione.Tutto or AmbitoSincronizzazione.Vendite ? await vendite.SincronizzaAsync(ct) : ((RisultatoVendite, RisultatoVendite)?)null;
        var risultato = new RisultatoSincronizzazione(coupon, collaboratori, venduto);
        await registro.RegistraAsync("integrazione.sincronizzata", "integrazione", null, dopo: new
        {
            ambito = ambito.ToString(), coupon, collaboratori,
            vendite = venduto is { } v ? new { woocommerce = v.Item1, stripe = v.Item2 } : null,
        });
        return risultato;
    }

    private async Task<RisultatoCoupon> CouponAsync(CancellationToken ct)
    {
        var r = new RisultatoCoupon();
        var esistenti = await db.Coupon.ToDictionaryAsync(c => c.Codice, ct);

        if (woo.Configurato)
        {
            try
            {
                foreach (var e in await woo.TuttiAsync("coupons", ct))
                    Applica(r.WooCommerce, esistenti, () => DaWooCommerce(e, Adesso));
            }
            catch (ErroreWooCommerce ex) { r.WooCommerce.Errori.Add(ex.Message); }
        }
        if (stripe.Configurato)
        {
            try
            {
                foreach (var p in await stripe.CodiciPromozionaliAttiviAsync(ct))
                    Applica(r.Stripe, esistenti, () => DaStripe(p));
            }
            catch (ErroreStripe ex) { r.Stripe.Errori.Add(ex.Message); }
        }
        await db.SaveChangesAsync(ct);
        return r;
    }

    /// <summary>Un coupon WooCommerce arrivato da un webhook (<c>coupon.created</c>, <c>coupon.updated</c>…).</summary>
    public async Task<bool> CouponWooCommerceAsync(JsonElement coupon, CancellationToken ct = default)
    {
        var letto = DaWooCommerce(coupon, Adesso);
        if (letto is null) return false;
        var codice = Coupon.NormalizzaCodice(letto.Dati.Codice);
        var esistente = await db.Coupon.FirstOrDefaultAsync(c => c.Codice == codice, ct);
        var esistenti = esistente is null ? new Dictionary<string, Coupon>() : new Dictionary<string, Coupon> { [esistente.Codice] = esistente };
        var r = new RisultatoPiattaforma();
        Applica(r, esistenti, () => letto);
        if (r.Errori.Count > 0) throw new DomainException(r.Errori[0]);
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Coupon eliminato su WooCommerce: il collegamento resta, in errore; un coupon non governato dal portale si disattiva.</summary>
    public async Task CouponWooCommerceEliminatoAsync(string idEsterno, CancellationToken ct = default)
    {
        var coupon = await db.Coupon.FirstOrDefaultAsync(c => c.Collegamenti.Any(x => x.Piattaforma == Piattaforma.WooCommerce && x.IdEsterno == idEsterno), ct);
        if (coupon is null) return;
        coupon.Collegamento(Piattaforma.WooCommerce).InErrore("Coupon eliminato su WooCommerce.");
        if (!coupon.GovernatoDalPortale) coupon.Disattiva(Adesso);
        await db.SaveChangesAsync(ct);
    }

    private void Applica(RisultatoPiattaforma r, Dictionary<string, Coupon> esistenti, Func<CouponLetto?> leggi)
    {
        CouponLetto? letto = null;
        try
        {
            letto = leggi();
            if (letto is null) return; // non è un coupon partner
            var codice = Coupon.NormalizzaCodice(letto.Dati.Codice);
            if (esistenti.TryGetValue(codice, out var coupon))
            {
                coupon.AggiornaDaImportazione(letto.Dati, Adesso);
                r.Aggiornati++;
            }
            else
            {
                coupon = Coupon.DaImportazione(letto.Dati, Adesso);
                db.Coupon.Add(coupon);
                esistenti[codice] = coupon;
                r.Importati++;
            }
            coupon.Collegamento(letto.Piattaforma).Sincronizzato(letto.IdEsterno, letto.IdCodicePromozionale, letto.Fotografia, letto.Utilizzi, Adesso);
        }
        catch (Exception ex) when (ex is DomainException or InvalidOperationException or FormatException)
        {
            r.Errori.Add($"{letto?.Dati.Codice ?? "coupon"}: {ex.Message}");
        }
    }

    internal sealed record CouponLetto(Piattaforma Piattaforma, DatiImportati Dati, string IdEsterno, string? IdCodicePromozionale, int Utilizzi, string Fotografia);

    /// <summary>Un coupon WooCommerce letto come <c>wooInput</c> del vecchio portale; null se non è un coupon partner.</summary>
    internal static CouponLetto? DaWooCommerce(JsonElement c, DateTime adesso)
    {
        var meta = new Dictionary<string, JsonElement>();
        if (c.TryGetProperty("meta_data", out var elenco) && elenco.ValueKind == JsonValueKind.Array)
            foreach (var m in elenco.EnumerateArray())
                if (m.TryGetProperty("key", out var k) && k.GetString() is { } chiave && m.TryGetProperty("value", out var v))
                    meta.TryAdd(chiave, v);
        var testi = meta.ToDictionary(m => m.Key, m => TestoDi(m.Value));
        var classificazione = ClassificazioneCoupon.WooCommerce(testi);
        if (!classificazione.Affiliato) return null;

        var scade = Data(ServizioCoupon.Testo(c, "date_expires_gmt"));
        var limite = ServizioCoupon.Intero(c, "usage_limit");
        var utilizzi = ServizioCoupon.Intero(c, "usage_count");
        var sconti = ScontiDi(Primo(meta, "_ccm_initial_product_discount_percents", "_ccm_product_discount_percents"));
        var scontiRinnovi = ScontiDi(Primo(meta, "_ccm_renewal_product_discount_percents", "_ccm_recurring_product_discount_percents"));
        var predefinito = Numero(PrimoTesto(testi, "_ccm_initial_discount_percent", "_ccm_default_discount_percent"));
        var rinnovo = Numero(PrimoTesto(testi, "_ccm_renewal_discount_percent", "_ccm_recurring_discount_percent"));
        var importo = Numero(ServizioCoupon.Testo(c, "amount")) ?? 0;
        var mantieni = testi.GetValueOrDefault("_ccm_keep_on_renewals") is "1" or "true" or "yes";

        var dati = new DatiImportati(
            (ServizioCoupon.Testo(c, "code") ?? "").ToUpperInvariant(), classificazione.Affiliato, classificazione.TipoAffiliato,
            classificazione.IdProprietarioWordPress, PrimoTesto(testi, "_ccm_coupon_type", "coupon_type"),
            ServizioCoupon.Testo(c, "discount_type") == "percent" ? TipoSconto.Percentuale : TipoSconto.Fisso,
            predefinito is > 0 ? predefinito.Value : importo, rinnovo is > 0 ? rinnovo : null, sconti, scontiRinnovi,
            Interi(c, "product_ids"), Interi(c, "excluded_product_ids"), mantieni ? DurataSconto.AncheRinnovi : DurataSconto.SoloPrimoAnno,
            limite > 0 ? limite : null, scade, (limite <= 0 || utilizzi < limite) && (scade is null || scade > adesso), null);
        return new CouponLetto(Piattaforma.WooCommerce, dati, ServizioCoupon.Testo(c, "id") ?? "", null, utilizzi, c.GetRawText());
    }

    /// <summary>Un codice promozionale Stripe letto come <c>stripeInput</c> del vecchio portale; null se non è un coupon partner.</summary>
    internal static CouponLetto? DaStripe(PromotionCode p)
    {
        var coupon = p.Promotion?.Coupon ?? throw new InvalidOperationException("Coupon Stripe del codice non disponibile.");
        var metadata = new Dictionary<string, string>(coupon.Metadata ?? []);
        foreach (var (k, v) in p.Metadata ?? []) metadata[k] = v;
        var classificazione = ClassificazioneCoupon.Stripe(metadata);
        if (!classificazione.Affiliato) return null;
        var percentuale = coupon.PercentOff is not null;
        var dati = new DatiImportati(
            p.Code.ToUpperInvariant(), true, classificazione.TipoAffiliato, classificazione.IdProprietarioWordPress, metadata.GetValueOrDefault("coupon_type"),
            percentuale ? TipoSconto.Percentuale : TipoSconto.Fisso, percentuale ? coupon.PercentOff!.Value : (coupon.AmountOff ?? 0) / 100m, null, [], [], [], [],
            coupon.Duration == "once" ? DurataSconto.SoloPrimoAnno : DurataSconto.AncheRinnovi,
            p.MaxRedemptions is { } max ? (int)max : null, p.ExpiresAt, p.Active, coupon.Currency);
        return new CouponLetto(Piattaforma.Stripe, dati, coupon.Id, p.Id, (int)p.TimesRedeemed, p.ToJson());
    }

    /// <summary>
    /// Crea o collega i collaboratori proprietari dei coupon importati (utente WordPress del vecchio plugin), poi assegna loro
    /// i coupon. L'email arriva dal cliente WooCommerce con lo stesso id; un collaboratore già collegato non si rilegge.
    /// </summary>
    private async Task<RisultatoCollaboratori> CollaboratoriAsync(CancellationToken ct)
    {
        var r = new RisultatoCollaboratori();
        var daAssegnare = await db.Coupon
            .Where(c => c.IdProprietarioWordPress != null && c.Affiliato && c.ProprietarioId == null && !c.GestitoDalPortale)
            .ToListAsync(ct);
        foreach (var gruppo in daAssegnare.GroupBy(c => c.IdProprietarioWordPress!.Value))
        {
            var idWp = gruppo.Key;
            try
            {
                var collaboratore = await db.Collaboratori.FirstOrDefaultAsync(c => c.IdUtenteWordPress == idWp, ct);
                if (collaboratore is null)
                {
                    if (!woo.Configurato) throw new DomainException("WooCommerce non è configurato.");
                    var cliente = await woo.LeggiAsync($"customers/{idWp}", ct);
                    var email = Collaboratore.NormalizzaEmail(ServizioCoupon.Testo(cliente, "email"));
                    collaboratore = await db.Collaboratori.FirstOrDefaultAsync(c => c.Email == email, ct);
                    if (collaboratore is null)
                    {
                        collaboratore = new Collaboratore(NomeCliente(cliente, email), email, TipoDa(gruppo.Select(c => c.TipoAffiliato)),
                            Collaboratore.SezioniPredefinite, null, Adesso);
                        db.Collaboratori.Add(collaboratore);
                        r.Creati++;
                    }
                    else r.Collegati++;
                    collaboratore.CollegaWordPress(idWp, Adesso);
                }
                foreach (var coupon in gruppo) coupon.AssegnaProprietarioImportato(collaboratore.Id, Adesso);
                await db.SaveChangesAsync(ct);
                r.CouponAssegnati += gruppo.Count();
                // Le vendite già registrate con questi coupon vanno al nuovo proprietario.
                vendite.Dimentica();
                foreach (var coupon in gruppo) await vendite.RicalcolaCouponAsync(coupon.Id, ct: ct);
            }
            // Questi errori arrivano prima di qualsiasi modifica: si passa al proprietario successivo.
            catch (Exception ex) when (ex is DomainException or ErroreWooCommerce)
            {
                logger.LogWarning("Utente WordPress {Id} non sincronizzato: {Errore}", idWp, ex.Message);
                r.Errori.Add($"Utente WordPress {idWp}: {ex.Message}");
            }
            // Salvataggio rifiutato (es. la stessa email creata nel frattempo): le modifiche restano a metà, ci si ferma.
            catch (DbUpdateException ex)
            {
                logger.LogWarning(ex, "Sincronizzazione dei collaboratori interrotta");
                r.Errori.Add($"Utente WordPress {idWp}: salvataggio non riuscito, sincronizzazione interrotta. Riprova.");
                break;
            }
        }
        return r;
    }

    private static TipoCollaboratore TipoDa(IEnumerable<string?> tipi)
    {
        var t = tipi.Where(x => x is not null).Select(x => x!).ToList();
        if (t.Any(x => x.StartsWith("influencer", StringComparison.Ordinal))) return TipoCollaboratore.Influencer;
        if (t.Any(x => x.StartsWith("affiliate", StringComparison.Ordinal))) return TipoCollaboratore.Affiliato;
        return TipoCollaboratore.Partner;
    }

    private static string NomeCliente(JsonElement c, string email)
    {
        var nome = $"{ServizioCoupon.Testo(c, "first_name")} {ServizioCoupon.Testo(c, "last_name")}".Trim();
        if (nome.Length > 0) return nome;
        if (c.TryGetProperty("billing", out var b) && ServizioCoupon.Testo(b, "company")?.Trim() is { Length: > 0 } azienda) return azienda;
        return ServizioCoupon.Testo(c, "username")?.Trim() is { Length: > 0 } utente ? utente : email;
    }

    private static string? TestoDi(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => v.GetString(),
        JsonValueKind.Number => v.GetRawText(),
        JsonValueKind.True => "1",
        JsonValueKind.False => "0",
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => v.GetRawText(),
    };

    private static JsonElement? Primo(Dictionary<string, JsonElement> meta, params string[] chiavi) =>
        chiavi.Select(k => meta.TryGetValue(k, out var v) ? v : (JsonElement?)null).FirstOrDefault(v => v is not null);

    private static string? PrimoTesto(Dictionary<string, string?> testi, params string[] chiavi) =>
        chiavi.Select(k => testi.GetValueOrDefault(k)).FirstOrDefault(v => v is not null);

    /// <summary>Sconti per prodotto da un oggetto (id → %) o da un elenco (posizione → %), come <c>wooProductDiscounts</c>.</summary>
    private static Dictionary<int, decimal> ScontiDi(JsonElement? v) => v switch
    {
        { ValueKind: JsonValueKind.Object } o => ClassificazioneCoupon.ScontiProdotto(o.EnumerateObject().Select(p => KeyValuePair.Create(p.Name, TestoDi(p.Value)))),
        { ValueKind: JsonValueKind.Array } a => ClassificazioneCoupon.ScontiProdotto(a.EnumerateArray().Select((x, i) => KeyValuePair.Create(i.ToString(CultureInfo.InvariantCulture), TestoDi(x)))),
        _ => [],
    };

    private static decimal? Numero(string? t) =>
        decimal.TryParse(t, NumberStyles.Number, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static DateTime? Data(string? t) =>
        DateTime.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d) ? d : null;

    private static List<int> Interi(JsonElement c, string nome) =>
        c.TryGetProperty(nome, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Number && x.TryGetInt32(out var n) && n > 0).Select(x => x.GetInt32()).Distinct().ToList()
            : [];
}
