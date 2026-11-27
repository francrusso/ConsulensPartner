using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Security.Claims;
using System.Text;
using CP.Domain.Accessi;
using CP.Infrastructure.Email;
using CP.Infrastructure.Identity;
using CP.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace CP.Web.Infrastruttura;

/// <summary>Esito di un invito o di un link: il link va mostrato a chi invita solo se l'email non è partita.</summary>
public sealed record EsitoInvito(bool Riuscito, string? Errore, string? Link, bool EmailInviata)
{
    public static EsitoInvito Fallito(string errore) => new(false, errore, null, false);
}

public enum StatoAccesso { InvitoInAttesa, Attivo, Disattivato }

/// <summary>Riga dell'elenco dello staff. Proprietà init (non costruttore) così EF può filtrare e ordinare dopo la proiezione.</summary>
public sealed record UtenteRiga
{
    public required string Id { get; init; }
    public required string Email { get; init; }
    public required string Nome { get; init; }
    public bool Amministratore { get; init; }
    public FunzioneStaff? Funzione { get; init; }
    public StatoAccesso Stato { get; init; }
    public DateTime? UltimoAccessoIl { get; init; }
}

/// <summary>Dati di un utente dello staff da creare o aggiornare.</summary>
public sealed record DatiStaff(string Nome, bool Amministratore, FunzioneStaff? Funzione, IReadOnlyCollection<PermessoStaff> Permessi);

public static class QueryUtenti
{
    /// <summary>Id degli utenti con il ruolo indicato, da usare dentro altre query (diventa una sottoquery SQL).</summary>
    public static IQueryable<string> IdConRuolo(this AppDbContext db, string ruolo) =>
        from ur in db.UserRoles
        join r in db.Roles on ur.RoleId equals r.Id
        where r.Name == ruolo
        select ur.UserId;
}

/// <summary>
/// Accessi al portale: inviti, link per scegliere la password, permessi dello staff, attivazione ed eliminazione.
/// L'utente invitato non ha password: la sceglie dal link (3 giorni), che vale anche come conferma dell'email.
/// Chi ha già la password e la dimentica riceve un link di recupero (20 minuti). Ogni modifica va nel registro attività.
/// </summary>
public sealed class ServizioAccessi(
    UserManager<ApplicationUser> users,
    AppDbContext db,
    IInvioEmail email,
    LinkGenerator link,
    IHttpContextAccessor http,
    IConfiguration config,
    RegistroAttivita registro)
{
    /// <summary>Email confermata = ha scelto la password dal link; finché non lo fa l'invito è in attesa.</summary>
    public static StatoAccesso Stato(ApplicationUser u) =>
        !u.Attivo ? StatoAccesso.Disattivato : u.EmailConfirmed ? StatoAccesso.Attivo : StatoAccesso.InvitoInAttesa;

    /// <summary>Utenti dello staff (super amministratori compresi), in una sola query.</summary>
    public IQueryable<UtenteRiga> ElencoStaff()
    {
        var staff = db.IdConRuolo(Ruoli.Staff);
        var amministratori = db.IdConRuolo(Ruoli.Amministratore);
        return from u in db.Users
               where staff.Contains(u.Id)
               select new UtenteRiga
               {
                   Id = u.Id, Email = u.Email!, Nome = u.Nome, Amministratore = amministratori.Contains(u.Id),
                   Funzione = u.Funzione, UltimoAccessoIl = u.UltimoAccessoIl,
                   // Come Stato(), scritto per esteso perché EF lo traduca in SQL.
                   Stato = !u.Attivo ? StatoAccesso.Disattivato : u.EmailConfirmed ? StatoAccesso.Attivo : StatoAccesso.InvitoInAttesa,
               };
    }

    /// <summary>Permessi dello staff per utente, per gli utenti indicati.</summary>
    public async Task<Dictionary<string, List<PermessoStaff>>> PermessiAsync(IReadOnlyCollection<string> idUtenti)
    {
        var righe = await db.UserClaims.AsNoTracking()
            .Where(c => idUtenti.Contains(c.UserId) && c.ClaimType == ClaimsPersonalizzati.Permesso)
            .Select(c => new { c.UserId, c.ClaimValue }).ToListAsync();
        return righe.Where(r => Enum.TryParse<PermessoStaff>(r.ClaimValue, out _))
            .GroupBy(r => r.UserId)
            .ToDictionary(g => g.Key, g => g.Select(r => Enum.Parse<PermessoStaff>(r.ClaimValue!)).Order().ToList());
    }

    public async Task<bool> IsAmministratoreAsync(ApplicationUser u) => await users.IsInRoleAsync(u, Ruoli.Amministratore);

    public Task<EsitoInvito> InvitaStaffAsync(string indirizzo, DatiStaff dati) =>
        InvitaAsync(indirizzo, dati.Nome, dati.Amministratore ? [Ruoli.Staff, Ruoli.Amministratore] : [Ruoli.Staff],
            u => u.Funzione = dati.Amministratore ? null : dati.Funzione,
            dati.Amministratore ? [] : dati.Permessi.Distinct().Select(p => new Claim(ClaimsPersonalizzati.Permesso, p.ToString())).ToList(),
            u => Fotografia(u, dati.Amministratore, dati.Permessi));

    /// <summary>Accesso al portale partner per un collaboratore: utente Partner con la sua email, collegato al collaboratore.</summary>
    public Task<EsitoInvito> InvitaPartnerAsync(string indirizzo, string nome, Guid collaboratoreId) =>
        InvitaAsync(indirizzo, nome, [Ruoli.Partner], u => u.CollaboratoreId = collaboratoreId, [],
            u => new { nome = u.Nome, email = u.Email, ruolo = Ruoli.Partner, collaboratoreId });

    private async Task<EsitoInvito> InvitaAsync(string indirizzo, string nome, string[] ruoli, Action<ApplicationUser> completa,
        IReadOnlyCollection<Claim> claims, Func<ApplicationUser, object> fotografia)
    {
        indirizzo = indirizzo.Trim();
        if (await users.FindByEmailAsync(indirizzo) is not null)
            return EsitoInvito.Fallito($"Esiste già un accesso con l'email {indirizzo}.");

        // Con i nuovi tentativi automatici la transazione va dentro la strategia di esecuzione: se la connessione cade
        // a metà si riparte da capo, senza lasciare accessi creati a metà.
        ApplicationUser utente = null!;
        string? errore = null;
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            utente = new ApplicationUser { UserName = indirizzo, Email = indirizzo, Nome = nome.Trim() };
            completa(utente);
            await using var tx = await db.Database.BeginTransactionAsync();
            var creato = await users.CreateAsync(utente); // senza password: la sceglierà dal link
            if (!creato.Succeeded) { errore = string.Join(" ", creato.Errors.Select(e => e.Description)); return; }
            await users.AddToRolesAsync(utente, ruoli);
            if (claims.Count > 0) await users.AddClaimsAsync(utente, claims);
            await registro.RegistraAsync("utente.invitato", "utente", utente.Id, dopo: fotografia(utente));
            await tx.CommitAsync();
        });
        if (errore is not null) return EsitoInvito.Fallito(errore);

        return await InviaLinkAsync(utente);
    }

    /// <summary>
    /// Nome, ruolo e permessi di un utente dello staff. Restituisce l'errore da mostrare, oppure null.
    /// Le sessioni aperte dell'utente decadono (nuovo security stamp), così vede subito i permessi nuovi.
    /// </summary>
    public async Task<string?> AggiornaStaffAsync(ApplicationUser u, DatiStaff dati, string? idAttore)
    {
        if (string.IsNullOrWhiteSpace(dati.Nome)) return "Inserisci il nome.";
        var eraAmministratore = await IsAmministratoreAsync(u);
        if (eraAmministratore && !dati.Amministratore)
        {
            if (u.Id == idAttore) return "Non puoi togliere a te stesso il ruolo di super amministratore.";
            if (await AmministratoriAttiviAsync() <= 1) return "Serve almeno un super amministratore attivo.";
        }

        var permessiPrima = (await users.GetClaimsAsync(u)).Where(c => c.Type == ClaimsPersonalizzati.Permesso).ToList();
        var prima = Fotografia(u, eraAmministratore, permessiPrima.Select(c => Enum.Parse<PermessoStaff>(c.Value)).ToList());

        u.Nome = dati.Nome.Trim();
        u.Funzione = dati.Amministratore ? null : dati.Funzione;
        var esito = await users.UpdateAsync(u);
        if (!esito.Succeeded) return string.Join(" ", esito.Errors.Select(e => e.Description));

        if (dati.Amministratore && !eraAmministratore) await users.AddToRoleAsync(u, Ruoli.Amministratore);
        if (!dati.Amministratore && eraAmministratore) await users.RemoveFromRoleAsync(u, Ruoli.Amministratore);
        if (permessiPrima.Count > 0) await users.RemoveClaimsAsync(u, permessiPrima);
        // Il super amministratore ha già tutto: i permessi singoli valgono solo per lo staff.
        var permessi = dati.Amministratore ? [] : dati.Permessi.Distinct().ToList();
        if (permessi.Count > 0)
            await users.AddClaimsAsync(u, permessi.Select(p => new Claim(ClaimsPersonalizzati.Permesso, p.ToString())));
        await users.UpdateSecurityStampAsync(u);

        await registro.RegistraAsync("utente.modificato", "utente", u.Id, prima, Fotografia(u, dati.Amministratore, permessi));
        return null;
    }

    /// <summary>Nuovo link di invito (se l'utente non ha ancora scelto la password) o di recupero.</summary>
    public async Task<EsitoInvito> InviaLinkAsync(ApplicationUser utente)
    {
        var invito = !utente.EmailConfirmed;
        // I token di Identity contengono caratteri non adatti a un URL: viaggiano codificati in Base64 URL-safe.
        var grezzo = invito
            ? await users.GenerateUserTokenAsync(utente, TokenOptions.DefaultProvider, TokenAccesso.ScopoInvito)
            : await users.GeneratePasswordResetTokenAsync(utente);
        var token = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(grezzo));
        var url = ComponiUrl(link.GetPathByAction("ImpostaPassword", "Account", new { uid = utente.Id, token })
                             ?? throw new InvalidOperationException("Impossibile comporre il link."));

        var href = WebUtility.HtmlEncode(url);
        var (oggetto, testo) = invito
            ? ("Il tuo accesso a Consulens Partner",
               "è stato creato il tuo accesso a Consulens Partner.<br>Per attivarlo scegli la tua password da questo link (valido 3 giorni):")
            : ("Reimposta la password di Consulens Partner",
               "abbiamo ricevuto una richiesta di reimpostazione della password. Se non l'hai fatta tu puoi ignorare questa email.<br>Per scegliere una nuova password usa questo link (valido 20 minuti):");

        var html = $"""
            <p>Ciao {Saluto(utente)},</p>
            <p>{testo}</p>
            <p><a href="{href}">{href}</a></p>
            <p>Consulens Partner</p>
            """;
        var inviata = await email.InviaAsync(utente.Email!, oggetto, html);
        return new EsitoInvito(true, null, url, inviata);
    }

    /// <summary>
    /// In produzione "App:UrlPubblico" fissa l'indirizzo dei link: non ci si fida dell'header Host della richiesta,
    /// che chi chiede il recupero password potrebbe falsificare per far puntare il link a un altro sito.
    /// </summary>
    public string ComponiUrl(string percorso)
    {
        if (config["App:UrlPubblico"] is { Length: > 0 } baseUrl) return baseUrl.TrimEnd('/') + percorso;
        var req = http.HttpContext?.Request ?? throw new InvalidOperationException("Serve una richiesta HTTP per comporre il link.");
        return $"{req.Scheme}://{req.Host}{req.PathBase}{percorso}";
    }

    /// <summary>
    /// Nuova email di accesso decisa dal super amministratore: vale subito e resta confermata. Le sessioni aperte decadono;
    /// la persona riceve un avviso al nuovo indirizzo. Restituisce l'errore da mostrare, oppure null.
    /// </summary>
    public async Task<string?> CambiaEmailAsync(ApplicationUser utente, string nuova)
    {
        nuova = (nuova ?? "").Trim();
        if (!EmailValida(nuova)) return "Email non valida.";
        if (string.Equals(utente.Email, nuova, StringComparison.OrdinalIgnoreCase)) return null;
        if (await users.FindByEmailAsync(nuova) is not null) return $"Esiste già un accesso con l'email {nuova}.";

        var vecchia = utente.Email;
        // Proprietà scritte direttamente (non SetEmailAsync) così l'email resta confermata e l'accesso non va riattivato.
        utente.Email = nuova;
        utente.UserName = nuova;
        var esito = await users.UpdateAsync(utente);
        if (!esito.Succeeded) return string.Join(" ", esito.Errors.Select(e => e.Description));
        await users.UpdateSecurityStampAsync(utente);
        await registro.RegistraAsync("email.cambiata", "utente", utente.Id, new { email = vecchia }, new { email = nuova });

        await email.InviaAsync(nuova, "La tua email di accesso a Consulens Partner è cambiata",
            $"<p>Ciao {Saluto(utente)},</p><p>da ora per entrare in Consulens Partner usa questo indirizzo: {WebUtility.HtmlEncode(nuova)}. La password resta la stessa.</p><p>Consulens Partner</p>");
        return null;
    }

    /// <summary>
    /// Cambio dell'email chiesto dall'utente dal proprio profilo: vale solo dopo la conferma dal link inviato al nuovo
    /// indirizzo (<see cref="UserManager{TUser}.GenerateChangeEmailTokenAsync"/>). Restituisce l'esito con il link.
    /// </summary>
    public async Task<EsitoInvito> RichiediCambioEmailAsync(ApplicationUser utente, string nuova)
    {
        nuova = (nuova ?? "").Trim();
        if (!EmailValida(nuova)) return EsitoInvito.Fallito("Email non valida.");
        if (string.Equals(utente.Email, nuova, StringComparison.OrdinalIgnoreCase)) return EsitoInvito.Fallito("È già la tua email di accesso.");
        if (await users.FindByEmailAsync(nuova) is not null) return EsitoInvito.Fallito($"Esiste già un accesso con l'email {nuova}.");
        // L'email del partner è anche quella del suo collaboratore (anomalia A8): non deve essere di un altro collaboratore.
        if (utente.CollaboratoreId is { } cid && await db.Collaboratori.AnyAsync(c => c.Id != cid && c.Email == nuova.ToLower()))
            return EsitoInvito.Fallito("Questa email è già di un altro collaboratore.");

        var token = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(await users.GenerateChangeEmailTokenAsync(utente, nuova)));
        var url = ComponiUrl(link.GetPathByAction("ConfermaEmail", "Account", new { uid = utente.Id, email = nuova, token })
                             ?? throw new InvalidOperationException("Impossibile comporre il link."));
        var href = WebUtility.HtmlEncode(url);
        var inviata = await email.InviaAsync(nuova, "Conferma la nuova email di Consulens Partner",
            $"""
            <p>Ciao {Saluto(utente)},</p>
            <p>per usare questo indirizzo come email di accesso a Consulens Partner confermalo da questo link (valido 3 giorni):</p>
            <p><a href="{href}">{href}</a></p>
            <p>Fino alla conferma resta valida l'email di prima. Se non hai chiesto tu il cambio puoi ignorare questa email.</p>
            <p>Consulens Partner</p>
            """);
        await registro.RegistraAsync("email.cambio_richiesto", "utente", utente.Id, new { email = utente.Email }, new { email = nuova });
        return new EsitoInvito(true, null, url, inviata);
    }

    public async Task<bool> ImpostaAttivoAsync(ApplicationUser utente, bool attivo)
    {
        if (utente.Attivo == attivo) return true;
        if (!attivo && await IsAmministratoreAsync(utente) && await AmministratoriAttiviAsync() <= 1) return false;
        utente.Attivo = attivo;
        var esito = await users.UpdateAsync(utente);
        if (!esito.Succeeded) return false;
        // Nuovo security stamp: le sessioni aperte dell'utente disattivato decadono alla prossima verifica.
        if (!attivo) await users.UpdateSecurityStampAsync(utente);
        await registro.RegistraAsync(attivo ? "utente.riattivato" : "utente.disattivato", "utente", utente.Id,
            new { attivo = !attivo }, new { attivo });
        return true;
    }

    /// <summary>Eliminazione definitiva di un utente dello staff. Il registro attività conserva le sue voci (con l'email).</summary>
    public async Task<string?> EliminaAsync(ApplicationUser utente)
    {
        var amministratore = await IsAmministratoreAsync(utente);
        if (amministratore && await AmministratoriAttiviAsync() <= 1) return "Serve almeno un super amministratore attivo.";
        var permessi = (await users.GetClaimsAsync(utente)).Where(c => c.Type == ClaimsPersonalizzati.Permesso)
            .Select(c => Enum.Parse<PermessoStaff>(c.Value)).ToList();
        var prima = Fotografia(utente, amministratore, permessi);
        var esito = await users.DeleteAsync(utente);
        if (!esito.Succeeded) return string.Join(" ", esito.Errors.Select(e => e.Description));
        await registro.RegistraAsync("utente.eliminato", "utente", utente.Id, prima);
        return null;
    }

    private Task<int> AmministratoriAttiviAsync()
    {
        var amministratori = db.IdConRuolo(Ruoli.Amministratore);
        return db.Users.CountAsync(u => u.Attivo && amministratori.Contains(u.Id));
    }

    private static object Fotografia(ApplicationUser u, bool amministratore, IEnumerable<PermessoStaff> permessi) => new
    {
        nome = u.Nome,
        email = u.Email,
        ruolo = amministratore ? Ruoli.Amministratore : Ruoli.Staff,
        funzione = u.Funzione?.ToString(),
        permessi = amministratore ? [] : permessi.Order().Select(p => p.ToString()).ToArray(),
        attivo = u.Attivo,
    };

    private static bool EmailValida(string email) => email.Length is > 0 and <= 256 && new EmailAddressAttribute().IsValid(email);

    /// <summary>Nome con cui si apre l'email (o l'indirizzo, se manca), già codificato per l'HTML.</summary>
    private static string Saluto(ApplicationUser u) => WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(u.Nome) ? u.Email ?? "" : u.Nome);
}
