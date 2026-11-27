namespace CP.Domain.Accessi;

/// <summary>
/// Sezioni del back office che un utente dello staff può gestire. Il super amministratore le ha tutte, più la gestione
/// degli utenti dello staff e il registro attività, che restano solo sue.
/// </summary>
public enum PermessoStaff
{
    Collaboratori,
    Lead,
    Coupon,
    Vendite,
    Commissioni,
    Materiali,
    Contratti,
    Integrazioni,
}

/// <summary>Etichetta di un utente dello staff (come "Contabilità"): non dà permessi, quelli sono in <see cref="PermessoStaff"/>.</summary>
public enum FunzioneStaff
{
    Amministrazione,
    Contabilita,
    Assistenza,
}

public static class PermessiStaff
{
    public static readonly IReadOnlyList<PermessoStaff> Tutti = Enum.GetValues<PermessoStaff>();

    public static string Nome(this PermessoStaff p) => p switch
    {
        PermessoStaff.Collaboratori => "Collaboratori",
        PermessoStaff.Lead => "Lead",
        PermessoStaff.Coupon => "Coupon e campagne",
        PermessoStaff.Vendite => "Vendite",
        PermessoStaff.Commissioni => "Commissioni",
        PermessoStaff.Materiali => "Materiali",
        PermessoStaff.Contratti => "Contratti e regole economiche",
        PermessoStaff.Integrazioni => "Integrazioni",
        _ => p.ToString(),
    };

    public static string Nome(this FunzioneStaff f) => f switch
    {
        FunzioneStaff.Amministrazione => "Amministrazione",
        FunzioneStaff.Contabilita => "Contabilità",
        FunzioneStaff.Assistenza => "Assistenza",
        _ => f.ToString(),
    };

    /// <summary>
    /// Permesso con il nome usato dal vecchio portale (<c>users.permissions</c>), per l'importazione.
    /// <c>admin_users</c> e <c>*</c> non sono permessi: corrispondono al ruolo di super amministratore.
    /// </summary>
    public static PermessoStaff? DaNomeVecchioPortale(string nome) => nome switch
    {
        "collaborators" => PermessoStaff.Collaboratori,
        "leads" => PermessoStaff.Lead,
        "coupons" => PermessoStaff.Coupon,
        "sales" => PermessoStaff.Vendite,
        "commissions" => PermessoStaff.Commissioni,
        "materials" => PermessoStaff.Materiali,
        "contracts" => PermessoStaff.Contratti,
        "integrations" => PermessoStaff.Integrazioni,
        _ => null,
    };

    /// <summary>Ruolo del vecchio portale (<c>admin</c>, <c>accounting</c>, <c>support</c>) come funzione; null per gli altri.</summary>
    public static FunzioneStaff? FunzioneDaRuoloVecchioPortale(string ruolo) => ruolo switch
    {
        "admin" => FunzioneStaff.Amministrazione,
        "accounting" => FunzioneStaff.Contabilita,
        "support" => FunzioneStaff.Assistenza,
        _ => null,
    };
}
