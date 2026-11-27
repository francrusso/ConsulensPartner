using System.Security.Claims;
using CP.Domain.Accessi;
using CP.Infrastructure.Identity;
using CP.Web.Infrastruttura;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace CP.Tests.Web;

/// <summary>Le politiche delle sezioni del back office: il super amministratore passa sempre, lo staff solo con il permesso.</summary>
public sealed class PermessiTests : IDisposable
{
    private readonly AppFactory _app = new();

    public void Dispose() => _app.Dispose();

    private static ClaimsPrincipal Utente(string[] ruoli, params PermessoStaff[] permessi) => new(new ClaimsIdentity(
        ruoli.Select(r => new Claim(ClaimTypes.Role, r))
            .Concat(permessi.Select(p => new Claim(ClaimsPersonalizzati.Permesso, p.ToString()))),
        "test"));

    private async Task<bool> Passa(ClaimsPrincipal utente, PermessoStaff permesso)
    {
        using var scope = _app.Services.CreateScope();
        var auth = scope.ServiceProvider.GetRequiredService<IAuthorizationService>();
        return (await auth.AuthorizeAsync(utente, Policy.Di(permesso))).Succeeded;
    }

    [Fact]
    public async Task Lo_staff_passa_solo_le_sezioni_dei_suoi_permessi()
    {
        var staff = Utente([Ruoli.Staff], PermessoStaff.Commissioni, PermessoStaff.Contratti);
        Assert.True(await Passa(staff, PermessoStaff.Commissioni));
        Assert.True(await Passa(staff, PermessoStaff.Contratti));
        Assert.False(await Passa(staff, PermessoStaff.Coupon));
    }

    [Fact]
    public async Task Il_super_amministratore_passa_tutte_le_sezioni()
    {
        var admin = Utente([Ruoli.Amministratore, Ruoli.Staff]);
        foreach (var p in PermessiStaff.Tutti) Assert.True(await Passa(admin, p));
    }

    [Fact]
    public async Task Un_partner_con_un_claim_di_permesso_non_entra_nel_back_office()
    {
        // Difesa in profondità: il permesso vale solo insieme al ruolo Staff.
        var partner = Utente([Ruoli.Partner], PermessoStaff.Commissioni);
        Assert.False(await Passa(partner, PermessoStaff.Commissioni));
    }

    [Fact]
    public void Le_costanti_delle_politiche_corrispondono_ai_permessi()
    {
        Assert.Equal(Policy.Collaboratori, Policy.Di(PermessoStaff.Collaboratori));
        Assert.Equal(Policy.Lead, Policy.Di(PermessoStaff.Lead));
        Assert.Equal(Policy.Coupon, Policy.Di(PermessoStaff.Coupon));
        Assert.Equal(Policy.Vendite, Policy.Di(PermessoStaff.Vendite));
        Assert.Equal(Policy.Commissioni, Policy.Di(PermessoStaff.Commissioni));
        Assert.Equal(Policy.Materiali, Policy.Di(PermessoStaff.Materiali));
        Assert.Equal(Policy.Contratti, Policy.Di(PermessoStaff.Contratti));
        Assert.Equal(Policy.Integrazioni, Policy.Di(PermessoStaff.Integrazioni));
    }
}
