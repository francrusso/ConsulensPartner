using CP.Domain.Common;
using CP.Domain.Vendite;
using CP.Infrastructure.Persistence;
using CP.Infrastructure.WooCommerce;
using CP.Web.Infrastruttura;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CP.Web.Controllers;

public sealed class AttribuzioneForm
{
    public string? Abbonamento { get; set; }
    public string? PrimoOrdine { get; set; }
    public bool Manuale { get; set; }
    public Guid? PrincipaleId { get; set; }
    public List<Guid> Rete { get; set; } = [];
    public OrigineCliente Origine { get; set; }
    public string? Revisione { get; set; }

    public AttribuzioneManuale? Attribuzione() =>
        Manuale ? AttribuzioneManuale.Crea(PrincipaleId ?? throw new DomainException("Seleziona il collaboratore principale."), Rete, Origine) : null;
}

public sealed class AttribuzioneViewModel
{
    public required AttribuzioneForm Form { get; init; }
    public required List<(Guid Id, string Nome)> Collaboratori { get; init; }
    public AnteprimaAttribuzione? Anteprima { get; init; }
    public bool WooCommerce { get; init; }
}

/// <summary>
/// Collegamento di un abbonamento WooCommerce al collaboratore: dal coupon del primo ordine, o con i collaboratori scelti a
/// mano. Prima la verifica, poi la conferma (che scrive il collegamento sull'abbonamento in WooCommerce).
/// </summary>
[Authorize(Policy = Policy.Commissioni)]
public sealed class AbbonamentiController(AppDbContext db, ServizioAttribuzioni servizio, IClienteWooCommerce woo) : AppController
{
    [HttpGet]
    public async Task<IActionResult> Index() => View(await Modello(new AttribuzioneForm(), null));

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Index(AttribuzioneForm form, bool conferma = false)
    {
        AnteprimaAttribuzione? anteprima = null;
        try
        {
            var esito = await servizio.EseguiAsync(form.Abbonamento, form.PrimoOrdine, form.Attribuzione(), conferma, form.Revisione, HttpContext.RequestAborted);
            if (esito.Salvata)
            {
                if (esito.Avviso is { } a) Errore(a);
                else Conferma($"Abbonamento #{esito.Anteprima.AbbonamentoId} collegato: i rinnovi andranno a {esito.Anteprima.Collaboratore}.");
                return RedirectToAction(nameof(Index));
            }
            anteprima = esito.Anteprima;
            form.Revisione = anteprima.Revisione;
        }
        catch (Exception ex) when (ex is DomainException or ErroreWooCommerce)
        {
            ModelState.AddModelError("", ex is ErroreWooCommerce ? $"WooCommerce non ha risposto come previsto: {ex.Message}" : ex.Message);
        }
        return View(await Modello(form, anteprima));
    }

    private async Task<AttribuzioneViewModel> Modello(AttribuzioneForm form, AnteprimaAttribuzione? anteprima) => new()
    {
        Form = form, Anteprima = anteprima, WooCommerce = woo.Configurato,
        Collaboratori = (await db.Collaboratori.AsNoTracking().Where(c => c.Attivo).OrderBy(c => c.Nome).Select(c => new { c.Id, c.Nome }).ToListAsync())
            .Select(c => (c.Id, c.Nome)).ToList(),
    };
}
