using System.ComponentModel.DataAnnotations;
using System.Globalization;
using CP.Domain.Catalogo;
using CP.Domain.Collaboratori;
using CP.Domain.Common;
using CP.Domain.Coupons;
using CP.Infrastructure.Pagamenti;
using CP.Infrastructure.Persistence;
using CP.Infrastructure.WooCommerce;
using CP.Web.Infrastruttura;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CP.Web.Controllers;

public sealed class ScontoProdottoForm
{
    public int ProdottoId { get; set; }
    public decimal Sconto { get; set; }
    public decimal? ScontoRinnovi { get; set; }
}

public sealed class CouponForm
{
    [Required(ErrorMessage = "Inserisci il codice."), StringLength(Coupon.LunghezzaCodice)]
    public string Codice { get; set; } = "";
    [Required(ErrorMessage = "Scegli il collaboratore principale.")]
    public Guid? ProprietarioId { get; set; }
    public TipoCoupon Tipo { get; set; }
    public bool PredefinitoPerLead { get; set; }
    public TipoSconto TipoSconto { get; set; }
    public ModoSconto Modo { get; set; }
    public decimal? Sconto { get; set; }
    public decimal? ScontoRinnovi { get; set; }
    public List<ScontoProdottoForm> ScontiProdotto { get; set; } = [];
    /// <summary>Id WooCommerce separati da virgole (con lo sconto unico).</summary>
    public string? ProdottiInclusi { get; set; }
    public string? ProdottiEsclusi { get; set; }
    public string? ProdottiStripe { get; set; }
    public DurataSconto Durata { get; set; }
    public BeneficiariCoupon Beneficiari { get; set; }
    public List<Guid> Associati { get; set; } = [];
    public List<Guid> BeneficiariScelti { get; set; } = [];
    [Range(1, int.MaxValue, ErrorMessage = "Il numero massimo di utilizzi deve essere positivo.")]
    public int? UtilizziMassimi { get; set; }
    public DateOnly? ValidoFino { get; set; }
    public List<Piattaforma> Piattaforme { get; set; } = [];
    public string Valuta { get; set; } = "EUR";

    public DatiCoupon Dati()
    {
        var sconti = new Dictionary<int, decimal>();
        var rinnovi = new Dictionary<int, decimal>();
        foreach (var r in ScontiProdotto.Where(r => r.ProdottoId != 0))
        {
            if (!sconti.TryAdd(r.ProdottoId, r.Sconto)) throw new DomainException("Ogni prodotto può comparire una sola volta tra gli sconti per prodotto.");
            rinnovi[r.ProdottoId] = r.ScontoRinnovi ?? r.Sconto;
        }
        // Fine giornata (UTC), come il vecchio portale: la scadenza vale per tutto il giorno scelto.
        DateTime? fino = ValidoFino is { } d ? d.ToDateTime(new TimeOnly(23, 59, 59), DateTimeKind.Utc) : null;
        return new DatiCoupon(Codice, Tipo, PredefinitoPerLead, TipoSconto, Modo, Sconto ?? 0, ScontoRinnovi, sconti, rinnovi,
            Ids(ProdottiInclusi), Ids(ProdottiEsclusi), Testi(ProdottiStripe), Durata, Beneficiari, Associati, BeneficiariScelti,
            UtilizziMassimi, fino, Piattaforme, Valuta);
    }

    public static CouponForm Da(Coupon c) => new()
    {
        Codice = c.Codice, ProprietarioId = c.ProprietarioId, Tipo = c.Tipo, PredefinitoPerLead = c.PredefinitoPerLead, TipoSconto = c.TipoSconto,
        Modo = c.Modo, Sconto = c.Modo == ModoSconto.Unico ? c.Sconto : null,
        ScontoRinnovi = c.Modo == ModoSconto.Unico && c.Durata == DurataSconto.AncheRinnovi ? c.ScontoRinnovi : null,
        ScontiProdotto = c.ScontiProdotto.Select(p => new ScontoProdottoForm
        {
            ProdottoId = p.Key, Sconto = p.Value, ScontoRinnovi = c.ScontiProdottoRinnovi.GetValueOrDefault(p.Key, p.Value),
        }).ToList(),
        ProdottiInclusi = c.Modo == ModoSconto.Unico ? string.Join(", ", c.ProdottiInclusi) : null,
        ProdottiEsclusi = string.Join(", ", c.ProdottiEsclusi), ProdottiStripe = string.Join(", ", c.ProdottiStripe),
        Durata = c.Durata, Beneficiari = c.Beneficiari, Associati = c.Associati.Select(a => a.CollaboratoreId).ToList(),
        BeneficiariScelti = c.Associati.Where(a => a.RiceveCommissione).Select(a => a.CollaboratoreId).ToList(),
        UtilizziMassimi = c.UtilizziMassimi, ValidoFino = c.ValidoFino is { } f ? DateOnly.FromDateTime(f) : null,
        Piattaforme = c.Collegamenti.Select(x => x.Piattaforma).ToList(), Valuta = c.Valuta,
    };

    private static List<int> Ids(string? testo)
    {
        var ids = new List<int>();
        foreach (var parte in Testi(testo))
        {
            if (!int.TryParse(parte, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
                throw new DomainException($"'{parte}' non è un id di prodotto WooCommerce valido.");
            ids.Add(id);
        }
        return ids;
    }

    private static List<string> Testi(string? testo) =>
        (testo ?? "").Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
}

/// <summary>Prodotto o variante WooCommerce da scegliere per gli sconti per prodotto.</summary>
public sealed record OpzioneProdotto(int Id, string Etichetta, string Categoria);

public sealed class SchedaCouponViewModel
{
    public Coupon? Coupon { get; init; }
    public required CouponForm Form { get; init; }
    public IReadOnlyList<Collaboratore> Collaboratori { get; init; } = [];
    public IReadOnlyList<OpzioneProdotto> Prodotti { get; init; } = [];
    public string? AvvisoCatalogo { get; init; }
    public bool WooCommerce { get; init; }
    public bool Stripe { get; init; }
}

public sealed record RigaCoupon(Coupon Coupon, string? Proprietario, int Lead);

public sealed class CouponViewModel
{
    public IReadOnlyList<RigaCoupon> Righe { get; init; } = [];
    public string? Ricerca { get; init; }
    public TipoCoupon? Tipo { get; init; }
    public bool? Attivi { get; init; }
    public bool SenzaProprietario { get; init; }
    public IReadOnlyDictionary<TipoCoupon, int> Conteggi { get; init; } = new Dictionary<TipoCoupon, int>();
    public int Pagina { get; init; }
    public int Pagine { get; init; }
}

/// <summary>Coupon partner: creati qui e pubblicati su WooCommerce e Stripe, oppure importati dalla sincronizzazione.</summary>
[Authorize(Policy = Policy.Coupon)]
public sealed class CouponController(AppDbContext db, ServizioCoupon servizio, SincronizzazioneIntegrazioni sincronizzazione,
    ICatalogoProdotti catalogo, IClienteWooCommerce woo, IClienteStripe stripe) : AppController
{
    private const int PerPagina = 50;

    public async Task<IActionResult> Index(string? q, TipoCoupon? tipo, bool? attivi, bool senzaProprietario = false, int pagina = 1)
    {
        var nomi = await db.Collaboratori.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.Nome);
        var query = db.Coupon.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(q))
        {
            var t = q.Trim();
            var codice = t.ToUpperInvariant();
            var proprietari = nomi.Where(n => n.Value.Contains(t, StringComparison.OrdinalIgnoreCase)).Select(n => (Guid?)n.Key).ToList();
            query = query.Where(c => c.Codice.Contains(codice) || proprietari.Contains(c.ProprietarioId));
        }
        if (attivi is { } a) query = query.Where(c => c.Attivo == a);
        if (senzaProprietario) query = query.Where(c => c.ProprietarioId == null);
        var conteggi = await query.GroupBy(c => c.Tipo).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N);
        if (tipo is { } t2) query = query.Where(c => c.Tipo == t2);
        var totale = await query.CountAsync();
        var pagine = Math.Max(1, (int)Math.Ceiling(totale / (double)PerPagina));
        pagina = Math.Clamp(pagina, 1, pagine);
        var elenco = await query.OrderBy(c => c.Codice).Skip((pagina - 1) * PerPagina).Take(PerPagina).ToListAsync();
        var ids = elenco.Select(c => (Guid?)c.Id).ToList();
        var lead = await db.Segnalazioni.AsNoTracking().Where(s => ids.Contains(s.CouponId))
            .GroupBy(s => s.CouponId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key!.Value, x => x.N);
        return View(new CouponViewModel
        {
            Righe = elenco.Select(c => new RigaCoupon(c, c.ProprietarioId is { } p ? nomi.GetValueOrDefault(p) : null, lead.GetValueOrDefault(c.Id))).ToList(),
            Ricerca = q, Tipo = tipo, Attivi = attivi, SenzaProprietario = senzaProprietario, Conteggi = conteggi, Pagina = pagina, Pagine = pagine,
        });
    }

    [HttpGet]
    public async Task<IActionResult> Nuovo(Guid? proprietarioId) => View("Scheda", await Scheda(null, new CouponForm
    {
        ProprietarioId = proprietarioId,
        // Come il vecchio portale: retrocessioni ai soli associati scelti, a partire dal principale.
        BeneficiariScelti = proprietarioId is { } p ? [p] : [],
        Piattaforme = woo.Configurato ? [Piattaforma.WooCommerce] : stripe.Configurato ? [Piattaforma.Stripe] : [],
    }));

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Nuovo(CouponForm form)
    {
        if (ModelState.IsValid)
        {
            try
            {
                var (coupon, esiti) = await servizio.SalvaAsync(null, form.ProprietarioId!.Value, form.Dati(), HttpContext.RequestAborted);
                Esito($"Coupon {coupon.Codice} creato", esiti);
                return RedirectToAction(nameof(Modifica), new { id = coupon.Id });
            }
            catch (DomainException ex) { ModelState.AddModelError("", ex.Message); }
        }
        return View("Scheda", await Scheda(null, form));
    }

    [HttpGet]
    public async Task<IActionResult> Modifica(Guid id)
    {
        if (await db.Coupon.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id) is not { } c) return NotFound();
        return View("Scheda", await Scheda(c, CouponForm.Da(c)));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Modifica(Guid id, CouponForm form)
    {
        if (await db.Coupon.FirstOrDefaultAsync(c => c.Id == id) is not { } c) return NotFound();
        if (ModelState.IsValid)
        {
            try
            {
                var (_, esiti) = await servizio.SalvaAsync(c, form.ProprietarioId!.Value, form.Dati(), HttpContext.RequestAborted);
                Esito($"Coupon {c.Codice} salvato", esiti);
                return RedirectToAction(nameof(Modifica), new { id });
            }
            catch (DomainException ex) { ModelState.AddModelError("", ex.Message); }
        }
        return View("Scheda", await Scheda(c, form));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Disattiva(Guid id)
    {
        if (await db.Coupon.FirstOrDefaultAsync(c => c.Id == id) is not { } c) return NotFound();
        Esito($"Coupon {c.Codice} disattivato", await servizio.DisattivaAsync(c, HttpContext.RequestAborted));
        return RedirectToAction(nameof(Modifica), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Elimina(Guid id)
    {
        if (await db.Coupon.FirstOrDefaultAsync(c => c.Id == id) is not { } c) return NotFound();
        try
        {
            var codice = c.Codice;
            Esito($"Coupon {codice} eliminato", await servizio.EliminaAsync(c, HttpContext.RequestAborted));
            return RedirectToAction(nameof(Index));
        }
        catch (DomainException ex)
        {
            Errore(ex.Message);
            return RedirectToAction(nameof(Modifica), new { id });
        }
    }

    /// <summary>Riscrive su WooCommerce tutti i coupon partner del portale (prima di spegnere i plugin, <c>docs/cambio-senza-php.md</c>).</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Ripubblica()
    {
        var (pubblicati, disattivati, errori) = await servizio.RipubblicaWooCommerceAsync(HttpContext.RequestAborted);
        var testo = $"Coupon riscritti su WooCommerce: {pubblicati} attivi e {disattivati} disattivati.";
        if (errori.Count == 0) Conferma(testo);
        else Errore($"{testo} Non riusciti: {string.Join(" · ", errori.Take(10))}{(errori.Count > 10 ? $" (e altri {errori.Count - 10})" : "")}. Ripeti per riprovare.");
        return RedirectToAction(nameof(Index));
    }

    /// <summary>Importa i coupon partner di WooCommerce e Stripe (la sincronizzazione completa è nella pagina Integrazioni).</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Sincronizza()
    {
        var r = await sincronizzazione.EseguiAsync(AmbitoSincronizzazione.Coupon, HttpContext.RequestAborted);
        if (r?.Coupon is not { } c) Errore("Sincronizzazione già in corso: attendi che finisca.");
        else IntegrazioniController.Riepilogo(this, r);
        return RedirectToAction(nameof(Index));
    }

    private void Esito(string messaggio, IReadOnlyList<EsitoPiattaforma> esiti)
    {
        var errori = esiti.Where(e => e.Esito == EsitoOperazione.Errore).ToList();
        var dettaglio = esiti.Count > 0 ? $" ({string.Join("; ", esiti.Select(e => e.Testo))})" : "";
        if (errori.Count > 0) Errore($"{messaggio}, ma non su tutte le piattaforme{dettaglio}. Salva di nuovo per riprovare.");
        else Conferma($"{messaggio}{dettaglio}.");
    }

    private async Task<SchedaCouponViewModel> Scheda(Coupon? coupon, CouponForm form)
    {
        var collaboratori = await db.Collaboratori.AsNoTracking().OrderBy(c => c.Nome).ToListAsync();
        IReadOnlyList<OpzioneProdotto> prodotti = [];
        string? avviso = null;
        if (!catalogo.Disponibile) avviso = "WooCommerce non è configurato: per gli sconti per prodotto inserisci a mano l'id del prodotto o della variante.";
        else
        {
            try { prodotti = Opzioni(await catalogo.VociAsync(HttpContext.RequestAborted)); }
            catch (ErroreCatalogo ex) { avviso = ex.Message; }
        }
        return new SchedaCouponViewModel
        {
            Coupon = coupon, Form = form, Collaboratori = collaboratori, Prodotti = prodotti, AvvisoCatalogo = avviso,
            WooCommerce = woo.Configurato, Stripe = stripe.Configurato,
        };
    }

    /// <summary>Le voci del catalogo come prodotti scontabili: le voci a fatturazione automatica si dividono nelle loro varianti.</summary>
    internal static IReadOnlyList<OpzioneProdotto> Opzioni(IEnumerable<VoceCatalogo> voci) =>
        voci.SelectMany(v => v.FatturazioneAutomatica
                ? v.VariantiFatturazione.Select(f => new OpzioneProdotto(f.VarianteId, $"{v.Etichetta.Replace(" · Fatturazione automatica", "")} · {f.Etichetta}", v.Servizio.Categoria))
                : [new OpzioneProdotto(v.VarianteId ?? v.ProdottoId, v.Etichetta, v.Servizio.Categoria)])
            .DistinctBy(o => o.Id).OrderBy(o => o.Categoria).ThenBy(o => o.Etichetta).ToList();
}
