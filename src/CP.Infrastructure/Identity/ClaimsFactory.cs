using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace CP.Infrastructure.Identity;

public static class ClaimsPersonalizzati
{
    public const string NomeVisualizzato = "cp:nome";
    public const string CollaboratoreId = "cp:collaboratore_id";
    /// <summary>Un claim per ogni <see cref="CP.Domain.Accessi.PermessoStaff"/> dell'utente, salvato in AspNetUserClaims.</summary>
    public const string Permesso = "cp:permesso";
}

/// <summary>
/// Aggiunge al cookie di login il nome da mostrare e, per il partner, il collaboratore. I permessi dello staff sono
/// claim dell'utente: Identity li aggiunge da sé.
/// </summary>
internal sealed class ClaimsFactory(
    UserManager<ApplicationUser> userManager,
    RoleManager<IdentityRole> roleManager,
    IOptions<IdentityOptions> options)
    : UserClaimsPrincipalFactory<ApplicationUser, IdentityRole>(userManager, roleManager, options)
{
    protected override async Task<ClaimsIdentity> GenerateClaimsAsync(ApplicationUser user)
    {
        var id = await base.GenerateClaimsAsync(user);
        id.AddClaim(new Claim(ClaimsPersonalizzati.NomeVisualizzato, user.Nome.Length > 0 ? user.Nome : user.Email ?? ""));
        if (user.CollaboratoreId is { } c) id.AddClaim(new Claim(ClaimsPersonalizzati.CollaboratoreId, c.ToString()));
        return id;
    }
}
