using CP.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CP.Web.Infrastruttura;

public static class Transazioni
{
    /// <summary>
    /// Esegue il lavoro in una transazione. Su SQL Server i nuovi tentativi automatici vogliono la transazione dentro la
    /// strategia di esecuzione: se la connessione cade a metà, si riparte da capo senza lasciare modifiche a metà.
    /// </summary>
    public static Task InTransazioneAsync(this AppDbContext db, Func<Task> lavoro) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await lavoro();
            await tx.CommitAsync();
        });
}
