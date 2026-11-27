using CP.Domain.Accessi;
using Microsoft.AspNetCore.Identity;

namespace CP.Infrastructure.Identity;

/// <summary>
/// Utente della piattaforma. Il ruolo determina cosa vede: Amministratore → tutto; Staff → le sezioni dei suoi permessi
/// (claim <see cref="ClaimsPersonalizzati.Permesso"/>); Partner → solo il proprio collaboratore e la sua rete.
/// Un utente disattivato (<see cref="Attivo"/> = false) non accede più.
/// </summary>
public sealed class ApplicationUser : IdentityUser
{
    public const int LunghezzaNome = 180;

    /// <summary>Nome da mostrare: nome e cognome, oppure la ragione sociale del partner.</summary>
    public string Nome { get; set; } = "";
    public bool Attivo { get; set; } = true;
    /// <summary>Per un partner: il collaboratore di cui vede i dati.</summary>
    public Guid? CollaboratoreId { get; set; }
    /// <summary>Per lo staff: etichetta della funzione, senza effetto sui permessi.</summary>
    public FunzioneStaff? Funzione { get; set; }
    public DateTime CreatoIl { get; set; } = DateTime.UtcNow;
    public DateTime? UltimoAccessoIl { get; set; }
}

public static class Ruoli
{
    /// <summary>Super amministratore: tutte le sezioni, gli utenti dello staff e il registro attività. Ha anche il ruolo Staff.</summary>
    public const string Amministratore = "Amministratore";
    /// <summary>Utente del back office, con le sole sezioni dei suoi permessi.</summary>
    public const string Staff = "Staff";
    /// <summary>Partner, affiliato o influencer: il portale del proprio collaboratore.</summary>
    public const string Partner = "Partner";

    public static readonly IReadOnlyList<string> Tutti = [Amministratore, Staff, Partner];
}
