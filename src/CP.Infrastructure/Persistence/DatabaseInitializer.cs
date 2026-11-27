using CP.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CP.Infrastructure.Persistence;

/// <summary>
/// All'avvio, nell'ordine: schema del database, ruoli mancanti e super amministratore ("Seed:Amministratore").
/// È idempotente: ripetuto non duplica nulla. Le password vanno negli user-secrets, mai in appsettings.
/// </summary>
public static class DatabaseInitializer
{
    public static async Task InizializzaAsync(IServiceProvider services, bool applicaMigrazioni)
    {
        using var scope = services.CreateScope();
        var sp = scope.ServiceProvider;
        var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DatabaseInitializer));

        var db = sp.GetRequiredService<AppDbContext>();
        if (db.Database.IsSqlite())
            await db.Database.EnsureCreatedAsync(); // locale e demo: schema creato al volo, senza migrazioni
        else if (applicaMigrazioni)
        {
            // Le migrazioni per SQL Server nascono con la messa in produzione (fase 8 del piano): fino ad allora lo schema
            // di un database SQL Server di prova si crea dal modello.
            if (db.Database.GetMigrations().Any()) await db.Database.MigrateAsync();
            else await db.Database.EnsureCreatedAsync();
        }

        var roleManager = sp.GetRequiredService<RoleManager<IdentityRole>>();
        var esistenti = await roleManager.Roles.Select(r => r.Name).ToListAsync();
        foreach (var ruolo in Ruoli.Tutti.Except(esistenti))
            await roleManager.CreateAsync(new IdentityRole(ruolo!));

        await SuperAmministratoreAsync(sp, sp.GetRequiredService<IConfiguration>(), logger);
    }

    /// <summary>
    /// Super amministratore da "Seed:Amministratore:Email" (user-secrets). Se l'utente esiste già riceve i ruoli;
    /// altrimenti si crea con "Seed:Amministratore:Password" se c'è, oppure senza password: in quel caso nasce come un
    /// invito e la password si sceglie da "Password dimenticata?". Ha anche il ruolo Staff.
    /// </summary>
    private static async Task SuperAmministratoreAsync(IServiceProvider sp, IConfiguration config, ILogger logger)
    {
        var email = config["Seed:Amministratore:Email"];
        if (string.IsNullOrWhiteSpace(email)) return;
        var userManager = sp.GetRequiredService<UserManager<ApplicationUser>>();
        var utente = await userManager.FindByEmailAsync(email);
        if (utente is null)
        {
            var password = config["Seed:Amministratore:Password"];
            var conPassword = !string.IsNullOrWhiteSpace(password);
            utente = new ApplicationUser
            {
                UserName = email, Email = email, EmailConfirmed = conPassword,
                Nome = config["Seed:Amministratore:Nome"] is { Length: > 0 } nome ? nome : "Super amministratore",
            };
            var esito = conPassword ? await userManager.CreateAsync(utente, password!) : await userManager.CreateAsync(utente);
            if (!esito.Succeeded)
            {
                logger.LogError("Creazione super amministratore fallita: {Errori}", string.Join("; ", esito.Errors.Select(e => e.Description)));
                return;
            }
            logger.LogInformation(conPassword ? "Creato il super amministratore {Email}"
                : "Creato il super amministratore {Email}: la password si sceglie da \"Password dimenticata?\"", email);
        }
        foreach (var ruolo in new[] { Ruoli.Amministratore, Ruoli.Staff })
            if (!await userManager.IsInRoleAsync(utente, ruolo)) await userManager.AddToRoleAsync(utente, ruolo);
    }
}
