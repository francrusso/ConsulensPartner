using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using CP.Domain.Accessi;
using CP.Infrastructure;
using CP.Infrastructure.Identity;
using CP.Infrastructure.Persistence;
using CP.Web.Importazione;
using CP.Web.Infrastruttura;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.Extensions.WebEncoders;

// I comandi del passaggio dal vecchio portale (importa, confronta-motore, ricalcola-in-attesa) usano i servizi dell'app
// ma non avviano il sito: i loro argomenti non vanno alla configurazione.
var comando = ComandiPassaggio.Riconosce(args);
var builder = WebApplication.CreateBuilder(comando ? [] : args);

// Contratti firmati e materiali su disco, fuori da wwwroot (mai serviti come file statici). Sovrascrivibile con "Archivio:Percorso".
if (string.IsNullOrWhiteSpace(builder.Configuration["Archivio:Percorso"]))
    builder.Configuration["Archivio:Percorso"] = Path.Combine(builder.Environment.ContentRootPath, "App_Data", "archivio");

builder.Services.AddInfrastructure(builder.Configuration);
// Chiavi di cookie e link di invito nel database: un riavvio del server non fa uscire nessuno.
// Nei test restano in memoria: il database del test nasce dopo l'avvio dell'app.
if (!builder.Environment.IsEnvironment("Testing"))
    builder.Services.AddDataProtection().SetApplicationName("ConsulensPartner").PersistKeysToDbContext<AppDbContext>();
builder.Services.ConfigureApplicationCookie(o =>
{
    o.LoginPath = "/Account/Login";
    o.LogoutPath = "/Account/Logout";
    o.AccessDeniedPath = "/Account/AccessoNegato";
    o.Cookie.Name = "cp.auth";
    o.Cookie.HttpOnly = true;
    o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    o.Cookie.SameSite = SameSiteMode.Lax;
    // 12 ore, rinnovate mentre si lavora; con "Ricorda accesso" la durata è di 30 giorni (AccountController.Login).
    o.ExpireTimeSpan = TimeSpan.FromHours(12);
    o.SlidingExpiration = true;
});

// Politiche dei controller. Il super amministratore ha anche il ruolo Staff e passa ogni politica di permesso;
// le pagine solo sue (utenti dello staff, registro attività) usano [Authorize(Roles = Ruoli.Amministratore)].
var autorizzazioni = builder.Services.AddAuthorizationBuilder()
    .AddPolicy(Policy.SoloStaff, p => p.RequireRole(Ruoli.Staff))
    .AddPolicy(Policy.SoloPartner, p => p.RequireRole(Ruoli.Partner));
foreach (var permesso in PermessiStaff.Tutti)
    autorizzazioni.AddPolicy(Policy.Di(permesso), p => p.RequireAssertion(c =>
        c.User.IsInRole(Ruoli.Amministratore)
        || (c.User.IsInRole(Ruoli.Staff) && c.User.HasClaim(ClaimsPersonalizzati.Permesso, permesso.ToString()))));

// Lettere accentate scritte così come sono nell'HTML (senza &#xE0; ecc.).
builder.Services.Configure<WebEncoderOptions>(o => o.TextEncoderSettings = new TextEncoderSettings(UnicodeRanges.All));

builder.Services.AddHttpContextAccessor();
builder.Services.AddMemoryCache(o => o.SizeLimit = 5000);
builder.Services.AddLimitiRichieste();
// Il questionario Revolut è chiamato dalla landing del negozio: solo da quelle origini (decisione 8).
builder.Services.AddCors(o => o.AddPolicy(CP.Web.Controllers.Questionario.Cors, p => p
    .WithOrigins(CP.Web.Controllers.Questionario.Origini(builder.Configuration)).WithMethods("POST").WithHeaders("Content-Type")));
builder.Services.AddScoped<UtenteCorrente>();
builder.Services.AddScoped<RegistroAttivita>();
builder.Services.AddScoped<ServizioAccessi>();
builder.Services.AddScoped<ServizioCollaboratori>();
builder.Services.AddScoped<ServizioRegole>();
builder.Services.AddScoped<ServizioContratti>();
builder.Services.AddScoped<ServizioMateriali>();
builder.Services.AddScoped<ServizioSegnalazioni>();
builder.Services.AddSingleton<CodaSegnalazioni>();
builder.Services.AddScoped<ServizioCoupon>();
builder.Services.AddScoped<SincronizzazioneIntegrazioni>();
builder.Services.AddSingleton<BloccoSincronizzazione>();
builder.Services.AddSingleton<CodaWebhook>();
builder.Services.Configure<OpzioniMotore>(builder.Configuration.GetSection("Motore"));
builder.Services.Configure<OpzioniPagamentiMensili>(builder.Configuration.GetSection("PagamentiMensili"));
builder.Services.AddScoped<AbbonamentiWoo>();
builder.Services.Configure<OpzioniLink>(builder.Configuration.GetSection("Link"));
builder.Services.AddScoped<LinkTracciamento>();
builder.Services.AddScoped<ServizioVendite>();
builder.Services.AddScoped<ServizioCommissioni>();
builder.Services.AddScoped<ServizioAttribuzioni>();
builder.Services.Configure<OpzioniCampagne>(builder.Configuration.GetSection("Campagne"));
builder.Services.AddScoped<CampagneNative>();
builder.Services.AddScoped<TagClientiRevolut>();
builder.Services.AddScoped<FiltroWebhookWoo>();
builder.Services.AddScoped<WebhookWooCommerce>();
builder.Services.AddScoped<ServizioCampagne>();
builder.Services.AddScoped<ServizioPortalePartner>();
builder.Services.AddScoped<ImportazioneVecchioPortale>();
// Servizi in background. Nei test d'integrazione si lanciano a mano (il database lo prepara il test).
if (!builder.Environment.IsEnvironment("Testing"))
{
    builder.Services.AddHostedService<InvioSegnalazioni>();
    builder.Services.AddHostedService<RinnoviContratti>();
    builder.Services.AddHostedService<ElaborazioneWebhook>();
    builder.Services.AddHostedService<PagamentiMensiliAutomatici>();
    builder.Services.AddHostedService<TagRevolutInAttesa>();
}
else
{
    builder.Services.AddSingleton<InvioSegnalazioni>();
    builder.Services.AddSingleton<ElaborazioneWebhook>();
}

// Upload fino a 25 MB (materiali) più il resto del form.
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o => o.MultipartBodyLengthLimit = 27 * 1024 * 1024);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 28 * 1024 * 1024);

builder.Services.AddControllersWithViews(o =>
{
    // Tutto richiede login, salvo le azioni marcate [AllowAnonymous].
    o.Filters.Add(new AuthorizeFilter(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build()));
});

var app = builder.Build();

var italiano = new CultureInfo("it-IT");
app.UseRequestLocalization(new RequestLocalizationOptions
{
    DefaultRequestCulture = new RequestCulture(italiano),
    SupportedCultures = [italiano],
    SupportedUICultures = [italiano],
});

// In sviluppo lo schema si prepara all'avvio; altrove solo con "Database:ApplicaMigrazioni" = true.
// L'ambiente "Testing" prepara il database da sé.
if (!app.Environment.IsEnvironment("Testing"))
    await DatabaseInitializer.InizializzaAsync(app.Services, applicaMigrazioni:
        app.Environment.IsDevelopment() || app.Configuration.GetValue<bool>("Database:ApplicaMigrazioni"));

if (comando)
{
    Environment.ExitCode = await ComandiPassaggio.EseguiAsync(app.Services, args);
    return;
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
    app.UseHttpsRedirection();
}

app.UseIntestazioniSicurezza();
app.UseRouting();
app.UseCors();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapStaticAssets();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}")
    .WithStaticAssets();

app.Run();

public partial class Program; // per WebApplicationFactory nei test
