using CP.Domain.Accessi;
using CP.Domain.Common;
using CP.Domain.Registro;
using CP.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace CP.Tests.Domain;

public sealed class AccessiTests
{
    [Theory]
    [InlineData("collaborators", PermessoStaff.Collaboratori)]
    [InlineData("leads", PermessoStaff.Lead)]
    [InlineData("coupons", PermessoStaff.Coupon)]
    [InlineData("sales", PermessoStaff.Vendite)]
    [InlineData("commissions", PermessoStaff.Commissioni)]
    [InlineData("materials", PermessoStaff.Materiali)]
    [InlineData("contracts", PermessoStaff.Contratti)]
    [InlineData("integrations", PermessoStaff.Integrazioni)]
    public void I_permessi_del_vecchio_portale_hanno_un_corrispondente(string vecchio, PermessoStaff nuovo) =>
        Assert.Equal(nuovo, PermessiStaff.DaNomeVecchioPortale(vecchio));

    [Theory]
    [InlineData("admin_users")]
    [InlineData("*")]
    [InlineData("dashboard")]
    public void Ruoli_e_valori_sconosciuti_non_diventano_permessi(string vecchio) =>
        Assert.Null(PermessiStaff.DaNomeVecchioPortale(vecchio));

    [Fact]
    public void I_ruoli_admin_accounting_support_diventano_funzioni()
    {
        Assert.Equal(FunzioneStaff.Amministrazione, PermessiStaff.FunzioneDaRuoloVecchioPortale("admin"));
        Assert.Equal(FunzioneStaff.Contabilita, PermessiStaff.FunzioneDaRuoloVecchioPortale("accounting"));
        Assert.Equal(FunzioneStaff.Assistenza, PermessiStaff.FunzioneDaRuoloVecchioPortale("support"));
        Assert.Null(PermessiStaff.FunzioneDaRuoloVecchioPortale("super_admin"));
    }

    [Fact]
    public void Una_voce_di_registro_vuole_la_data_in_utc()
    {
        Assert.Throws<DomainException>(() => new VoceRegistro(DateTime.Now, null, null, "utente.invitato", "utente", "1", null, null, null));
        var v = new VoceRegistro(DateTime.UtcNow, "u1", "a@b.it", "utente.invitato", "utente", "1", null, "{}", "127.0.0.1");
        Assert.Equal("utente.invitato", v.Azione);
    }

    [Fact]
    public void L_hash_riconosce_bcrypt_e_chiede_di_riscriverlo()
    {
        var hasher = new HasherPassword(Options.Create(new PasswordHasherOptions()));
        var utente = new ApplicationUser();
        var bcrypt = BCrypt.Net.BCrypt.HashPassword("Segreta-123!", workFactor: 4);

        Assert.Equal(PasswordVerificationResult.SuccessRehashNeeded, hasher.VerifyHashedPassword(utente, bcrypt, "Segreta-123!"));
        Assert.Equal(PasswordVerificationResult.Failed, hasher.VerifyHashedPassword(utente, bcrypt, "Sbagliata-123!"));
        Assert.Equal(PasswordVerificationResult.Failed, hasher.VerifyHashedPassword(utente, "$2b$12$rovinato", "Segreta-123!"));

        var nuovo = hasher.HashPassword(utente, "Segreta-123!");
        Assert.False(HasherPassword.EBcrypt(nuovo));
        Assert.Equal(PasswordVerificationResult.Success, hasher.VerifyHashedPassword(utente, nuovo, "Segreta-123!"));
    }

    [Fact]
    public void Gli_hash_di_bcryptjs_con_prefisso_2a_e_2b_sono_entrambi_riconosciuti()
    {
        var hasher = new HasherPassword(Options.Create(new PasswordHasherOptions()));
        var h2b = BCrypt.Net.BCrypt.HashPassword("Segreta-123!", workFactor: 4);
        var h2a = "$2a$" + h2b[4..]; // bcryptjs scrive $2a$ o $2b$ con lo stesso algoritmo
        Assert.Equal(PasswordVerificationResult.SuccessRehashNeeded, hasher.VerifyHashedPassword(new ApplicationUser(), h2a, "Segreta-123!"));
    }
}
