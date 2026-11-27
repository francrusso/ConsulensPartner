using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using CP.Domain.Accessi;
using CP.Infrastructure.Identity;
using CP.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CP.Tests.Web;

/// <summary>L'app web completa, in memoria, su SQLite: nessun server di database, nessuna email vera.</summary>
public sealed class AppFactory : WebApplicationFactory<Program>
{
    public const string PasswordTest = "Password-di-test-1!";
    private readonly SqliteConnection _conn = new("DataSource=:memory:");

    /// <summary>Errori registrati dal server durante il test (utile per capire un 500).</summary>
    public List<string> ErroriServer { get; } = [];

    /// <summary>Email al posto dell'SMTP: come senza server finché un test non imposta <see cref="EmailFinte.Configurato"/>.</summary>
    public EmailFinte Email { get; } = new();

    /// <summary>ActiveCampaign finto: registra i contatti, o fallisce con <see cref="ActiveCampaignFinto.Errore"/>.</summary>
    public ActiveCampaignFinto ActiveCampaign { get; } = new();

    /// <summary>Archivio dei documenti in una cartella temporanea, eliminata alla fine del test.</summary>
    public string CartellaArchivio { get; } = Path.Combine(Path.GetTempPath(), "cp-test-" + Guid.NewGuid().ToString("N"));

    public AppFactory() => _conn.Open();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureLogging(l => l.AddProvider(new RaccoltaErrori(ErroriServer)));
        builder.UseSetting("ConnectionStrings:Default", "Server=non-usato");
        builder.UseSetting("Archivio:Percorso", CartellaArchivio);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<DbContextOptions<AppDbContext>>();
            services.RemoveAll<IDbContextOptionsConfiguration<AppDbContext>>();
            services.AddDbContext<AppDbContext>(o => o.UseSqlite(_conn));
            services.RemoveAll<CP.Infrastructure.Email.IInvioEmail>();
            services.AddSingleton<CP.Infrastructure.Email.IInvioEmail>(Email);
            // Nessuna chiamata a ActiveCampaign né a WooCommerce durante i test.
            services.RemoveAll<CP.Infrastructure.ActiveCampaign.IActiveCampaign>();
            services.AddSingleton<CP.Infrastructure.ActiveCampaign.IActiveCampaign>(ActiveCampaign);
            services.RemoveAll<CP.Infrastructure.WooCommerce.ICatalogoProdotti>();
            services.AddSingleton<CP.Infrastructure.WooCommerce.ICatalogoProdotti, CatalogoFinto>();
        });
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        var host = base.CreateHost(builder);
        using var scope = host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();
        DatabaseInitializer.InizializzaAsync(host.Services, applicaMigrazioni: false).GetAwaiter().GetResult();
        return host;
    }

    /// <summary>Super amministratore con password <see cref="PasswordTest"/> (ruoli Amministratore e Staff).</summary>
    public Task<ApplicationUser> CreaAmministratore(string email) => CreaUtente(email, [Ruoli.Amministratore, Ruoli.Staff]);

    /// <summary>Utente dello staff con i permessi indicati e password <see cref="PasswordTest"/>.</summary>
    public Task<ApplicationUser> CreaStaff(string email, params PermessoStaff[] permessi) =>
        CreaUtente(email, [Ruoli.Staff], permessi.Select(p => new Claim(ClaimsPersonalizzati.Permesso, p.ToString())));

    public async Task<ApplicationUser> CreaUtente(string email, string[] ruoli, IEnumerable<Claim>? claims = null,
        string? passwordHash = null)
    {
        using var scope = Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var u = new ApplicationUser { UserName = email, Email = email, EmailConfirmed = true, Nome = "Test " + string.Join(" ", ruoli) };
        IdentityResult r;
        if (passwordHash is null) r = await users.CreateAsync(u, PasswordTest);
        else
        {
            u.PasswordHash = passwordHash; // come un utente importato dal vecchio portale
            r = await users.CreateAsync(u);
        }
        Assert.True(r.Succeeded, string.Join("; ", r.Errors.Select(e => e.Description)));
        await users.AddToRolesAsync(u, ruoli);
        if (claims is not null) await users.AddClaimsAsync(u, claims);
        return u;
    }

    public async Task<T> ConDb<T>(Func<AppDbContext, Task<T>> f)
    {
        using var scope = Services.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    /// <summary>Accesso al portale partner per un collaboratore, con password <see cref="PasswordTest"/>.</summary>
    public Task<ApplicationUser> CreaPartner(string email, Guid collaboratoreId) =>
        ConUtente(email, [Ruoli.Partner], u => u.CollaboratoreId = collaboratoreId);

    private async Task<ApplicationUser> ConUtente(string email, string[] ruoli, Action<ApplicationUser> completa)
    {
        using var scope = Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var u = new ApplicationUser { UserName = email, Email = email, EmailConfirmed = true, Nome = "Partner di prova" };
        completa(u);
        var r = await users.CreateAsync(u, PasswordTest);
        Assert.True(r.Succeeded, string.Join("; ", r.Errors.Select(e => e.Description)));
        await users.AddToRolesAsync(u, ruoli);
        return u;
    }

    public async Task<T> ConServizio<TServizio, T>(Func<TServizio, Task<T>> f) where TServizio : notnull
    {
        using var scope = Services.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<TServizio>());
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            _conn.Dispose();
            if (Directory.Exists(CartellaArchivio)) Directory.Delete(CartellaArchivio, recursive: true);
        }
    }
}

internal sealed class RaccoltaErrori(List<string> errori) : ILoggerProvider, ILogger
{
    public ILogger CreateLogger(string categoria) => this;
    public void Dispose() { }
    public IDisposable? BeginScope<T>(T state) where T : notnull => null;
    public bool IsEnabled(LogLevel livello) => livello >= LogLevel.Error;
    public void Log<T>(LogLevel livello, EventId id, T state, Exception? ex, Func<T, Exception?, string> formatta)
    {
        if (!IsEnabled(livello)) return;
        lock (errori) errori.Add($"{formatta(state, ex)} {ex}");
    }
}

internal static partial class HttpTestExtensions
{
    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"")]
    private static partial Regex Token();

    public static async Task<string> TokenDa(this HttpClient client, string url)
    {
        var html = await client.GetStringAsync(url);
        return Token().Match(html).Groups[1].Value;
    }

    /// <summary>Invia un form come farebbe il browser (token antiforgery incluso).</summary>
    public static async Task<HttpResponseMessage> InviaForm(this HttpClient client, string paginaForm, string azione,
        Dictionary<string, string> campi)
    {
        campi["__RequestVerificationToken"] = await client.TokenDa(paginaForm);
        return await client.PostAsync(azione, new FormUrlEncodedContent(campi));
    }

    /// <summary>Invia un form con campi ripetuti (es. più caselle "Permessi").</summary>
    public static async Task<HttpResponseMessage> InviaFormMultiplo(this HttpClient client, string paginaForm, string azione,
        List<KeyValuePair<string, string>> campi)
    {
        campi.Add(new("__RequestVerificationToken", await client.TokenDa(paginaForm)));
        return await client.PostAsync(azione, new FormUrlEncodedContent(campi));
    }

    /// <summary>Invia un form con un file (multipart), token antiforgery incluso.</summary>
    public static async Task<HttpResponseMessage> InviaFormConFile(this HttpClient client, string paginaForm, string azione,
        List<KeyValuePair<string, string>> campi, string campoFile, string nomeFile, byte[] contenuto)
    {
        using var form = new MultipartFormDataContent();
        foreach (var (k, v) in campi) form.Add(new StringContent(v), k);
        form.Add(new StringContent(await client.TokenDa(paginaForm)), "__RequestVerificationToken");
        form.Add(new ByteArrayContent(contenuto), campoFile, nomeFile);
        return await client.PostAsync(azione, form);
    }

    public static Task<HttpResponseMessage> Login(this HttpClient client, string email, string password, bool ricordami = false) =>
        client.InviaForm("/Account/Login", "/Account/Login",
            new() { ["Email"] = email, ["Password"] = password, ["Ricordami"] = ricordami ? "true" : "false" });

    public static async Task Accedi(this HttpClient client, string email, string password = AppFactory.PasswordTest)
    {
        var r = await client.Login(email, password);
        // Login riuscito = redirect alla panoramica (seguito o no, a seconda del client).
        if (r.StatusCode == HttpStatusCode.Redirect) return;
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.DoesNotContain("Email o password non corretti", await r.Content.ReadAsStringAsync());
    }

    public static async Task<string> Testo(this HttpResponseMessage r) => WebUtility.HtmlDecode(await r.Content.ReadAsStringAsync());
}

/// <summary>Invio email finto: raccoglie i messaggi invece di spedirli.</summary>
public sealed class EmailFinte : CP.Infrastructure.Email.IInvioEmail
{
    public bool Configurato { get; set; }
    public System.Collections.Concurrent.ConcurrentQueue<(string A, string Oggetto, string Html)> Inviate { get; } = new();

    public Task<bool> InviaAsync(string destinatario, string oggetto, string html, CancellationToken ct = default)
    {
        if (!Configurato) return Task.FromResult(false);
        Inviate.Enqueue((destinatario, oggetto, html));
        return Task.FromResult(true);
    }

    /// <summary>L'ultima email arrivata con questo oggetto.</summary>
    public (string A, string Oggetto, string Html) Ultima(string oggetto) =>
        Inviate.LastOrDefault(m => m.Oggetto == oggetto) is { A: not null } m
            ? m : throw new InvalidOperationException($"Nessuna email \"{oggetto}\". Arrivate: {string.Join(" | ", Inviate.Select(x => x.Oggetto))}");
}

/// <summary>ActiveCampaign finto: raccoglie i contatti inviati; con <see cref="Errore"/> impostato fallisce con quel messaggio.</summary>
public sealed class ActiveCampaignFinto : CP.Infrastructure.ActiveCampaign.IActiveCampaign
{
    public bool Configurato => true;
    public string? Errore { get; set; }
    public System.Collections.Concurrent.ConcurrentQueue<CP.Infrastructure.ActiveCampaign.ContattoActiveCampaign> Inviati { get; } = new();

    public Task<CP.Infrastructure.ActiveCampaign.EsitoActiveCampaign> InviaLeadAsync(CP.Infrastructure.ActiveCampaign.ContattoActiveCampaign contatto, CancellationToken ct = default)
    {
        if (Errore is not null) throw new CP.Infrastructure.ActiveCampaign.ErroreActiveCampaign(Errore);
        Inviati.Enqueue(contatto);
        return Task.FromResult(new CP.Infrastructure.ActiveCampaign.EsitoActiveCampaign("10", "5"));
    }
}

/// <summary>WooCommerce non configurato: le righe delle regole si aggiungono a mano.</summary>
internal sealed class CatalogoFinto : CP.Infrastructure.WooCommerce.ICatalogoProdotti
{
    public bool Disponibile => false;
    public Task<IReadOnlyList<CP.Domain.Catalogo.VoceCatalogo>> VociAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<CP.Domain.Catalogo.VoceCatalogo>>([]);
}
