using CP.Domain.Common;
using CP.Domain.Coupons;
using CP.Domain.Vendite;
using CP.Infrastructure.Persistence;
using CP.Web.Infrastruttura;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CP.Web.Controllers;

public sealed record RigaVenditaElenco(Vendita Vendita, string? Collaboratore, string? Coupon, decimal Commissioni);

public sealed class VenditeViewModel
{
    public required List<RigaVenditaElenco> Righe { get; init; }
    public required List<(Guid Id, string Nome)> Collaboratori { get; init; }
    public string? Ricerca { get; init; }
    public Piattaforma? Piattaforma { get; init; }
    public Guid? CollaboratoreId { get; init; }
    public bool SoloRinnovi { get; init; }
    public int Pagina { get; init; }
    public int Pagine { get; init; }
    public int Totale { get; init; }
}

public sealed record RigaCommissioneVendita(Commissione Commissione, string Beneficiario);

public sealed class DettaglioVenditaViewModel
{
    public required Vendita Vendita { get; init; }
    public string? Collaboratore { get; init; }
    public Coupon? Coupon { get; init; }
    public required List<RigaCommissioneVendita> Commissioni { get; init; }
    public required Dictionary<Guid, string> Nomi { get; init; }
}

/// <summary>Vendite registrate da WooCommerce e Stripe con le loro commissioni. Elenco con paginazione sul server (A10).</summary>
[Authorize(Policy = Policy.Vendite)]
public sealed class VenditeController(AppDbContext db, ServizioVendite servizio) : AppController
{
    public const int PerPagina = 50;

    public async Task<IActionResult> Index(string? q, Piattaforma? piattaforma, Guid? collaboratoreId, bool soloRinnovi = false, int pagina = 1)
    {
        var query = db.Vendite.AsNoTracking();
        if (piattaforma is { } p) query = query.Where(v => v.Piattaforma == p);
        if (collaboratoreId is { } c) query = query.Where(v => v.CollaboratoreId == c);
        if (soloRinnovi) query = query.Where(v => v.Ricorrente);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var t = q.Trim().ToLower();
            var coupon = await db.Coupon.AsNoTracking().Where(x => x.Codice.ToLower().Contains(t)).Select(x => (Guid?)x.Id).ToListAsync();
            query = query.Where(v => v.IdEsterno.ToLower().Contains(t) || (v.EmailCliente != null && v.EmailCliente.Contains(t))
                                     || (v.NomeCliente != null && v.NomeCliente.ToLower().Contains(t)) || coupon.Contains(v.CouponId));
        }
        var totale = await query.CountAsync();
        var pagine = Math.Max(1, (int)Math.Ceiling(totale / (double)PerPagina));
        pagina = Math.Clamp(pagina, 1, pagine);
        var vendite = await query.OrderByDescending(v => v.PagataIl ?? v.CreataIl ?? v.CreatoIl).Skip((pagina - 1) * PerPagina).Take(PerPagina).ToListAsync();
        var ids = vendite.Select(v => (Guid?)v.Id).ToList();
        // Somme in memoria: SQLite (in locale) non somma i decimali.
        var commissioni = (await db.Commissioni.AsNoTracking().Where(k => ids.Contains(k.VenditaId) && k.EliminataIl == null && k.Stato != StatoCommissione.Annullata)
            .Select(k => new { k.VenditaId, k.Importo }).ToListAsync())
            .GroupBy(k => k.VenditaId).Select(g => new { g.Key, Totale = g.Sum(k => k.Importo) }).ToList();
        var collaboratori = await db.Collaboratori.AsNoTracking().OrderBy(x => x.Nome).Select(x => new { x.Id, x.Nome }).ToListAsync();
        var nomi = collaboratori.ToDictionary(x => x.Id, x => x.Nome);
        var idCoupon = vendite.Where(v => v.CouponId != null).Select(v => v.CouponId!.Value).Distinct().ToList();
        var codici = await db.Coupon.AsNoTracking().Where(x => idCoupon.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Codice);
        return View(new VenditeViewModel
        {
            Righe = vendite.Select(v => new RigaVenditaElenco(v, v.CollaboratoreId is { } k ? nomi.GetValueOrDefault(k) : null,
                v.CouponId is { } cp ? codici.GetValueOrDefault(cp) : null, commissioni.FirstOrDefault(x => x.Key == v.Id)?.Totale ?? 0)).ToList(),
            Collaboratori = collaboratori.Select(x => (x.Id, x.Nome)).ToList(),
            Ricerca = q, Piattaforma = piattaforma, CollaboratoreId = collaboratoreId, SoloRinnovi = soloRinnovi,
            Pagina = pagina, Pagine = pagine, Totale = totale,
        });
    }

    public async Task<IActionResult> Dettaglio(Guid id)
    {
        if (await db.Vendite.AsNoTracking().FirstOrDefaultAsync(v => v.Id == id) is not { } v) return NotFound();
        var commissioni = await db.Commissioni.AsNoTracking().Where(k => k.VenditaId == id).ToListAsync();
        var ids = commissioni.Select(k => (Guid?)k.Id).ToList();
        commissioni.AddRange(await db.Commissioni.AsNoTracking().Where(k => ids.Contains(k.StornoDiId)).ToListAsync());
        var nomi = await db.Collaboratori.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.Nome);
        return View(new DettaglioVenditaViewModel
        {
            Vendita = v, Collaboratore = v.CollaboratoreId is { } c ? nomi.GetValueOrDefault(c) : null,
            Coupon = v.CouponId is { } cp ? await db.Coupon.AsNoTracking().FirstOrDefaultAsync(x => x.Id == cp) : null,
            Commissioni = commissioni.OrderBy(k => k.Tipo).ThenBy(k => k.CreatoIl)
                .Select(k => new RigaCommissioneVendita(k, nomi.GetValueOrDefault(k.BeneficiarioId, "?"))).ToList(),
            Nomi = nomi,
        });
    }

    /// <summary>Ricalcola le commissioni della vendita (quelle manuali, approvate o pagate non cambiano).</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Ricalcola(Guid id)
    {
        if (await db.Vendite.FirstOrDefaultAsync(v => v.Id == id) is not { } v) return NotFound();
        try
        {
            await servizio.RicalcolaVenditaAsync(v, HttpContext.RequestAborted);
            Conferma("Commissioni ricalcolate.");
        }
        catch (DomainException ex) { Errore(ex.Message); }
        return RedirectToAction(nameof(Dettaglio), new { id });
    }
}
