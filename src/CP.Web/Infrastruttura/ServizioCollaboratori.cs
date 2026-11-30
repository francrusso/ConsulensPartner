using CP.Domain.Collaboratori;
using CP.Domain.Common;
using CP.Infrastructure.Identity;
using CP.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace CP.Web.Infrastruttura;

/// <summary>Dati di un collaboratore dal form dello staff.</summary>
public sealed record DatiCollaboratore(string Nome, string Email, TipoCollaboratore Tipo, Guid? SuperioreId, string? Slug,
    IReadOnlyCollection<SezionePortale> Sezioni);

/// <summary>Accesso al portale di un collaboratore: l'utente Partner collegato e il suo stato.</summary>
public sealed record AccessoPartner(ApplicationUser Utente, StatoAccesso Stato);

/// <summary>
/// Collaboratori, gerarchia e accesso al portale partner. L'email del collaboratore è anche quella di accesso (anomalia A8):
/// quando lo staff la cambia, cambia subito anche quella dell'utente collegato; un collaboratore sospeso non entra più.
/// </summary>
public sealed class ServizioCollaboratori(AppDbContext db, UserManager<ApplicationUser> users, ServizioAccessi accessi,
    RegistroAttivita registro, TimeProvider orologio, ServizioVendite vendite)
{
    private DateTime Adesso => orologio.GetUtcNow().UtcDateTime;

    public Task<Dictionary<Guid, Guid?>> SuperioriAsync() =>
        db.Collaboratori.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.SuperioreId);

    public Task<ApplicationUser?> UtenteDiAsync(Guid collaboratoreId) =>
        users.Users.FirstOrDefaultAsync(u => u.CollaboratoreId == collaboratoreId);

    public async Task<AccessoPartner?> AccessoAsync(Guid collaboratoreId) =>
        await UtenteDiAsync(collaboratoreId) is { } u ? new AccessoPartner(u, ServizioAccessi.Stato(u)) : null;

    /// <summary>Crea un collaboratore. Lancia <see cref="DomainException"/> con il motivo se i dati non vanno bene.</summary>
    public async Task<Collaboratore> CreaAsync(DatiCollaboratore d)
    {
        var c = new Collaboratore(d.Nome, d.Email, d.Tipo, d.Sezioni, d.Slug, Adesso);
        c.ImpostaSuperiore(d.SuperioreId, await SuperioriAsync(), Adesso);
        await ControllaUnicitaAsync(c, null);
        db.Collaboratori.Add(c);
        registro.Aggiungi("collaboratore.creato", "collaboratore", c.Id.ToString(), dopo: Fotografia(c));
        await db.SaveChangesAsync();
        return c;
    }

    /// <summary>
    /// Aggiorna un collaboratore. Se ha un accesso, nome ed email dell'utente si allineano subito (le sessioni aperte decadono
    /// se cambia l'email). Se cambia il superiore si ricalcolano le retrocessioni di rete delle sue vendite e dei subordinati.
    /// </summary>
    public async Task AggiornaAsync(Collaboratore c, DatiCollaboratore d)
    {
        var prima = Fotografia(c);
        var superiorePrima = c.SuperioreId;
        var emailPrima = c.Email;
        c.Aggiorna(d.Nome, d.Email, d.Tipo, d.Sezioni, d.Slug, Adesso);
        c.ImpostaSuperiore(d.SuperioreId, await SuperioriAsync(), Adesso);
        var utente = await UtenteDiAsync(c.Id);
        await ControllaUnicitaAsync(c, utente?.Id);

        await db.InTransazioneAsync(async () =>
        {
            registro.Aggiungi("collaboratore.modificato", "collaboratore", c.Id.ToString(), prima, Fotografia(c));
            await db.SaveChangesAsync();
            if (utente is not null)
            {
                utente.Nome = c.Nome;
                var cambiaEmail = !string.Equals(emailPrima, c.Email, StringComparison.OrdinalIgnoreCase);
                // Email scritta direttamente: resta confermata, la decide lo staff.
                if (cambiaEmail) { utente.Email = c.Email; utente.UserName = c.Email; }
                Controlla(await users.UpdateAsync(utente));
                if (cambiaEmail) Controlla(await users.UpdateSecurityStampAsync(utente));
            }
        });
        if (superiorePrima != c.SuperioreId) await vendite.RicalcolaReteDallaFonteAsync(c.Id);
    }

    /// <summary>Sospende il collaboratore e il suo accesso: le sessioni aperte decadono entro 5 minuti.</summary>
    public async Task SospendiAsync(Collaboratore c)
    {
        c.Sospendi(Adesso);
        registro.Aggiungi("collaboratore.sospeso", "collaboratore", c.Id.ToString(), new { attivo = true }, new { attivo = false });
        await db.SaveChangesAsync();
        if (await UtenteDiAsync(c.Id) is { Attivo: true } u) await accessi.ImpostaAttivoAsync(u, false);
    }

    /// <summary>Riattiva il collaboratore; l'accesso al portale si riattiva a parte, dalla sua scheda.</summary>
    public async Task RiattivaAsync(Collaboratore c)
    {
        c.Riattiva(Adesso);
        registro.Aggiungi("collaboratore.riattivato", "collaboratore", c.Id.ToString(), new { attivo = false }, new { attivo = true });
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Elimina definitivamente un collaboratore senza storico. Se ha subordinati, contratti o segnalazioni (e, con le fasi
    /// successive, coupon, vendite, commissioni o campagne) restituisce l'elenco di cosa lo blocca: in quel caso si sospende.
    /// </summary>
    public async Task<string?> EliminaAsync(Collaboratore c)
    {
        var blocchi = new List<string>();
        void Conta(int n, string uno, string tanti) { if (n > 0) blocchi.Add(n == 1 ? $"1 {uno}" : $"{n} {tanti}"); }
        Conta(await db.Collaboratori.CountAsync(x => x.SuperioreId == c.Id), "subordinato", "subordinati");
        Conta(await db.Contratti.CountAsync(x => x.CollaboratoreId == c.Id), "contratto", "contratti");
        Conta(await db.Segnalazioni.CountAsync(x => x.CollaboratoreId == c.Id), "segnalazione", "segnalazioni");
        if (blocchi.Count > 0)
            return $"Impossibile eliminare il collaboratore: {string.Join(", ", blocchi)}. Puoi sospenderlo per conservare lo storico.";

        await db.InTransazioneAsync(async () =>
        {
            foreach (var m in await db.Materiali.ToListAsync())
                if (m.Destinatari.Contains(c.Id)) m.TogliDestinatario(c.Id);
            if (await UtenteDiAsync(c.Id) is { } u) Controlla(await users.DeleteAsync(u));
            registro.Aggiungi("collaboratore.eliminato", "collaboratore", c.Id.ToString(), Fotografia(c));
            db.Collaboratori.Remove(c);
            await db.SaveChangesAsync();
        });
        return null;
    }

    /// <summary>
    /// Crea l'accesso al portale per il collaboratore (utente Partner con la sua email) e invia l'invito per scegliere la
    /// password. Il collaboratore deve essere attivo e l'email non usata da un altro accesso.
    /// </summary>
    public async Task<EsitoInvito> InvitaAccessoAsync(Collaboratore c)
    {
        if (!c.Attivo) return EsitoInvito.Fallito("Riattiva il collaboratore prima di creargli l'accesso.");
        if (await UtenteDiAsync(c.Id) is not null) return EsitoInvito.Fallito("Il collaboratore ha già un accesso al portale.");
        return await accessi.InvitaPartnerAsync(c.Email, c.Nome, c.Id);
    }

    /// <summary>Attiva o sospende l'accesso al portale, senza toccare il collaboratore.</summary>
    public async Task<string?> ImpostaAccessoAsync(Collaboratore c, bool attivo)
    {
        if (await UtenteDiAsync(c.Id) is not { } u) return "Il collaboratore non ha un accesso al portale.";
        if (attivo && !c.Attivo) return "Riattiva il collaboratore prima di abilitarne l'accesso.";
        return await accessi.ImpostaAttivoAsync(u, attivo) ? null : "Operazione non riuscita.";
    }

    /// <summary>Email e slug unici tra i collaboratori; l'email non deve essere l'accesso di un altro utente.</summary>
    private async Task ControllaUnicitaAsync(Collaboratore c, string? idUtente)
    {
        if (await db.Collaboratori.AnyAsync(x => x.Id != c.Id && x.Email == c.Email))
            throw new DomainException("Esiste già un collaboratore con questa email.");
        if (c.SlugTracciamento is { } s && await db.Collaboratori.AnyAsync(x => x.Id != c.Id && x.SlugTracciamento == s))
            throw new DomainException("Questo slug di tracciamento è già assegnato.");
        if (await users.FindByEmailAsync(c.Email) is { } altro && altro.Id != idUtente)
            throw new DomainException("Questa email è già usata da un altro accesso al portale.");
    }

    private static void Controlla(IdentityResult r)
    {
        if (!r.Succeeded) throw new DomainException(string.Join(" ", r.Errors.Select(e => e.Description)));
    }

    private static object Fotografia(Collaboratore c) => new
    {
        nome = c.Nome, email = c.Email, tipo = c.Tipo.ToString(), superioreId = c.SuperioreId, slug = c.SlugTracciamento,
        sezioni = c.Sezioni.Select(s => s.ToString()).ToArray(), attivo = c.Attivo,
    };
}
