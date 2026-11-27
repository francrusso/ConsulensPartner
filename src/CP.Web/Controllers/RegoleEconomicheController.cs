using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using CP.Domain.Catalogo;
using CP.Domain.Common;
using CP.Domain.RegoleEconomiche;
using CP.Infrastructure.Persistence;
using CP.Infrastructure.WooCommerce;
using CP.Web.Infrastruttura;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CP.Web.Controllers;

public sealed class RigaForm
{
    public int ProdottoId { get; set; }
    public int? VarianteId { get; set; }
    public string NomeProdotto { get; set; } = "";
    public string? NomeVariante { get; set; }
    public ModoValore Modo { get; set; }
    public Fatturazione Fatturazione { get; set; }
    /// <summary>Varianti di fatturazione in JSON (righe automatiche), come arrivano dal catalogo.</summary>
    public string? VariantiJson { get; set; }
    public decimal Diretto { get; set; }
    public decimal Lead { get; set; }
    public decimal? RinnovoDiretto { get; set; }
    public decimal? RinnovoLead { get; set; }
    public decimal ReteDiretto { get; set; }
    public decimal ReteLead { get; set; }
    public decimal? RinnovoReteDiretto { get; set; }
    public decimal? RinnovoReteLead { get; set; }
    public string? ServizioChiave { get; set; }
    public string? ServizioNome { get; set; }
    public string? ServizioCategoria { get; set; }

    public RigaProdotto Riga() => new(ProdottoId, VarianteId, NomeProdotto, NomeVariante, Modo, Fatturazione,
        string.IsNullOrWhiteSpace(VariantiJson) ? [] : JsonSerializer.Deserialize<List<VarianteFatturazione>>(VariantiJson) ?? [],
        new ImportiRiga(Diretto, Lead, RinnovoDiretto ?? Diretto, RinnovoLead ?? Lead, ReteDiretto, ReteLead,
            RinnovoReteDiretto ?? ReteDiretto, RinnovoReteLead ?? ReteLead),
        ServizioChiave, ServizioNome, ServizioCategoria);

    public static RigaForm Da(RigaProdotto r) => new()
    {
        ProdottoId = r.ProdottoId, VarianteId = r.VarianteId, NomeProdotto = r.NomeProdotto, NomeVariante = r.NomeVariante,
        Modo = r.Modo, Fatturazione = r.Fatturazione,
        VariantiJson = r.VariantiFatturazione.Count > 0 ? JsonSerializer.Serialize(r.VariantiFatturazione) : null,
        Diretto = r.Importi.Diretto, Lead = r.Importi.Lead, RinnovoDiretto = r.Importi.RinnovoDiretto, RinnovoLead = r.Importi.RinnovoLead,
        ReteDiretto = r.Importi.ReteDiretto, ReteLead = r.Importi.ReteLead,
        RinnovoReteDiretto = r.Importi.RinnovoReteDiretto, RinnovoReteLead = r.Importi.RinnovoReteLead,
        ServizioChiave = r.ServizioChiave, ServizioNome = r.ServizioNome, ServizioCategoria = r.ServizioCategoria,
    };
}

public sealed class RegolaForm
{
    [Required(ErrorMessage = "Inserisci il nome."), StringLength(RegolaEconomica.LunghezzaNome)]
    public string Nome { get; set; } = "";
    public TipoCalcolo Tipo { get; set; } = TipoCalcolo.PerProdotto;
    public decimal? Valore { get; set; }
    public bool ValeAncheRinnovi { get; set; }
    public decimal? ValoreRinnovo { get; set; }
    public bool Predefinita { get; set; }
    public bool Attiva { get; set; } = true;
    public List<RigaForm> Righe { get; set; } = [];

    public DatiRegola Dati() => new(Nome, Tipo, Valore, ValeAncheRinnovi, ValoreRinnovo,
        Tipo == TipoCalcolo.PerProdotto ? Righe.Select(r => r.Riga()).ToList() : [], Predefinita, Attiva);

    public static RegolaForm Da(RegolaEconomica r) => new()
    {
        Nome = r.Nome, Tipo = r.Tipo, Valore = r.Importo ?? r.Percentuale, ValeAncheRinnovi = r.ValeAncheRinnovi,
        ValoreRinnovo = r.ValoreRinnovo, Predefinita = r.Predefinita, Attiva = r.Attiva, Righe = r.Righe.Select(RigaForm.Da).ToList(),
    };
}

public sealed class RegolaViewModel
{
    public Guid? Id { get; init; }
    public required RegolaForm Form { get; init; }
    public IReadOnlyList<VoceCatalogo> Catalogo { get; init; } = [];
    /// <summary>Perché il catalogo non c'è (WooCommerce non configurato o non raggiungibile), se manca.</summary>
    public string? AvvisoCatalogo { get; init; }
    public int Contratti { get; init; }
    /// <summary>Dove tornare dopo il salvataggio (es. il contratto da cui si è partiti).</summary>
    public string? Ritorno { get; init; }
}

/// <summary>Regole economiche dei contratti: fisse, a percentuale o per prodotto, con gli importi per prima vendita, rinnovi e rete.</summary>
[Authorize(Policy = Policy.Contratti)]
public sealed class RegoleEconomicheController(AppDbContext db, ServizioRegole servizio, ICatalogoProdotti catalogo) : AppController
{
    public async Task<IActionResult> Index(bool tutte = false)
    {
        var regole = await db.RegoleEconomiche.AsNoTracking().Where(r => tutte || r.Attiva).OrderByDescending(r => r.Predefinita).ThenBy(r => r.Nome).ToListAsync();
        ViewBag.Contratti = await servizio.ContrattiPerRegolaAsync();
        ViewBag.Tutte = tutte;
        return View(regole);
    }

    [HttpGet]
    public async Task<IActionResult> Nuova(string? ritorno) => View("Scheda", await Scheda(null, new RegolaForm(), ritorno));

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Nuova(RegolaForm form, string? ritorno)
    {
        if (ModelState.IsValid)
        {
            try
            {
                var r = await servizio.CreaAsync(form.Dati());
                Conferma($"Regola {r.Nome} creata.");
                // Dal contratto si torna al contratto, con la regola nuova già scelta.
                return Url.IsLocalUrl(ritorno) ? LocalRedirect(AggiungiRegola(ritorno!, r.Id)) : RedirectToAction(nameof(Index));
            }
            catch (Exception ex) when (ex is DomainException or JsonException) { ModelState.AddModelError("", Messaggio(ex)); }
        }
        return View("Scheda", await Scheda(null, form, ritorno));
    }

    [HttpGet]
    public async Task<IActionResult> Modifica(Guid id)
    {
        if (await db.RegoleEconomiche.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id) is not { } r) return NotFound();
        return View("Scheda", await Scheda(r.Id, RegolaForm.Da(r), null));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Modifica(Guid id, RegolaForm form)
    {
        if (await db.RegoleEconomiche.FirstOrDefaultAsync(r => r.Id == id) is not { } r) return NotFound();
        if (ModelState.IsValid)
        {
            try
            {
                await servizio.AggiornaAsync(r, form.Dati());
                Conferma("Regola aggiornata.");
                return RedirectToAction(nameof(Index));
            }
            catch (Exception ex) when (ex is DomainException or JsonException) { ModelState.AddModelError("", Messaggio(ex)); }
        }
        return View("Scheda", await Scheda(id, form, null));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Disattiva(Guid id)
    {
        if (await db.RegoleEconomiche.FirstOrDefaultAsync(r => r.Id == id) is not { } r) return NotFound();
        await servizio.DisattivaAsync(r);
        Conferma($"Regola {r.Nome} disattivata.");
        return RedirectToAction(nameof(Index));
    }

    private async Task<RegolaViewModel> Scheda(Guid? id, RegolaForm form, string? ritorno)
    {
        IReadOnlyList<VoceCatalogo> voci = [];
        string? avviso = null;
        if (!catalogo.Disponibile) avviso = "WooCommerce non è configurato: i prodotti si aggiungono indicando a mano ID e nome.";
        else
        {
            try { voci = await catalogo.VociAsync(HttpContext.RequestAborted); }
            catch (ErroreCatalogo ex) { avviso = ex.Message; }
        }
        return new RegolaViewModel
        {
            Id = id, Form = form, Catalogo = voci, AvvisoCatalogo = avviso, Ritorno = Url.IsLocalUrl(ritorno) ? ritorno : null,
            Contratti = id is { } r ? await db.Contratti.CountAsync(c => c.RegolaEconomicaId == r) : 0,
        };
    }

    private static string AggiungiRegola(string url, Guid regolaId) =>
        url + (url.Contains('?') ? '&' : '?') + "regolaEconomicaId=" + regolaId;

    private static string Messaggio(Exception ex) => ex is JsonException ? "Le varianti di fatturazione di una riga non sono valide." : ex.Message;
}
