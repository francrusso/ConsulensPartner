namespace CP.Web.Infrastruttura;

/// <summary>
/// Rinnovo tacito dei contratti scaduti, all'avvio e poi ogni ora. Nel vecchio portale succedeva a ogni apertura della
/// pagina dei dati; qui è un servizio in background (sul server IIS il pool dell'app deve restare sempre attivo).
/// </summary>
public sealed class RinnoviContratti(IServiceScopeFactory scope, ILogger<RinnoviContratti> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                using var s = scope.CreateScope();
                var rinnovati = await s.ServiceProvider.GetRequiredService<ServizioContratti>().RinnovaScadutiAsync();
                if (rinnovati > 0) logger.LogInformation("Rinnovati tacitamente {Numero} contratti", rinnovati);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Rinnovo tacito dei contratti non riuscito");
            }
        }
        while (await Attendi(timer, stop));
    }

    private static async Task<bool> Attendi(PeriodicTimer timer, CancellationToken stop)
    {
        try { return await timer.WaitForNextTickAsync(stop); }
        catch (OperationCanceledException) { return false; }
    }
}
