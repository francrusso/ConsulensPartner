using System.ComponentModel.DataAnnotations;
using CP.Domain.Common;
using CP.Domain.Coupons;
using CP.Domain.Vendite;
using CP.Infrastructure.Persistence;
using CP.Web.Infrastruttura;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CP.Web.Controllers;

public sealed record RigaCommissione(Commissione Commissione, string Beneficiario, Vendita? Vendita);

public sealed class CommissioniViewModel
{
    public required List<RigaCommissione> Righe { get; init; }
    public required List<(Guid Id, string Nome)> Collaboratori { get; init; }
    public required List<(Guid Id, string Codice)> Coupon { get; init; }
    public StatoCommissione? Stato { get; init; }
    public TipoCommissione? Tipo { get; init; }
    public Guid? BeneficiarioId { get; init; }
    public bool Sospese { get; init; }
    public bool Eliminate { get; init; }
    public int Pagina { get; init; }
    public int Pagine { get; init; }
    public int Totale { get; init; }
    public decimal Somma { get; init; }
    public EsitoPagamentiMensili? PagamentiMensili { get; init; }
    public string? NomePagamentiMensili { get; init; }
    public bool PagamentiMensiliAutomatici { get; init; }
}

public sealed class CommissioneForm
{
    [Required(ErrorMessage = "Scegli il beneficiario.")]
    public Guid? BeneficiarioId { get; set; }
    public Guid? VenditaId { get; set; }
    public Guid? RegolaEconomicaId { get; set; }
    [Required(ErrorMessage = "Inserisci l'importo.")]
    public decimal? Importo { get; set; }
    public string Valuta { get; set; } = "EUR";
    public StatoCommissione Stato { get; set; } = StatoCommissione.InAttesa;
    [StringLength(2000)]
    public string? Motivo { get; set; }
    public DateOnly? PagataIl { get; set; }
    [StringLength(Commissione.LunghezzaRiferimento)]
    public string? RiferimentoPagamento { get; set; }
    [StringLength(1000)]
    public string? NotePagamento { get; set; }

    public DatiCommissioneManuale Dati() => new(BeneficiarioId!.Value, VenditaId, RegolaEconomicaId, Importo ?? 0, Valuta, Stato, Motivo,
        PagataIl?.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Utc), RiferimentoPagamento, NotePagamento);

    public static CommissioneForm Da(Commissione k) => new()
    {
        BeneficiarioId = k.BeneficiarioId, VenditaId = k.VenditaId, RegolaEconomicaId = k.RegolaEconomicaId, Importo = k.Importo, Valuta = k.Valuta,
        Stato = k.Stato, Motivo = k.Motivo, PagataIl = k.PagataIl is { } p ? DateOnly.FromDateTime(p) : null,
        RiferimentoPagamento = k.RiferimentoPagamento, NotePagamento = k.NotePagamento,
    };
}

public sealed class SchedaCommissioneViewModel
{
    public Commissione? Commissione { get; init; }
    public required CommissioneForm Form { get; init; }
    public Vendita? Vendita { get; init; }
    public required List<(Guid Id, string Nome)> Collaboratori { get; init; }
    public required List<(Guid Id, string Nome)> Regole { get; init; }
    public Commissione? Originale { get; init; }
}

/// <summary>
/// Commissioni: approvazione e pagamento (anche più insieme), commissioni manuali, eliminazione, ricalcolo storico di un
/// coupon e pagamenti mensili. Una commissione sospesa (ordine in sospeso, A2) non si approva né si paga.
/// </summary>
[Authorize(Policy = Policy.Commissioni)]
public sealed class CommissioniController(AppDbContext db, ServizioCommissioni servizio, ServizioVendite vendite,
    IOptions<OpzioniPagamentiMensili> mensili) : AppController
{
    public const int PerPagina = 50;

    public async Task<IActionResult> Index(StatoCommissione? stato, TipoCommissione? tipo, Guid? beneficiarioId, bool sospese = false,
        bool eliminate = false, int pagina = 1)
    {
        var query = db.Commissioni.AsNoTracking().Where(k => eliminate ? k.EliminataIl != null : k.EliminataIl == null);
        if (stato is { } s) query = query.Where(k => k.Stato == s);
        if (tipo is { } t) query = query.Where(k => k.Tipo == t);
        if (beneficiarioId is { } b) query = query.Where(k => k.BeneficiarioId == b);
        if (sospese) query = query.Where(k => k.Sospesa);
        var totale = await query.CountAsync();
        var pagine = Math.Max(1, (int)Math.Ceiling(totale / (double)PerPagina));
        pagina = Math.Clamp(pagina, 1, pagine);
        var somma = (await query.Select(k => k.Importo).ToListAsync()).Sum(); // in memoria: SQLite non somma i decimali
        var elenco = await query.OrderByDescending(k => k.CreatoIl).Skip((pagina - 1) * PerPagina).Take(PerPagina).ToListAsync();
        var idVendite = elenco.Where(k => k.VenditaId != null).Select(k => k.VenditaId!.Value).Distinct().ToList();
        var venduto = await db.Vendite.AsNoTracking().Where(v => idVendite.Contains(v.Id)).ToDictionaryAsync(v => v.Id);
        var collaboratori = await db.Collaboratori.AsNoTracking().OrderBy(x => x.Nome).Select(x => new { x.Id, x.Nome }).ToListAsync();
        var nomi = collaboratori.ToDictionary(x => x.Id, x => x.Nome);
        EsitoPagamentiMensili? mensile = null;
        if (mensili.Value.CollaboratoreId is not null)
        {
            try { mensile = await servizio.PagamentiMensiliAsync(applica: false); }
            catch (DomainException ex) { Errore(ex.Message); }
        }
        return View(new CommissioniViewModel
        {
            Righe = elenco.Select(k => new RigaCommissione(k, nomi.GetValueOrDefault(k.BeneficiarioId, "?"),
                k.VenditaId is { } v ? venduto.GetValueOrDefault(v) : null)).ToList(),
            Collaboratori = collaboratori.Select(x => (x.Id, x.Nome)).ToList(),
            Coupon = (await db.Coupon.AsNoTracking().Where(c => c.ProprietarioId != null).OrderBy(c => c.Codice).Select(c => new { c.Id, c.Codice }).ToListAsync())
                .Select(c => (c.Id, c.Codice)).ToList(),
            Stato = stato, Tipo = tipo, BeneficiarioId = beneficiarioId, Sospese = sospese, Eliminate = eliminate,
            Pagina = pagina, Pagine = pagine, Totale = totale, Somma = somma,
            PagamentiMensili = mensile, PagamentiMensiliAutomatici = mensili.Value.Attivi,
            NomePagamentiMensili = mensili.Value.CollaboratoreId is { } m ? nomi.GetValueOrDefault(m) : null,
        });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Approva(List<Guid> ids, string? ritorno)
    {
        try { Conferma($"Approvate {await servizio.ApprovaAsync(ids)} commissioni su {ids.Count} scelte."); }
        catch (DomainException ex) { Errore(ex.Message); }
        return Torna(ritorno);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Paga(List<Guid> ids, DateOnly? pagataIl, string? riferimento, string? note, string? ritorno)
    {
        try
        {
            if (pagataIl is not { } data) throw new DomainException("Indica data e riferimento del pagamento.");
            Conferma($"Segnate pagate {await servizio.SegnaPagateAsync(ids, data, riferimento ?? "", note)} commissioni su {ids.Count} scelte.");
        }
        catch (DomainException ex) { Errore(ex.Message); }
        return Torna(ritorno);
    }

    [HttpGet]
    public async Task<IActionResult> Nuova(Guid? venditaId, Guid? beneficiarioId) =>
        View("Scheda", await Scheda(null, new CommissioneForm { VenditaId = venditaId, BeneficiarioId = beneficiarioId }));

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Nuova(CommissioneForm form)
    {
        if (ModelState.IsValid)
        {
            try
            {
                var k = await servizio.SalvaAsync(null, form.Dati());
                Conferma("Commissione salvata.");
                return k.VenditaId is { } v ? RedirectToAction("Dettaglio", "Vendite", new { id = v }) : RedirectToAction(nameof(Index));
            }
            catch (DomainException ex) { ModelState.AddModelError("", ex.Message); }
        }
        return View("Scheda", await Scheda(null, form));
    }

    [HttpGet]
    public async Task<IActionResult> Modifica(Guid id)
    {
        if (await db.Commissioni.AsNoTracking().FirstOrDefaultAsync(k => k.Id == id) is not { } k) return NotFound();
        return View("Scheda", await Scheda(k, CommissioneForm.Da(k)));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Modifica(Guid id, CommissioneForm form)
    {
        if (await db.Commissioni.FirstOrDefaultAsync(k => k.Id == id) is not { } k) return NotFound();
        form.VenditaId = k.VenditaId;
        if (ModelState.IsValid)
        {
            try
            {
                await servizio.SalvaAsync(k, form.Dati());
                Conferma("Commissione salvata: da ora è manuale e i ricalcoli non la cambiano.");
                return RedirectToAction(nameof(Modifica), new { id });
            }
            catch (DomainException ex) { ModelState.AddModelError("", ex.Message); }
        }
        return View("Scheda", await Scheda(k, form));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Elimina(Guid id)
    {
        if (await db.Commissioni.FirstOrDefaultAsync(k => k.Id == id) is not { } k) return NotFound();
        try
        {
            await servizio.EliminaAsync(k);
            Conferma("Commissione eliminata.");
        }
        catch (DomainException ex) { Errore(ex.Message); }
        return k.VenditaId is { } v ? RedirectToAction("Dettaglio", "Vendite", new { id = v }) : RedirectToAction(nameof(Index));
    }

    /// <summary>
    /// Ricalcolo storico di un coupon: tutte le commissioni automatiche delle sue vendite si rifanno, anche quelle già
    /// approvate (tornano in attesa). Le pagate e le manuali restano. Il registro conserva prima e dopo.
    /// </summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> RicalcolaCoupon(Guid? couponId)
    {
        try
        {
            if (couponId is not { } id) throw new DomainException("Seleziona un coupon valido.");
            Conferma($"Ricalcolate {await vendite.RicalcolaCouponAsync(id, storico: true, HttpContext.RequestAborted)} vendite del coupon.");
        }
        catch (DomainException ex) { Errore(ex.Message); }
        return RedirectToAction(nameof(Index));
    }

    /// <summary>Registra subito i pagamenti mensili scaduti del collaboratore configurato (segna pagate, non sposta denaro).</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> PagamentiMensili()
    {
        try
        {
            var e = await servizio.PagamentiMensiliAsync(applica: true);
            Conferma(e.Segnate == 0 ? "Nessuna commissione da registrare." : $"Segnate pagate {e.Segnate} commissioni ({e.Totale:N2} €) con riferimento AUTO-MENSILE-{e.Scadenza}.");
        }
        catch (DomainException ex) { Errore(ex.Message); }
        return RedirectToAction(nameof(Index));
    }

    private IActionResult Torna(string? ritorno) => Url.IsLocalUrl(ritorno) ? LocalRedirect(ritorno!) : RedirectToAction(nameof(Index));

    private async Task<SchedaCommissioneViewModel> Scheda(Commissione? k, CommissioneForm form) => new()
    {
        Commissione = k, Form = form,
        Vendita = form.VenditaId is { } v ? await db.Vendite.AsNoTracking().FirstOrDefaultAsync(x => x.Id == v) : null,
        Collaboratori = (await db.Collaboratori.AsNoTracking().OrderBy(x => x.Nome).Select(x => new { x.Id, x.Nome }).ToListAsync()).Select(x => (x.Id, x.Nome)).ToList(),
        Regole = (await db.RegoleEconomiche.AsNoTracking().OrderBy(x => x.Nome).Select(x => new { x.Id, x.Nome }).ToListAsync()).Select(x => (x.Id, x.Nome)).ToList(),
        Originale = k?.StornoDiId is { } o ? await db.Commissioni.AsNoTracking().FirstOrDefaultAsync(x => x.Id == o) : null,
    };
}
