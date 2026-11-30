using System.Text.Json;
using CP.Domain.Common;
using CP.Domain.Contratti;
using CP.Domain.Coupons;
using CP.Domain.Integrazioni;
using CP.Domain.RegoleEconomiche;
using CP.Domain.Vendite;
using CP.Infrastructure.Pagamenti;
using CP.Infrastructure.Persistence;
using CP.Infrastructure.WooCommerce;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Coupon = CP.Domain.Coupons.Coupon;

namespace CP.Web.Infrastruttura;

/// <summary>Sezione "Motore": con <see cref="Sospeso"/> i webhook di ordini e pagamenti si salvano senza elaborarli (passaggio).</summary>
public sealed class OpzioniMotore
{
    public bool Sospeso { get; set; }
    /// <summary>Da quando sincronizzare le vendite la prima volta (come <c>SYNC_SINCE</c> del vecchio portale).</summary>
    public DateTime? VenditeDal { get; set; }
}

public sealed class RisultatoVendite
{
    public int Registrate { get; set; }
    public int Saltate { get; set; }
    public List<string> Errori { get; } = [];
}

/// <summary>
/// Le vendite e il motore delle commissioni: registra ordini WooCommerce e pagamenti Stripe con un coupon partner (o
/// un'attribuzione manuale), calcola le commissioni con <see cref="MotoreCommissioni"/> e le ricalcola quando cambiano
/// coupon, contratti, regole e gerarchia. Ogni vendita si salva insieme alle sue commissioni: se il calcolo fallisce (per
/// esempio una decorrenza mancante) non si salva nulla e l'errore resta sull'evento o nell'elenco da riprovare.
/// </summary>
/// <summary>Una differenza tra le commissioni importate e quelle che calcola il motore nuovo.</summary>
public sealed record DifferenzaMotore(Piattaforma Piattaforma, string Vendita, Guid BeneficiarioId, string Beneficiario, decimal? Importata,
    decimal? Calcolata, StatoCommissione? Stato, string Nota, bool Informativa);

/// <summary>Una commissione toccata dal ricalcolo controllato: prima e dopo.</summary>
public sealed record DifferenzaRicalcolo(Piattaforma Piattaforma, string Vendita, Guid CommissioneId, Guid BeneficiarioId, string Beneficiario,
    decimal? ImportoPrima, decimal ImportoDopo, StatoCommissione? StatoPrima, StatoCommissione StatoDopo, string? Motivo);

public sealed class ServizioVendite(AppDbContext db, IClienteWooCommerce woo, IClienteStripe stripe, IOptions<OpzioniMotore> opzioni,
    RegistroAttivita registro, TimeProvider orologio, ILogger<ServizioVendite> logger, AbbonamentiWoo abbonamenti)
{
    private DateTime Adesso => orologio.GetUtcNow().UtcDateTime;
    private DatiMotore? _dati;

    /// <summary>Collaboratori, contratti e regole, letti una volta per operazione (anche per i ricalcoli di molte vendite).</summary>
    private sealed record DatiMotore(Dictionary<Guid, InfoCollaboratore> Collaboratori, ILookup<Guid, Contratto> Contratti, Dictionary<Guid, RegolaEconomica> Regole);

    private async Task<DatiMotore> DatiAsync(CancellationToken ct) => _dati ??= new DatiMotore(
        await db.Collaboratori.AsNoTracking().ToDictionaryAsync(c => c.Id, c => new InfoCollaboratore(c.Nome, c.SuperioreId), ct),
        (await db.Contratti.AsNoTracking().Where(c => c.Stato == StatoContratto.FirmatoAttivo || c.Stato == StatoContratto.Scaduto).ToListAsync(ct))
            .ToLookup(c => c.CollaboratoreId),
        await db.RegoleEconomiche.AsNoTracking().ToDictionaryAsync(r => r.Id, ct));

    /// <summary>Nuovi contratti, regole o superiori: i dati del motore vanno riletti.</summary>
    public void Dimentica() => _dati = null;

    // ---------------------------------------------------------------- WooCommerce

    /// <summary>
    /// Un ordine WooCommerce (<c>processWooOrder</c>): entra se ha un coupon partner con proprietario (nelle righe coupon o
    /// ereditato dall'abbonamento) o un'attribuzione manuale. Null se non riguarda il portale.
    /// </summary>
    public async Task<Vendita?> OrdineWooAsync(JsonElement json, CancellationToken ct = default)
    {
        // Senza connettore PHP attribuzioni e decorrenze degli abbonamenti le aggiunge il portale (fase 10c).
        json = await abbonamenti.ArricchisciAsync(json, ct);
        var ordine = LetturaVendite.Ordine(json);
        var esistente = await db.Vendite.FirstOrDefaultAsync(v => v.Piattaforma == Piattaforma.WooCommerce && v.IdEsterno == ordine.Id.ToString(), ct);
        var attribuzioneManuale = ordine.AttribuzioneManuale;
        // Un webhook vecchio può arrivare senza l'arricchimento: l'attribuzione manuale già registrata resta.
        if (attribuzioneManuale is null && esistente?.AttribuzioneManuale is not null)
        {
            if (esistente.Attribuzioni.Count != 1 || esistente.Attribuzioni[0].Manuale is null) throw new DomainException("Collegamento manuale storico incompleto.");
            ordine = ordine with { Attribuzioni = esistente.Attribuzioni };
            attribuzioneManuale = ordine.AttribuzioneManuale;
        }
        var manuale = attribuzioneManuale?.Manuale;
        if (manuale is not null)
        {
            var ids = manuale.Rete.Prepend(manuale.PrincipaleId).ToList();
            if (await db.Collaboratori.CountAsync(c => ids.Contains(c.Id), ct) != ids.Count) throw new DomainException("Collaboratore abbonamento non trovato.");
            // A7: un coupon di segnalazione nell'ordine o nell'abbonamento rende il cliente un lead.
            var codici = ordine.CodiciCoupon.Append(attribuzioneManuale!.CodiceCoupon ?? "").Select(c => c.Trim().ToUpperInvariant()).Where(c => c.Length > 0).ToList();
            if (await EUnLeadAsync(codici, ct)) manuale = manuale with { Origine = OrigineCliente.Lead };
        }

        var collegati = new List<Coupon>();
        foreach (var codice in ordine.CodiciAttribuzione)
            if (await CouponPartnerAsync(codice, ct) is { } c && collegati.All(x => x.Id != c.Id)) collegati.Add(c);
        if (manuale is null && collegati.Select(c => c.ProprietarioId).Distinct().Count() > 1)
            throw new DomainException($"L'ordine {ordine.Id} contiene coupon partner di collaboratori diversi.");
        if (manuale is null && collegati.Count > 1 && ordine.Attribuzioni.Count > 0)
            throw new DomainException($"Attribuzione ambigua per l'ordine {ordine.Id}: verificare i coupon dell'abbonamento.");
        var coupon = collegati.Count == 1 ? collegati[0] : null;
        // Senza coupon partner né collegamento manuale, un ordine arrivato dal link di tracciamento di un collaboratore vale
        // come se avesse il suo coupon (scelta del 30/11/2026); un coupon nell'ordine vince sempre sul link.
        var viaLink = false;
        if (coupon is null && manuale is null && LinkTracciamento.SlugDaOrdine(json) is { } slug
            && await LinkTracciamento.CouponAsync(db, slug, ct) is { } delLink)
            (coupon, viaLink) = (delLink, true);
        if (coupon is null && manuale is null) return null;

        var dati = new DatiVendita(Piattaforma.WooCommerce, ordine.Id.ToString(), manuale?.PrincipaleId ?? coupon!.ProprietarioId, coupon?.Id,
            ordine.Email, ordine.Nome, ordine.Totale + ordine.Sconti, ordine.Totale, ordine.BaseRighe, ordine.Valuta, ordine.Stato, ordine.Ricorrente,
            ordine.PagatoIl, ordine.CreatoIl, ordine.Righe, ordine.Periodi, ordine.Attribuzioni, manuale, ViaLink: viaLink);
        return await RegistraAsync(dati, esistente, ct);
    }

    // ---------------------------------------------------------------- Stripe

    /// <summary>Evento Stripe salvato dal webhook: sessioni di checkout, fatture pagate dei rinnovi, rimborsi.</summary>
    public async Task<Vendita?> EventoStripeAsync(string json, CancellationToken ct = default)
    {
        using var doc = JsonDocument.Parse(json);
        var evento = doc.RootElement;
        var tipo = LetturaVendite.Testo(evento, "type") ?? "";
        var oggetto = evento.GetProperty("data").GetProperty("object");
        if (tipo.StartsWith("checkout.session.", StringComparison.Ordinal))
            return await SessioneStripeAsync(await stripe.SessioneAsync(LetturaVendite.Testo(oggetto, "id")!, ct), ct);
        if (tipo == "invoice.paid") return await FatturaStripeAsync(oggetto, ct);
        if (tipo == "charge.refunded") return await RimborsoStripeAsync(oggetto, LetturaVendite.Testo(evento, "id")!, ct);
        return null;
    }

    /// <summary>Prima vendita da una sessione di checkout con un codice promozionale partner.</summary>
    /// <summary>A3: totale della sessione senza IVA e senza spedizione.</summary>
    internal static decimal BaseSessione(JsonElement s)
    {
        var dettagli = s.TryGetProperty("total_details", out var d) && d.ValueKind == JsonValueKind.Object ? d : default;
        return LetturaVendite.Centesimi(s, "amount_total")
               - (dettagli.ValueKind == JsonValueKind.Object ? LetturaVendite.Centesimi(dettagli, "amount_tax") + LetturaVendite.Centesimi(dettagli, "amount_shipping") : 0);
    }

    /// <summary>A3: totale della fattura senza IVA (i rinnovi non hanno spedizione).</summary>
    internal static decimal BaseFattura(JsonElement f) =>
        f.TryGetProperty("total_excluding_tax", out var te) && te.ValueKind == JsonValueKind.Number ? te.GetInt64() / 100m : LetturaVendite.Centesimi(f, "total");

    public async Task<Vendita?> SessioneStripeAsync(JsonElement s, CancellationToken ct = default)
    {
        var (idCodice, codice) = LetturaVendite.CodicePromozionale(s);
        if (await CouponDaPromozioneAsync(idCodice, codice, ct) is not { } coupon) return null;
        var id = LetturaVendite.Testo(s, "id")!;
        var totale = LetturaVendite.Centesimi(s, "amount_total");
        var dettagli = s.TryGetProperty("total_details", out var d) && d.ValueKind == JsonValueKind.Object ? d : default;
        var baseImponibile = BaseSessione(s);
        var cliente = s.TryGetProperty("customer_details", out var c) && c.ValueKind == JsonValueKind.Object ? c : default;
        var stato = LetturaVendite.Testo(s, "payment_status") ?? "unpaid";
        var creata = LetturaVendite.DaUnix(LetturaVendite.Lungo(s, "created"));
        var esistente = await db.Vendite.FirstOrDefaultAsync(v => v.Piattaforma == Piattaforma.Stripe && v.IdEsterno == id, ct);
        var dati = new DatiVendita(Piattaforma.Stripe, id, coupon.ProprietarioId, coupon.Id,
            (cliente.ValueKind == JsonValueKind.Object ? LetturaVendite.Testo(cliente, "email") : null) ?? LetturaVendite.Testo(s, "customer_email"),
            cliente.ValueKind == JsonValueKind.Object ? LetturaVendite.Testo(cliente, "name") : null,
            LetturaVendite.Centesimi(s, "amount_subtotal"), totale, baseImponibile, (LetturaVendite.Testo(s, "currency") ?? "EUR").ToUpperInvariant(),
            stato, false, stato == "paid" ? creata : null, creata, [], [], [], null,
            LetturaVendite.IdEspandibile(s, "subscription"), LetturaVendite.IdEspandibile(s, "payment_intent"));
        return await RegistraAsync(dati, esistente, ct);
    }

    /// <summary>Rinnovo da una fattura pagata (<c>subscription_cycle</c>): coupon dell'abbonamento, o quello della vendita d'origine.</summary>
    public async Task<Vendita?> FatturaStripeAsync(JsonElement f, CancellationToken ct = default)
    {
        if (LetturaVendite.Testo(f, "billing_reason") != "subscription_cycle") return null;
        if (LetturaVendite.AbbonamentoFattura(f) is not { } abbonamento) return null;
        var (idCodice, codice) = LetturaVendite.CodicePromozionale(await stripe.AbbonamentoAsync(abbonamento, ct));
        var coupon = await CouponDaPromozioneAsync(idCodice, codice, ct);
        if (coupon is null)
        {
            var origine = await db.Vendite.AsNoTracking().Where(v => v.Piattaforma == Piattaforma.Stripe && v.AbbonamentoStripe == abbonamento && v.CouponId != null)
                .OrderBy(v => v.CreatoIl).Select(v => v.CouponId).FirstOrDefaultAsync(ct);
            if (origine is { } couponId) coupon = await db.Coupon.FirstOrDefaultAsync(c => c.Id == couponId && c.Affiliato, ct);
        }
        if (coupon is null) return null;
        var id = LetturaVendite.Testo(f, "id")!;
        var statoFattura = LetturaVendite.Testo(f, "status");
        var pagata = f.TryGetProperty("status_transitions", out var t) && t.ValueKind == JsonValueKind.Object ? LetturaVendite.Lungo(t, "paid_at") : 0;
        var esistente = await db.Vendite.FirstOrDefaultAsync(v => v.Piattaforma == Piattaforma.Stripe && v.IdEsterno == id, ct);
        var dati = new DatiVendita(Piattaforma.Stripe, id, coupon.ProprietarioId, coupon.Id, LetturaVendite.Testo(f, "customer_email"),
            LetturaVendite.Testo(f, "customer_name"), LetturaVendite.Centesimi(f, "subtotal"), LetturaVendite.Centesimi(f, "total"),
            BaseFattura(f),
            (LetturaVendite.Testo(f, "currency") ?? "EUR").ToUpperInvariant(), statoFattura == "paid" ? "paid" : statoFattura ?? "open", true,
            LetturaVendite.DaUnix(pagata > 0 ? pagata : LetturaVendite.Lungo(f, "created")), LetturaVendite.DaUnix(LetturaVendite.Lungo(f, "created")),
            [], [], [], null, abbonamento, LetturaVendite.IdEspandibile(f, "payment_intent"));
        return await RegistraAsync(dati, esistente, ct);
    }

    /// <summary>
    /// Rimborso (<c>charge.refunded</c>): l'importo rimborsato resta sulla vendita (A1); la commissione si riduce o si
    /// annulla, e se era già pagata nasce una rettifica (una sola per evento).
    /// </summary>
    public async Task<Vendita?> RimborsoStripeAsync(JsonElement addebito, string idEvento, CancellationToken ct = default)
    {
        var pagamento = LetturaVendite.IdEspandibile(addebito, "payment_intent");
        var fattura = LetturaVendite.IdEspandibile(addebito, "invoice");
        if (pagamento is null && fattura is null) return null;
        var vendita = await db.Vendite.FirstOrDefaultAsync(v => v.Piattaforma == Piattaforma.Stripe
            && ((fattura != null && v.IdEsterno == fattura) || (pagamento != null && v.PagamentoStripe == pagamento)), ct);
        if (vendita is null) return null;
        var totale = LetturaVendite.Lungo(addebito, "amount");
        var rimborsato = LetturaVendite.Lungo(addebito, "amount_refunded");
        if (totale <= 0 || rimborsato <= 0) return vendita;
        var (cumulata, nuova) = vendita.RegistraRimborso(totale, rimborsato, Adesso);
        var contesto = await ContestoAsync(vendita, ct);
        MotoreCommissioni.Rimborso(contesto, cumulata, nuova, idEvento);
        Salva(contesto);
        await db.SaveChangesAsync(ct);
        return vendita;
    }

    // ---------------------------------------------------------------- Registrazione e ricalcoli

    private async Task<Vendita> RegistraAsync(DatiVendita dati, Vendita? esistente, CancellationToken ct)
    {
        Guid? precedente = null;
        if (esistente is null) db.Vendite.Add(esistente = new Vendita(dati, Adesso));
        else
        {
            precedente = esistente.CollaboratoreId;
            esistente.Aggiorna(dati, Adesso);
        }
        var contesto = await ContestoAsync(esistente, ct);
        if (precedente is { } p && p != esistente.CollaboratoreId) MotoreCommissioni.Riattribuisci(contesto, p);
        MotoreCommissioni.Calcola(contesto);
        Salva(contesto);
        await db.SaveChangesAsync(ct);
        return esistente;
    }

    private async Task<ContestoCalcolo> ContestoAsync(Vendita v, CancellationToken ct)
    {
        var dati = await DatiAsync(ct);
        var commissioni = db.Entry(v).State == EntityState.Added ? [] : await db.Commissioni.Where(k => k.VenditaId == v.Id).ToListAsync(ct);
        // Le commissioni già nel contesto (nuove in questa operazione) contano anche se non sono ancora salvate.
        commissioni = commissioni.Union(db.Commissioni.Local.Where(k => k.VenditaId == v.Id)).ToList();
        var ids = commissioni.Select(k => (Guid?)k.Id).ToList();
        var rettifiche = ids.Count == 0 ? [] : await db.Commissioni.Where(k => ids.Contains(k.StornoDiId)).ToListAsync(ct);
        return new ContestoCalcolo
        {
            Vendita = v, Coupon = v.CouponId is { } c ? await db.Coupon.FirstOrDefaultAsync(x => x.Id == c, ct) : null,
            Collaboratori = dati.Collaboratori, Contratti = dati.Contratti, Regole = dati.Regole,
            Commissioni = commissioni, Rettifiche = rettifiche, Adesso = Adesso,
        };
    }

    private void Salva(ContestoCalcolo c)
    {
        db.Commissioni.AddRange(c.Nuove);
        foreach (var r in c.Nuove.Where(n => n.Tipo == TipoCommissione.Rettifica))
            registro.Aggiungi("commissione.rettifica_automatica", "commissione", r.Id.ToString(), dopo: new { r.BeneficiarioId, r.Importo, r.StornoDiId, r.RiferimentoStorno });
    }

    /// <summary>Ricalcola le commissioni di più vendite (già nel contesto): un errore su una non ferma le altre.</summary>
    private async Task<int> CalcolaAsync(IEnumerable<Vendita> vendite, CancellationToken ct, List<string>? errori = null)
    {
        var n = 0;
        foreach (var v in vendite)
        {
            try
            {
                var contesto = await ContestoAsync(v, ct);
                MotoreCommissioni.Calcola(contesto);
                Salva(contesto);
                n++;
            }
            catch (DomainException ex)
            {
                logger.LogWarning("Ricalcolo della vendita {Vendita} non riuscito: {Errore}", v.IdEsterno, ex.Message);
                errori?.Add($"{v.IdEsterno}: {ex.Message}");
            }
        }
        await db.SaveChangesAsync(ct);
        return n;
    }

    // ---------------------------------------------------------------- Passaggio dal vecchio portale

    /// <summary>
    /// Confronto in sola lettura (paragrafo 9 del piano): ricalcola da zero ogni vendita con il motore nuovo, senza salvare,
    /// e lo confronta con le commissioni importate (rettifiche escluse). Una differenza su una commissione automatica va
    /// spiegata; su una manuale, eliminata o annullata è solo informativa, perché il motore non la tocca (A4).
    /// </summary>
    public async Task<(int Vendite, List<DifferenzaMotore> Differenze, List<string> Errori)> ConfrontaAsync(CancellationToken ct = default)
    {
        var dati = await DatiAsync(ct);
        var coupon = await db.Coupon.AsNoTracking().ToDictionaryAsync(c => c.Id, ct);
        var vendite = await db.Vendite.AsNoTracking().OrderBy(v => v.CreatoIl).ToListAsync(ct);
        var importate = (await db.Commissioni.AsNoTracking().Where(c => c.VenditaId != null && c.Tipo != TipoCommissione.Rettifica).ToListAsync(ct))
            .ToLookup(c => c.VenditaId!.Value);
        var differenze = new List<DifferenzaMotore>();
        var errori = new List<string>();
        foreach (var v in vendite)
        {
            var contesto = new ContestoCalcolo
            {
                Vendita = v, Coupon = v.CouponId is { } c ? coupon.GetValueOrDefault(c) : null, Collaboratori = dati.Collaboratori,
                Contratti = dati.Contratti, Regole = dati.Regole, Commissioni = [], Rettifiche = [], Adesso = Adesso,
            };
            try { MotoreCommissioni.Calcola(contesto); }
            catch (DomainException ex) { errori.Add($"{v.Piattaforma} {v.IdEsterno}: {ex.Message}"); continue; }
            var calcolate = contesto.Nuove.Where(k => k.Stato != StatoCommissione.Annullata && k.Tipo != TipoCommissione.Rettifica)
                .GroupBy(k => k.BeneficiarioId).ToDictionary(g => g.Key, g => g.Sum(k => k.Importo));
            var vecchie = importate[v.Id].GroupBy(k => k.BeneficiarioId).ToDictionary(g => g.Key, g => g.OrderBy(k => k.EliminataIl != null).First());
            var percentuale = contesto.Nuove.Any(k => k.Dettaglio is { } d && (d.TipoCalcolo == TipoCalcolo.Percentuale || d.Righe.Any(r => r.Modo == ModoValore.Percentuale)));
            foreach (var b in calcolate.Keys.Union(vecchie.Keys))
            {
                var vecchia = vecchie.GetValueOrDefault(b);
                var dopo = calcolate.TryGetValue(b, out var y) ? y : (decimal?)null;
                var spenta = vecchia is not null && (vecchia.EliminataIl is not null || vecchia.Stato == StatoCommissione.Annullata);
                var prima = vecchia is null || spenta ? (decimal?)null : vecchia.Importo;
                if (prima is { } p1 && dopo is { } d1 && Math.Round(p1, 2) == Math.Round(d1, 2)) continue;
                if (prima is null && dopo is null) continue;
                var (nota, informativa) = vecchia switch
                {
                    { EliminataIl: not null } => ("eliminata nel vecchio portale: il motore non la ricrea", true),
                    { Manuale: true, Stato: StatoCommissione.Annullata } => ("annullata a mano nel vecchio portale: il motore non la tocca (A4)", true),
                    { Manuale: true } => ("manuale con importo diverso: il motore non la tocca (A4)", true),
                    { Stato: StatoCommissione.Annullata } => ("annullata nel vecchio portale, il motore nuovo la calcola", false),
                    null => ("solo nel motore nuovo", false),
                    _ when dopo is null => ("solo nell'importazione", false),
                    _ => (percentuale && v.Base != v.Totale ? "percentuale: base senza IVA e spedizione (A3)" : "importo diverso", false),
                };
                differenze.Add(new DifferenzaMotore(v.Piattaforma, v.IdEsterno, b, dati.Collaboratori.GetValueOrDefault(b)?.Nome ?? b.ToString(),
                    vecchia?.Importo, dopo, vecchia?.Stato, nota, informativa));
            }
        }
        return (vendite.Count, differenze, errori);
    }

    /// <summary>
    /// Ricalcolo controllato delle commissioni ancora in attesa con le regole nuove (anomalia A3, passo 4.4 del piano). Le
    /// vendite Stripe rileggono prima la base da Stripe, se è configurato. Senza <paramref name="applica"/> non salva nulla
    /// e restituisce solo il rapporto con gli importi prima e dopo.
    /// </summary>
    public async Task<(List<DifferenzaRicalcolo> Righe, List<string> Errori)> RicalcolaInAttesaAsync(bool applica, CancellationToken ct = default)
    {
        var ids = await db.Commissioni.Where(c => c.Stato == StatoCommissione.InAttesa && !c.Manuale && c.EliminataIl == null && c.VenditaId != null)
            .Select(c => c.VenditaId!.Value).Distinct().ToListAsync(ct);
        var righe = new List<DifferenzaRicalcolo>();
        var errori = new List<string>();
        foreach (var id in ids)
        {
            var v = await db.Vendite.FirstAsync(x => x.Id == id, ct);
            try
            {
                if (v.Piattaforma == Piattaforma.Stripe)
                {
                    if (!stripe.Configurato) errori.Add($"Stripe {v.IdEsterno}: Stripe non configurato, base non riletta.");
                    else
                    {
                        var oggetto = v.IdEsterno.StartsWith("in_", StringComparison.Ordinal) ? await stripe.FatturaAsync(v.IdEsterno, ct) : await stripe.SessioneAsync(v.IdEsterno, ct);
                        v.CorreggiBase(v.IdEsterno.StartsWith("in_", StringComparison.Ordinal) ? BaseFattura(oggetto) : BaseSessione(oggetto), Adesso);
                    }
                }
                var nomi = (await DatiAsync(ct)).Collaboratori;
                var prima = (await db.Commissioni.AsNoTracking().Where(k => k.VenditaId == id).ToListAsync(ct)).ToDictionary(k => k.Id);
                var contesto = await ContestoAsync(v, ct);
                MotoreCommissioni.Calcola(contesto);
                Salva(contesto);
                foreach (var k in contesto.Commissioni.Concat(contesto.Nuove))
                {
                    var p = prima.GetValueOrDefault(k.Id);
                    if (p is not null && p.Importo == k.Importo && p.Stato == k.Stato) continue;
                    righe.Add(new DifferenzaRicalcolo(v.Piattaforma, v.IdEsterno, k.Id, k.BeneficiarioId,
                        nomi.GetValueOrDefault(k.BeneficiarioId)?.Nome ?? k.BeneficiarioId.ToString(), p?.Importo, k.Importo, p?.Stato, k.Stato, k.Motivo));
                }
            }
            catch (Exception ex) when (ex is DomainException or ErroreStripe)
            {
                errori.Add($"{v.Piattaforma} {v.IdEsterno}: {ex.Message}");
            }
        }
        if (applica)
        {
            registro.Aggiungi("commissioni.ricalcolo_controllato", "commissione", null, dopo: new { Vendite = ids.Count, Modificate = righe.Count });
            await db.SaveChangesAsync(ct);
        }
        else db.ChangeTracker.Clear();
        return (righe, errori);
    }

    /// <summary>Ricalcola una vendita (pulsante della scheda).</summary>
    public async Task RicalcolaVenditaAsync(Vendita v, CancellationToken ct = default)
    {
        var errori = new List<string>();
        await CalcolaAsync([v], ct, errori);
        if (errori.Count > 0) throw new DomainException(errori[0]);
    }

    /// <summary>
    /// Il coupon è cambiato (<c>recalculateCouponCommissions</c>): le vendite vanno al proprietario attuale, le commissioni
    /// automatiche in attesa si rifanno. Con <paramref name="storico"/> anche quelle già approvate tornano in attesa.
    /// </summary>
    public async Task<int> RicalcolaCouponAsync(Guid couponId, bool storico = false, CancellationToken ct = default)
    {
        var coupon = await db.Coupon.AsNoTracking().FirstOrDefaultAsync(c => c.Id == couponId, ct);
        if (coupon?.ProprietarioId is not { } proprietario)
            return storico ? throw new DomainException("Assegna un collaboratore al coupon prima del ricalcolo.") : 0;
        var vendite = await db.Vendite.Where(v => v.CouponId == couponId).ToListAsync(ct);
        var ids = vendite.Select(v => (Guid?)v.Id).ToList();
        var commissioni = await db.Commissioni.Where(k => ids.Contains(k.VenditaId)).ToListAsync(ct);
        var prima = storico ? commissioni.Where(k => k.Automatica).Select(k => new { k.Id, k.BeneficiarioId, k.Importo, Stato = k.Stato.ToString() }).ToList() : null;
        foreach (var v in vendite.Where(v => v.AttribuzioneManuale is null))
        {
            v.AssegnaCollaboratore(proprietario, Adesso);
            foreach (var k in commissioni.Where(k => k.VenditaId == v.Id)) k.AnnullaPerRicalcolo(Adesso, ancheDaPagare: storico);
        }
        if (storico)
            foreach (var k in commissioni.Where(k => vendite.Any(v => v.AttribuzioneManuale is not null && v.Id == k.VenditaId)))
                k.AnnullaPerRicalcolo(Adesso, ancheDaPagare: true);
        var n = await CalcolaAsync(vendite, ct);
        if (storico)
            await registro.RegistraAsync("commissione.ricalcolo_coupon", "coupon", couponId.ToString(), new { commissioni = prima },
                new { coupon.Codice, vendite = n, commissioni = commissioni.Concat(db.Commissioni.Local.Where(k => ids.Contains(k.VenditaId))).Distinct()
                    .Select(k => new { k.Id, k.BeneficiarioId, k.Importo, Stato = k.Stato.ToString() }) });
        return n;
    }

    /// <summary>
    /// Contratto o regola del collaboratore cambiati (<c>recalculateCollaboratorCommissions</c> e
    /// <c>recalculateNetworkCommissionsForCollaborator</c>): le sue commissioni automatiche in attesa si rifanno, e così
    /// le retrocessioni di rete che riceve dalle vendite dei suoi subordinati.
    /// </summary>
    public async Task<int> RicalcolaCollaboratoreAsync(Guid collaboratoreId, CancellationToken ct = default)
    {
        Dimentica();
        var associati = await db.Coupon.AsNoTracking().Where(c => c.Associati.Any(a => a.CollaboratoreId == collaboratoreId)).Select(c => (Guid?)c.Id).ToListAsync(ct);
        var vendite = await db.Vendite.Where(v => v.CollaboratoreId == collaboratoreId || associati.Contains(v.CouponId) || v.AttribuzioneManuale != null).ToListAsync(ct);
        vendite = vendite.Where(v => v.CollaboratoreId == collaboratoreId || associati.Contains(v.CouponId) || v.AttribuzioneManuale?.Rete.Contains(collaboratoreId) == true).ToList();
        foreach (var k in await db.Commissioni.Where(k => k.BeneficiarioId == collaboratoreId && k.Stato == StatoCommissione.InAttesa && !k.Manuale && k.EliminataIl == null).ToListAsync(ct))
            k.AnnullaPerRicalcolo(Adesso);
        var n = await CalcolaAsync(vendite, ct);
        return n + await RicalcolaReteAsync(collaboratoreId, includiFonte: false, ct);
    }

    /// <summary>
    /// Il superiore di un collaboratore è cambiato (<c>recalculateNetworkCommissionsFromSource</c>): si rifanno le
    /// retrocessioni di rete delle vendite sue e dei suoi subordinati. Quelle corrette a mano non si toccano (A4).
    /// </summary>
    public Task<int> RicalcolaReteDallaFonteAsync(Guid collaboratoreId, CancellationToken ct = default)
    {
        Dimentica();
        return RicalcolaReteAsync(collaboratoreId, includiFonte: true, ct);
    }

    private async Task<int> RicalcolaReteAsync(Guid collaboratoreId, bool includiFonte, CancellationToken ct)
    {
        var tutti = await db.Collaboratori.AsNoTracking().Select(c => new { c.Id, c.SuperioreId }).ToListAsync(ct);
        var fonti = CP.Domain.Collaboratori.Collaboratore.ConSubordinati(collaboratoreId, tutti.Select(c => (c.Id, c.SuperioreId)));
        if (!includiFonte) fonti.Remove(collaboratoreId);
        if (fonti.Count == 0) return 0;
        var idFonti = fonti.Select(f => (Guid?)f).ToList();
        var vendite = await db.Vendite.Where(v => idFonti.Contains(v.CollaboratoreId)).ToListAsync(ct);
        var idVendite = vendite.Select(v => (Guid?)v.Id).ToList();
        foreach (var k in await db.Commissioni.Where(k => idVendite.Contains(k.VenditaId) && k.Tipo == TipoCommissione.Rete && k.Stato == StatoCommissione.InAttesa).ToListAsync(ct))
            k.AnnullaPerRicalcolo(Adesso);
        return await CalcolaAsync(vendite, ct);
    }

    /// <summary>Ricalcolo per più collaboratori (contratto salvato o eliminato, regola cambiata, rinnovo tacito).</summary>
    public async Task RicalcolaCollaboratoriAsync(IEnumerable<Guid> collaboratori, CancellationToken ct = default)
    {
        foreach (var id in collaboratori.Distinct()) await RicalcolaCollaboratoreAsync(id, ct);
    }

    // ---------------------------------------------------------------- Sincronizzazione

    /// <summary>
    /// Ordini WooCommerce dal cursore (meno 7 giorni) e pagamenti Stripe (<c>syncAllSales</c>). Entrano gli ordini con un
    /// codice partner e anche i rinnovi con attribuzione ereditata (A6); quelli andati in errore si riprovano la volta dopo.
    /// </summary>
    public async Task<(RisultatoVendite WooCommerce, RisultatoVendite Stripe)> SincronizzaAsync(CancellationToken ct = default)
    {
        var inizio = Adesso;
        var rw = new RisultatoVendite();
        var rs = new RisultatoVendite();
        var codiciPartner = (await db.Coupon.AsNoTracking().Where(c => c.Affiliato && c.ProprietarioId != null).Select(c => c.Codice).ToListAsync(ct)).ToHashSet();
        var daRiprovare = await db.VenditeDaRiprovare.ToListAsync(ct);
        // Si riprovano solo quelli rimasti dalle volte precedenti e non già ripassati in questa sincronizzazione.
        var precedenti = daRiprovare.ToList();
        var visti = new HashSet<(Piattaforma, string)>();

        if (woo.Configurato)
        {
            try
            {
                var cursore = await db.CursoriSincronizzazione.FirstOrDefaultAsync(c => c.Piattaforma == Piattaforma.WooCommerce && c.Risorsa == "orders", ct);
                var dal = cursore is not null ? cursore.Cursore.AddDays(-7) : opzioni.Value.VenditeDal;
                var percorso = "orders?orderby=date&order=asc" + (dal is { } d ? $"&dates_are_gmt=true&after={d:yyyy-MM-ddTHH:mm:ss}" : "");
                foreach (var ordine in await woo.TuttiAsync(percorso, ct))
                {
                    var o = LetturaVendite.Ordine(ordine);
                    if (!o.CodiciCoupon.Any(c => codiciPartner.Contains(c.Trim().ToUpperInvariant())) && o.Attribuzioni.Count == 0) { rw.Saltate++; continue; }
                    visti.Add((Piattaforma.WooCommerce, o.Id.ToString()));
                    await ProvaAsync(Piattaforma.WooCommerce, o.Id.ToString(), () => OrdineWooAsync(ordine, ct), rw, daRiprovare, ct);
                }
                if (cursore is null) db.CursoriSincronizzazione.Add(new CursoreSincronizzazione(Piattaforma.WooCommerce, "orders", inizio));
                else cursore.Avanza(inizio);
                await db.SaveChangesAsync(ct);
            }
            catch (ErroreWooCommerce ex) { rw.Errori.Add(ex.Message); }
            foreach (var r in precedenti.Where(r => r.Piattaforma == Piattaforma.WooCommerce && !visti.Contains((r.Piattaforma, r.IdEsterno))))
                await ProvaAsync(r.Piattaforma, r.IdEsterno, async () => await OrdineWooAsync(await woo.LeggiAsync($"orders/{r.IdEsterno}", ct), ct), rw, daRiprovare, ct);
        }
        if (stripe.Configurato)
        {
            try
            {
                var dal = opzioni.Value.VenditeDal;
                foreach (var s in await stripe.SessioniAsync(dal, ct))
                {
                    var id = LetturaVendite.Testo(s, "id")!;
                    visti.Add((Piattaforma.Stripe, id));
                    await ProvaAsync(Piattaforma.Stripe, id, () => SessioneStripeAsync(s, ct), rs, daRiprovare, ct);
                }
                foreach (var f in await stripe.FattureRinnovoAsync(dal, ct))
                {
                    var id = LetturaVendite.Testo(f, "id")!;
                    visti.Add((Piattaforma.Stripe, id));
                    await ProvaAsync(Piattaforma.Stripe, id, () => FatturaStripeAsync(f, ct), rs, daRiprovare, ct);
                }
            }
            catch (ErroreStripe ex) { rs.Errori.Add(ex.Message); }
            foreach (var r in precedenti.Where(r => r.Piattaforma == Piattaforma.Stripe && !visti.Contains((r.Piattaforma, r.IdEsterno))))
                await ProvaAsync(r.Piattaforma, r.IdEsterno, async () => r.IdEsterno.StartsWith("in_", StringComparison.Ordinal)
                    ? await FatturaStripeAsync(await stripe.FatturaAsync(r.IdEsterno, ct), ct)
                    : await SessioneStripeAsync(await stripe.SessioneAsync(r.IdEsterno, ct), ct), rs, daRiprovare, ct);
        }
        return (rw, rs);
    }

    private async Task ProvaAsync(Piattaforma piattaforma, string id, Func<Task<Vendita?>> lavoro, RisultatoVendite r, List<VenditaDaRiprovare> daRiprovare,
        CancellationToken ct)
    {
        var inElenco = daRiprovare.FirstOrDefault(x => x.Piattaforma == piattaforma && x.IdEsterno == id);
        try
        {
            if (await lavoro() is null) r.Saltate++; else r.Registrate++;
            if (inElenco is not null)
            {
                db.VenditeDaRiprovare.Remove(inElenco);
                daRiprovare.Remove(inElenco);
                await db.SaveChangesAsync(ct);
            }
        }
        catch (Exception ex) when (ex is DomainException or ErroreWooCommerce or ErroreStripe or JsonException or InvalidOperationException or DbUpdateException)
        {
            // Le modifiche a metà di questa vendita si scartano; resta (o entra) nell'elenco da riprovare.
            foreach (var e in db.ChangeTracker.Entries().Where(e => e.State != EntityState.Unchanged && e.Entity is not VenditaDaRiprovare).ToList())
            {
                if (e.State == EntityState.Added) { e.State = EntityState.Detached; continue; }
                e.CurrentValues.SetValues(e.OriginalValues);
                e.State = EntityState.Unchanged;
            }
            r.Errori.Add($"{(piattaforma == Piattaforma.WooCommerce ? "Ordine" : "Pagamento")} {id}: {ex.Message}");
            if (inElenco is null) { inElenco = new VenditaDaRiprovare(piattaforma, id, ex.Message, Adesso); db.VenditeDaRiprovare.Add(inElenco); daRiprovare.Add(inElenco); }
            else inElenco.Fallita(ex.Message, Adesso);
            await db.SaveChangesAsync(ct);
        }
    }

    // ---------------------------------------------------------------- Coupon

    /// <summary>Coupon partner con proprietario dal codice.</summary>
    private Task<Coupon?> CouponPartnerAsync(string codice, CancellationToken ct)
    {
        var c = codice.Trim().ToUpperInvariant();
        return db.Coupon.FirstOrDefaultAsync(x => x.Codice == c && x.Affiliato && x.ProprietarioId != null, ct);
    }

    private async Task<Coupon?> CouponDaPromozioneAsync(string? idCodice, string? codice, CancellationToken ct)
    {
        if (idCodice is not null && await db.Coupon.FirstOrDefaultAsync(c => c.Affiliato && c.ProprietarioId != null
                && c.Collegamenti.Any(l => l.Piattaforma == Piattaforma.Stripe && l.IdCodicePromozionale == idCodice), ct) is { } collegato)
            return collegato;
        return codice is null ? null : await CouponPartnerAsync(codice, ct);
    }

    /// <summary>A7: è un lead se uno dei codici è un coupon di segnalazione del portale (o, se il portale non lo conosce, dal codice).</summary>
    private async Task<bool> EUnLeadAsync(IReadOnlyList<string> codici, CancellationToken ct)
    {
        if (codici.Count == 0) return false;
        var noti = await db.Coupon.AsNoTracking().Where(c => codici.Contains(c.Codice)).Select(c => new { c.Codice, c.Tipo }).ToListAsync(ct);
        return codici.Any(codice => noti.FirstOrDefault(n => n.Codice == codice)?.Tipo == TipoCoupon.Segnalazione
                                    || (noti.All(n => n.Codice != codice) && Coupon.TipoDaCodice(codice, null) == TipoCoupon.Segnalazione));
    }
}
