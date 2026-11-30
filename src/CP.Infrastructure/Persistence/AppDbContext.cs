using CP.Domain.Campagne;
using CP.Domain.Collaboratori;
using CP.Domain.Contratti;
using CP.Domain.Coupons;
using CP.Domain.Integrazioni;
using CP.Domain.Lead;
using CP.Domain.Materiali;
using CP.Domain.Registro;
using CP.Domain.RegoleEconomiche;
using CP.Domain.Vendite;
using CP.Infrastructure.Identity;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace CP.Infrastructure.Persistence;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options)
    : IdentityDbContext<ApplicationUser>(options), IDataProtectionKeyContext
{
    /// <summary>Schema dedicato su SQL Server (su SQLite gli schemi non esistono e viene ignorato).</summary>
    public const string Schema = "partner";

    public DbSet<VoceRegistro> Registro => Set<VoceRegistro>();
    public DbSet<Collaboratore> Collaboratori => Set<Collaboratore>();
    public DbSet<ClicLink> ClicLink => Set<ClicLink>();
    public DbSet<RegolaEconomica> RegoleEconomiche => Set<RegolaEconomica>();
    public DbSet<Contratto> Contratti => Set<Contratto>();
    public DbSet<Materiale> Materiali => Set<Materiale>();
    public DbSet<Segnalazione> Segnalazioni => Set<Segnalazione>();
    public DbSet<Coupon> Coupon => Set<Coupon>();
    public DbSet<EventoWebhook> EventiWebhook => Set<EventoWebhook>();
    public DbSet<Vendita> Vendite => Set<Vendita>();
    public DbSet<Commissione> Commissioni => Set<Commissione>();
    public DbSet<CursoreSincronizzazione> CursoriSincronizzazione => Set<CursoreSincronizzazione>();
    public DbSet<VenditaDaRiprovare> VenditeDaRiprovare => Set<VenditaDaRiprovare>();
    public DbSet<Campagna> Campagne => Set<Campagna>();
    public DbSet<LottoCodici> LottiCodici => Set<LottoCodici>();
    public DbSet<CodiceCampagna> CodiciCampagna => Set<CodiceCampagna>();
    public DbSet<ConsegnaCodici> ConsegneCodici => Set<ConsegnaCodici>();
    public DbSet<OperazioneCampagna> OperazioniCampagna => Set<OperazioneCampagna>();
    /// <summary>
    /// Chiavi che firmano cookie di accesso e link di invito: nel database restano valide anche quando il server riavvia
    /// l'app (altrimenti a ogni riavvio tutti escono e i link già inviati non valgono più).
    /// </summary>
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder); // tabelle Identity
        builder.HasDefaultSchema(Schema);
        builder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder c)
    {
        // Importi: 2 decimali (le percentuali, a 4, lo dichiarano nella propria configurazione).
        // Enum salvati come testo: leggibili nel database e indipendenti dall'ordine dei valori.
        c.Properties<decimal>().HavePrecision(12, 2);
        c.Properties<Enum>().HaveConversion<string>().HaveMaxLength(32);
    }
}
