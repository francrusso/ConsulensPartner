using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CP.Domain.Common;
using CP.Domain.Coupons;
using CP.Domain.Integrazioni;
using CP.Infrastructure.Pagamenti;
using CP.Infrastructure.Persistence;
using CP.Infrastructure.WooCommerce;
using CP.Web.Infrastruttura;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Stripe;

namespace CP.Web.Controllers;

/// <summary>
/// Webhook di WooCommerce e Stripe, agli stessi indirizzi del vecchio portale (al passaggio cambia solo il server). La firma
/// si verifica sempre; l'evento si salva e si risponde subito, l'elaborazione la fa <see cref="ElaborazioneWebhook"/>. Così un
/// errore del portale non fa sospendere il webhook alla piattaforma, e lo stesso evento ricevuto due volte conta una volta.
/// </summary>
[AllowAnonymous, IgnoreAntiforgeryToken, Route("api/webhooks")]
public sealed class WebhookController(AppDbContext db, CodaWebhook coda, IOptions<OpzioniWooCommerce> woo, IOptions<OpzioniStripe> stripe,
    TimeProvider orologio, FiltroWebhookWoo filtro, ILogger<WebhookController> logger) : Controller
{
    private const int MassimoByte = 2 * 1024 * 1024;

    [HttpPost("woocommerce"), RequestSizeLimit(MassimoByte)]
    public async Task<IActionResult> WooCommerce()
    {
        var corpo = await CorpoAsync();
        if (corpo is null) return StatusCode(StatusCodes.Status413PayloadTooLarge, new { error = "Payload too large" });
        var firma = Request.Headers["X-WC-Webhook-Signature"].ToString();
        if (EPing(corpo, Request.ContentType ?? "", firma)) return Ok(new { received = true, ping = true });
        if (string.IsNullOrWhiteSpace(woo.Value.SegretoWebhook))
        {
            logger.LogError("Webhook WooCommerce ricevuto ma WooCommerce:SegretoWebhook non è configurato");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Webhook not configured" });
        }
        if (!FirmaValida(corpo, firma, woo.Value.SegretoWebhook)) return Unauthorized(new { error = "Invalid signature" });
        var testo = Encoding.UTF8.GetString(corpo);
        var tipo = Request.Headers["X-WC-Webhook-Topic"].ToString() is { Length: > 0 } t ? t : "unknown";
        try
        {
            using var documento = JsonDocument.Parse(testo);
            // Gli ordini che non riguardano il portale non si salvano affatto (senza PHP nostro arrivano tutti).
            if (!await filtro.DaSalvareAsync(tipo, documento.RootElement, HttpContext.RequestAborted))
            {
                logger.LogDebug("Evento WooCommerce {Tipo} non pertinente: scartato", tipo);
                return Ok(new { received = true, ignored = true });
            }
        }
        catch (JsonException) { return BadRequest(new { error = "Invalid JSON" }); }
        // Senza id di consegna, un id ricavato dal contenuto: lo stesso evento rimandato resta uno solo.
        var id = Request.Headers["X-WC-Webhook-Delivery-ID"].ToString() is { Length: > 0 } consegna
            ? consegna : "sha256:" + Convert.ToHexStringLower(SHA256.HashData(corpo));
        return await SalvaAsync(Piattaforma.WooCommerce, id, tipo, testo);
    }

    [HttpPost("stripe"), RequestSizeLimit(MassimoByte)]
    public async Task<IActionResult> Stripe()
    {
        var corpo = await CorpoAsync();
        if (corpo is null) return StatusCode(StatusCodes.Status413PayloadTooLarge, new { error = "Payload too large" });
        var firma = Request.Headers["Stripe-Signature"].ToString();
        if (firma.Length == 0) return BadRequest(new { error = "Missing signature" });
        if (string.IsNullOrWhiteSpace(stripe.Value.SegretoWebhook))
        {
            logger.LogError("Webhook Stripe ricevuto ma Stripe:SegretoWebhook non è configurato");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Webhook unavailable" });
        }
        var testo = Encoding.UTF8.GetString(corpo);
        Event evento;
        try { evento = EventUtility.ConstructEvent(testo, firma, stripe.Value.SegretoWebhook, throwOnApiVersionMismatch: false); }
        catch (Exception ex) when (ex is StripeException or JsonException or ArgumentException) { return BadRequest(new { error = "Invalid webhook" }); }
        return await SalvaAsync(Piattaforma.Stripe, evento.Id, evento.Type, testo);
    }

    private async Task<IActionResult> SalvaAsync(Piattaforma piattaforma, string id, string tipo, string payload)
    {
        if (await db.EventiWebhook.FirstOrDefaultAsync(e => e.Piattaforma == piattaforma && e.IdEsterno == id) is { } esistente)
        {
            // Rimandato dopo un errore: si riprova.
            if (esistente.Stato == StatoEvento.Errore)
            {
                esistente.DaRiprovare();
                await db.SaveChangesAsync();
                coda.Accoda(esistente.Id);
            }
            return Ok(new { received = true, duplicate = true });
        }
        EventoWebhook evento;
        try { evento = new EventoWebhook(piattaforma, id, tipo, payload, orologio.GetUtcNow().UtcDateTime); }
        catch (DomainException) { return BadRequest(new { error = "Invalid event" }); }
        db.EventiWebhook.Add(evento);
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException) { return Ok(new { received = true, duplicate = true }); } // arrivato due volte insieme
        coda.Accoda(evento.Id);
        return Ok(new { received = true });
    }

    /// <summary>Il corpo grezzo (la firma si calcola su questo), o null se supera il limite.</summary>
    private async Task<byte[]?> CorpoAsync()
    {
        if (Request.ContentLength > MassimoByte) return null;
        using var memoria = new MemoryStream();
        var buffer = new byte[81920];
        int letti;
        while ((letti = await Request.Body.ReadAsync(buffer, HttpContext.RequestAborted)) > 0)
        {
            if (memoria.Length + letti > MassimoByte) return null;
            memoria.Write(buffer, 0, letti);
        }
        return memoria.ToArray();
    }

    /// <summary>Firma di WooCommerce: HMAC-SHA256 del corpo con il segreto, in base64; confronto a tempo costante.</summary>
    internal static bool FirmaValida(byte[] corpo, string firma, string segreto)
    {
        var attesa = Encoding.ASCII.GetBytes(Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(segreto), corpo)));
        return CryptographicOperations.FixedTimeEquals(attesa, Encoding.ASCII.GetBytes(firma));
    }

    /// <summary>
    /// Il ping che WooCommerce manda quando si attiva un webhook: senza firma, con il solo <c>webhook_id</c> (come
    /// <c>woo-webhook-protocol.ts</c>). Non contiene dati e non si salva.
    /// </summary>
    internal static bool EPing(byte[] corpo, string contentType, string firma)
    {
        if (firma.Length > 0 || corpo.Length > 200) return false;
        var testo = Encoding.UTF8.GetString(corpo);
        string? valore;
        if (contentType.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
        {
            var campi = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(testo);
            if (campi.Count != 1 || !campi.TryGetValue("webhook_id", out var v) || v.Count != 1) return false;
            valore = v[0];
        }
        else if (contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var doc = JsonDocument.Parse(testo);
                var r = doc.RootElement;
                if (r.ValueKind != JsonValueKind.Object || r.EnumerateObject().Count() != 1 || !r.TryGetProperty("webhook_id", out var v)) return false;
                valore = v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.Number => v.GetRawText(), _ => null };
            }
            catch (JsonException) { return false; }
        }
        else return false;
        return valore is { Length: > 0 and <= 15 } && valore[0] != '0' && valore.All(char.IsAsciiDigit);
    }
}
