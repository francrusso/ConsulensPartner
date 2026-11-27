using System.ComponentModel.DataAnnotations;
using CP.Domain.Common;
using CP.Domain.Materiali;
using CP.Infrastructure.Persistence;
using CP.Web.Infrastruttura;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CP.Web.Controllers;

public sealed class MaterialeForm
{
    [Required(ErrorMessage = "Inserisci il titolo."), StringLength(Materiale.LunghezzaTitolo)]
    public string Titolo { get; set; } = "";

    [Required(ErrorMessage = "Inserisci la categoria."), StringLength(Materiale.LunghezzaCategoria)]
    public string Categoria { get; set; } = "";

    [StringLength(Materiale.LunghezzaVersione)]
    public string? Versione { get; set; }
    public string? Descrizione { get; set; }
    public VisibilitaMateriale Visibilita { get; set; } = VisibilitaMateriale.Tutti;
    public List<Guid> Destinatari { get; set; } = [];
    /// <summary>"file" o "link".</summary>
    public string Risorsa { get; set; } = "file";
    public string? Link { get; set; }
    public bool Attivo { get; set; } = true;

    public DatiMateriale Dati() => new(Titolo, Categoria, Versione, Descrizione, Visibilita, Destinatari, Attivo);
}

public sealed class SchedaMaterialeViewModel
{
    public Guid? Id { get; init; }
    public required MaterialeForm Form { get; init; }
    public FileMateriale? File { get; init; }
    public required List<string> Categorie { get; init; }
    public required List<(Guid Id, string Nome)> Collaboratori { get; init; }
}

/// <summary>Materiali per i collaboratori: file o link, con la visibilità per tipo di collaboratore o per collaboratori scelti.</summary>
[Authorize(Policy = Policy.Materiali)]
public sealed class MaterialiController(AppDbContext db, ServizioMateriali servizio) : AppController
{
    public async Task<IActionResult> Index(string? q, string? categoria)
    {
        var query = db.Materiali.AsNoTracking().Where(m => m.EliminatoIl == null);
        if (!string.IsNullOrWhiteSpace(categoria)) query = query.Where(m => m.Categoria == categoria);
        if (!string.IsNullOrWhiteSpace(q)) { var t = q.Trim().ToLower(); query = query.Where(m => m.Titolo.ToLower().Contains(t)); }
        ViewBag.Categorie = await Categorie();
        ViewBag.Ricerca = q;
        ViewBag.Categoria = categoria;
        return View(await query.OrderBy(m => m.Categoria).ThenBy(m => m.Titolo).ToListAsync());
    }

    [HttpGet]
    public async Task<IActionResult> Nuovo() => View("Scheda", await Scheda(null, null, new MaterialeForm()));

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Nuovo(MaterialeForm form, IFormFile? file)
    {
        if (ModelState.IsValid)
        {
            try
            {
                var m = await servizio.CreaAsync(form.Dati(), form.Risorsa == "file" ? await Caricato(file) : null, form.Risorsa == "link" ? form.Link : null);
                Conferma($"Materiale {m.Titolo} creato.");
                return RedirectToAction(nameof(Index));
            }
            catch (DomainException ex) { ModelState.AddModelError("", ex.Message); }
        }
        return View("Scheda", await Scheda(null, null, form));
    }

    [HttpGet]
    public async Task<IActionResult> Modifica(Guid id)
    {
        if (await db.Materiali.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id && m.EliminatoIl == null) is not { } m) return NotFound();
        return View("Scheda", await Scheda(m.Id, m.File, new MaterialeForm
        {
            Titolo = m.Titolo, Categoria = m.Categoria, Versione = m.Versione, Descrizione = m.Descrizione, Visibilita = m.Visibilita,
            Destinatari = m.Destinatari, Risorsa = m.File is null ? "link" : "file", Link = m.LinkEsterno, Attivo = m.Attivo,
        }));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Modifica(Guid id, MaterialeForm form, IFormFile? file)
    {
        if (await db.Materiali.FirstOrDefaultAsync(m => m.Id == id && m.EliminatoIl == null) is not { } m) return NotFound();
        if (ModelState.IsValid)
        {
            try
            {
                await servizio.AggiornaAsync(m, form.Dati(), form.Risorsa == "file" ? await Caricato(file) : null, form.Risorsa == "link" ? form.Link : null);
                Conferma("Materiale aggiornato.");
                return RedirectToAction(nameof(Index));
            }
            catch (DomainException ex) { ModelState.AddModelError("", ex.Message); }
        }
        return View("Scheda", await Scheda(id, m.File, form));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Elimina(Guid id)
    {
        if (await db.Materiali.FirstOrDefaultAsync(m => m.Id == id && m.EliminatoIl == null) is not { } m) return NotFound();
        await servizio.EliminaAsync(m);
        Conferma($"Materiale {m.Titolo} eliminato.");
        return RedirectToAction(nameof(Index));
    }

    private static async Task<FileCaricato?> Caricato(IFormFile? file)
    {
        if (file is null || file.Length == 0) return null;
        if (file.Length > FormatiMateriale.DimensioneMassima) throw new DomainException("Il file non può superare 25 MB.");
        using var m = new MemoryStream();
        await file.CopyToAsync(m);
        return new FileCaricato(file.FileName, m.ToArray());
    }

    private Task<List<string>> Categorie() =>
        db.Materiali.AsNoTracking().Where(m => m.EliminatoIl == null).Select(m => m.Categoria).Distinct().OrderBy(c => c).ToListAsync();

    private async Task<SchedaMaterialeViewModel> Scheda(Guid? id, FileMateriale? file, MaterialeForm form) => new()
    {
        Id = id, File = file, Form = form, Categorie = await Categorie(),
        Collaboratori = (await db.Collaboratori.AsNoTracking().OrderBy(c => c.Nome).Select(c => new { c.Id, c.Nome }).ToListAsync())
            .Select(c => (c.Id, c.Nome)).ToList(),
    };
}
