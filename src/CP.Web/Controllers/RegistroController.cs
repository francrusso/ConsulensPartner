using CP.Domain.Registro;
using CP.Infrastructure.Identity;
using CP.Infrastructure.Persistence;
using CP.Web.Infrastruttura;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CP.Web.Controllers;

public sealed class RegistroViewModel
{
    public required List<VoceRegistro> Voci { get; init; }
    public required List<string> Tipi { get; init; }
    public string? Ricerca { get; init; }
    public string? Tipo { get; init; }
    public int Pagina { get; init; }
    public int Pagine { get; init; }
    public int Totale { get; init; }
}

/// <summary>Registro attività: chi ha modificato cosa, con lo stato prima e dopo. Solo per il super amministratore.</summary>
[Authorize(Roles = Ruoli.Amministratore)]
public sealed class RegistroController(AppDbContext db) : AppController
{
    public const int VociPerPagina = 50;

    public async Task<IActionResult> Index(string? q, string? tipo, int pagina = 1)
    {
        var query = db.Registro.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(tipo)) query = query.Where(v => v.TipoOggetto == tipo);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var t = q.Trim().ToLower();
            query = query.Where(v => v.Azione.ToLower().Contains(t) || (v.AutoreEmail != null && v.AutoreEmail.ToLower().Contains(t))
                                     || (v.OggettoId != null && v.OggettoId.ToLower().Contains(t)));
        }
        var totale = await query.CountAsync();
        var pagine = Math.Max(1, (int)Math.Ceiling(totale / (double)VociPerPagina));
        pagina = Math.Clamp(pagina, 1, pagine);
        return View(new RegistroViewModel
        {
            Voci = await query.OrderByDescending(v => v.Data).Skip((pagina - 1) * VociPerPagina).Take(VociPerPagina).ToListAsync(),
            Tipi = await db.Registro.AsNoTracking().Select(v => v.TipoOggetto).Distinct().OrderBy(t => t).ToListAsync(),
            Ricerca = q, Tipo = tipo, Pagina = pagina, Pagine = pagine, Totale = totale,
        });
    }
}
