using System.ComponentModel.DataAnnotations;
using CP.Domain.Accessi;
using CP.Infrastructure.Identity;
using CP.Web.Infrastruttura;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CP.Web.Controllers;

public sealed class StaffForm
{
    [Required(ErrorMessage = "Inserisci l'email."), EmailAddress(ErrorMessage = "Email non valida."), StringLength(256)]
    public string Email { get; set; } = "";

    [Required(ErrorMessage = "Inserisci il nome."), StringLength(ApplicationUser.LunghezzaNome)]
    public string Nome { get; set; } = "";

    public bool Amministratore { get; set; }
    public FunzioneStaff? Funzione { get; set; }
    public List<PermessoStaff> Permessi { get; set; } = [];

    public DatiStaff Dati() => new(Nome, Amministratore, Funzione, Permessi);
}

public sealed class StaffViewModel
{
    public required List<UtenteRiga> Utenti { get; init; }
    public required Dictionary<string, List<PermessoStaff>> Permessi { get; init; }
    public string? Ricerca { get; init; }
    public StatoAccesso? Stato { get; init; }
    public Dictionary<StatoAccesso, int> Conteggi { get; init; } = [];
}

public sealed class ModificaStaffViewModel
{
    public required string Id { get; init; }
    public required StaffForm Form { get; init; }
    public StatoAccesso Stato { get; init; }
    public bool SeStesso { get; init; }
    public DateTime? UltimoAccessoIl { get; init; }
}

/// <summary>
/// Utenti dello staff, solo per il super amministratore (come la sezione "Utenti admin" del vecchio portale).
/// Nessuno può togliersi il ruolo di super amministratore, disattivarsi o eliminarsi, e resta sempre almeno un super
/// amministratore attivo. Gli accessi dei partner si gestiscono dalla scheda del collaboratore (fase 2 del piano).
/// </summary>
[Authorize(Roles = Ruoli.Amministratore)]
public sealed class UtentiController(UserManager<ApplicationUser> users, SignInManager<ApplicationUser> signIn,
    ServizioAccessi accessi, UtenteCorrente utente) : AppController
{
    public static readonly StatoAccesso[] Stati = [StatoAccesso.Attivo, StatoAccesso.InvitoInAttesa, StatoAccesso.Disattivato];

    public async Task<IActionResult> Index(string? q, StatoAccesso? stato)
    {
        var query = accessi.ElencoStaff();
        if (!string.IsNullOrWhiteSpace(q))
        {
            var t = q.Trim().ToLower();
            query = query.Where(u => u.Email.ToLower().Contains(t) || u.Nome.ToLower().Contains(t));
        }
        var tutti = await query.OrderBy(u => u.Nome).ThenBy(u => u.Email).ToListAsync();
        var elenco = stato is null ? tutti : tutti.Where(u => u.Stato == stato).ToList();
        return View(new StaffViewModel
        {
            Utenti = elenco,
            Permessi = await accessi.PermessiAsync(elenco.Select(u => u.Id).ToList()),
            Ricerca = q, Stato = stato,
            Conteggi = tutti.GroupBy(u => u.Stato).ToDictionary(g => g.Key, g => g.Count()),
        });
    }

    [HttpGet]
    public IActionResult Nuovo() => View(new StaffForm());

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Nuovo(StaffForm form)
    {
        if (!ModelState.IsValid) return View(form);
        var esito = await accessi.InvitaStaffAsync(form.Email, form.Dati());
        if (!esito.Riuscito)
        {
            ModelState.AddModelError("", esito.Errore!);
            return View(form);
        }
        Esito(esito, form.Email.Trim(), nuovo: true);
        return RedirectToAction(nameof(Index));
    }

    [HttpGet]
    public async Task<IActionResult> Modifica(string id)
    {
        if (await Staff(id) is not { } u) return NotFound();
        var permessi = await accessi.PermessiAsync([u.Id]);
        return View(new ModificaStaffViewModel
        {
            Id = u.Id, Stato = ServizioAccessi.Stato(u), SeStesso = u.Id == utente.UserId, UltimoAccessoIl = u.UltimoAccessoIl,
            Form = new StaffForm
            {
                Email = u.Email!, Nome = u.Nome, Funzione = u.Funzione, Amministratore = await accessi.IsAmministratoreAsync(u),
                Permessi = permessi.GetValueOrDefault(u.Id) ?? [],
            },
        });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Modifica(string id, StaffForm form)
    {
        if (await Staff(id) is not { } u) return NotFound();
        ModelState.Remove(nameof(StaffForm.Email)); // l'email si cambia con il suo pulsante
        form.Email = u.Email!;
        if (ModelState.IsValid && await accessi.AggiornaStaffAsync(u, form.Dati(), utente.UserId) is { } errore)
            ModelState.AddModelError("", errore);
        if (!ModelState.IsValid)
            return View(new ModificaStaffViewModel
            {
                Id = u.Id, Form = form, Stato = ServizioAccessi.Stato(u), SeStesso = u.Id == utente.UserId, UltimoAccessoIl = u.UltimoAccessoIl,
            });

        if (u.Id == utente.UserId) await signIn.RefreshSignInAsync(u); // le proprie modifiche valgono subito
        Conferma($"Utente {u.Email} aggiornato.");
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CambiaEmail(string id, string? email)
    {
        if (await Staff(id) is not { } u) return NotFound();
        var vecchia = u.Email;
        if (await accessi.CambiaEmailAsync(u, email ?? "") is { } errore) Errore(errore);
        else if (!string.Equals(vecchia, u.Email, StringComparison.OrdinalIgnoreCase))
        {
            if (u.Id == utente.UserId) await signIn.RefreshSignInAsync(u);
            Conferma($"Email di accesso cambiata in {u.Email}.");
        }
        return RedirectToAction(nameof(Modifica), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Reinvia(string id)
    {
        if (await Staff(id) is not { } u) return NotFound();
        if (!u.Attivo)
        {
            Errore("L'accesso è disattivato: riattivalo prima di inviare un nuovo link.");
            return RedirectToAction(nameof(Index));
        }
        Esito(await accessi.InviaLinkAsync(u), u.Email!, nuovo: false);
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CambiaStato(string id)
    {
        if (await Staff(id) is not { } u) return NotFound();
        if (u.Id == utente.UserId) Errore("Non puoi disattivare il tuo stesso accesso.");
        else if (await accessi.ImpostaAttivoAsync(u, !u.Attivo))
            Conferma(u.Attivo ? $"Accesso di {u.Email} riattivato." : $"Accesso di {u.Email} disattivato: non potrà più entrare.");
        else Errore("Serve almeno un super amministratore attivo.");
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Elimina(string id)
    {
        if (await Staff(id) is not { } u) return NotFound();
        if (u.Id == utente.UserId) Errore("Non puoi eliminare l'accesso con cui sei entrato.");
        else if (await accessi.EliminaAsync(u) is { } errore) Errore(errore);
        else Conferma($"Utente {u.Email} eliminato.");
        return RedirectToAction(nameof(Index));
    }

    private void Esito(EsitoInvito esito, string email, bool nuovo)
    {
        if (esito.EmailInviata)
        {
            Conferma(nuovo ? $"Invito inviato a {email}." : $"Nuovo link inviato a {email}.");
            return;
        }
        // Email non configurata (o invio fallito): chi invita comunica il link di persona (lo mostra _Messaggi).
        Conferma(nuovo ? $"Accesso creato per {email}." : $"Nuovo link generato per {email}.");
        TempData["LinkInvito"] = esito.Link;
        TempData["LinkInvitoEmail"] = email;
    }

    /// <summary>L'utente se è dello staff (i partner hanno la loro gestione), altrimenti null.</summary>
    private async Task<ApplicationUser?> Staff(string id) =>
        await users.FindByIdAsync(id) is { } u && await users.IsInRoleAsync(u, Ruoli.Staff) ? u : null;
}
