using System.ComponentModel.DataAnnotations;
using CP.Domain.Common;
using CP.Domain.Contratti;
using CP.Infrastructure.Persistence;
using CP.Web.Infrastruttura;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CP.Web.Controllers;

public sealed class ContrattoForm
{
    public Guid CollaboratoreId { get; set; }

    [Required(ErrorMessage = "Inserisci il numero."), StringLength(Contratto.LunghezzaNumero)]
    public string Numero { get; set; } = "";

    [Required(ErrorMessage = "Inserisci il tipo."), StringLength(Contratto.LunghezzaTipo)]
    public string Tipo { get; set; } = Contratto.TipiProposti[0];

    public StatoContratto Stato { get; set; } = StatoContratto.DaVisionare;
    public Guid? RegolaEconomicaId { get; set; }

    [Required(ErrorMessage = "Inserisci la decorrenza.")]
    public DateTime? DecorrenzaIl { get; set; }
    public DateTime? ScadenzaIl { get; set; }
    public bool Ricorrente { get; set; }
    public bool RinnovoTacito { get; set; }
    public int MesiRinnovo { get; set; } = 12;
    public ModalitaRinnovo ModalitaRinnovo { get; set; } = ModalitaRinnovo.Approvazione;
    public int GiorniPreavviso { get; set; } = 60;
    public string? Termini { get; set; }
    public bool RimuoviPdf { get; set; }

    /// <summary>Le date scelte nel calendario valgono dalla mezzanotte UTC, come nel vecchio portale.</summary>
    public DatiContratto Dati() => new(Numero, Tipo, Stato, RegolaEconomicaId, Utc(DecorrenzaIl!.Value), ScadenzaIl is { } s ? Utc(s) : null,
        Ricorrente, RinnovoTacito, MesiRinnovo, ModalitaRinnovo, GiorniPreavviso, Termini);

    private static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d.Date, DateTimeKind.Utc);

    public static ContrattoForm Da(Contratto c) => new()
    {
        CollaboratoreId = c.CollaboratoreId, Numero = c.Numero, Tipo = c.Tipo, Stato = c.Stato, RegolaEconomicaId = c.RegolaEconomicaId,
        DecorrenzaIl = c.DecorrenzaIl, ScadenzaIl = c.ScadenzaIl, Ricorrente = c.Ricorrente, RinnovoTacito = c.RinnovoTacito,
        MesiRinnovo = c.MesiRinnovo, ModalitaRinnovo = c.ModalitaRinnovo, GiorniPreavviso = c.GiorniPreavviso, Termini = c.Termini,
    };
}

public sealed record RigaContratto(Contratto Contratto, string Collaboratore, string? Regola);

public sealed class ContrattiViewModel
{
    public required List<RigaContratto> Righe { get; init; }
    public required List<(Guid Id, string Nome)> Collaboratori { get; init; }
    public StatoContratto? Stato { get; init; }
    public Guid? CollaboratoreId { get; init; }
    public string? Ricerca { get; init; }
}

public sealed class SchedaContrattoViewModel
{
    public Guid? Id { get; init; }
    public required ContrattoForm Form { get; init; }
    public required List<(Guid Id, string Nome, bool Attivo)> Collaboratori { get; init; }
    /// <summary>Regole attive, più quella del contratto anche se disattivata (per non perderla di vista).</summary>
    public required List<(Guid Id, string Nome, bool Attiva)> Regole { get; init; }
    public bool HaPdf { get; init; }
    public bool FirmatoDigitalmente { get; init; }
    public StatoContratto? StatoEffettivo { get; init; }
    public List<RinnovoContratto> Storico { get; init; } = [];
    /// <summary>Commissioni in attesa del suo periodo che l'eliminazione annullerebbe (B1).</summary>
    public Impatto? InAttesa { get; init; }
}

/// <summary>Contratti dei collaboratori, con PDF firmato e rinnovo tacito. Le regole economiche hanno la loro pagina.</summary>
[Authorize(Policy = Policy.Contratti)]
public sealed class ContrattiController(AppDbContext db, ServizioContratti servizio, ServizioCommissioni commissioni, TimeProvider orologio) : AppController
{
    public async Task<IActionResult> Index(StatoContratto? stato, Guid? collaboratoreId, string? q)
    {
        var adesso = orologio.GetUtcNow().UtcDateTime;
        var query = db.Contratti.AsNoTracking();
        if (collaboratoreId is { } c) query = query.Where(x => x.CollaboratoreId == c);
        if (!string.IsNullOrWhiteSpace(q)) { var t = q.Trim().ToUpper(); query = query.Where(x => x.Numero.Contains(t)); }
        var contratti = await query.OrderByDescending(x => x.DecorrenzaIl).ToListAsync();
        // Lo stato mostrato e filtrato è quello effettivo: un attivo con la scadenza passata è scaduto.
        if (stato is { } s) contratti = contratti.Where(x => x.StatoEffettivo(adesso) == s).ToList();
        var collaboratori = await db.Collaboratori.AsNoTracking().OrderBy(x => x.Nome).Select(x => new { x.Id, x.Nome }).ToListAsync();
        var nomi = collaboratori.ToDictionary(x => x.Id, x => x.Nome);
        var regole = await db.RegoleEconomiche.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.Nome);
        return View(new ContrattiViewModel
        {
            Righe = contratti.Select(x => new RigaContratto(x, nomi.GetValueOrDefault(x.CollaboratoreId, "?"),
                x.RegolaEconomicaId is { } r ? regole.GetValueOrDefault(r) : null)).ToList(),
            Collaboratori = collaboratori.Select(x => (x.Id, x.Nome)).ToList(),
            Stato = stato, CollaboratoreId = collaboratoreId, Ricerca = q,
        });
    }

    [HttpGet]
    public async Task<IActionResult> Nuovo(Guid? collaboratoreId, Guid? regolaEconomicaId) =>
        View("Scheda", await Scheda(null, new ContrattoForm
        {
            CollaboratoreId = collaboratoreId ?? Guid.Empty,
            RegolaEconomicaId = regolaEconomicaId,
            Numero = $"PART-{orologio.GetUtcNow().Year}-",
            DecorrenzaIl = orologio.GetUtcNow().UtcDateTime.Date,
        }));

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Nuovo(ContrattoForm form, IFormFile? pdf)
    {
        if (form.CollaboratoreId == Guid.Empty) ModelState.AddModelError(nameof(form.CollaboratoreId), "Scegli il collaboratore.");
        if (ModelState.IsValid)
        {
            try
            {
                var c = await servizio.CreaAsync(form.CollaboratoreId, form.Dati(), await Pdf(pdf));
                Conferma($"Contratto {c.Numero} creato.");
                return RedirectToAction(nameof(Modifica), new { id = c.Id });
            }
            catch (DomainException ex) { ModelState.AddModelError("", ex.Message); }
        }
        return View("Scheda", await Scheda(null, form));
    }

    [HttpGet]
    public async Task<IActionResult> Modifica(Guid id, Guid? regolaEconomicaId)
    {
        if (await db.Contratti.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id) is not { } c) return NotFound();
        var form = ContrattoForm.Da(c);
        if (regolaEconomicaId is { } r) form.RegolaEconomicaId = r; // appena creata dal contratto
        return View("Scheda", await Scheda(c, form));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Modifica(Guid id, ContrattoForm form, IFormFile? pdf)
    {
        if (await db.Contratti.FirstOrDefaultAsync(c => c.Id == id) is not { } c) return NotFound();
        if (ModelState.IsValid)
        {
            try
            {
                await servizio.AggiornaAsync(c, form.Dati(), await Pdf(pdf), form.RimuoviPdf);
                Conferma("Contratto aggiornato.");
                return RedirectToAction(nameof(Modifica), new { id });
            }
            catch (DomainException ex) { ModelState.AddModelError("", ex.Message); }
        }
        return View("Scheda", await Scheda(c, form));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Elimina(Guid id)
    {
        if (await db.Contratti.FirstOrDefaultAsync(c => c.Id == id) is not { } c) return NotFound();
        await servizio.EliminaAsync(c);
        Conferma($"Contratto {c.Numero} eliminato.");
        return RedirectToAction(nameof(Index));
    }

    private static async Task<PdfCaricato?> Pdf(IFormFile? file)
    {
        if (file is null || file.Length == 0) return null;
        if (file.Length > ServizioContratti.DimensioneMassimaPdf) throw new DomainException("Il PDF firmato non può superare 20 MB.");
        using var m = new MemoryStream();
        await file.CopyToAsync(m);
        return new PdfCaricato(file.FileName, m.ToArray());
    }

    private async Task<SchedaContrattoViewModel> Scheda(Contratto? c, ContrattoForm form)
    {
        var regole = await db.RegoleEconomiche.AsNoTracking()
            .Where(r => r.Attiva || r.Id == form.RegolaEconomicaId)
            .OrderByDescending(r => r.Predefinita).ThenBy(r => r.Nome).Select(r => new { r.Id, r.Nome, r.Attiva }).ToListAsync();
        var collaboratori = await db.Collaboratori.AsNoTracking().OrderBy(x => x.Nome).Select(x => new { x.Id, x.Nome, x.Attivo }).ToListAsync();
        return new SchedaContrattoViewModel
        {
            Id = c?.Id, Form = form, HaPdf = c?.FileFirmato is not null, FirmatoDigitalmente = DocumentiFirmati.FirmatoDigitalmente(c?.FileFirmato),
            StatoEffettivo = c?.StatoEffettivo(orologio.GetUtcNow().UtcDateTime),
            Storico = c?.StoricoRinnovi.OrderByDescending(r => r.RinnovatoIl).ToList() ?? [],
            Regole = regole.Select(r => (r.Id, r.Nome, r.Attiva)).ToList(),
            Collaboratori = collaboratori.Select(x => (x.Id, x.Nome, x.Attivo)).ToList(),
            InAttesa = c is null ? null : await commissioni.InAttesaPerContrattoAsync(c),
        };
    }
}
