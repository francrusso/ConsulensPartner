using System.Globalization;
using CP.Domain.Catalogo;
using CP.Domain.Collaboratori;
using CP.Domain.Contratti;
using CP.Domain.Coupons;
using CP.Domain.Lead;
using CP.Domain.Materiali;
using CP.Domain.RegoleEconomiche;
using CP.Domain.Vendite;
using CP.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CP.Web.Infrastruttura;

/// <summary>
/// Chi sta guardando il portale partner: il collaboratore stesso, oppure il super amministratore in anteprima (le sue
/// azioni restano a suo nome nel registro).
/// </summary>
public sealed record Portale(Collaboratore Collaboratore, bool Anteprima)
{
    public bool Vede(SezionePortale s) => Collaboratore.Attivo && Collaboratore.Vede(s);
}

/// <summary>Una commissione come la vede il partner: con la vendita, il codice e il cliente solo se la vendita è sua.</summary>
public sealed record MovimentoPartner(Commissione Commissione, Vendita? Vendita, string? Codice, string? Cliente, string? Fonte);

public sealed record RiepilogoCommissioni(decimal Totale, decimal Pagato, decimal DaPagare);

public sealed record CollaboratoreRete(Guid Id, string Nome, TipoCollaboratore Tipo, bool Attivo, IReadOnlyList<string> Codici, int Conversioni,
    decimal Generato, decimal Guadagno);

/// <summary>Un prodotto del listino con il prezzo scontato dal coupon scelto (null se il coupon non vale per quel prodotto).</summary>
public sealed record PrezzoListino(string Etichetta, int ProdottoId, int? VarianteId, decimal? Prezzo, decimal? Scontato, decimal? ScontoProdotto, string? Url, string? Sku);

/// <summary>
/// I dati del portale partner, con le regole del vecchio <c>/api/portal/data</c>: il partner vede solo le commissioni
/// approvate o pagate (mai quelle in attesa né le sospese, A2), il nome del cliente solo per le vendite sue, le note interne
/// mai; ogni sezione si controlla anche qui, non solo nel menù (A9). Elenchi con paginazione (A10).
/// </summary>
public sealed class ServizioPortalePartner(AppDbContext db, UtenteCorrente utente, TimeProvider orologio)
{
    public const int PerPagina = 25;

    /// <summary>Il portale da mostrare, o null se l'utente non può vederlo (partner senza scheda, staff senza anteprima).</summary>
    public async Task<Portale?> PortaleAsync(Guid? anteprima)
    {
        if (anteprima is { } id)
            return utente.IsAmministratore && await db.Collaboratori.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id) is { } c ? new Portale(c, true) : null;
        if (!utente.IsPartner || utente.CollaboratoreId is not { } proprio) return null;
        return await db.Collaboratori.AsNoTracking().FirstOrDefaultAsync(c => c.Id == proprio) is { } mio ? new Portale(mio, false) : null;
    }

    /// <summary>Le sezioni abilitate del partner collegato (per il menù); vuoto per lo staff o un profilo sospeso.</summary>
    public async Task<IReadOnlyList<SezionePortale>> SezioniAsync()
    {
        if (!utente.IsPartner || utente.CollaboratoreId is not { } id) return [];
        var c = await db.Collaboratori.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
        return c is { Attivo: true } ? c.Sezioni : [];
    }

    private IQueryable<Commissione> Visibili(Guid collaboratoreId) => db.Commissioni.AsNoTracking()
        .Where(k => k.BeneficiarioId == collaboratoreId && k.EliminataIl == null && !k.Sospesa
                    && (k.Stato == StatoCommissione.DaPagare || k.Stato == StatoCommissione.Pagata));

    /// <summary>Coupon associati al collaboratore (proprietario o associato), attivi.</summary>
    public Task<List<Coupon>> CouponAsync(Guid collaboratoreId) =>
        db.Coupon.AsNoTracking().Where(c => c.Attivo && (c.ProprietarioId == collaboratoreId || c.Associati.Any(a => a.CollaboratoreId == collaboratoreId)))
            .OrderBy(c => c.Codice).ToListAsync();

    /// <summary>Commissioni dirette (non di rete), con il riepilogo calcolato su tutte, e una pagina di movimenti.</summary>
    public async Task<(RiepilogoCommissioni Riepilogo, List<MovimentoPartner> Movimenti, int Pagine)> CommissioniAsync(Guid collaboratoreId, int pagina)
    {
        var query = Visibili(collaboratoreId).Where(k => k.Tipo != TipoCommissione.Rete);
        var importi = await query.Select(k => new { k.Stato, k.Importo }).ToListAsync();
        var riepilogo = new RiepilogoCommissioni(importi.Sum(x => x.Importo), importi.Where(x => x.Stato == StatoCommissione.Pagata).Sum(x => x.Importo),
            importi.Where(x => x.Stato == StatoCommissione.DaPagare).Sum(x => x.Importo));
        var pagine = Math.Max(1, (int)Math.Ceiling(importi.Count / (double)PerPagina));
        var elenco = await query.OrderByDescending(k => k.CreatoIl).Skip((Math.Clamp(pagina, 1, pagine) - 1) * PerPagina).Take(PerPagina).ToListAsync();
        return (riepilogo, await MovimentiAsync(elenco, collaboratoreId), pagine);
    }

    private async Task<List<MovimentoPartner>> MovimentiAsync(List<Commissione> commissioni, Guid collaboratoreId)
    {
        var idVendite = commissioni.Where(k => k.VenditaId != null).Select(k => k.VenditaId!.Value).Distinct().ToList();
        var vendite = await db.Vendite.AsNoTracking().Where(v => idVendite.Contains(v.Id)).ToDictionaryAsync(v => v.Id);
        var idCoupon = vendite.Values.Where(v => v.CouponId != null).Select(v => v.CouponId!.Value).Distinct().ToList();
        var codici = await db.Coupon.AsNoTracking().Where(c => idCoupon.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Codice);
        var idFonti = commissioni.Select(k => k.Dettaglio?.CollaboratoreOrigineId).Where(id => id != null).Select(id => id!.Value)
            .Concat(vendite.Values.Where(v => v.CollaboratoreId != null).Select(v => v.CollaboratoreId!.Value)).Distinct().ToList();
        var nomi = await db.Collaboratori.AsNoTracking().Where(c => idFonti.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Nome);
        return commissioni.Select(k =>
        {
            var v = k.VenditaId is { } id ? vendite.GetValueOrDefault(id) : null;
            // Il cliente si vede solo per le vendite del collaboratore stesso, non per quelle della rete.
            var cliente = v is not null && v.CollaboratoreId == collaboratoreId ? v.NomeCliente ?? v.EmailCliente : null;
            var fonte = k.Dettaglio?.CollaboratoreOrigineId ?? (v?.CollaboratoreId != collaboratoreId ? v?.CollaboratoreId : null);
            return new MovimentoPartner(k, v, v?.CouponId is { } c ? codici.GetValueOrDefault(c) : null, cliente, fonte is { } f ? nomi.GetValueOrDefault(f) : null);
        }).ToList();
    }

    /// <summary>
    /// La rete: i subordinati (anche indiretti) e chi ha generato una retrocessione di rete per il collaboratore, con codici,
    /// conversioni, valore generato e guadagno di rete approvato.
    /// </summary>
    public async Task<(List<CollaboratoreRete> Rete, RiepilogoCommissioni Riepilogo, List<MovimentoPartner> Movimenti, int Pagine, int Conversioni)>
        ReteAsync(Guid collaboratoreId, int pagina)
    {
        var tutti = await db.Collaboratori.AsNoTracking().Select(c => new { c.Id, c.Nome, c.Tipo, c.Attivo, c.SuperioreId }).ToListAsync();
        var subordinati = Collaboratore.ConSubordinati(collaboratoreId, tutti.Select(c => (c.Id, c.SuperioreId)));
        subordinati.Remove(collaboratoreId);
        var rete = await Visibili(collaboratoreId).Where(k => k.Tipo == TipoCommissione.Rete).OrderByDescending(k => k.CreatoIl).ToListAsync();
        var movimenti = await MovimentiAsync(rete, collaboratoreId);
        var fonteDi = movimenti.ToDictionary(m => m.Commissione.Id, m => m.Commissione.Dettaglio?.CollaboratoreOrigineId ?? m.Vendita?.CollaboratoreId);
        var membri = tutti.Where(c => subordinati.Contains(c.Id) || fonteDi.Values.Contains(c.Id)).ToList();
        var idMembri = membri.Select(m => (Guid?)m.Id).ToList();
        var codici = await db.Coupon.AsNoTracking().Where(c => c.Affiliato && idMembri.Contains(c.ProprietarioId)).OrderBy(c => c.Codice)
            .Select(c => new { c.ProprietarioId, c.Codice }).ToListAsync();
        var righe = membri.Select(m =>
        {
            var suoi = movimenti.Where(x => fonteDi[x.Commissione.Id] == m.Id).ToList();
            var vendite = suoi.Where(x => x.Vendita is not null).Select(x => x.Vendita!).DistinctBy(v => v.Id).ToList();
            return new CollaboratoreRete(m.Id, m.Nome, m.Tipo, m.Attivo, codici.Where(c => c.ProprietarioId == m.Id).Select(c => c.Codice).ToList(),
                vendite.Count, vendite.Sum(v => v.Totale), suoi.Sum(x => x.Commissione.Importo));
        }).OrderByDescending(r => r.Generato).ThenBy(r => r.Nome, StringComparer.Create(CultureInfo.GetCultureInfo("it-IT"), true)).ToList();
        var riepilogo = new RiepilogoCommissioni(rete.Sum(k => k.Importo), rete.Where(k => k.Stato == StatoCommissione.Pagata).Sum(k => k.Importo),
            rete.Where(k => k.Stato == StatoCommissione.DaPagare).Sum(k => k.Importo));
        var pagine = Math.Max(1, (int)Math.Ceiling(movimenti.Count / (double)PerPagina));
        var conversioni = movimenti.Where(m => m.Vendita is not null).Select(m => m.Vendita!.Id).Distinct().Count();
        return (righe, riepilogo, movimenti.Skip((Math.Clamp(pagina, 1, pagine) - 1) * PerPagina).Take(PerPagina).ToList(), pagine, conversioni);
    }

    /// <summary>Le segnalazioni del collaboratore (senza note interne), con il filtro per stato.</summary>
    /// <summary>Gli ordini attribuiti al collaboratore dal suo link di tracciamento (senza coupon).</summary>
    public Task<int> OrdiniDaLinkAsync(Guid collaboratoreId) =>
        db.Vendite.CountAsync(v => v.CollaboratoreId == collaboratoreId && v.ViaLink);

    public async Task<(List<Segnalazione> Segnalazioni, Dictionary<StatoLead, int> Conteggi, int Pagine)> SegnalazioniAsync(Guid collaboratoreId, StatoLead? stato, int pagina)
    {
        var conteggi = await db.Segnalazioni.AsNoTracking().Where(s => s.CollaboratoreId == collaboratoreId)
            .GroupBy(s => s.Stato).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N);
        var query = db.Segnalazioni.AsNoTracking().Where(s => s.CollaboratoreId == collaboratoreId && (stato == null || s.Stato == stato));
        var totale = await query.CountAsync();
        var pagine = Math.Max(1, (int)Math.Ceiling(totale / (double)PerPagina));
        var elenco = await query.OrderByDescending(s => s.CreatoIl).Skip((Math.Clamp(pagina, 1, pagine) - 1) * PerPagina).Take(PerPagina).ToListAsync();
        return (elenco, conteggi, pagine);
    }

    /// <summary>Il contratto da mostrare: quello firmato e attivo oggi, altrimenti il più recente.</summary>
    public async Task<(Contratto? Contratto, RegolaEconomica? Regola)> ContrattoAsync(Guid collaboratoreId)
    {
        var adesso = orologio.GetUtcNow().UtcDateTime;
        var contratti = await db.Contratti.AsNoTracking().Where(c => c.CollaboratoreId == collaboratoreId).OrderByDescending(c => c.CreatoIl).ToListAsync();
        var contratto = contratti.FirstOrDefault(c => c.StatoEffettivo(adesso) == StatoContratto.FirmatoAttivo) ?? contratti.FirstOrDefault();
        var regola = contratto?.RegolaEconomicaId is { } r ? await db.RegoleEconomiche.AsNoTracking().FirstOrDefaultAsync(x => x.Id == r) : null;
        return (contratto, regola);
    }

    /// <summary>Servizi proposti nel modulo dei lead: i prodotti della regola del contratto, più "Altro / da definire".</summary>
    public async Task<List<string>> ServiziPerLeadAsync(Guid collaboratoreId)
    {
        var (_, regola) = await ContrattoAsync(collaboratoreId);
        var servizi = regola?.Righe.Select(r => r.Etichetta).Distinct().ToList() ?? [];
        if (servizi.Count > 0) servizi.Add("Altro / da definire");
        return servizi;
    }

    public async Task<List<Materiale>> MaterialiAsync(Collaboratore c) =>
        (await db.Materiali.AsNoTracking().Where(m => m.Attivo && m.EliminatoIl == null).OrderByDescending(m => m.CreatoIl).ToListAsync())
            .Where(m => ServizioMateriali.PuoScaricare(m, c)).ToList();

    /// <summary>
    /// Prezzi del listino con lo sconto del coupon (come <c>ServicesView</c>): per prodotto la percentuale della variante o
    /// del prodotto; sconto unico se il prodotto non è escluso ed è tra gli inclusi (o non ce ne sono). Null = non si applica.
    /// </summary>
    public static decimal? ScontoPer(Coupon? coupon, int prodottoId, int? varianteId)
    {
        if (coupon is null) return null;
        if (coupon.Modo == ModoSconto.PerProdotto)
        {
            var valore = varianteId is { } v && coupon.ScontiProdotto.TryGetValue(v, out var sv) ? sv
                : coupon.ScontiProdotto.TryGetValue(prodottoId, out var sp) ? sp : 0;
            return valore > 0 ? valore : null;
        }
        return !coupon.ProdottiEsclusi.Contains(prodottoId) && (coupon.ProdottiInclusi.Count == 0 || coupon.ProdottiInclusi.Contains(prodottoId)) ? coupon.Sconto : null;
    }

    public static decimal? PrezzoScontato(Coupon? coupon, decimal? prezzo, decimal? sconto)
    {
        if (prezzo is not { } p || coupon is null || sconto is not { } s) return prezzo;
        return coupon.TipoSconto == TipoSconto.Percentuale ? Math.Max(0, Math.Round(p * (1 - s / 100), 2)) : Math.Max(0, p - s);
    }

    public static List<PrezzoListino> Listino(IEnumerable<VoceCatalogo> voci, Coupon? coupon)
    {
        static decimal? Prezzo(string t) => decimal.TryParse(t, NumberStyles.Number, CultureInfo.InvariantCulture, out var p) && p > 0 ? p : null;
        var righe = new List<PrezzoListino>();
        foreach (var v in voci)
        {
            if (v.FatturazioneAutomatica)
                foreach (var f in v.VariantiFatturazione)
                {
                    var sconto = ScontoPer(coupon, v.ProdottoId, f.VarianteId);
                    righe.Add(new PrezzoListino($"{v.NomeProdotto}{(v.NomeVariante.Length > 0 ? $" · {v.NomeVariante}" : "")} · {f.Etichetta}", v.ProdottoId,
                        f.VarianteId, Prezzo(f.Prezzo), PrezzoScontato(coupon, Prezzo(f.Prezzo), sconto), sconto, f.Url ?? v.Url, f.Sku));
                }
            else
            {
                var sconto = ScontoPer(coupon, v.ProdottoId, v.VarianteId);
                righe.Add(new PrezzoListino(v.Etichetta, v.ProdottoId, v.VarianteId, Prezzo(v.Prezzo), PrezzoScontato(coupon, Prezzo(v.Prezzo), sconto), sconto, v.Url, v.Sku));
            }
        }
        return righe;
    }
}
