using CP.Domain.Lead;
using CP.Infrastructure.Persistence;
using CP.Web.Infrastruttura;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CP.Web.Controllers;

public sealed record RigaSegnalazione(Segnalazione Segnalazione, string Collaboratore);

public sealed class SegnalazioniViewModel
{
    public required List<RigaSegnalazione> Righe { get; init; }
    public required List<(Guid Id, string Nome)> Collaboratori { get; init; }
    public string? Ricerca { get; init; }
    public StatoLead? Stato { get; init; }
    public Guid? CollaboratoreId { get; init; }
    public int Pagina { get; init; }
    public int Pagine { get; init; }
    public int Totale { get; init; }
}

/// <summary>
/// Segnalazioni (lead) dei collaboratori: avanzamento commerciale, note interne e invio ad ActiveCampaign. I collaboratori le
/// inviano dal portale partner (fase 6). Elenco con paginazione sul server (anomalia A10).
/// </summary>
[Authorize(Policy = Policy.Lead)]
public sealed class SegnalazioniController(AppDbContext db, ServizioSegnalazioni servizio) : AppController
{
    public const int PerPagina = 50;

    public async Task<IActionResult> Index(string? q, StatoLead? stato, Guid? collaboratoreId, int pagina = 1)
    {
        var query = db.Segnalazioni.AsNoTracking();
        if (stato is { } s) query = query.Where(x => x.Stato == s);
        if (collaboratoreId is { } c) query = query.Where(x => x.CollaboratoreId == c);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var t = q.Trim().ToLower();
            query = query.Where(x => x.Nome.ToLower().Contains(t) || x.Cognome.ToLower().Contains(t) || x.Email.Contains(t)
                                     || (x.Azienda != null && x.Azienda.ToLower().Contains(t)) || x.Servizio.ToLower().Contains(t));
        }
        var totale = await query.CountAsync();
        var pagine = Math.Max(1, (int)Math.Ceiling(totale / (double)PerPagina));
        pagina = Math.Clamp(pagina, 1, pagine);
        var voci = await query.OrderByDescending(x => x.CreatoIl).Skip((pagina - 1) * PerPagina).Take(PerPagina).ToListAsync();
        var collaboratori = await db.Collaboratori.AsNoTracking().OrderBy(x => x.Nome).Select(x => new { x.Id, x.Nome }).ToListAsync();
        var nomi = collaboratori.ToDictionary(x => x.Id, x => x.Nome);
        return View(new SegnalazioniViewModel
        {
            Righe = voci.Select(v => new RigaSegnalazione(v, nomi.GetValueOrDefault(v.CollaboratoreId, "?"))).ToList(),
            Collaboratori = collaboratori.Select(x => (x.Id, x.Nome)).ToList(),
            Ricerca = q, Stato = stato, CollaboratoreId = collaboratoreId, Pagina = pagina, Pagine = pagine, Totale = totale,
        });
    }

    [HttpGet]
    public async Task<IActionResult> Dettaglio(Guid id)
    {
        if (await db.Segnalazioni.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id) is not { } s) return NotFound();
        ViewBag.Collaboratore = await db.Collaboratori.AsNoTracking().Where(c => c.Id == s.CollaboratoreId).Select(c => c.Nome).FirstOrDefaultAsync();
        ViewBag.Coupon = s.CouponId is { } couponId ? await db.Coupon.AsNoTracking().Where(c => c.Id == couponId).Select(c => c.Codice).FirstOrDefaultAsync() : null;
        return View(s);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Dettaglio(Guid id, StatoLead stato, string? noteInterne)
    {
        if (await db.Segnalazioni.FirstOrDefaultAsync(x => x.Id == id) is not { } s) return NotFound();
        try
        {
            await servizio.AggiornaAsync(s, stato, noteInterne);
            Conferma("Segnalazione aggiornata.");
        }
        catch (CP.Domain.Common.DomainException ex) { Errore(ex.Message); }
        return RedirectToAction(nameof(Dettaglio), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Reinvia(Guid id)
    {
        if (await db.Segnalazioni.FirstOrDefaultAsync(x => x.Id == id) is not { } s) return NotFound();
        await servizio.ReinviaAsync(s);
        Conferma("Invio ad ActiveCampaign rimesso in coda: ricarica la pagina tra qualche secondo per vedere l'esito.");
        return RedirectToAction(nameof(Dettaglio), new { id });
    }
}
