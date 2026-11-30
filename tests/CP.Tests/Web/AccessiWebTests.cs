using System.Net;
using System.Text.RegularExpressions;
using CP.Domain.Accessi;
using CP.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CP.Tests.Web;

/// <summary>Login, inviti, recupero password, email di accesso e utenti dello staff.</summary>
public sealed partial class AccessiWebTests : IDisposable
{
    private const string NuovaPassword = "Nuova-Password-2026!";
    private readonly AppFactory _app = new();

    public void Dispose() => _app.Dispose();

    [GeneratedRegex("id=\"linkInvito\" value=\"([^\"]+)\"")]
    private static partial Regex LinkAschermo();

    [GeneratedRegex("href=\"(http[^\"]+)\"")]
    private static partial Regex LinkEmail();

    private static string Percorso(string url) => new Uri(WebUtility.HtmlDecode(url)).PathAndQuery;

    private static string LinkMostrato(string html)
    {
        var m = LinkAschermo().Match(html);
        Assert.True(m.Success, "Link non mostrato a schermo");
        return Percorso(m.Groups[1].Value);
    }

    private async Task<HttpClient> Amministratore(string email = "admin@test.it")
    {
        await _app.CreaAmministratore(email);
        var c = _app.CreateClient();
        await c.Accedi(email);
        return c;
    }

    /// <summary>Apre il link e sceglie la password: restituisce il client già autenticato e la pagina finale.</summary>
    private async Task<(HttpClient Client, HttpResponseMessage Risposta)> ScegliPassword(string link, string password = NuovaPassword)
    {
        var c = _app.CreateClient();
        var pagina = WebUtility.HtmlDecode(await c.GetStringAsync(link));
        var r = await c.InviaForm(link, "/Account/ImpostaPassword", new()
        {
            ["Uid"] = Regex.Match(pagina, "name=\"Uid\" value=\"([^\"]+)\"").Groups[1].Value,
            ["Token"] = Regex.Match(pagina, "name=\"Token\" value=\"([^\"]+)\"").Groups[1].Value,
            ["Password"] = password, ["Conferma"] = password,
        });
        return (c, r);
    }

    [Fact]
    public async Task Senza_login_si_va_alla_pagina_di_accesso()
    {
        var c = _app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var r = await c.GetAsync("/Utenti");
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.StartsWith("/Account/Login", r.Headers.Location!.PathAndQuery);
    }

    [Fact]
    public async Task Ogni_risposta_ha_le_intestazioni_di_sicurezza()
    {
        var r = await _app.CreateClient().GetAsync("/Account/Login");
        Assert.Equal("DENY", r.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("frame-ancestors 'none'", r.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Fact]
    public async Task Amministratore_invita_staff_che_attiva_l_accesso_e_vede_solo_i_suoi_permessi()
    {
        var admin = await Amministratore();
        var r = await admin.InviaFormMultiplo("/Utenti/Nuovo", "/Utenti/Nuovo", new List<KeyValuePair<string, string>>
        {
            new("Nome", "Anna Bianchi"), new("Email", "anna@test.it"), new("Funzione", nameof(FunzioneStaff.Contabilita)),
            new("Permessi", nameof(PermessoStaff.Commissioni)), new("Permessi", nameof(PermessoStaff.Contratti)),
        });
        var html = await r.Testo();
        Assert.Contains("Accesso creato per anna@test.it", html);
        Assert.Contains("Invito in attesa", html);

        var (anna, finale) = await ScegliPassword(LinkMostrato(html));
        var panoramica = await finale.Testo();
        Assert.Contains("il tuo accesso è attivo", panoramica);
        Assert.Contains(PermessoStaff.Commissioni.Nome(), panoramica);
        Assert.Contains(PermessoStaff.Contratti.Nome(), panoramica);
        Assert.DoesNotContain(PermessoStaff.Coupon.Nome(), panoramica);

        // Gli utenti dello staff e il registro sono solo del super amministratore.
        var utenti = await anna.GetAsync("/Utenti");
        Assert.Contains("/Account/AccessoNegato", utenti.RequestMessage!.RequestUri!.PathAndQuery);

        // Il link dell'invito non vale una seconda volta.
        var dinuovo = await _app.CreateClient().GetStringAsync(LinkMostrato(html));
        Assert.Contains("Link non valido", dinuovo);
    }

    [Fact]
    public async Task L_invito_e_le_modifiche_finiscono_nel_registro_attivita()
    {
        var admin = await Amministratore();
        await admin.InviaFormMultiplo("/Utenti/Nuovo", "/Utenti/Nuovo", new List<KeyValuePair<string, string>>
        {
            new("Nome", "Luca Verdi"), new("Email", "luca@test.it"), new("Permessi", nameof(PermessoStaff.Lead)),
        });
        var luca = await _app.ConDb(db => db.Users.SingleAsync(u => u.Email == "luca@test.it"));
        await admin.InviaFormMultiplo($"/Utenti/Modifica/{luca.Id}", $"/Utenti/Modifica/{luca.Id}", new List<KeyValuePair<string, string>>
        {
            new("Nome", "Luca Verdi"), new("Permessi", nameof(PermessoStaff.Coupon)),
        });

        var voci = await _app.ConDb(db => db.Registro.Where(v => v.OggettoId == luca.Id).OrderBy(v => v.Data).ToListAsync());
        Assert.Equal(["utente.invitato", "utente.modificato"], voci.Select(v => v.Azione));
        Assert.Contains("\"Lead\"", voci[1].Prima);
        Assert.Contains("\"Coupon\"", voci[1].Dopo);
        Assert.All(voci, v => Assert.Equal("admin@test.it", v.AutoreEmail));

        var pagina = await (await admin.GetAsync("/Registro")).Testo();
        Assert.Contains("Utente modificato", pagina);
    }

    [Fact]
    public async Task Il_super_amministratore_non_puo_togliersi_il_ruolo_ne_disattivarsi()
    {
        var admin = await Amministratore();
        var io = await _app.ConDb(db => db.Users.SingleAsync(u => u.Email == "admin@test.it"));

        // Anche forzando il form senza la casella, resta super amministratore.
        var r = await admin.InviaFormMultiplo($"/Utenti/Modifica/{io.Id}", $"/Utenti/Modifica/{io.Id}", new List<KeyValuePair<string, string>>
        {
            new("Nome", "Admin"),
        });
        Assert.Contains("Non puoi togliere a te stesso il ruolo di super amministratore", await r.Testo());

        r = await admin.InviaForm("/Utenti", $"/Utenti/CambiaStato/{io.Id}", new Dictionary<string, string>());
        Assert.Contains("Non puoi disattivare il tuo stesso accesso", await r.Testo());
        Assert.True((await _app.ConDb(db => db.Users.SingleAsync(u => u.Id == io.Id))).Attivo);
    }

    [Fact]
    public async Task Utente_disattivato_non_entra_piu()
    {
        var admin = await Amministratore();
        var anna = await _app.CreaStaff("anna@test.it", PermessoStaff.Lead);
        await admin.InviaForm("/Utenti", $"/Utenti/CambiaStato/{anna.Id}", new Dictionary<string, string>());

        var r = await _app.CreateClient().Login("anna@test.it", AppFactory.PasswordTest);
        Assert.Contains("Il tuo accesso è disattivato", await r.Testo());
        // Con la password sbagliata il messaggio non rivela che l'account esiste.
        r = await _app.CreateClient().Login("anna@test.it", "Sbagliata-123!");
        Assert.Contains("Email o password non corretti", await r.Testo());
    }

    [Fact]
    public async Task Dopo_cinque_password_sbagliate_l_accesso_si_blocca()
    {
        await _app.CreaStaff("anna@test.it");
        var c = _app.CreateClient();
        for (var i = 0; i < 5; i++) await c.Login("anna@test.it", "Sbagliata-123!");
        var r = await c.Login("anna@test.it", AppFactory.PasswordTest);
        Assert.Contains("accesso bloccato per 15 minuti", await r.Testo());
    }

    [Fact]
    public async Task Ricorda_accesso_tiene_il_cookie_trenta_giorni()
    {
        await _app.CreaStaff("anna@test.it");
        var c = _app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var senza = await c.Login("anna@test.it", AppFactory.PasswordTest);
        Assert.DoesNotContain(CookieAccesso(senza), x => x.Contains("expires=", StringComparison.OrdinalIgnoreCase));

        var con = await _app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false })
            .Login("anna@test.it", AppFactory.PasswordTest, ricordami: true);
        var scadenza = Regex.Match(CookieAccesso(con).Single(), "expires=([^;]+)", RegexOptions.IgnoreCase).Groups[1].Value;
        var giorni = (DateTimeOffset.Parse(scadenza) - DateTimeOffset.UtcNow).TotalDays;
        Assert.InRange(giorni, 29, 30.1);
    }

    private static List<string> CookieAccesso(HttpResponseMessage r)
    {
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        return r.Headers.GetValues("Set-Cookie").Where(x => x.StartsWith("cp.auth=", StringComparison.Ordinal)).ToList() is { Count: > 0 } l
            ? l : throw new InvalidOperationException("Cookie di accesso assente");
    }

    [Fact]
    public async Task Password_dimenticata_manda_un_link_di_venti_minuti_che_vale_una_volta()
    {
        _app.Email.Configurato = true;
        await _app.CreaStaff("anna@test.it");
        var c = _app.CreateClient();
        var r = await c.InviaForm("/Account/PasswordDimenticata", "/Account/PasswordDimenticata", new() { ["Email"] = "anna@test.it" });
        Assert.Contains("riceverai a breve", await r.Testo());

        var email = _app.Email.Ultima("Reimposta la password di Consulens Partner");
        Assert.Equal("anna@test.it", email.A);
        Assert.Contains("valido 20 minuti", email.Html);
        var link = Percorso(LinkEmail().Match(email.Html).Groups[1].Value);

        var (_, finale) = await ScegliPassword(link);
        Assert.Contains("Password aggiornata", await finale.Testo());
        await _app.CreateClient().Accedi("anna@test.it", NuovaPassword);
        Assert.Contains("Link non valido", await _app.CreateClient().GetStringAsync(link));
    }

    [Fact]
    public async Task Password_dimenticata_risponde_uguale_per_email_sconosciute()
    {
        _app.Email.Configurato = true;
        var r = await _app.CreateClient().InviaForm("/Account/PasswordDimenticata", "/Account/PasswordDimenticata",
            new() { ["Email"] = "nessuno@test.it" });
        Assert.Contains("riceverai a breve", await r.Testo());
        Assert.Empty(_app.Email.Inviate);
    }

    [Fact]
    public async Task La_nuova_password_deve_rispettare_le_regole_del_vecchio_portale()
    {
        var admin = await Amministratore();
        var r = await admin.InviaFormMultiplo("/Utenti/Nuovo", "/Utenti/Nuovo", new List<KeyValuePair<string, string>>
        {
            new("Nome", "Anna"), new("Email", "anna@test.it"),
        });
        var (_, finale) = await ScegliPassword(LinkMostrato(await r.Testo()), "SenzaSimbolo123");
        Assert.Contains("almeno un simbolo", await finale.Testo());
    }

    [Fact]
    public async Task Il_cambio_di_email_vale_solo_dopo_la_conferma_dal_nuovo_indirizzo()
    {
        _app.Email.Configurato = true;
        await _app.CreaStaff("anna@test.it");
        var c = _app.CreateClient();
        await c.Accedi("anna@test.it");

        var r = await c.InviaForm("/Account/Profilo", "/Account/CambiaEmail",
            new() { ["nuovaEmail"] = "anna.nuova@test.it", ["passwordEmail"] = AppFactory.PasswordTest });
        Assert.Contains("l'email cambia quando lo apri", await r.Testo());
        // Prima della conferma vale ancora la vecchia email.
        await _app.CreateClient().Accedi("anna@test.it");

        var email = _app.Email.Ultima("Conferma la nuova email di Consulens Partner");
        Assert.Equal("anna.nuova@test.it", email.A);
        var conferma = await _app.CreateClient().GetStringAsync(Percorso(LinkEmail().Match(email.Html).Groups[1].Value));
        Assert.Contains("Email confermata", conferma);

        await _app.CreateClient().Accedi("anna.nuova@test.it");
        var vecchia = await _app.CreateClient().Login("anna@test.it", AppFactory.PasswordTest);
        Assert.Contains("Email o password non corretti", await vecchia.Testo());
    }

    [Fact]
    public async Task Il_cambio_di_email_chiede_la_password_attuale()
    {
        _app.Email.Configurato = true;
        await _app.CreaStaff("anna@test.it");
        var c = _app.CreateClient();
        await c.Accedi("anna@test.it");
        var r = await c.InviaForm("/Account/Profilo", "/Account/CambiaEmail",
            new() { ["nuovaEmail"] = "anna.nuova@test.it", ["passwordEmail"] = "Sbagliata-123!" });
        Assert.Contains("La password attuale non è corretta", await r.Testo());
        Assert.Empty(_app.Email.Inviate);
    }

    [Fact]
    public async Task Password_bcrypt_del_vecchio_portale_funziona_ed_e_riscritta_al_primo_accesso()
    {
        var hashVecchio = BCrypt.Net.BCrypt.HashPassword("Vecchia-Password-1!", workFactor: 4);
        await _app.CreaUtente("partner@test.it", [Ruoli.Partner], passwordHash: hashVecchio);

        await _app.CreateClient().Accedi("partner@test.it", "Vecchia-Password-1!");

        var hash = await _app.ConDb(db => db.Users.Where(u => u.Email == "partner@test.it").Select(u => u.PasswordHash).SingleAsync());
        Assert.False(hash!.StartsWith("$2", StringComparison.Ordinal), "L'hash bcrypt doveva essere riscritto");
        await _app.CreateClient().Accedi("partner@test.it", "Vecchia-Password-1!");
    }

    [Fact]
    public async Task Il_partner_vede_la_sua_panoramica_e_non_il_back_office()
    {
        await _app.CreaUtente("partner@test.it", [Ruoli.Partner]);
        var c = _app.CreateClient();
        await c.Accedi("partner@test.it");
        Assert.Contains("Profilo non collegato", await c.GetStringAsync("/")); // accesso partner senza scheda collaboratore
        var r = await c.GetAsync("/Registro");
        Assert.Contains("/Account/AccessoNegato", r.RequestMessage!.RequestUri!.PathAndQuery);
    }

    [Fact]
    public async Task Resta_sempre_almeno_un_super_amministratore_attivo()
    {
        await Amministratore();
        var altro = await _app.CreaAmministratore("altro@test.it");
        var c = _app.CreateClient();
        await c.Accedi("altro@test.it");
        var io = await _app.ConDb(db => db.Users.SingleAsync(u => u.Email == "admin@test.it"));

        // Altro disattiva il primo amministratore: resta lui, l'unico attivo, che non può togliersi il ruolo.
        await c.InviaForm("/Utenti", $"/Utenti/CambiaStato/{io.Id}", new Dictionary<string, string>());
        Assert.False((await _app.ConDb(db => db.Users.SingleAsync(u => u.Id == io.Id))).Attivo);
        using var scope = _app.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        Assert.True(await users.IsInRoleAsync((await users.FindByIdAsync(altro.Id))!, Ruoli.Amministratore));
        Assert.Empty(_app.ErroriServer);
    }
}
