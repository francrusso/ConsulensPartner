using System.ComponentModel.DataAnnotations;
using System.Text;
using CP.Infrastructure.Identity;
using CP.Infrastructure.Persistence;
using CP.Web.Infrastruttura;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;

namespace CP.Web.Controllers;

public sealed class LoginViewModel
{
    [Required(ErrorMessage = "Inserisci l'email."), EmailAddress(ErrorMessage = "Email non valida.")]
    [Display(Name = "Email")]
    public string Email { get; set; } = "";

    [Required(ErrorMessage = "Inserisci la password."), DataType(DataType.Password)]
    [Display(Name = "Password")]
    public string Password { get; set; } = "";

    [Display(Name = "Ricorda accesso")]
    public bool Ricordami { get; set; }

    public string? ReturnUrl { get; set; }
}

public sealed class ImpostaPasswordViewModel
{
    public string Uid { get; set; } = "";
    public string Token { get; set; } = "";
    public string Email { get; set; } = "";
    public bool PrimoAccesso { get; set; }

    [Required(ErrorMessage = "Scegli una password."), DataType(DataType.Password)]
    [StringLength(100, MinimumLength = 12, ErrorMessage = "Almeno 12 caratteri.")]
    [Display(Name = "Nuova password")]
    public string Password { get; set; } = "";

    [Required(ErrorMessage = "Ripeti la password."), DataType(DataType.Password)]
    [Compare(nameof(Password), ErrorMessage = "Le due password non coincidono.")]
    [Display(Name = "Ripeti la password")]
    public string Conferma { get; set; } = "";
}

public sealed class PasswordDimenticataViewModel
{
    [Required(ErrorMessage = "Inserisci l'email."), EmailAddress(ErrorMessage = "Email non valida.")]
    [Display(Name = "Email")]
    public string Email { get; set; } = "";

    public bool Inviata { get; set; }
}

public sealed class ProfiloViewModel
{
    public string Email { get; set; } = "";
    public string Nome { get; set; } = "";
    public string Ruolo { get; set; } = "";

    [Required(ErrorMessage = "Inserisci la password attuale."), DataType(DataType.Password)]
    [Display(Name = "Password attuale")]
    public string PasswordAttuale { get; set; } = "";

    [Required(ErrorMessage = "Scegli la nuova password."), DataType(DataType.Password)]
    [StringLength(100, MinimumLength = 12, ErrorMessage = "Almeno 12 caratteri.")]
    [Display(Name = "Nuova password")]
    public string NuovaPassword { get; set; } = "";

    [Required(ErrorMessage = "Ripeti la nuova password."), DataType(DataType.Password)]
    [Compare(nameof(NuovaPassword), ErrorMessage = "Le due password non coincidono.")]
    [Display(Name = "Ripeti la nuova password")]
    public string Conferma { get; set; } = "";
}

/// <summary>
/// Accesso, uscita, password ed email di accesso. Il link dell'invito e quello di "Password dimenticata?" portano
/// entrambi a ImpostaPassword: l'invito (3 giorni) vale anche come conferma dell'email; il recupero vale 20 minuti.
/// "Ricorda accesso" tiene la sessione per 30 giorni anche chiudendo il browser; senza, la sessione dura 12 ore.
/// </summary>
public sealed class AccountController(SignInManager<ApplicationUser> signIn, UserManager<ApplicationUser> users,
    ServizioAccessi accessi, UtenteCorrente corrente, RegistroAttivita registro, TimeProvider orologio, AppDbContext db,
    ILogger<AccountController> logger) : AppController
{
    public static readonly TimeSpan DurataRicordaAccesso = TimeSpan.FromDays(30);

    [AllowAnonymous, HttpGet]
    public IActionResult Login(string? returnUrl = null)
    {
        if (User.Identity?.IsAuthenticated == true) return RedirectToAction("Index", "Home");
        return View(new LoginViewModel { ReturnUrl = returnUrl });
    }

    [AllowAnonymous, HttpPost, ValidateAntiForgeryToken, EnableRateLimiting(LimitiRichieste.Accesso)]
    public async Task<IActionResult> Login(LoginViewModel model)
    {
        if (!ModelState.IsValid) return View(model);

        var utente = await users.FindByEmailAsync(model.Email);
        var esito = utente is null
            ? Microsoft.AspNetCore.Identity.SignInResult.Failed
            : await signIn.CheckPasswordSignInAsync(utente, model.Password, lockoutOnFailure: true);

        if (esito.Succeeded && utente is { Attivo: false })
        {
            // Solo a chi conosce la password si dice che l'accesso è disattivato: agli altri non si rivela che l'email esiste.
            ModelState.AddModelError("", "Il tuo accesso è disattivato. Contatta Consulens.");
            return View(model);
        }
        if (esito.Succeeded && utente is not null)
        {
            var adesso = orologio.GetUtcNow();
            await signIn.SignInAsync(utente, new AuthenticationProperties
            {
                IsPersistent = model.Ricordami,
                ExpiresUtc = model.Ricordami ? adesso.Add(DurataRicordaAccesso) : null,
            });
            utente.UltimoAccessoIl = adesso.UtcDateTime;
            await users.UpdateAsync(utente);
            await registro.RegistraAsync("accesso.effettuato", "utente", utente.Id, dopo: new { ricorda = model.Ricordami },
                autore: (utente.Id, utente.Email));
            return Url.IsLocalUrl(model.ReturnUrl) ? LocalRedirect(model.ReturnUrl) : RedirectToAction("Index", "Home");
        }

        ModelState.AddModelError("", esito.IsLockedOut
            ? "Troppi tentativi falliti: accesso bloccato per 15 minuti."
            : "Email o password non corretti.");
        return View(model);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        await signIn.SignOutAsync();
        return RedirectToAction(nameof(Login));
    }

    /// <summary>Dal link di invito o di recupero: l'utente sceglie la password ed entra.</summary>
    [AllowAnonymous, HttpGet]
    public async Task<IActionResult> ImpostaPassword(string? uid, string? token)
    {
        var utente = await UtenteDaLink(uid, token);
        if (utente is null) return View("LinkNonValido");
        return View(new ImpostaPasswordViewModel { Uid = uid!, Token = token!, Email = utente.Email!, PrimoAccesso = !utente.EmailConfirmed });
    }

    [AllowAnonymous, HttpPost, ValidateAntiForgeryToken, EnableRateLimiting(LimitiRichieste.Recupero)]
    public async Task<IActionResult> ImpostaPassword(ImpostaPasswordViewModel model)
    {
        var utente = await UtenteDaLink(model.Uid, model.Token);
        if (utente is null) return View("LinkNonValido");
        model.Email = utente.Email!;
        model.PrimoAccesso = !utente.EmailConfirmed;
        if (!ModelState.IsValid) return View(model);

        var errori = await ErroriPassword(utente, model.Password);
        if (errori.Count == 0)
        {
            IdentityResult esito;
            if (model.PrimoAccesso)
            {
                // Invito: token del provider predefinito, già verificato da UtenteDaLink. AddPassword cambia il security
                // stamp, quindi il link non vale una seconda volta.
                if (await users.HasPasswordAsync(utente)) await users.RemovePasswordAsync(utente);
                esito = await users.AddPasswordAsync(utente, model.Password);
                if (esito.Succeeded)
                {
                    utente.EmailConfirmed = true; // aver ricevuto il link dimostra il possesso dell'indirizzo
                    await users.UpdateAsync(utente);
                }
            }
            else esito = await users.ResetPasswordAsync(utente, Decodifica(model.Token)!, model.Password);
            errori = esito.Errors.Select(e => e.Code == "InvalidToken" ? "Il link è scaduto o è già stato usato: chiedine uno nuovo." : e.Description).ToList();
        }
        if (errori.Count > 0)
        {
            foreach (var e in errori) ModelState.AddModelError(nameof(model.Password), e);
            return View(model);
        }

        await users.ResetAccessFailedCountAsync(utente);
        await users.SetLockoutEndDateAsync(utente, null);
        utente.UltimoAccessoIl = orologio.GetUtcNow().UtcDateTime;
        await users.UpdateAsync(utente);
        await signIn.SignInAsync(utente, isPersistent: false);
        await registro.RegistraAsync("password.impostata", "utente", utente.Id, dopo: new { primoAccesso = model.PrimoAccesso },
            autore: (utente.Id, utente.Email));
        Conferma(model.PrimoAccesso ? "Benvenuto in Consulens Partner: il tuo accesso è attivo." : "Password aggiornata.");
        return RedirectToAction("Index", "Home");
    }

    [AllowAnonymous, HttpGet]
    public IActionResult PasswordDimenticata() => View(new PasswordDimenticataViewModel());

    [AllowAnonymous, HttpPost, ValidateAntiForgeryToken, EnableRateLimiting(LimitiRichieste.Recupero)]
    public async Task<IActionResult> PasswordDimenticata(PasswordDimenticataViewModel model)
    {
        if (!ModelState.IsValid) return View(model);

        // Stessa risposta che l'utente esista o no: la pagina non rivela quali email sono registrate.
        if (await users.FindByEmailAsync(model.Email) is { Attivo: true } utente)
        {
            var esito = await accessi.InviaLinkAsync(utente);
            if (!esito.EmailInviata)
                logger.LogWarning("Email non configurata: link per {Email} non inviato. In sviluppo: {Link}", utente.Email, esito.Link);
        }
        return View(new PasswordDimenticataViewModel { Email = model.Email, Inviata = true });
    }

    [HttpGet]
    public async Task<IActionResult> Profilo() => View(ProfiloDi(new ProfiloViewModel(), await users.GetUserAsync(User)));

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Profilo(ProfiloViewModel model)
    {
        var utente = await users.GetUserAsync(User);
        if (utente is null) return Challenge();
        if (!ModelState.IsValid) return View(ProfiloDi(model, utente));

        var esito = await users.ChangePasswordAsync(utente, model.PasswordAttuale, model.NuovaPassword);
        if (!esito.Succeeded)
        {
            foreach (var e in esito.Errors)
                ModelState.AddModelError(e.Code == "PasswordMismatch" ? nameof(model.PasswordAttuale) : nameof(model.NuovaPassword), e.Description);
            return View(ProfiloDi(model, utente));
        }

        await signIn.RefreshSignInAsync(utente); // il nuovo security stamp chiude le altre sessioni, non questa
        await registro.RegistraAsync("password.cambiata", "utente", utente.Id);
        Conferma("Password aggiornata. Le altre sessioni aperte sono state chiuse.");
        return RedirectToAction(nameof(Profilo));
    }

    /// <summary>
    /// Nuova email di accesso chiesta dall'utente: serve la password attuale e vale solo dopo la conferma dal link
    /// inviato al nuovo indirizzo.
    /// </summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CambiaEmail(string? nuovaEmail, string? passwordEmail)
    {
        var utente = await users.GetUserAsync(User);
        if (utente is null) return Challenge();
        // Come al login: i tentativi sbagliati contano per il blocco dell'account.
        if (string.IsNullOrEmpty(passwordEmail) || !(await signIn.CheckPasswordSignInAsync(utente, passwordEmail, lockoutOnFailure: true)).Succeeded)
        {
            Errore("La password attuale non è corretta.");
            return RedirectToAction(nameof(Profilo));
        }
        var esito = await accessi.RichiediCambioEmailAsync(utente, nuovaEmail ?? "");
        if (!esito.Riuscito) Errore(esito.Errore!);
        else if (esito.EmailInviata) Conferma($"Ti abbiamo inviato un link a {nuovaEmail!.Trim()}: l'email cambia quando lo apri.");
        else
        {
            Conferma("L'invio delle email non è configurato: apri il link qui sotto per confermare la nuova email.");
            TempData["LinkInvito"] = esito.Link;
            TempData["LinkInvitoEmail"] = nuovaEmail!.Trim();
        }
        return RedirectToAction(nameof(Profilo));
    }

    /// <summary>Dal link inviato al nuovo indirizzo: l'email di accesso cambia e le altre sessioni decadono.</summary>
    [AllowAnonymous, HttpGet]
    public async Task<IActionResult> ConfermaEmail(string? uid, string? email, string? token)
    {
        if (string.IsNullOrEmpty(uid) || string.IsNullOrWhiteSpace(email) || Decodifica(token) is not { } t
            || await users.FindByIdAsync(uid) is not { Attivo: true } utente)
            return View("LinkNonValido");
        var vecchia = utente.Email;
        var esito = await users.ChangeEmailAsync(utente, email, t);
        if (!esito.Succeeded) return View("LinkNonValido");
        await users.SetUserNameAsync(utente, email);
        // Per un partner l'email di accesso è anche quella del collaboratore (anomalia A8).
        if (utente.CollaboratoreId is { } cid && await db.Collaboratori.FindAsync(cid) is { } collaboratore)
        {
            collaboratore.CambiaEmail(email, orologio.GetUtcNow().UtcDateTime);
            await db.SaveChangesAsync();
        }
        await registro.RegistraAsync("email.cambiata", "utente", utente.Id, new { email = vecchia }, new { email },
            autore: (utente.Id, email));
        if (corrente.UserId == utente.Id) await signIn.RefreshSignInAsync(utente);
        return View("EmailConfermata", email);
    }

    [AllowAnonymous]
    public IActionResult AccessoNegato() => View();

    private ProfiloViewModel ProfiloDi(ProfiloViewModel model, ApplicationUser? utente)
    {
        model.Email = utente?.Email ?? "";
        model.Nome = corrente.Nome;
        model.Ruolo = corrente.Ruolo;
        return model;
    }

    /// <summary>Errori delle regole sulle password, controllati prima di toccare la password esistente.</summary>
    private async Task<List<string>> ErroriPassword(ApplicationUser utente, string password)
    {
        var errori = new List<string>();
        foreach (var v in users.PasswordValidators)
        {
            var r = await v.ValidateAsync(users, utente, password);
            errori.AddRange(r.Errors.Select(e => e.Description));
        }
        return errori;
    }

    /// <summary>
    /// L'utente del link, se è attivo e il token non è scaduto né già usato; altrimenti null. Chi non ha ancora
    /// confermato l'email ha ricevuto un invito; gli altri un link di recupero.
    /// </summary>
    private async Task<ApplicationUser?> UtenteDaLink(string? uid, string? token)
    {
        if (string.IsNullOrEmpty(uid) || Decodifica(token) is not { } t) return null;
        if (await users.FindByIdAsync(uid) is not { Attivo: true } u) return null;
        var valido = u.EmailConfirmed
            ? await users.VerifyUserTokenAsync(u, users.Options.Tokens.PasswordResetTokenProvider, UserManager<ApplicationUser>.ResetPasswordTokenPurpose, t)
            : await users.VerifyUserTokenAsync(u, TokenOptions.DefaultProvider, TokenAccesso.ScopoInvito, t);
        return valido ? u : null;
    }

    /// <summary>Il token viaggia nel link in Base64 URL-safe (vedi ServizioAccessi); null se non è decodificabile.</summary>
    private static string? Decodifica(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        try { return Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(token)); }
        catch (FormatException) { return null; }
    }
}
