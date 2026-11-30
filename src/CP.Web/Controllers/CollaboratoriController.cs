using System.ComponentModel.DataAnnotations;
using CP.Domain.Collaboratori;
using CP.Domain.Common;
using CP.Domain.Contratti;
using CP.Infrastructure.Persistence;
using CP.Web.Infrastruttura;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CP.Web.Controllers;

public sealed class CollaboratoreForm
{
    [Required(ErrorMessage = "Inserisci il nome."), StringLength(Collaboratore.LunghezzaNome)]
    public string Nome { get; set; } = "";

    [Required(ErrorMessage = "Inserisci l'email."), StringLength(Collaboratore.LunghezzaEmail)]
    public string Email { get; set; } = "";

    public TipoCollaboratore Tipo { get; set; } = TipoCollaboratore.Partner;
    public Guid? SuperioreId { get; set; }
    public string? Slug { get; set; }
    /// <summary>Vuota se non arriva nessuna casella: le sezioni predefinite le mette solo il form nuovo.</summary>
    public List<SezionePortale> Sezioni { get; set; } = [];

    public DatiCollaboratore Dati() => new(Nome, Email, Tipo, SuperioreId, Slug, Sezioni);
}

public sealed record RigaCollaboratore(Collaboratore Collaboratore, string? Superiore, int Contratti, StatoAccesso? Accesso);

public sealed class CollaboratoriViewModel
{
    public required List<RigaCollaboratore> Righe { get; init; }
    public string? Ricerca { get; init; }
    public TipoCollaboratore? Tipo { get; init; }
    public bool? Attivi { get; init; }
    public Dictionary<TipoCollaboratore, int> Conteggi { get; init; } = [];
}

public sealed class SchedaCollaboratoreViewModel
{
    public Guid? Id { get; init; }
    public required CollaboratoreForm Form { get; init; }
    public bool Attivo { get; init; } = true;
    /// <summary>Superiori possibili: tutti tranne sé stesso e i propri subordinati.</summary>
    public required List<(Guid Id, string Nome)> Superiori { get; init; }
    public List<(Guid Id, string Nome)> Subordinati { get; init; } = [];
    public List<Contratto> Contratti { get; init; } = [];
    public AccessoPartner? Accesso { get; init; }
    /// <summary>I suoi link di tracciamento (destinazione → indirizzo), se ha uno slug.</summary>
    public List<(string Destinazione, string Url)> Link { get; init; } = [];
    public Dictionary<string, int> Clic { get; init; } = [];
    /// <summary>I suoi coupon, tra cui scegliere quello del link.</summary>
    public List<CP.Domain.Coupons.Coupon> CouponPropri { get; init; } = [];
    public Guid? CouponLinkId { get; init; }
}

/// <summary>Collaboratori (partner, affiliati, influencer): anagrafica, gerarchia, sezioni del portale e accesso partner.</summary>
[Authorize(Policy = Policy.Collaboratori)]
public sealed class CollaboratoriController(AppDbContext db, ServizioCollaboratori servizio, LinkTracciamento link) : AppController
{
    public async Task<IActionResult> Index(string? q, TipoCollaboratore? tipo, bool? attivi)
    {
        var query = db.Collaboratori.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(q))
        {
            var t = q.Trim().ToLower();
            query = query.Where(c => c.Nome.ToLower().Contains(t) || c.Email.Contains(t) || (c.SlugTracciamento != null && c.SlugTracciamento.Contains(t)));
        }
        if (attivi is { } a) query = query.Where(c => c.Attivo == a);
        var tutti = await query.OrderBy(c => c.Nome).ToListAsync();
        var elenco = tipo is null ? tutti : tutti.Where(c => c.Tipo == tipo).ToList();

        var ids = elenco.Select(c => c.Id).ToList();
        var nomi = await db.Collaboratori.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.Nome);
        var contratti = await db.Contratti.AsNoTracking().Where(c => ids.Contains(c.CollaboratoreId))
            .GroupBy(c => c.CollaboratoreId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N);
        var accessi = (await db.Users.AsNoTracking().Where(u => u.CollaboratoreId != null && ids.Contains(u.CollaboratoreId.Value)).ToListAsync())
            .ToDictionary(u => u.CollaboratoreId!.Value, ServizioAccessi.Stato);
        return View(new CollaboratoriViewModel
        {
            Righe = elenco.Select(c => new RigaCollaboratore(c, c.SuperioreId is { } s ? nomi.GetValueOrDefault(s) : null,
                contratti.GetValueOrDefault(c.Id), accessi.TryGetValue(c.Id, out var st) ? st : null)).ToList(),
            Ricerca = q, Tipo = tipo, Attivi = attivi,
            Conteggi = tutti.GroupBy(c => c.Tipo).ToDictionary(g => g.Key, g => g.Count()),
        });
    }

    [HttpGet]
    public async Task<IActionResult> Nuovo() =>
        View("Scheda", await Scheda(null, new CollaboratoreForm { Sezioni = [.. Collaboratore.SezioniPredefinite] }));

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Nuovo(CollaboratoreForm form)
    {
        if (ModelState.IsValid)
        {
            try
            {
                var c = await servizio.CreaAsync(form.Dati());
                Conferma($"Collaboratore {c.Nome} creato.");
                return RedirectToAction(nameof(Modifica), new { id = c.Id });
            }
            catch (DomainException ex) { ModelState.AddModelError("", ex.Message); }
        }
        return View("Scheda", await Scheda(null, form));
    }

    [HttpGet]
    public async Task<IActionResult> Modifica(Guid id)
    {
        if (await db.Collaboratori.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id) is not { } c) return NotFound();
        return View("Scheda", await Scheda(c, new CollaboratoreForm
        {
            Nome = c.Nome, Email = c.Email, Tipo = c.Tipo, SuperioreId = c.SuperioreId, Slug = c.SlugTracciamento, Sezioni = c.Sezioni,
        }));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Modifica(Guid id, CollaboratoreForm form)
    {
        if (await db.Collaboratori.FirstOrDefaultAsync(c => c.Id == id) is not { } c) return NotFound();
        if (ModelState.IsValid)
        {
            try
            {
                await servizio.AggiornaAsync(c, form.Dati());
                Conferma("Collaboratore aggiornato.");
                return RedirectToAction(nameof(Modifica), new { id });
            }
            catch (DomainException ex) { ModelState.AddModelError("", ex.Message); }
        }
        return View("Scheda", await Scheda(c, form));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Sospendi(Guid id)
    {
        if (await db.Collaboratori.FirstOrDefaultAsync(c => c.Id == id) is not { } c) return NotFound();
        await servizio.SospendiAsync(c);
        Conferma($"{c.Nome} sospeso: il suo accesso al portale è disattivato.");
        return RedirectToAction(nameof(Modifica), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Riattiva(Guid id)
    {
        if (await db.Collaboratori.FirstOrDefaultAsync(c => c.Id == id) is not { } c) return NotFound();
        await servizio.RiattivaAsync(c);
        Conferma($"{c.Nome} riattivato. L'accesso al portale si riattiva dalla sezione Accesso.");
        return RedirectToAction(nameof(Modifica), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Elimina(Guid id)
    {
        if (await db.Collaboratori.FirstOrDefaultAsync(c => c.Id == id) is not { } c) return NotFound();
        if (await servizio.EliminaAsync(c) is { } errore)
        {
            Errore(errore);
            return RedirectToAction(nameof(Modifica), new { id });
        }
        Conferma($"Collaboratore {c.Nome} eliminato.");
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> InvitaAccesso(Guid id)
    {
        if (await db.Collaboratori.FirstOrDefaultAsync(c => c.Id == id) is not { } c) return NotFound();
        Esito(await servizio.InvitaAccessoAsync(c), c.Email, nuovo: true);
        return RedirectToAction(nameof(Modifica), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ReinviaAccesso(Guid id, [FromServices] ServizioAccessi accessi)
    {
        if (await db.Collaboratori.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id) is not { } c) return NotFound();
        if (await servizio.UtenteDiAsync(id) is not { Attivo: true } u) Errore("L'accesso non esiste o è disattivato.");
        else Esito(await accessi.InviaLinkAsync(u), u.Email!, nuovo: false);
        return RedirectToAction(nameof(Modifica), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Accesso(Guid id, bool attivo)
    {
        if (await db.Collaboratori.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id) is not { } c) return NotFound();
        if (await servizio.ImpostaAccessoAsync(c, attivo) is { } errore) Errore(errore);
        else Conferma(attivo ? "Accesso al portale riattivato." : "Accesso al portale disattivato: le sessioni aperte si chiudono entro 5 minuti.");
        return RedirectToAction(nameof(Modifica), new { id });
    }

    private void Esito(EsitoInvito esito, string email, bool nuovo)
    {
        if (!esito.Riuscito) { Errore(esito.Errore!); return; }
        if (esito.EmailInviata) { Conferma(nuovo ? $"Invito inviato a {email}." : $"Nuovo link inviato a {email}."); return; }
        Conferma(nuovo ? $"Accesso creato per {email}." : $"Nuovo link generato per {email}.");
        TempData["LinkInvito"] = esito.Link;
        TempData["LinkInvitoEmail"] = email;
    }

    private async Task<SchedaCollaboratoreViewModel> Scheda(Collaboratore? c, CollaboratoreForm form)
    {
        var tutti = await db.Collaboratori.AsNoTracking().OrderBy(x => x.Nome).Select(x => new { x.Id, x.Nome, x.SuperioreId }).ToListAsync();
        var esclusi = c is null ? [] : Collaboratore.ConSubordinati(c.Id, tutti.Select(x => (x.Id, x.SuperioreId)));
        return new SchedaCollaboratoreViewModel
        {
            Id = c?.Id,
            Form = form,
            Attivo = c?.Attivo ?? true,
            Superiori = tutti.Where(x => !esclusi.Contains(x.Id)).Select(x => (x.Id, x.Nome)).ToList(),
            Subordinati = c is null ? [] : tutti.Where(x => x.SuperioreId == c.Id).Select(x => (x.Id, x.Nome)).ToList(),
            Contratti = c is null ? [] : await db.Contratti.AsNoTracking().Where(x => x.CollaboratoreId == c.Id).OrderByDescending(x => x.DecorrenzaIl).ToListAsync(),
            Accesso = c is null ? null : await servizio.AccessoAsync(c.Id),
            Link = c?.SlugTracciamento is { } slug ? Link(slug) : [],
            Clic = c?.SlugTracciamento is null ? [] : await link.ClicRecentiAsync(c.Id),
            CouponPropri = c is null ? [] : await db.Coupon.AsNoTracking().Where(k => k.ProprietarioId == c.Id).OrderBy(k => k.Codice).ToListAsync(),
            CouponLinkId = c?.CouponLinkId,
        };
    }

    /// <summary>I link di un collaboratore: <c>/l/slug</c> per la home e <c>/l/slug/chiave</c> per le altre destinazioni.</summary>
    private List<(string, string)> Link(string slug) =>
        link.Destinazioni.Keys.OrderBy(k => k == LinkTracciamento.Principale ? "" : k)
            .Select(k => (k, $"{IndirizzoPortale}/l/{slug}{(k == LinkTracciamento.Principale ? "" : "/" + k)}")).ToList();

    /// <summary>Il coupon con cui valgono gli ordini arrivati dal suo link senza coupon (vuoto: il suo unico coupon per i clienti).</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CouponLink(Guid id, Guid? couponId)
    {
        if (await db.Collaboratori.FirstOrDefaultAsync(c => c.Id == id) is not { } c) return NotFound();
        if (couponId is { } k && !await db.Coupon.AnyAsync(x => x.Id == k && x.ProprietarioId == id))
            Errore("Scegli uno dei coupon del collaboratore.");
        else
        {
            c.ImpostaCouponLink(couponId, DateTime.UtcNow);
            await db.SaveChangesAsync();
            Conferma("Coupon del link salvato.");
        }
        return RedirectToAction(nameof(Modifica), new { id });
    }
}
