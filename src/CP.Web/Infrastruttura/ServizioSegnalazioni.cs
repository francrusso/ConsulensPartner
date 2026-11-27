using System.Threading.Channels;
using CP.Domain.Collaboratori;
using CP.Domain.Common;
using CP.Domain.Coupons;
using CP.Domain.Lead;
using CP.Infrastructure.ActiveCampaign;
using CP.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CP.Web.Infrastruttura;

/// <summary>
/// Segnalazioni (lead) dei collaboratori. L'invio ad ActiveCampaign non blocca la pagina: la segnalazione si salva con
/// l'invio "in attesa" e la manda <see cref="InvioSegnalazioni"/> in background; l'esito resta sulla segnalazione.
/// </summary>
public sealed class ServizioSegnalazioni(AppDbContext db, CodaSegnalazioni coda, RegistroAttivita registro, TimeProvider orologio)
{
    private DateTime Adesso => orologio.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Segnalazione di un collaboratore (dal portale partner, fase 6). Serve la sezione Lead abilitata e la conferma di
    /// essere autorizzato a condividere i dati del contatto. Si collega il coupon di segnalazione del collaboratore (A7).
    /// </summary>
    public async Task<Segnalazione> CreaAsync(Collaboratore collaboratore, DatiSegnalazione dati, bool consenso)
    {
        if (!collaboratore.Attivo || !collaboratore.Vede(SezionePortale.Lead))
            throw new DomainException("La presentazione dei lead non è abilitata per questo profilo.");
        if (!consenso) throw new DomainException("Conferma di essere autorizzato a condividere i dati del contatto.");
        var s = new Segnalazione(collaboratore.Id, await CouponPerLeadAsync(collaboratore.Id), dati, Adesso);
        s.InvioInAttesa(Adesso);
        db.Segnalazioni.Add(s);
        registro.Aggiungi("segnalazione.inviata", "segnalazione", s.Id.ToString(),
            dopo: new { collaboratoreId = collaboratore.Id, servizio = s.Servizio, stato = s.Stato.ToString() });
        await db.SaveChangesAsync();
        coda.Accoda(s.Id);
        return s;
    }

    /// <summary>
    /// Il coupon di segnalazione attivo e non scaduto di cui il collaboratore è principale: quello predefinito per i lead,
    /// altrimenti il più vecchio. Null se non ne ha.
    /// </summary>
    public async Task<Guid?> CouponPerLeadAsync(Guid collaboratoreId)
    {
        var adesso = Adesso;
        return await db.Coupon.AsNoTracking()
            .Where(c => c.ProprietarioId == collaboratoreId && c.Attivo && c.Tipo == TipoCoupon.Segnalazione && (c.ValidoFino == null || c.ValidoFino > adesso))
            .OrderByDescending(c => c.PredefinitoPerLead).ThenBy(c => c.CreatoIl)
            .Select(c => (Guid?)c.Id).FirstOrDefaultAsync();
    }

    public async Task AggiornaAsync(Segnalazione s, StatoLead stato, string? noteInterne)
    {
        var prima = new { stato = s.Stato.ToString(), noteInterne = s.NoteInterne };
        s.AggiornaAvanzamento(stato, noteInterne, Adesso);
        registro.Aggiungi("segnalazione.modificata", "segnalazione", s.Id.ToString(), prima,
            new { stato = s.Stato.ToString(), noteInterne = s.NoteInterne });
        await db.SaveChangesAsync();
    }

    /// <summary>Rimette in coda l'invio ad ActiveCampaign (dopo un errore o una segnalazione mai inviata).</summary>
    public async Task ReinviaAsync(Segnalazione s)
    {
        s.InvioInAttesa(Adesso);
        await db.SaveChangesAsync();
        coda.Accoda(s.Id);
    }
}

/// <summary>Segnalazioni da inviare ad ActiveCampaign. In memoria: se l'app si ferma, all'avvio si riprendono quelle in attesa.</summary>
public sealed class CodaSegnalazioni
{
    private readonly Channel<Guid> _canale = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions { SingleReader = true });

    public void Accoda(Guid id) => _canale.Writer.TryWrite(id);

    internal ChannelReader<Guid> Lettore => _canale.Reader;
}

/// <summary>Manda le segnalazioni in coda ad ActiveCampaign e salva l'esito sulla segnalazione.</summary>
public sealed class InvioSegnalazioni(CodaSegnalazioni coda, IServiceScopeFactory scope, ILogger<InvioSegnalazioni> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            // All'avvio: quelle rimaste in attesa (l'app si era fermata prima di inviarle).
            using (var s = scope.CreateScope())
            {
                var db = s.ServiceProvider.GetRequiredService<AppDbContext>();
                foreach (var id in await db.Segnalazioni.Where(x => x.StatoInvio == StatoInvioLead.InAttesa).Select(x => x.Id).ToListAsync(stop))
                    coda.Accoda(id);
            }
            await foreach (var id in coda.Lettore.ReadAllAsync(stop)) await InviaAsync(id, stop);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    internal async Task InviaAsync(Guid id, CancellationToken ct)
    {
        using var s = scope.CreateScope();
        var db = s.ServiceProvider.GetRequiredService<AppDbContext>();
        var ac = s.ServiceProvider.GetRequiredService<IActiveCampaign>();
        var adesso = s.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        if (await db.Segnalazioni.FirstOrDefaultAsync(x => x.Id == id, ct) is not { StatoInvio: StatoInvioLead.InAttesa } segnalazione) return;
        try
        {
            await ac.InviaLeadAsync(new ContattoActiveCampaign(segnalazione.Nome, segnalazione.Cognome, segnalazione.Email, segnalazione.Telefono), ct);
            segnalazione.InvioRiuscito(adesso);
        }
        catch (ErroreActiveCampaign ex)
        {
            logger.LogWarning("Segnalazione {Id} non inviata ad ActiveCampaign: {Errore}", id, ex.Message);
            segnalazione.InvioNonRiuscito(ex.Message, adesso);
        }
        await db.SaveChangesAsync(ct);
    }
}
