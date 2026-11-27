using CP.Domain.Accessi;
using CP.Domain.Common;
using CP.Domain.Coupons;
using CP.Domain.Integrazioni;
using CP.Infrastructure.ActiveCampaign;
using CP.Infrastructure.Pagamenti;
using CP.Infrastructure.Persistence;
using CP.Infrastructure.WooCommerce;
using CP.Web.Infrastruttura;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CP.Web.Controllers;

public sealed record StatoPiattaforma(string Nome, bool Configurato, bool WebhookConfigurato, string? Verifica, string? Errore);

public sealed class IntegrazioniViewModel
{
    public required IReadOnlyList<StatoPiattaforma> Piattaforme { get; init; }
    public bool ActiveCampaign { get; init; }
    public IReadOnlyList<EventoWebhook> Eventi { get; init; } = [];
    public IReadOnlyDictionary<StatoEvento, int> ConteggiEventi { get; init; } = new Dictionary<StatoEvento, int>();
    public AmbitoSincronizzazione? InCorso { get; init; }
    public bool Verificato { get; init; }
    public string IndirizzoWooCommerce { get; init; } = "";
    public string IndirizzoStripe { get; init; } = "";
}

/// <summary>
/// Stato di WooCommerce, Stripe e ActiveCampaign, verifica delle connessioni, sincronizzazione e ultimi eventi dei webhook,
/// come la scheda Integrazioni del vecchio portale. Sincronizzare solo coupon o collaboratori basta il relativo permesso.
/// </summary>
[Authorize(Policy = Policy.SoloStaff)]
public sealed class IntegrazioniController(AppDbContext db, IClienteWooCommerce woo, IClienteStripe stripe, IOptions<OpzioniWooCommerce> opzioniWoo,
    IOptions<OpzioniStripe> opzioniStripe, IOptions<OpzioniActiveCampaign> opzioniAc, SincronizzazioneIntegrazioni sincronizzazione,
    BloccoSincronizzazione blocco, CodaWebhook coda, UtenteCorrente utente) : AppController
{
    [Authorize(Policy = Policy.Integrazioni)]
    public async Task<IActionResult> Index(bool verifica = false)
    {
        string? verificaWoo = null, erroreWoo = null, verificaStripe = null, erroreStripe = null;
        if (verifica)
        {
            if (woo.Configurato)
            {
                try
                {
                    var coupon = await woo.ContaAsync("coupons", HttpContext.RequestAborted);
                    var ordini = await woo.ContaAsync("orders", HttpContext.RequestAborted);
                    verificaWoo = $"Connesso: {coupon} coupon e {ordini} ordini nel negozio.";
                }
                catch (ErroreWooCommerce ex) { erroreWoo = ex.Message; }
            }
            if (stripe.Configurato)
            {
                try { verificaStripe = $"Connesso: {await stripe.RiepilogoAsync(HttpContext.RequestAborted)}."; }
                catch (ErroreStripe ex) { erroreStripe = ex.Message; }
            }
        }
        var eventi = await db.EventiWebhook.AsNoTracking().OrderByDescending(e => e.RicevutoIl).Take(20).ToListAsync();
        var conteggi = await db.EventiWebhook.AsNoTracking().GroupBy(e => e.Stato).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N);
        var basso = $"{Request.Scheme}://{Request.Host}";
        return View(new IntegrazioniViewModel
        {
            Piattaforme =
            [
                new("WooCommerce", woo.Configurato, !string.IsNullOrWhiteSpace(opzioniWoo.Value.SegretoWebhook), verificaWoo, erroreWoo),
                new("Stripe", stripe.Configurato, !string.IsNullOrWhiteSpace(opzioniStripe.Value.SegretoWebhook), verificaStripe, erroreStripe),
            ],
            ActiveCampaign = opzioniAc.Value.Configurato,
            Eventi = eventi, ConteggiEventi = conteggi, InCorso = blocco.InCorso, Verificato = verifica,
            IndirizzoWooCommerce = $"{basso}/api/webhooks/woocommerce", IndirizzoStripe = $"{basso}/api/webhooks/stripe",
        });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Sincronizza(AmbitoSincronizzazione ambito)
    {
        var permesso = ambito switch
        {
            AmbitoSincronizzazione.Coupon => PermessoStaff.Coupon,
            AmbitoSincronizzazione.Collaboratori => PermessoStaff.Collaboratori,
            _ => PermessoStaff.Integrazioni,
        };
        if (!utente.Ha(permesso)) return Forbid();
        var r = await sincronizzazione.EseguiAsync(ambito, HttpContext.RequestAborted);
        if (r is null) Errore($"Sincronizzazione già in corso ({blocco.InCorso}): attendi che finisca.");
        else Riepilogo(this, r);
        return utente.Ha(PermessoStaff.Integrazioni) ? RedirectToAction(nameof(Index))
            : ambito == AmbitoSincronizzazione.Coupon ? RedirectToAction("Index", "Coupon") : RedirectToAction("Index", "Collaboratori");
    }

    [HttpPost, ValidateAntiForgeryToken, Authorize(Policy = Policy.Integrazioni)]
    public async Task<IActionResult> Riprova(Guid id)
    {
        if (await db.EventiWebhook.FirstOrDefaultAsync(e => e.Id == id) is not { } evento) return NotFound();
        if (ProvaOAvvisa(evento.DaRiprovare))
        {
            await db.SaveChangesAsync();
            coda.Accoda(evento.Id);
            Conferma("Evento rimesso in coda.");
        }
        return RedirectToAction(nameof(Index));
    }

    /// <summary>Il risultato di una sincronizzazione come messaggio della pagina (errori compresi).</summary>
    internal static void Riepilogo(Controller c, RisultatoSincronizzazione r)
    {
        var parti = new List<string>();
        var errori = new List<string>();
        if (r.Coupon is { } cp)
        {
            parti.Add($"WooCommerce {cp.WooCommerce.Importati} coupon nuovi e {cp.WooCommerce.Aggiornati} aggiornati");
            parti.Add($"Stripe {cp.Stripe.Importati} nuovi e {cp.Stripe.Aggiornati} aggiornati");
            errori.AddRange(cp.WooCommerce.Errori.Select(e => $"WooCommerce: {e}"));
            errori.AddRange(cp.Stripe.Errori.Select(e => $"Stripe: {e}"));
        }
        if (r.Collaboratori is { } co)
        {
            parti.Add($"collaboratori {co.Creati} creati e {co.Collegati} collegati, {co.CouponAssegnati} coupon assegnati");
            errori.AddRange(co.Errori);
        }
        var testo = "Sincronizzazione completata: " + string.Join("; ", parti) + ".";
        if (errori.Count == 0) c.TempData["Messaggio"] = testo;
        else c.TempData["Errore"] = testo + " Errori: " + string.Join(" · ", errori.Take(10)) + (errori.Count > 10 ? $" (e altri {errori.Count - 10})" : "");
    }
}
