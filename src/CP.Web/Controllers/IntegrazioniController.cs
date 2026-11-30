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
    public bool MotoreSospeso { get; init; }
    public IReadOnlyList<CP.Domain.Integrazioni.VenditaDaRiprovare> DaRiprovare { get; init; } = [];
    public bool Verificato { get; init; }
    public string IndirizzoWooCommerce { get; init; } = "";
    public string IndirizzoStripe { get; init; } = "";
    /// <summary>Dove i webhook creati dal portale consegnano (configurato o ricavato da come si usa il portale).</summary>
    public string IndirizzoWebhook { get; init; } = "";
    public bool IndirizzoWebhookValido { get; init; }
    /// <summary>Lo stato dei webhook nel negozio, letto con la verifica delle connessioni.</summary>
    public IReadOnlyList<WebhookNegozio>? WebhookNegozio { get; init; }
    public string? ErroreWebhook { get; init; }
}

/// <summary>
/// Stato di WooCommerce, Stripe e ActiveCampaign, verifica delle connessioni, sincronizzazione e ultimi eventi dei webhook,
/// come la scheda Integrazioni del vecchio portale. Sincronizzare solo coupon o collaboratori basta il relativo permesso.
/// </summary>
[Authorize(Policy = Policy.SoloStaff)]
public sealed class IntegrazioniController(AppDbContext db, IClienteWooCommerce woo, IClienteStripe stripe, IOptions<OpzioniWooCommerce> opzioniWoo,
    IOptions<OpzioniStripe> opzioniStripe, IOptions<OpzioniActiveCampaign> opzioniAc, SincronizzazioneIntegrazioni sincronizzazione,
    BloccoSincronizzazione blocco, CodaWebhook coda, UtenteCorrente utente, IOptions<OpzioniMotore> motore, WebhookWooCommerce webhook) : AppController
{
    [Authorize(Policy = Policy.Integrazioni)]
    public async Task<IActionResult> Index(bool verifica = false)
    {
        string? verificaWoo = null, erroreWoo = null, verificaStripe = null, erroreStripe = null, erroreWebhook = null;
        IReadOnlyList<WebhookNegozio>? statoWebhook = null;
        var basso = $"{Request.Scheme}://{Request.Host}";
        var indirizzoWebhook = webhook.Indirizzo(basso);
        if (verifica && woo.Configurato)
        {
            try { statoWebhook = await webhook.StatoAsync(indirizzoWebhook, HttpContext.RequestAborted); }
            catch (ErroreWooCommerce ex) { erroreWebhook = ex.Message; }
        }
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
        return View(new IntegrazioniViewModel
        {
            Piattaforme =
            [
                new("WooCommerce", woo.Configurato, !string.IsNullOrWhiteSpace(opzioniWoo.Value.SegretoWebhook), verificaWoo, erroreWoo),
                new("Stripe", stripe.Configurato, !string.IsNullOrWhiteSpace(opzioniStripe.Value.SegretoWebhook), verificaStripe, erroreStripe),
            ],
            ActiveCampaign = opzioniAc.Value.Configurato,
            Eventi = eventi, ConteggiEventi = conteggi, InCorso = blocco.InCorso, Verificato = verifica, MotoreSospeso = motore.Value.Sospeso,
            DaRiprovare = await db.VenditeDaRiprovare.AsNoTracking().OrderByDescending(v => v.UltimoTentativoIl).Take(50).ToListAsync(),
            IndirizzoWooCommerce = $"{basso}/api/webhooks/woocommerce", IndirizzoStripe = $"{basso}/api/webhooks/stripe",
            IndirizzoWebhook = indirizzoWebhook, IndirizzoWebhookValido = WebhookWooCommerce.IndirizzoValido(indirizzoWebhook),
            WebhookNegozio = statoWebhook, ErroreWebhook = erroreWebhook,
        });
    }

    /// <summary>
    /// Crea nel negozio i webhook verso il portale che mancano e riattiva gli altri con indirizzo e segreto del portale (al
    /// posto del connettore PHP). L'indirizzo è quello mostrato nella pagina, che l'utente conferma.
    /// </summary>
    [HttpPost, ValidateAntiForgeryToken, Authorize(Policy = Policy.Integrazioni)]
    public async Task<IActionResult> AllineaWebhook(string indirizzo)
    {
        var atteso = webhook.Indirizzo($"{Request.Scheme}://{Request.Host}");
        if (!string.Equals(indirizzo, atteso, StringComparison.Ordinal))
        {
            Errore("L'indirizzo dei webhook è cambiato nel frattempo: ricontrollalo e riprova.");
            return RedirectToAction(nameof(Index), new { verifica = true });
        }
        try
        {
            var (creati, aggiornati, inPausa) = await webhook.AllineaAsync(atteso, HttpContext.RequestAborted);
            Conferma($"Webhook del negozio verso {atteso}: {creati} creati, {aggiornati} aggiornati e attivi" + (inPausa > 0 ? $", {inPausa} doppioni messi in pausa." : "."));
        }
        catch (DomainException ex) { Errore(ex.Message); }
        catch (ErroreWooCommerce ex) { Errore($"WooCommerce non ha accettato i webhook: {ex.Message}"); }
        return RedirectToAction(nameof(Index), new { verifica = true });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Sincronizza(AmbitoSincronizzazione ambito)
    {
        var permesso = ambito switch
        {
            AmbitoSincronizzazione.Coupon => utente.Ha(PermessoStaff.Coupon),
            AmbitoSincronizzazione.Collaboratori => utente.Ha(PermessoStaff.Collaboratori),
            AmbitoSincronizzazione.Vendite => utente.Ha(PermessoStaff.Vendite) || utente.Ha(PermessoStaff.Commissioni),
            _ => utente.Ha(PermessoStaff.Integrazioni),
        };
        if (!permesso) return Forbid();
        var r = await sincronizzazione.EseguiAsync(ambito, HttpContext.RequestAborted);
        if (r is null) Errore($"Sincronizzazione già in corso ({blocco.InCorso}): attendi che finisca.");
        else Riepilogo(this, r);
        return utente.Ha(PermessoStaff.Integrazioni) ? RedirectToAction(nameof(Index)) : ambito switch
        {
            AmbitoSincronizzazione.Coupon => RedirectToAction("Index", "Coupon"),
            AmbitoSincronizzazione.Vendite => utente.Ha(PermessoStaff.Vendite) ? RedirectToAction("Index", "Vendite") : RedirectToAction("Index", "Commissioni"),
            _ => RedirectToAction("Index", "Collaboratori"),
        };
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

    /// <summary>Gli eventi rimasti in attesa mentre il motore era sospeso tornano in coda (passaggio dal vecchio portale).</summary>
    [HttpPost, ValidateAntiForgeryToken, Authorize(Policy = Policy.Integrazioni)]
    public async Task<IActionResult> ElaboraInAttesa()
    {
        if (motore.Value.Sospeso) { Errore("Il motore è sospeso (Motore:Sospeso): riattivalo nella configurazione e riavvia l'app."); return RedirectToAction(nameof(Index)); }
        var eventi = await db.EventiWebhook.Where(e => e.Stato == StatoEvento.InAttesaMotore).OrderBy(e => e.RicevutoIl).ToListAsync();
        foreach (var e in eventi) e.DaElaborare();
        await db.SaveChangesAsync();
        foreach (var e in eventi) coda.Accoda(e.Id);
        Conferma($"{eventi.Count} eventi rimessi in coda.");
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
        if (r.Vendite is { } venduto)
        {
            var (vw, vs) = venduto;
            parti.Add($"vendite WooCommerce {vw.Registrate} registrate e {vw.Saltate} senza coupon partner");
            parti.Add($"vendite Stripe {vs.Registrate} registrate e {vs.Saltate} saltate");
            errori.AddRange(vw.Errori.Select(e => $"WooCommerce: {e}"));
            errori.AddRange(vs.Errori.Select(e => $"Stripe: {e}"));
        }
        var testo = "Sincronizzazione completata: " + string.Join("; ", parti) + ".";
        if (errori.Count == 0) c.TempData["Messaggio"] = testo;
        else c.TempData["Errore"] = testo + " Errori: " + string.Join(" · ", errori.Take(10)) + (errori.Count > 10 ? $" (e altri {errori.Count - 10})" : "");
    }
}
