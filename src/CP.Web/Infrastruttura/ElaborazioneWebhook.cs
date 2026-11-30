using System.Text.Json;
using System.Threading.Channels;
using CP.Domain.Common;
using CP.Domain.Coupons;
using CP.Domain.Integrazioni;
using CP.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CP.Web.Infrastruttura;

/// <summary>Eventi dei webhook da elaborare. In memoria: all'avvio si riprendono quelli salvati e non ancora elaborati.</summary>
public sealed class CodaWebhook
{
    private readonly Channel<Guid> _canale = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions { SingleReader = true });

    public void Accoda(Guid id) => _canale.Writer.TryWrite(id);

    internal ChannelReader<Guid> Lettore => _canale.Reader;
}

/// <summary>
/// Elabora gli eventi salvati dai webhook, uno alla volta. I coupon di WooCommerce aggiornano il portale; ordini WooCommerce
/// e pagamenti Stripe passano al motore delle vendite e delle commissioni, oppure, con il motore sospeso (passaggio dal
/// vecchio portale), restano in attesa con i loro dati; in modalità nativa gli ordini aggiornano anche prove e conversioni
/// dei codici delle campagne; gli altri tipi non servono. Un errore resta sull'evento, che si
/// può riprovare dalla pagina Integrazioni.
/// </summary>
public sealed class ElaborazioneWebhook(CodaWebhook coda, IServiceScopeFactory scope, ILogger<ElaborazioneWebhook> logger) : BackgroundService
{
    /// <summary>Eventi che elabora il motore delle commissioni (come il webhook WooCommerce e <c>processStripeEvent</c> del vecchio portale).</summary>
    internal static bool PerIlMotore(Piattaforma p, string tipo) => p == Piattaforma.WooCommerce
        ? tipo.StartsWith("order.", StringComparison.Ordinal)
        : tipo.StartsWith("checkout.session.", StringComparison.Ordinal) || tipo is "invoice.paid" or "charge.refunded";

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            using (var s = scope.CreateScope())
            {
                var db = s.ServiceProvider.GetRequiredService<AppDbContext>();
                foreach (var id in await db.EventiWebhook.Where(e => e.Stato == StatoEvento.Ricevuto).OrderBy(e => e.RicevutoIl).Select(e => e.Id).ToListAsync(stop))
                    coda.Accoda(id);
            }
            await foreach (var id in coda.Lettore.ReadAllAsync(stop)) await ElaboraAsync(id, stop);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    internal async Task ElaboraAsync(Guid id, CancellationToken ct)
    {
        try
        {
            using var s = scope.CreateScope();
            var db = s.ServiceProvider.GetRequiredService<AppDbContext>();
            var adesso = s.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
            if (await db.EventiWebhook.FirstOrDefaultAsync(e => e.Id == id, ct) is not { Stato: StatoEvento.Ricevuto } evento) return;

            if (PerIlMotore(evento.Piattaforma, evento.Tipo))
            {
                // Modalità nativa delle campagne: prove e conversioni dei codici Revolut, indipendenti dal motore.
                if (evento.Piattaforma == Piattaforma.WooCommerce && s.ServiceProvider.GetRequiredService<IOptions<OpzioniCampagne>>().Value.Nativa)
                {
                    using var ordine = JsonDocument.Parse(evento.Payload);
                    await s.ServiceProvider.GetRequiredService<ServizioCampagne>().OrdineNativoAsync(ordine.RootElement, ct);
                }
                if (s.ServiceProvider.GetRequiredService<IOptions<OpzioniMotore>>().Value.Sospeso) evento.InAttesaDelMotore();
                else
                {
                    var vendite = s.ServiceProvider.GetRequiredService<ServizioVendite>();
                    if (evento.Piattaforma == Piattaforma.WooCommerce)
                    {
                        using var ordine = JsonDocument.Parse(evento.Payload);
                        await vendite.OrdineWooAsync(ordine.RootElement, ct);
                    }
                    else await vendite.EventoStripeAsync(evento.Payload, ct);
                    evento.Elaborato(adesso);
                }
            }
            else if (evento.Piattaforma == Piattaforma.WooCommerce && evento.Tipo.StartsWith("coupon.", StringComparison.Ordinal))
            {
                var sincronizzazione = s.ServiceProvider.GetRequiredService<SincronizzazioneIntegrazioni>();
                using var payload = JsonDocument.Parse(evento.Payload);
                if (evento.Tipo == "coupon.deleted")
                {
                    await sincronizzazione.CouponWooCommerceEliminatoAsync(ServizioCoupon.Testo(payload.RootElement, "id") ?? "", ct);
                    evento.Elaborato(adesso);
                }
                else if (await sincronizzazione.CouponWooCommerceAsync(payload.RootElement, ct)) evento.Elaborato(adesso);
                else evento.Ignorato(adesso); // non è un coupon partner
            }
            else evento.Ignorato(adesso);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DomainException or JsonException or DbUpdateException or InvalidOperationException or KeyNotFoundException
                                       or CP.Infrastructure.Pagamenti.ErroreStripe or CP.Infrastructure.WooCommerce.ErroreWooCommerce && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Evento webhook {Id} non elaborato", id);
            // Contesto nuovo: quello dell'elaborazione può avere modifiche a metà.
            using var s = scope.CreateScope();
            var db = s.ServiceProvider.GetRequiredService<AppDbContext>();
            if (await db.EventiWebhook.FirstOrDefaultAsync(e => e.Id == id, ct) is { } evento)
            {
                evento.Fallito(ex.Message);
                await db.SaveChangesAsync(ct);
            }
        }
    }
}
