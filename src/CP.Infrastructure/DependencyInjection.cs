using CP.Infrastructure.ActiveCampaign;
using CP.Infrastructure.Analisi;
using CP.Infrastructure.Archivio;
using CP.Infrastructure.Email;
using CP.Infrastructure.Pagamenti;
using CP.Infrastructure.WooCommerce;
using CP.Infrastructure.Identity;
using CP.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace CP.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Default")
            ?? throw new InvalidOperationException("Connection string 'Default' non configurata.");

        // "Data Source=file.db" = SQLite in locale (nessun server, schema creato senza migrazioni).
        // Altrimenti SQL Server, come ConsulensNew: con nuovi tentativi automatici sugli errori di rete momentanei.
        if (UsaSqlite(connectionString))
            services.AddDbContext<AppDbContext>(o => o.UseSqlite(connectionString));
        else
            services.AddDbContext<AppDbContext>(o => o.UseSqlServer(connectionString, sql => sql
                .MigrationsAssembly(typeof(AppDbContext).Assembly.FullName)
                .MigrationsHistoryTable("__EFMigrationsHistory", AppDbContext.Schema)
                .EnableRetryOnFailure(maxRetryCount: 3, maxRetryDelay: TimeSpan.FromSeconds(5), errorNumbersToAdd: null)));

        services.AddIdentity<ApplicationUser, IdentityRole>(o =>
            {
                o.User.RequireUniqueEmail = true;
                o.SignIn.RequireConfirmedAccount = false;
                // Regola del vecchio portale: almeno 12 caratteri con maiuscola, minuscola, numero e simbolo.
                o.Password.RequiredLength = 12;
                o.Password.RequireNonAlphanumeric = true;
                o.Lockout.MaxFailedAccessAttempts = 5;
                o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
                o.Tokens.PasswordResetTokenProvider = TokenRecuperoPassword.Nome;
            })
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders()
            .AddTokenProvider<TokenRecuperoPassword>(TokenRecuperoPassword.Nome)
            .AddClaimsPrincipalFactory<ClaimsFactory>()
            .AddErrorDescriber<ErroriIdentityItaliano>();

        // Hash di Identity che riconosce anche le password bcrypt importate dal vecchio portale.
        services.Replace(ServiceDescriptor.Scoped<IPasswordHasher<ApplicationUser>, HasherPassword>());
        // Inviti: 3 giorni (provider predefinito). Recupero password: 20 minuti (TokenRecuperoPassword).
        services.Configure<DataProtectionTokenProviderOptions>(o => o.TokenLifespan = TimeSpan.FromDays(3));
        services.Configure<OpzioniTokenRecuperoPassword>(_ => { });
        // Utente disattivato, permessi cambiati o password cambiata: le sessioni aperte decadono entro 5 minuti.
        services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.FromMinutes(5));

        services.Configure<OpzioniEmail>(configuration.GetSection("Email"));
        services.AddSingleton<IInvioEmail, InvioEmailSmtp>();
        services.AddSingleton<CodaEmail>();
        services.AddHostedService<InvioCodaEmail>();

        services.Configure<OpzioniArchivio>(configuration.GetSection("Archivio"));
        services.AddSingleton<IArchivioDocumenti, ArchivioSuDisco>();

        // Servizi esterni: le chiamate partono dal server, con un tempo massimo e senza seguire redirect
        // (le credenziali non devono finire su un altro indirizzo).
        services.Configure<OpzioniWooCommerce>(configuration.GetSection("WooCommerce"));
        services.AddSingleton<LimitatoreWooCommerce>();
        services.AddHttpClient<IClienteWooCommerce, ClienteWooCommerce>(c => c.Timeout = TimeSpan.FromSeconds(20))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddScoped<ICatalogoProdotti, CatalogoWooCommerce>();
        services.Configure<OpzioniStripe>(configuration.GetSection("Stripe"));
        services.AddHttpClient<IClienteStripe, ClienteStripe>(c => c.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.Configure<OpzioniActiveCampaign>(configuration.GetSection("ActiveCampaign"));
        services.AddHttpClient<IActiveCampaign, ClienteActiveCampaign>(c => c.Timeout = TimeSpan.FromSeconds(20))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });

        // Analisi dei contratti: OpenAI (a pagamento) oppure un servizio compatibile, anche gratuito (sezione "Analisi").
        // Il PDF fino a 20 MB e la lettura del modello possono richiedere minuti, i modelli gratuiti di più.
        services.Configure<OpzioniOpenAI>(configuration.GetSection("OpenAI"));
        services.Configure<OpzioniAnalisi>(configuration.GetSection("Analisi"));
        services.AddHttpClient<AnalisiContrattiOpenAI>(c => c.Timeout = TimeSpan.FromSeconds(120))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddHttpClient<AnalisiContrattiCompatibile>(c => c.Timeout = TimeSpan.FromSeconds(180))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddTransient<IAnalisiContratti>(sp =>
            sp.GetRequiredService<IOptions<OpzioniAnalisi>>().Value.UsaOpenAI(sp.GetRequiredService<IOptions<OpzioniOpenAI>>().Value)
                ? sp.GetRequiredService<AnalisiContrattiOpenAI>()
                : sp.GetRequiredService<AnalisiContrattiCompatibile>());

        services.AddSingleton(TimeProvider.System);
        return services;
    }

    private static bool UsaSqlite(string connectionString) =>
        connectionString.TrimStart().StartsWith("Data Source=", StringComparison.OrdinalIgnoreCase);
}
