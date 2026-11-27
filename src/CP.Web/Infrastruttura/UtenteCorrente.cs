using System.Security.Claims;
using CP.Domain.Accessi;
using CP.Infrastructure.Identity;

namespace CP.Web.Infrastruttura;

/// <summary>Nomi delle politiche di autorizzazione (definite in Program.cs).</summary>
public static class Policy
{
    /// <summary>Back office: staff e super amministratore.</summary>
    public const string SoloStaff = nameof(SoloStaff);
    /// <summary>Portale del partner.</summary>
    public const string SoloPartner = nameof(SoloPartner);

    // Una politica per sezione del back office: il super amministratore le passa tutte, lo staff solo con il permesso.
    public const string Collaboratori = "Permesso." + nameof(PermessoStaff.Collaboratori);
    public const string Lead = "Permesso." + nameof(PermessoStaff.Lead);
    public const string Coupon = "Permesso." + nameof(PermessoStaff.Coupon);
    public const string Vendite = "Permesso." + nameof(PermessoStaff.Vendite);
    public const string Commissioni = "Permesso." + nameof(PermessoStaff.Commissioni);
    public const string Materiali = "Permesso." + nameof(PermessoStaff.Materiali);
    public const string Contratti = "Permesso." + nameof(PermessoStaff.Contratti);
    public const string Integrazioni = "Permesso." + nameof(PermessoStaff.Integrazioni);

    public static string Di(PermessoStaff permesso) => "Permesso." + permesso;
}

/// <summary>Chi sta usando l'applicazione e cosa può vedere (letto dai claim del cookie di login).</summary>
public sealed class UtenteCorrente(IHttpContextAccessor accessor)
{
    private ClaimsPrincipal User => accessor.HttpContext?.User ?? new ClaimsPrincipal();

    public string Email => User.FindFirstValue(ClaimTypes.Email) ?? User.Identity?.Name ?? "";
    public string Nome => User.FindFirstValue(ClaimsPersonalizzati.NomeVisualizzato) ?? Email;
    public string? UserId => User.FindFirstValue(ClaimTypes.NameIdentifier);
    public bool IsAutenticato => User.Identity?.IsAuthenticated == true;
    /// <summary>Super amministratore: tutte le sezioni, utenti dello staff e registro attività.</summary>
    public bool IsAmministratore => User.IsInRole(Ruoli.Amministratore);
    /// <summary>Vero anche per il super amministratore, che ha entrambi i ruoli.</summary>
    public bool IsStaff => User.IsInRole(Ruoli.Staff);
    public bool IsPartner => User.IsInRole(Ruoli.Partner);
    public Guid? CollaboratoreId => Guid.TryParse(User.FindFirstValue(ClaimsPersonalizzati.CollaboratoreId), out var g) ? g : null;

    /// <summary>Il super amministratore ha ogni permesso; lo staff quelli salvati come claim.</summary>
    public bool Ha(PermessoStaff permesso) =>
        IsAmministratore || (IsStaff && User.HasClaim(ClaimsPersonalizzati.Permesso, permesso.ToString()));

    public string Ruolo => IsAmministratore ? "Super amministratore" : IsStaff ? "Staff" : IsPartner ? "Partner" : "";
}
