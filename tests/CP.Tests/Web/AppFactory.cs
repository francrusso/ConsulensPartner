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

    /// <summary>WooCommerce finto: coupon e clienti in memoria, scritture registrate.</summary>
    public WooFinto Woo { get; } = new();

    /// <summary>Stripe finto: codici promozionali creati, sostituiti e disattivati.</summary>
    public StripeFinto Stripe { get; } = new();

    /// <summary>Catalogo di WooCommerce: vuoto e non disponibile finché un test non lo riempie.</summary>
    public CatalogoFinto Catalogo { get; } = new();

    /// <summary>Analisi dei contratti finta: restituisce <see cref="AnalisiFinta.Risultato"/>.</summary>
    public AnalisiFinta Analisi { get; } = new();

    /// <summary>Collaboratore dei pagamenti mensili (letto la prima volta che serve).</summary>
    public Guid? BeneficiarioMensile { get; set; }

    /// <summary>Motore sospeso (passaggio): ordini e pagamenti dei webhook restano in attesa. Letto la prima volta che serve.</summary>
    public bool MotoreSospeso { get; set; }

    /// <summary>Campagne Revolut senza PHP nostro: codici come coupon nativi di WooCommerce (fase 10). Letto la prima volta che serve.</summary>
    public bool CampagneNative { get; set; }

    /// <summary>"App:UrlPubblico" (l'indirizzo pubblico del portale), se un test lo imposta. Letto la prima volta che serve.</summary>
    public string? UrlPubblico { get; set; }

    public const string SegretoWoo = "segreto-webhook-woo";
    public const string SegretoStripe = "whsec_segreto_di_test";
    /// <summary>Il sito della landing Revolut, l'unico da cui il questionario accetta richieste nei test.</summary>
    public const string OrigineLanding = "https://negozio.test";

    /// <summary>Archivio dei documenti in una cartella temporanea, eliminata alla fine del test.</summary>
    public string CartellaArchivio { get; } = Path.Combine(Path.GetTempPath(), "cp-test-" + Guid.NewGuid().ToString("N"));

    public AppFactory() => _conn.Open();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureLogging(l => l.AddProvider(new RaccoltaErrori(ErroriServer)));
        builder.UseSetting("ConnectionStrings:Default", "Server=non-usato");
        builder.UseSetting("Archivio:Percorso", CartellaArchivio);
        builder.UseSetting("WooCommerce:SegretoWebhook", SegretoWoo);
        builder.UseSetting("Stripe:SegretoWebhook", SegretoStripe);
        builder.UseSetting("Questionario:Origini:0", OrigineLanding);
        builder.UseSetting("Link:Destinazioni:home", "https://negozio.test/");
        builder.UseSetting("Link:Destinazioni:prezzi", "https://negozio.test/prezzi/");
        if (UrlPubblico is not null) builder.UseSetting("App:UrlPubblico", UrlPubblico);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<DbContextOptions<AppDbContext>>();
            services.RemoveAll<IDbContextOptionsConfiguration<AppDbContext>>();
            // Come SQL Server in produzione: strategia con nuovi tentativi, così una transazione aperta fuori dalla
            // strategia di esecuzione fallisce anche qui (SQLite da solo non se ne accorgerebbe).
            services.AddDbContext<AppDbContext>(o => o.UseSqlite(_conn, s => s.ExecutionStrategy(d => new TentativiComeSqlServer(d))));
            services.RemoveAll<CP.Infrastructure.Email.IInvioEmail>();
            services.AddSingleton<CP.Infrastructure.Email.IInvioEmail>(Email);
            // Nessuna chiamata a ActiveCampaign né a WooCommerce durante i test.
            services.RemoveAll<CP.Infrastructure.ActiveCampaign.IActiveCampaign>();
            services.AddSingleton<CP.Infrastructure.ActiveCampaign.IActiveCampaign>(ActiveCampaign);
            services.RemoveAll<CP.Infrastructure.WooCommerce.ICatalogoProdotti>();
            services.AddSingleton<CP.Infrastructure.WooCommerce.ICatalogoProdotti>(Catalogo);
            services.RemoveAll<CP.Infrastructure.WooCommerce.IClienteWooCommerce>();
            services.AddSingleton<CP.Infrastructure.WooCommerce.IClienteWooCommerce>(Woo);
            services.RemoveAll<CP.Infrastructure.Pagamenti.IClienteStripe>();
            services.AddSingleton<CP.Infrastructure.Pagamenti.IClienteStripe>(Stripe);
            services.RemoveAll<CP.Infrastructure.Analisi.IAnalisiContratti>();
            services.AddSingleton<CP.Infrastructure.Analisi.IAnalisiContratti>(Analisi);
            services.PostConfigure<CP.Web.Infrastruttura.OpzioniPagamentiMensili>(o => o.CollaboratoreId ??= BeneficiarioMensile);
            services.PostConfigure<CP.Web.Infrastruttura.OpzioniMotore>(o => o.Sospeso = MotoreSospeso);
            services.PostConfigure<CP.Web.Infrastruttura.OpzioniCampagne>(o => { if (CampagneNative) o.Modalita = CP.Web.Infrastruttura.ModalitaCampagne.Nativa; });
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

/// <summary>
/// Strategia di esecuzione "con nuovi tentativi" come quella di SQL Server (<c>EnableRetryOnFailure</c>), senza ritentare davvero:
/// serve perché EF rifiuti, come in produzione, le transazioni aperte a mano fuori dalla strategia.
/// </summary>
public sealed class TentativiComeSqlServer(Microsoft.EntityFrameworkCore.Storage.ExecutionStrategyDependencies d)
    : Microsoft.EntityFrameworkCore.Storage.ExecutionStrategy(d, maxRetryCount: 1, maxRetryDelay: TimeSpan.Zero)
{
    protected override bool ShouldRetryOn(Exception exception) => false;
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

    /// <summary>Tag assegnati: email e tag.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<(string Email, string Tag)> Tag { get; } = new();

    public Task AggiungiTagAsync(string email, string tag, CancellationToken ct = default)
    {
        if (Errore is not null) throw new CP.Infrastructure.ActiveCampaign.ErroreActiveCampaign(Errore);
        Tag.Enqueue((email, tag));
        return Task.CompletedTask;
    }
}

/// <summary>Catalogo finto: senza voci non è disponibile (le righe delle regole si aggiungono a mano).</summary>
public sealed class CatalogoFinto : CP.Infrastructure.WooCommerce.ICatalogoProdotti
{
    public List<CP.Domain.Catalogo.VoceCatalogo> Voci { get; } = [];
    public bool Disponibile => Voci.Count > 0;
    public Task<IReadOnlyList<CP.Domain.Catalogo.VoceCatalogo>> VociAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<CP.Domain.Catalogo.VoceCatalogo>>(Voci.ToList());
}

/// <summary>WooCommerce in memoria: <see cref="Coupon"/> per gli elenchi, <see cref="Risorse"/> per le letture, scritture registrate.</summary>
public sealed class WooFinto : CP.Infrastructure.WooCommerce.IClienteWooCommerce
{
    private int _prossimoId = 500;
    public bool Configurato { get; set; } = true;
    /// <summary>Con un valore, ogni scrittura fallisce con questo messaggio.</summary>
    public string? Errore { get; set; }
    public List<System.Text.Json.JsonElement> Coupon { get; } = [];
    public List<System.Text.Json.JsonElement> Ordini { get; } = [];
    public List<System.Text.Json.JsonElement> Webhook { get; } = [];
    /// <summary>Abbonamenti di WooCommerce Subscriptions per gli elenchi (<c>subscriptions?parent=…</c>).</summary>
    public List<System.Text.Json.JsonElement> Abbonamenti { get; } = [];
    /// <summary>Percorsi letti con <see cref="LeggiAsync"/>.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> Letture { get; } = new();
    /// <summary>Percorsi letti con <see cref="TuttiAsync"/> (per controllare i filtri della sincronizzazione).</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> Elenchi { get; } = new();
    public Dictionary<string, System.Text.Json.JsonElement> Risorse { get; } = [];
    public System.Collections.Concurrent.ConcurrentQueue<(string Metodo, string Percorso, string Corpo)> Scritture { get; } = new();
    public System.Collections.Concurrent.ConcurrentQueue<string> Eliminati { get; } = new();
    /// <summary>Risposte preparate per le scritture, per percorso (es. <c>consulens-campaigns/batches</c>).</summary>
    public Dictionary<string, System.Text.Json.JsonElement> Risposte { get; } = [];
    /// <summary>Errori preparati per le scritture, per percorso: stato HTTP e corpo.</summary>
    public Dictionary<string, (System.Net.HttpStatusCode Stato, string Corpo)> ErroriScrittura { get; } = [];

    public Task<System.Text.Json.JsonElement> LeggiAsync(string percorso, CancellationToken ct = default)
    {
        Letture.Enqueue(percorso);
        return Risorse.TryGetValue(percorso, out var r) ? Task.FromResult(r)
            : throw new CP.Infrastructure.WooCommerce.ErroreWooCommerce($"WooCommerce 404: {percorso}", System.Net.HttpStatusCode.NotFound);
    }

    public Task<List<System.Text.Json.JsonElement>> TuttiAsync(string percorso, CancellationToken ct = default)
    {
        Elenchi.Enqueue(percorso);
        return Task.FromResult(percorso.StartsWith("coupons", StringComparison.Ordinal) ? Coupon.ToList()
            : percorso.StartsWith("orders", StringComparison.Ordinal) ? Ordini.ToList()
            : percorso.StartsWith("webhooks", StringComparison.Ordinal) ? Webhook.ToList()
            : percorso.StartsWith("subscriptions?parent=", StringComparison.Ordinal)
                ? Abbonamenti.Where(a => a.GetProperty("parent_id").ToString() == percorso["subscriptions?parent=".Length..].Split('&')[0]).ToList()
            : []);
    }

    public Task<int> ContaAsync(string percorso, CancellationToken ct = default) => Task.FromResult(Coupon.Count);

    public Task<System.Text.Json.JsonElement> ScriviAsync(HttpMethod metodo, string percorso, object corpo, CancellationToken ct = default)
    {
        if (Errore is not null) throw new CP.Infrastructure.WooCommerce.ErroreWooCommerce(Errore);
        var json = System.Text.Json.JsonSerializer.Serialize(corpo, System.Text.Json.JsonSerializerOptions.Web);
        Scritture.Enqueue((metodo.Method, percorso, json));
        if (ErroriScrittura.TryGetValue(percorso, out var errore))
            throw new CP.Infrastructure.WooCommerce.ErroreWooCommerce($"WooCommerce {(int)errore.Stato}: {errore.Corpo}", errore.Stato) { Dettaglio = errore.Corpo };
        if (Risposte.TryGetValue(percorso, out var preparata)) return Task.FromResult(preparata);
        if (percorso == "coupons/batch")
        {
            // Come WooCommerce: per ogni elemento creato o aggiornato la risorsa salvata, con il suo id.
            var batch = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
            var esito = new System.Text.Json.Nodes.JsonObject();
            foreach (var parte in new[] { "create", "update" })
            {
                var elenco = new System.Text.Json.Nodes.JsonArray();
                foreach (var e in batch[parte]?.AsArray() ?? [])
                {
                    var r = e!.DeepClone().AsObject();
                    if (parte == "create") r["id"] = ++_prossimoId;
                    elenco.Add(r);
                }
                esito[parte] = elenco;
            }
            return Task.FromResult(System.Text.Json.JsonSerializer.SerializeToElement(esito));
        }
        // La risposta è il corpo inviato con l'id della risorsa (come WooCommerce, che restituisce la risorsa salvata).
        var parti = percorso.Split('/');
        var risposta = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        risposta["id"] = parti.Length > 1 && long.TryParse(parti[1], out var n) ? n : ++_prossimoId;
        risposta["usage_count"] = 0;
        return Task.FromResult(System.Text.Json.JsonSerializer.SerializeToElement(risposta));
    }

    public Task EliminaAsync(string percorso, CancellationToken ct = default)
    {
        if (Errore is not null) throw new CP.Infrastructure.WooCommerce.ErroreWooCommerce(Errore);
        Eliminati.Enqueue(percorso);
        return Task.CompletedTask;
    }
}

/// <summary>Stripe in memoria: registra creazioni, sostituzioni e disattivazioni dei codici promozionali.</summary>
public sealed class StripeFinto : CP.Infrastructure.Pagamenti.IClienteStripe
{
    private int _n;
    public bool Configurato { get; set; } = true;
    public string? Errore { get; set; }
    public List<global::Stripe.PromotionCode> Codici { get; } = [];
    public System.Collections.Concurrent.ConcurrentQueue<CP.Infrastructure.Pagamenti.PromozioneStripe> Create { get; } = new();
    public System.Collections.Concurrent.ConcurrentQueue<string> Sostituiti { get; } = new();
    public System.Collections.Concurrent.ConcurrentQueue<string> Disattivati { get; } = new();

    public Task<IReadOnlyList<global::Stripe.PromotionCode>> CodiciPromozionaliAttiviAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<global::Stripe.PromotionCode>>(Codici.ToList());

    public Task<CP.Infrastructure.Pagamenti.EsitoPromozione> CreaPromozioneAsync(CP.Infrastructure.Pagamenti.PromozioneStripe p, CancellationToken ct = default)
    {
        if (Errore is not null) throw new CP.Infrastructure.Pagamenti.ErroreStripe(Errore);
        Create.Enqueue(p);
        var n = Interlocked.Increment(ref _n);
        return Task.FromResult(new CP.Infrastructure.Pagamenti.EsitoPromozione($"coupon_{n}", $"promo_{n}",
            new global::Stripe.PromotionCode { Id = $"promo_{n}", Code = p.Codice, Active = true }));
    }

    public Task<CP.Infrastructure.Pagamenti.EsitoPromozione> SostituisciPromozioneAsync(string idCodiceVecchio, CP.Infrastructure.Pagamenti.PromozioneStripe p, CancellationToken ct = default)
    {
        Sostituiti.Enqueue(idCodiceVecchio);
        return CreaPromozioneAsync(p, ct);
    }

    public Task DisattivaPromozioneAsync(string idCodicePromozionale, CancellationToken ct = default)
    {
        if (Errore is not null) throw new CP.Infrastructure.Pagamenti.ErroreStripe(Errore);
        Disattivati.Enqueue(idCodicePromozionale);
        return Task.CompletedTask;
    }

    public Task<string> RiepilogoAsync(CancellationToken ct = default) => Task.FromResult("codici promozionali attivi presenti; valute del saldo: EUR");

    /// <summary>Oggetti di Stripe nel JSON delle API, per id (sessioni, abbonamenti, fatture).</summary>
    public Dictionary<string, System.Text.Json.JsonElement> Oggetti { get; } = [];

    private Task<System.Text.Json.JsonElement> Oggetto(string id) =>
        Oggetti.TryGetValue(id, out var o) ? Task.FromResult(o) : throw new CP.Infrastructure.Pagamenti.ErroreStripe($"Stripe: {id} non trovato");

    public Task<System.Text.Json.JsonElement> SessioneAsync(string id, CancellationToken ct = default) => Oggetto(id);
    public Task<System.Text.Json.JsonElement> AbbonamentoAsync(string id, CancellationToken ct = default) => Oggetto(id);
    public Task<System.Text.Json.JsonElement> FatturaAsync(string id, CancellationToken ct = default) => Oggetto(id);
    public Task<List<System.Text.Json.JsonElement>> SessioniAsync(DateTime? dal, CancellationToken ct = default) =>
        Task.FromResult(Oggetti.Where(o => o.Key.StartsWith("cs_", StringComparison.Ordinal)).Select(o => o.Value).ToList());
    public Task<List<System.Text.Json.JsonElement>> FattureRinnovoAsync(DateTime? dal, CancellationToken ct = default) =>
        Task.FromResult(Oggetti.Where(o => o.Key.StartsWith("in_", StringComparison.Ordinal)).Select(o => o.Value).ToList());
}

/// <summary>Analisi dei contratti finta: restituisce <see cref="Risultato"/> e ricorda il file ricevuto.</summary>
public sealed class AnalisiFinta : CP.Infrastructure.Analisi.IAnalisiContratti
{
    public bool Configurata { get; set; } = true;
    public string Fornitore => "Analisi di prova";
    public CP.Infrastructure.Analisi.AnalisiContratto Risultato { get; set; } = new(false, [], []);
    public string? UltimoFile { get; private set; }

    public Task<CP.Infrastructure.Analisi.AnalisiContratto> AnalizzaAsync(byte[] pdf, string nomeFile, CancellationToken ct = default)
    {
        UltimoFile = nomeFile;
        return Task.FromResult(Risultato);
    }
}
