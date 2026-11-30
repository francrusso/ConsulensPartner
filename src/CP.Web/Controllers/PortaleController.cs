using System.ComponentModel.DataAnnotations;
using CP.Domain.Collaboratori;
using CP.Domain.Common;
using CP.Domain.Contratti;
using CP.Domain.Coupons;
using CP.Domain.Lead;
using CP.Domain.Materiali;
using CP.Domain.RegoleEconomiche;
using CP.Infrastructure.WooCommerce;
using CP.Web.Infrastruttura;
using Microsoft.AspNetCore.Mvc;

namespace CP.Web.Controllers;

public abstract class PaginaPortale
{
    public required Portale Portale { get; init; }
    /// <summary>Id del collaboratore da riportare nei link in anteprima (null per il partner stesso).</summary>
    public Guid? Anteprima => Portale.Anteprima ? Portale.Collaboratore.Id : null;
}

public sealed class CruscottoViewModel : PaginaPortale
{
    public required List<Coupon> Coupon { get; init; }
    /// <summary>I suoi link di tracciamento, i clic degli ultimi 30 giorni e gli ordini attribuiti dal link.</summary>
    public List<string> Link { get; init; } = [];
    public int Clic { get; init; }
    public int OrdiniDaLink { get; init; }
    public RiepilogoCommissioni? Riepilogo { get; init; }
    public List<MovimentoPartner> Movimenti { get; init; } = [];
    public int Pagina { get; init; }
    public int Pagine { get; init; }
}

public sealed class ReteViewModel : PaginaPortale
{
    public required List<CollaboratoreRete> Rete { get; init; }
    public required RiepilogoCommissioni Riepilogo { get; init; }
    public required List<MovimentoPartner> Movimenti { get; init; }
    public int Conversioni { get; init; }
    public int Pagina { get; init; }
    public int Pagine { get; init; }
}

public sealed class LeadForm
{
    [Required(ErrorMessage = "Inserisci il nome."), StringLength(120)] public string Nome { get; set; } = "";
    [Required(ErrorMessage = "Inserisci il cognome."), StringLength(120)] public string Cognome { get; set; } = "";
    [Required(ErrorMessage = "Inserisci l'email."), EmailAddress(ErrorMessage = "Email non valida."), StringLength(320)] public string Email { get; set; } = "";
    [StringLength(60)] public string? Telefono { get; set; }
    [StringLength(180)] public string? Azienda { get; set; }
    [StringLength(40)] public string? PartitaIva { get; set; }
    [Required(ErrorMessage = "Scegli il servizio di interesse."), StringLength(180)] public string Servizio { get; set; } = "";
    [StringLength(5000)] public string? Note { get; set; }
    public bool Consenso { get; set; }

    public DatiSegnalazione Dati() => new(Nome, Cognome, Email, Telefono, Azienda, PartitaIva, Servizio, Note);
}

public sealed class LeadViewModel : PaginaPortale
{
    public required LeadForm Form { get; init; }
    public required List<string> Servizi { get; init; }
    public required List<Segnalazione> Segnalazioni { get; init; }
    public required Dictionary<StatoLead, int> Conteggi { get; init; }
    public StatoLead? Stato { get; init; }
    public bool Inviata { get; init; }
    public int Pagina { get; init; }
    public int Pagine { get; init; }
}

public sealed class ListinoViewModel : PaginaPortale
{
    public required List<Coupon> Coupon { get; init; }
    public Coupon? Scelto { get; init; }
    public required List<PrezzoListino> Prezzi { get; init; }
    public string? Ricerca { get; init; }
    public string? Avviso { get; init; }
}

public sealed class MaterialiPartnerViewModel : PaginaPortale
{
    public required List<Materiale> Materiali { get; init; }
    public required List<string> Categorie { get; init; }
    public string? Ricerca { get; init; }
    public string? Categoria { get; init; }
}

public sealed class ContrattoPartnerViewModel : PaginaPortale
{
    public Contratto? Contratto { get; init; }
    public RegolaEconomica? Regola { get; init; }
}

/// <summary>
/// Il portale del partner: cruscotto con codici, link e commissioni, rete, lead, listino, materiali e contratto. Ogni
/// sezione si controlla qui (A9). Il super amministratore lo vede in anteprima con <c>?collaboratore=…</c>.
/// </summary>
public sealed class PortaleController(ServizioPortalePartner servizio, ServizioSegnalazioni segnalazioni, ICatalogoProdotti catalogo,
    UtenteCorrente utente, LinkTracciamento link) : AppController
{
    public static readonly (SezionePortale Sezione, string Azione, string Nome, string Icona)[] Sezioni =
    [
        (SezionePortale.Cruscotto, "Index", "Cruscotto", "ri-dashboard-line"),
        (SezionePortale.Lead, "Lead", "Presenta un lead", "ri-user-add-line"),
        (SezionePortale.Rete, "Rete", "Rete", "ri-team-line"),
        (SezionePortale.Servizi, "Listino", "Listino servizi", "ri-shopping-bag-3-line"),
        (SezionePortale.Materiali, "Materiali", "Materiali", "ri-folder-3-line"),
        (SezionePortale.Contratti, "Contratto", "Contratto", "ri-file-text-line"),
    ];

    public async Task<IActionResult> Index(Guid? collaboratore, int pagina = 1)
    {
        if (await servizio.PortaleAsync(collaboratore) is not { } p)
            // Un accesso partner senza scheda collaboratore: lo dice invece di negare l'accesso.
            return collaboratore is null && utente.IsPartner && !utente.IsStaff ? View("ProfiloNonCollegato") : Forbid();
        if (!p.Vede(SezionePortale.Cruscotto))
        {
            // Senza cruscotto si apre la prima sezione abilitata.
            if (Sezioni.FirstOrDefault(s => p.Vede(s.Sezione)) is { Azione: { } azione }) return RedirectToAction(azione, new { collaboratore });
            return View("NessunaSezione", p);
        }
        var id = p.Collaboratore.Id;
        var m = new CruscottoViewModel
        {
            Portale = p, Coupon = await servizio.CouponAsync(id),
            Link = p.Collaboratore.SlugTracciamento is { } slug
                ? link.Destinazioni.Keys.OrderBy(k => k == LinkTracciamento.Principale ? "" : k)
                    .Select(k => $"{IndirizzoPortale}/l/{slug}{(k == LinkTracciamento.Principale ? "" : "/" + k)}").ToList()
                : [],
            Clic = (await link.ClicRecentiAsync(id)).Values.Sum(),
            OrdiniDaLink = await servizio.OrdiniDaLinkAsync(id),
        };
        if (!p.Vede(SezionePortale.Commissioni)) return View(m);
        var (riepilogo, movimenti, pagine) = await servizio.CommissioniAsync(id, pagina);
        return View(new CruscottoViewModel
        {
            Portale = p, Coupon = m.Coupon, Link = m.Link, Clic = m.Clic, OrdiniDaLink = m.OrdiniDaLink,
            Riepilogo = riepilogo, Movimenti = movimenti, Pagina = Math.Clamp(pagina, 1, pagine), Pagine = pagine,
        });
    }

    public async Task<IActionResult> Rete(Guid? collaboratore, int pagina = 1)
    {
        if (await Sezione(collaboratore, SezionePortale.Rete) is not { } p) return Forbid();
        var (rete, riepilogo, movimenti, pagine, conversioni) = await servizio.ReteAsync(p.Collaboratore.Id, pagina);
        return View(new ReteViewModel
        {
            Portale = p, Rete = rete, Riepilogo = riepilogo, Movimenti = movimenti, Conversioni = conversioni, Pagina = Math.Clamp(pagina, 1, pagine), Pagine = pagine,
        });
    }

    [HttpGet]
    public async Task<IActionResult> Lead(Guid? collaboratore, StatoLead? stato, bool inviata = false, int pagina = 1)
    {
        if (await Sezione(collaboratore, SezionePortale.Lead) is not { } p) return Forbid();
        return View(await LeadModello(p, new LeadForm(), stato, inviata, pagina));
    }

    /// <summary>Nuova segnalazione: si collega il coupon di segnalazione del collaboratore e parte l'invio ad ActiveCampaign.</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Lead(Guid? collaboratore, LeadForm form)
    {
        if (await Sezione(collaboratore, SezionePortale.Lead) is not { } p) return Forbid();
        if (ModelState.IsValid)
        {
            try
            {
                await segnalazioni.CreaAsync(p.Collaboratore, form.Dati(), form.Consenso);
                return RedirectToAction(nameof(Lead), new { collaboratore, inviata = true });
            }
            catch (DomainException ex) { ModelState.AddModelError("", ex.Message); }
        }
        return View(await LeadModello(p, form, null, false, 1));
    }

    public async Task<IActionResult> Listino(Guid? collaboratore, Guid? coupon, string? q)
    {
        if (await Sezione(collaboratore, SezionePortale.Servizi) is not { } p) return Forbid();
        // I coupon di segnalazione servono per i lead, non per il listino (A7).
        var disponibili = (await servizio.CouponAsync(p.Collaboratore.Id)).Where(c => c.Tipo != TipoCoupon.Segnalazione).ToList();
        var scelto = disponibili.FirstOrDefault(c => c.Id == coupon) ?? disponibili.FirstOrDefault();
        List<PrezzoListino> prezzi = [];
        string? avviso = null;
        if (!catalogo.Disponibile) avviso = "Listino non disponibile.";
        else
        {
            try { prezzi = ServizioPortalePartner.Listino(await catalogo.VociAsync(HttpContext.RequestAborted), scelto); }
            catch (ErroreCatalogo ex) { avviso = ex.Message; }
        }
        if (!string.IsNullOrWhiteSpace(q))
            prezzi = prezzi.Where(x => $"{x.Etichetta} {x.Sku}".Contains(q.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        return View(new ListinoViewModel { Portale = p, Coupon = disponibili, Scelto = scelto, Prezzi = prezzi, Ricerca = q, Avviso = avviso });
    }

    public async Task<IActionResult> Materiali(Guid? collaboratore, string? q, string? categoria)
    {
        if (await Sezione(collaboratore, SezionePortale.Materiali) is not { } p) return Forbid();
        var tutti = await servizio.MaterialiAsync(p.Collaboratore);
        var visibili = tutti.Where(m => (string.IsNullOrEmpty(categoria) || m.Categoria == categoria)
            && (string.IsNullOrWhiteSpace(q) || $"{m.Titolo} {m.Descrizione} {m.Categoria} {m.Versione}".Contains(q.Trim(), StringComparison.OrdinalIgnoreCase))).ToList();
        return View(new MaterialiPartnerViewModel
        {
            Portale = p, Materiali = visibili, Categorie = tutti.Select(m => m.Categoria).Distinct().Order().ToList(), Ricerca = q, Categoria = categoria,
        });
    }

    public async Task<IActionResult> Contratto(Guid? collaboratore)
    {
        if (await Sezione(collaboratore, SezionePortale.Contratti) is not { } p) return Forbid();
        var (contratto, regola) = await servizio.ContrattoAsync(p.Collaboratore.Id);
        return View(new ContrattoPartnerViewModel { Portale = p, Contratto = contratto, Regola = regola });
    }

    private async Task<Portale?> Sezione(Guid? collaboratore, SezionePortale sezione) =>
        await servizio.PortaleAsync(collaboratore) is { } p && p.Vede(sezione) ? p : null;

    private async Task<LeadViewModel> LeadModello(Portale p, LeadForm form, StatoLead? stato, bool inviata, int pagina)
    {
        var (elenco, conteggi, pagine) = await servizio.SegnalazioniAsync(p.Collaboratore.Id, stato, pagina);
        return new LeadViewModel
        {
            Portale = p, Form = form, Servizi = await servizio.ServiziPerLeadAsync(p.Collaboratore.Id), Segnalazioni = elenco, Conteggi = conteggi,
            Stato = stato, Inviata = inviata, Pagina = Math.Clamp(pagina, 1, pagine), Pagine = pagine,
        };
    }
}
