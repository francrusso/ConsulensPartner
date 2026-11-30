using CP.Domain.Campagne;
using CP.Infrastructure.ActiveCampaign;
using CP.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CP.Web.Infrastruttura;

/// <summary>
/// Tag "Revolut" su ActiveCampaign per i clienti che hanno avviato la prova con un codice, in modalità nativa (col plugin lo
/// assegna il plugin, <c>customer-tags.php</c>). La prova confermata lo chiede una volta (<see cref="CodiceCampagna.AggiornaUtilizzoNativo"/>);
/// se ActiveCampaign non risponde si riprova con attese crescenti. Il tag cliente di AutomateWoo che il plugin assegnava
/// anche nel negozio (tassonomia <c>user_tag</c>) non serve più (30/11/2026, <c>docs/senza-php.md</c>).
/// </summary>
public sealed class TagClientiRevolut(AppDbContext db, IActiveCampaign ac, TimeProvider orologio, ILogger<TagClientiRevolut> logger)
{
    public const string Tag = "Revolut";
    private const int PerVolta = 50;
    /// <summary>Un'assegnazione alla volta: webhook, pulsanti e lavoro periodico non mandano due volte lo stesso tag insieme.</summary>
    private static readonly SemaphoreSlim Uno = new(1, 1);

    /// <summary>Assegna i tag in attesa il cui tentativo è dovuto. Restituisce quanti ne ha assegnati e quanti sono falliti.</summary>
    public async Task<(int Assegnati, int Falliti)> AssegnaAsync(CancellationToken ct = default)
    {
        await Uno.WaitAsync(ct);
        try
        {
            var adesso = orologio.GetUtcNow().UtcDateTime;
            var codici = await db.CodiciCampagna
                .Where(c => c.TagCliente == StatoTagCliente.DaAssegnare && (c.ProssimoTentativoTag == null || c.ProssimoTentativoTag <= adesso))
                .OrderBy(c => c.ProssimoTentativoTag).Take(PerVolta).ToListAsync(ct);
            int assegnati = 0, falliti = 0;
            foreach (var c in codici)
            {
                if (!c.Utilizzo.ProvaConfermata) c.TagAnnullato();
                else
                {
                    try
                    {
                        await ac.AggiungiTagAsync(c.Utilizzo.ClienteEmail.Trim(), Tag, ct);
                        c.TagRiuscito(adesso);
                        assegnati++;
                    }
                    catch (ErroreActiveCampaign ex)
                    {
                        c.TagFallito(ex.Message, adesso);
                        falliti++;
                        logger.LogWarning("Tag {Tag} del codice {Codice} non assegnato: {Errore}", Tag, c.Id, ex.Message);
                    }
                }
                // Uno per volta: se dopo qualcosa va storto, quelli già assegnati non si rifanno.
                await db.SaveChangesAsync(ct);
            }
            return (assegnati, falliti);
        }
        finally { Uno.Release(); }
    }
}

/// <summary>Riprova ogni 5 minuti i tag "Revolut" rimasti in attesa (solo in modalità nativa).</summary>
public sealed class TagRevolutInAttesa(IServiceScopeFactory scope, IOptions<OpzioniCampagne> opzioni, ILogger<TagRevolutInAttesa> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!opzioni.Value.Nativa) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        try
        {
            do
            {
                try
                {
                    using var s = scope.CreateScope();
                    await s.ServiceProvider.GetRequiredService<TagClientiRevolut>().AssegnaAsync(stop);
                }
                catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException && !stop.IsCancellationRequested)
                {
                    logger.LogError(ex, "Tag Revolut in attesa non riprovati");
                }
            } while (await timer.WaitForNextTickAsync(stop));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }
}
